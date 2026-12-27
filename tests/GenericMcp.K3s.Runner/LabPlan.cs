using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;
using static Candidate;

internal sealed record LabStep(string Phase,string Action,string Target,JsonObject? Data=null,int Seconds=100);

// The planner has no Kubernetes or database client. The offline executor models ownership,
// sequencing and cleanup and exposes only digests of payloads.
internal static class LabPlan
{
    internal static JsonObject Edge(string direction,string service,int port) => new()
    {
        [direction]=new JsonArray(ObjOf(new {podSelector=new {matchLabels=new {app=service}}})),
        ["ports"]=new JsonArray(ObjOf(new {port}))
    };

    private static JsonObject Dns()=>Parse("""
        {"to":[{"namespaceSelector":{"matchLabels":{"kubernetes.io/metadata.name":"kube-system"}},
        "podSelector":{"matchLabels":{"k8s-app":"kube-dns"}}}],"ports":[{"protocol":"TCP","port":53},{"protocol":"UDP","port":53}]}
        """);

    internal static string[] Migrations(string profile,string sourceRoot=".")
    {
        if (profile is "m3" or "m4")
        {
            var platform=Path.GetFullPath(Path.Combine(sourceRoot,"docs/migrations/platform"));
            var root=Path.GetDirectoryName(platform)!;
            var entries=File.ReadLines(Path.Combine(platform,"install.sql")).Where(l=>l.StartsWith("\\ir ",StringComparison.Ordinal))
                .Select(l=>Path.GetRelativePath(root,Path.GetFullPath(l[4..],platform)).Replace('\\','/')).ToArray();
            Require(entries.Length>0 && entries.Distinct().Count()==entries.Length &&
                entries.All(p=>Regex.IsMatch(p,@"\A(?:(?:platform|optional)/)?[0-9]{3}_[a-z_]+\.sql\z") && !p.Contains("order_writes")),
                "unexpected platform migration");
            return entries.Select(p=>"docs/migrations/"+p).Append("samples/OrderExtension/database/order-read.sql").ToArray();
        }
        string[] historical=["000_local_seed","001_exposed_tables","002_readonly_role","003_rls_policies","005_read_only_launch",
            "optional/006_select_rows","optional/007_order_writes","009_tool_rbac","010_audit_events","011_audit_lifecycle",
            "012_identity_bindings","013_delegation_sessions","014_delegation_grants","015_delegation_lifecycle",
            "017_binding_recovery","018_workload_audit","020_identity_upgrade","021_workload_tools","022_platform_upgrade",
            "023_catalog_governance","024_identity_guard","025_personal_tokens","026_portal_sessions","027_delegation_reservations"];
        return historical.Select(m=>"docs/migrations/"+m+".sql").ToArray();
    }

