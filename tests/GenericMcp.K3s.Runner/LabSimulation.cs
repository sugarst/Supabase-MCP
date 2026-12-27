using System.Text.Json.Nodes;
using static Candidate;
using static Canonical;

internal interface ILabTarget
{
    Task<string> Create(string ns,CancellationToken stop);
    Task<string> Uid(string ns,CancellationToken stop);
    Task Execute(string ns,string uid,LabStep operation,CancellationToken stop);
    Task Delete(string ns,string uid,CancellationToken stop);
}

internal static class LabRun
{
    internal static async Task Run(ILabTarget target,string profile,string ns,IReadOnlyList<LabStep> plan,CancellationToken stop)
    {
        LabEvidence.Owner(profile,ns);
        Require(plan.Count>1 && plan[0].Action=="create" && plan[0].Target==ns && plan[^1].Action=="collect","incomplete run");
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(stop);
        startup.CancelAfter(TimeSpan.FromSeconds(100));
        var uid=await target.Create(ns,startup.Token);
        Require(!string.IsNullOrWhiteSpace(uid),"missing namespace UID");
        try
        {
            foreach (var op in plan.Skip(1))
            {
                Require(op.Action!="create" && op.Seconds is >0 and <=300,"unexpected operation");
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(op.Seconds));
                Require(await target.Uid(ns,deadline.Token)==uid,"namespace UID changed");
                await target.Execute(ns,uid,op,deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            Require(await target.Uid(ns,cleanup.Token)==uid,"namespace changed, refused cleanup");
            await target.Delete(ns,uid,cleanup.Token);
        }
    }
}

internal sealed class LabSimulation(string sourceRoot=".") : ILabTarget
{
    private readonly Dictionary<string,JsonObject> resources=new();
    private readonly HashSet<string> ready=new(), foundations=new(), migrations=new(), checks=new(), probes=new();
    private readonly Queue<string> verification=new();
    private readonly JsonArray trace=new();
    private readonly string id=Guid.NewGuid().ToString("N");
    private string? current;
    private bool rolledBack,restored,restricted;
    private readonly HashSet<string> certificates=new();
    private string? profile,gateway;
    private bool provider,upgrade,guard,fixtures,restarted,checkedPods;
    private string[] sequence=[];
    private string ReadSource(string path)=>Source(Path.Combine(sourceRoot,path));
    internal bool Cleaned { get; private set; }
    internal Action<LabStep>? BeforeStep { get; init; }
    internal JsonArray Trace=>trace;

    public Task<string> Create(string ns,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Require(current==null && !Cleaned,"namespace already exists");
        profile=ns.Split('-')[2];
        LabEvidence.Owner(profile,ns);
        sequence=LabPlan.Migrations(profile,sourceRoot);
        // Independent acceptance order. An interrupted or reordered probe sequence must not
        // produce a successful report even if the same set of probes eventually ran.
        verification.Enqueue("check-pods/ready");
        verification.Enqueue("probe/"+(profile is "m3" or "m4"?"m2":profile)+"-client");
        if (profile=="m1")
        {
            verification.Enqueue("restart/delegation");
            verification.Enqueue("rollout/delegation");
            verification.Enqueue("assert/revocation-preserved");
        }
        if (profile=="m4") verification.Enqueue("probe/m4-client");
        if (profile is "m3" or "m4")
        {
            verification.Enqueue("probe/m3-browser");
            foreach (var check in new[]{"disabled-and-oauth-available","restored"})
            {
                verification.Enqueue("configure/"+(profile=="m4"?"OAUTH_DISCOVERY_ENABLED":"PORTAL_ENABLED"));
                verification.Enqueue("rollout/delegation");
                verification.Enqueue("assert/"+check);
                if (profile=="m4") verification.Enqueue("assert/gateway-trust-unchanged");
            }
        }
        verification.Enqueue("check-pods/ready");
        verification.Enqueue("collect/same-run");
        current=ns;
        return Task.FromResult(id);
    }

    public Task<string> Uid(string ns,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Require(ns==current,"wrong namespace");
        return Task.FromResult(id);
    }