    internal static List<LabStep> Build(string profile,string ns,JsonObject images,JsonArray workloads,string sourceRoot=".")
    {
        LabEvidence.Owner(profile,ns);
        var digests=LabEvidence.Digests(images);
        var steps=new List<LabStep>();
        string ReadSource(string file)=>Source(Path.Combine(sourceRoot,file));
        string phase="prepare";
        void Add(string action,string name,JsonObject? data=null,int seconds=100)=>steps.Add(new(phase,action,name,data,seconds));
        void Apply(JsonObject obj)
        {
            var meta=obj.Obj("metadata");
            Require(!meta.ContainsKey("namespace") || meta.Text("namespace")==ns,"foreign namespace");
            meta["namespace"]=ns;
            Add("apply",obj.Text("kind")+"/"+meta.Text("name"),obj);
        }
        void Policy(string name,JsonObject selector,JsonArray ingress,JsonArray egress) =>
            Apply(ObjOf(new {apiVersion="networking.k8s.io/v1",kind="NetworkPolicy",metadata=new {name},
                spec=new {podSelector=selector,policyTypes=new[]{"Ingress","Egress"},ingress,egress}}));
        void Restrict(string name,(string app,int port)[] inbound,(string app,int port)[] outbound)
        {
            var ingress=new JsonArray();
            var egress=new JsonArray(Dns());
            foreach (var (app,port) in inbound) ingress.Add(Edge("from",app,port));
            foreach (var (app,port) in outbound) egress.Add(Edge("to",app,port));
            Policy(name,ObjOf(new {matchLabels=new {app=name}}),ingress,egress);
        }
        void Rollout(string name)=>Add("rollout",name,null,90);
        void Probe(string name)
        {
            var file="tests/k3s/"+name+".mjs";
            Add("probe",name,ObjOf(new {sha256=Sha(ReadSource(file))}),300);
        }

        Add("create",ns);
        Apply(Parse("""
            {"apiVersion":"v1","kind":"ResourceQuota","metadata":{"name":"bounds"},"spec":{"hard":{
                "requests.cpu":"950m","requests.memory":"3300Mi","limits.memory":"5800Mi",
                "pods":"19","services.nodeports":"0","services.loadbalancers":"0"}}}
            """));
        Policy("isolate",new(),Decode("""[{"from":[{"podSelector":{}}]}]""").AsArray(),
            new JsonArray(Parse("""{"to":[{"podSelector":{}}]}"""),Dns()));
        phase="provision";
        foreach (var name in new[]{"db","api","generic","order","gateway","delegation","client"}) Add("certificate",name+"-tls");
        Add("configuration","realm",LabRealm.Create(profile));
        foreach (var app in new[]{"db","kc","client"})
            Add("foundation",app,ObjOf(new {image=images.Text(app=="client"?"adapter":app),port=app switch {"db"=>5432,"kc"=>8080,_=>0}}));
        phase="database";
        foreach (var app in new[]{"db","client","kc"}) Rollout(app);
        Add("wait","pg_isready",null,45);
        if (profile is "m3" or "m4")
        {
            Add("assert","empty-database");
            Add("provider","tests/DatabaseChecks/provider.sql",ObjOf(new {sha256=Sha(ReadSource("tests/DatabaseChecks/provider.sql").Split("create function public.verify")[0])}));
        }
        foreach (var path in Migrations(profile,sourceRoot))
        {
            if (path.EndsWith("/017_binding_recovery.sql") && profile is "m0" or "m1" or "m2") Add("fixture","upgrade-bindings");
            Add("migrate",path,ObjOf(new {sha256=Sha(ReadSource(path))}));
        }
        Add("assert",profile is "m3" or "m4"?"read-only-orders":"upgrade-preserves-healthy-sessions");
        Add("guard",profile,ObjOf(new {required=profile!="m0",patEnabled=profile is "m2" or "m3" or "m4"}));
        Add("foundation","api",ObjOf(new {auth=digests["auth"],relay=digests["adapter"],edge=digests["edge"],expiry=80,
            rotation=true,events=profile!="m0",portal=profile is "m3" or "m4"}));
        Rollout("api");
        Add("wait","identity-and-auth",null,150);
        if (profile!="m0")
        {
            phase="checks";
            foreach (var check in new[]{"empty","upgrade","governed"}) Add("database-check",check,null,300);
        }
        phase="deploy";
        var names=new HashSet<string>();
        foreach (var resource in workloads)
        {
            var item=resource!.AsObject();
            Require(item.Text("kind") is "ConfigMap" or "Service" or "Deployment" or "NetworkPolicy","forbidden resource");
            if (item.Text("kind")=="Deployment") Require(names.Add(item.Obj("metadata").Text("name")),"duplicate deployment");
            Apply(item);
        }
        Require(names.SetEquals(["generic","order","delegation","gateway"]),"wrong deployment set");
        foreach (var app in new[]{"generic","order","delegation","gateway"}) Rollout(app);
        phase="fixtures";
        Add("fixture","two-users-four-orders");
        Rollout("api");
        Restrict("db",[("api",5432),("generic",5432),("delegation",5432)],[]);
        Restrict("kc",[("api",8080)],[]);
        Restrict("api",[("client",8443),("generic",8443),("order",8443),("delegation",8443)],[("db",5432),("kc",8080)]);
        Restrict("client",[],[("api",8443),("delegation",8081)]);
        Policy("isolate",new(),new(),new());
        phase=profile is "m3" or "m4"?"regression":"verify";
        Add("check-pods","ready",digests);
        Probe((profile is "m3" or "m4"?"m2":profile)+"-client");
        if (profile=="m1")
        {
            phase="persistence";
            Add("restart","delegation");
            Rollout("delegation");
            Add("assert","revocation-preserved");
        }
        if (profile=="m4") { phase="verify"; Probe("m4-client"); }
        if (profile is "m3" or "m4")
        {
            phase="browser";
            Probe("m3-browser");
            phase="rollback";
            var setting=profile=="m4"?"OAUTH_DISCOVERY_ENABLED":"PORTAL_ENABLED";
            foreach (var enabled in new[]{false,true})
            {
                Add("configure",setting,ObjOf(new {enabled}));
                Rollout("delegation");
                Add("assert",enabled?"restored":"disabled-and-oauth-available");
                if (profile=="m4") Add("assert","gateway-trust-unchanged");
            }
        }
        phase="report";
        Add("check-pods","ready",digests);
        Add("collect","same-run");
        return steps;
    }
}