    public Task Execute(string ns,string uid,LabStep op,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Require(uid==id && current==ns,"wrong owner");
        BeforeStep?.Invoke(op);
        var name=op.Target;
        var data=op.Data;
        if (restricted)
            Require(verification.TryDequeue(out var expected) && expected==op.Action+"/"+name,"missing or reordered verification");
        switch (op.Action)
        {
            case "apply":
                if (data==null) throw new InvalidDataException("missing manifest");
                var meta=data.Obj("metadata");
                Require(meta.Text("namespace")==ns && name==data.Text("kind")+"/"+meta.Text("name"),"invalid namespace or resource");
                if (name=="NetworkPolicy/isolate" && op.Phase=="fixtures")
                {
                    Require(new[]{"api","kc","db","client"}.All(app=>resources.ContainsKey("NetworkPolicy/"+app)) &&
                        data["spec"]!["ingress"]!.AsArray().Count==0 && data["spec"]!["egress"]!.AsArray().Count==0,
                        "missing network isolation");
                    restricted=true;
                }
                else Require(!resources.ContainsKey(name),"duplicate resource");
                if (name=="Deployment/gateway") gateway=Digest(data);
                resources[name]=data.DeepClone().AsObject();
                break;
            case "foundation":
                Require(certificates.Count==7 && (name!="api" || guard),"missing prerequisites");
                Require(resources.ContainsKey("ResourceQuota/bounds") && resources.ContainsKey("NetworkPolicy/isolate") &&
                    foundations.Add(name),"unbounded or duplicate workload");
                break;
            case "rollout":
                Require(foundations.Contains(name) || resources.ContainsKey("Deployment/"+name),"unknown rollout");
                ready.Add(name);
                break;
            case "wait":
                Require(ready.Contains(name=="pg_isready"?"db":"api"),"service not ready");
                break;
            case "migrate":
                Require(ready.Contains("db") && migrations.Count<sequence.Length && sequence[migrations.Count]==name &&
                    (profile is "m3" or "m4" ? provider : !name.EndsWith("/017_binding_recovery.sql") || upgrade) &&
                    migrations.Add(name) && Sha(ReadSource(name))==data!.Text("sha256"),"migration drift");
                break;
            case "database-check":
                Require(ready.Contains("api") && migrations.Count>0 && checks.Add(name),"database prerequisites missing");
                break;
            case "check-pods":
                Require(fixtures && restricted && ready.SetEquals(["db","kc","client","api","generic","order","delegation","gateway"]),"missing rollout");
                var pods=new JsonArray();
                foreach (var app in ready)
                {
                    string[] names=app switch
                    {
                        "api"=>["auth","edge","relay"],
                        "db" or "kc" or "client"=>[app],
                        _=>resources["Deployment/"+app].Obj("spec").Obj("template").Obj("spec").Items("containers").Select(c=>c.Text("name")).ToArray()
                    };
                    int count=resources.TryGetValue("Deployment/"+app,out var deployment)?deployment.Obj("spec").Number("replicas"):1;
                    if (deployment!=null)
                    {
                        Require(count==(app=="delegation"?2:1),"wrong replica count");
                        foreach (var container in deployment.Obj("spec").Obj("template").Obj("spec").Items("containers"))
                        {
                            var key=container.Text("name");
                            Require(container.Text("image").EndsWith("@"+data!.Text(key=="gateway"?"router":key),StringComparison.Ordinal),
                                "deployment image drift");
                        }
                    }
                    for (int i=0;i<count;i++)
                        pods.Add(ObjOf(new {metadata=new {name=app+"-"+i,@namespace=ns,labels=new {app}},
                            spec=new {containers=names.Select(n=>new {name=n})},
                            status=new {containerStatuses=names.Select(n=>new {name=n,ready=true,
                                imageID=data!.Text(n switch {"gateway"=>"router","client" or "relay"=>"adapter",_=>n})})}}));
                }
                LabEvidence.Runtime(pods,data!,ns);
                checkedPods=true;
                break;
            case "probe":
                Require(checkedPods && restricted && ready.Contains("delegation") && Sha(ReadSource("tests/k3s/"+name+".mjs"))==data!.Text("sha256") &&
                    probes.Add(name),"unexpected probe");
                break;
            case "restart":
                Require(probes.Contains("m1-client") && ready.Remove(name),"restart before readiness");
                restarted=true;
                break;
            case "configure":
                Require(probes.Contains("m3-browser"),"rollback before browser probe");
                var appContainer=resources["Deployment/delegation"].Obj("spec").Obj("template").Obj("spec").Items("containers")
                    .Single(c=>c.Text("name")=="delegation");
                var flag=appContainer.Items("env").Single(e=>e.Text("name")==name);
                var enable=data!["enabled"]!.GetValue<bool>();
                Require(flag.Text("value")==(enable?"false":"true") && ready.Remove("delegation"),"unexpected feature state");
                flag["value"]=enable?"true":"false";
                if (!enable) rolledBack=true;
                else restored=rolledBack;
                break;
            case "collect":
                Require(verification.Count==0 && probes.SetEquals(profile switch {
                    "m3"=>["m2-client","m3-browser"], "m4"=>["m2-client","m4-client","m3-browser"],
                    _=>[profile+"-client"] }) && (!probes.Contains("m3-browser") || restored) &&
                    (probes.Contains("m0-client") || checks.SetEquals(["empty","upgrade","governed"])),"incomplete simulation");
                break;
            case "certificate":
                Require(name is "db-tls" or "api-tls" or "generic-tls" or "order-tls" or "gateway-tls" or
                    "delegation-tls" or "client-tls" && certificates.Add(name),"invalid certificate request");
                break;
            case "configuration":
                Require(name=="realm" && JsonNode.DeepEquals(data,LabRealm.Create(profile!)) &&
                    resources.TryAdd("realm",data!),"realm drift");
                break;
            case "guard":
                Require(name==profile && migrations.Count==sequence.Length && resources.ContainsKey("realm") &&
                    data!["required"]!.GetValue<bool>()==(profile!="m0") &&
                    data["patEnabled"]!.GetValue<bool>()==(profile is "m2" or "m3" or "m4"),"guard drift");
                guard=true;
                break;
            case "provider":
                Require(profile is "m3" or "m4" && !provider && migrations.Count==0 && name=="tests/DatabaseChecks/provider.sql" &&
                    Sha(ReadSource(name).Split("create function public.verify")[0])==data!.Text("sha256"),"provider drift");
                provider=true;
                break;
            case "fixture":
                if (name=="upgrade-bindings")
                {
                    Require(sequence[migrations.Count].EndsWith("/017_binding_recovery.sql"),"incorrect upgrade fixture order");
                    upgrade=true;
                }
                else
                {
                    Require(name=="two-users-four-orders" && ready.Contains("gateway") && !restricted,"unexpected fixture");
                    fixtures=true;
                }
                break;
            case "assert":
                Require(name switch
                {
                    "empty-database"=>ready.Contains("db") && migrations.Count==0 && !provider,
                    "read-only-orders"=>provider && sequence.Length==migrations.Count,
                    "upgrade-preserves-healthy-sessions"=>upgrade && sequence.Length==migrations.Count,
                    "revocation-preserved"=>restarted && ready.Contains("delegation"),
                    "disabled-and-oauth-available"=>ready.Contains("delegation") && rolledBack && !restored,
                    "restored"=>ready.Contains("delegation") && restored,
                    "gateway-trust-unchanged"=>gateway==Digest(resources["Deployment/gateway"]),
                    _=>false
                },"invalid assertion sequence");
                break;
            default: throw new InvalidDataException("unknown simulation action");
        }
        trace.Add(ObjOf(new {phase=op.Phase,action=op.Action,target=name,seconds=op.Seconds,sha256=data==null?null:Digest(data)}));
        return Task.CompletedTask;
    }

    public Task Delete(string ns,string uid,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Require(ns==current && uid==id,"refused foreign cleanup");
        resources.Clear();
        current=null;
        Cleaned=true;
        return Task.CompletedTask;
    }
}
