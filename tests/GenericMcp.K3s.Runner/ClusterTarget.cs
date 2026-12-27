using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;
using static Candidate;

// Explicit opt-in only. The independently approved lab file contains synthetic, environment-specific
// dependencies. Never print its contents, kubectl output or credentials.
internal sealed class ClusterTarget(JsonObject lab,string config,LabCommand kubectl) : ILabTarget
{
    private readonly string owner=Guid.NewGuid().ToString("N");
    private readonly JsonArray receipts=new();
    internal string ReceiptDigest=>Digest(receipts);

    internal static JsonObject Approve(string path,string approval,string profile,string archive,JsonObject images)
    {
        var bytes=File.ReadAllBytes(path);
        Require(Catalog.Hash(bytes)==approval,"unapproved lab inputs");
        var lab=Parse(new System.Text.UTF8Encoding(false,true).GetString(bytes));
        Require(lab.Text("profile")==profile && lab.Text("archive")==archive &&
            JsonNode.DeepEquals(lab["images"],images) && Uri.TryCreate(lab.Text("server"),UriKind.Absolute,out var url) &&
            url.Scheme=="https" && url.UserInfo+url.Query+url.Fragment=="" && url.AbsolutePath=="/","unexpected lab target");
        Observation.Hash(lab.Text("configSha256"));
        return lab;
    }

    private Task<string> Command(CancellationToken stop,string? input,params string[] args)
    {
        Require(Catalog.Hash(File.ReadAllBytes(config))==lab.Text("configSha256"),"changed lab context");
        return kubectl(["--kubeconfig",config,..args],input,stop);
    }

    public async Task<string> Create(string ns,CancellationToken stop)
    {
        LabEvidence.Owner(lab.Text("profile"),ns);
        var view=Parse(await Command(stop,null,"config","view","--minify","-o","json"));
        var cluster=view.Items("clusters").Single().Obj("cluster");
        Require(cluster.Text("server")==lab.Text("server") && cluster["insecure-skip-tls-verify"]?.GetValue<bool>()!=true &&
            !cluster.ContainsKey("proxy-url"),"wrong cluster or insecure connection");
        var resource=ObjOf(new {apiVersion="v1",kind="Namespace",metadata=new {name=ns,labels=new Dictionary<string,string>
            {["mcp-lab-owner"]=owner,["pod-security.kubernetes.io/enforce"]="baseline"}}});
        return await Command(stop,Encode(resource),"create","-f","-","-o","jsonpath={.metadata.uid}");
    }

    public async Task<string> Uid(string ns,CancellationToken stop)
    {
        var item=Parse(await Command(stop,null,"get","namespace",ns,"-o","json")).Obj("metadata");
        Require(item.Text("name")==ns && item.Obj("labels").Text("mcp-lab-owner")==owner,"namespace ownership lost");
        return item.Text("uid");
    }

    public async Task Delete(string ns,string uid,CancellationToken stop)
    {
        Require(Guid.TryParseExact(uid,"D",out _),"invalid owner UID");
        var options=ObjOf(new {apiVersion="v1",kind="DeleteOptions",preconditions=new {uid}});
        await Command(stop,Encode(options),"delete","--raw","/api/v1/namespaces/"+ns,"-f","-");
        while ((await Command(stop,null,"get","namespace",ns,"--ignore-not-found","-o","name")).Length!=0)
            await Task.Delay(1000,stop);
    }

    private async Task Apply(string ns,JsonObject resource,CancellationToken stop)
    {
        var meta=resource.Obj("metadata");
        Require(!meta.ContainsKey("namespace") || meta.Text("namespace")==ns,"foreign lab namespace");
        meta["namespace"]=ns;
        var kind=resource.Text("kind");
        Require(resource.Text("apiVersion")== (kind switch {
            "ResourceQuota" or "Secret" or "ConfigMap" or "Service"=>"v1",
            "Deployment"=>"apps/v1","NetworkPolicy"=>"networking.k8s.io/v1",_=>throw new InvalidDataException("invalid lab kind")
        }),"invalid lab resource version");
        if (kind=="Service")
            Require((resource.Obj("spec")["type"]?.ToString()??"ClusterIP")=="ClusterIP" &&
                !resource.Obj("spec").ContainsKey("externalIPs"),"external lab service");
        if (kind=="Deployment")
        {
            var pod=resource.Obj("spec").Obj("template").Obj("spec");
            Require(!pod["automountServiceAccountToken"]!.GetValue<bool>(),"unexpected service account access");
            foreach (var key in new[]{"containers","initContainers"}.Where(pod.ContainsKey))
                foreach (var app in pod.Items(key))
                    Require(lab.Obj("images").Any(i=>i.Value!.ToString()==app.Text("image")),"unexpected lab image");
        }
        await Command(stop,Encode(resource),"-n",ns,"apply","--server-side","--field-manager=mcp-lab","-f","-");
    }

    public async Task Execute(string ns,string uid,LabStep op,CancellationToken stop)
    {
        var name=op.Target;
        Task<string> Run(string? stdin,params string[] args)=>Command(stop,stdin,["-n",ns,..args]);
        async Task Sql(string sql)=>await Run(sql,"exec","-i","deployment/db","--","psql","-X","-v","ON_ERROR_STOP=1","-U","postgres","-d","postgres");
        switch (op.Action)
        {
            case "apply":
                var resource=op.Data!.DeepClone().AsObject();
                if (resource.Text("kind")=="ConfigMap" && resource["data"]?["route.yaml"]!=null)
                {
                    var route=resource.Obj("data").Text("route.yaml");
                    var keys=lab.Obj("publicJwks");
                    Require(keys.Items("keys").Any() && keys.Items("keys").All(k=>k.Text("kty")=="RSA" &&
                        k.All(p=>p.Key is "kid" or "kty" or "alg" or "use" or "e" or "n")),"expected only public verification keys");
                    resource.Obj("data")["route.yaml"]=route.Replace("__INTERNAL_PUBLIC_KEYS__",Encode(keys).Replace("'","''"));
                }
                await Apply(ns,resource,stop);
                break;
            case "certificate" or "configuration" or "foundation" or "guard" or "fixture":
                if (op.Action=="guard")
                {
                    var pat=op.Data!["patEnabled"]!.GetValue<bool>()?"true":"false";
                    await Sql("update mcp_identity.guard_policy set pat_enabled="+pat+" where required;");
                }
                var entry=lab.Obj("resources").Obj(op.Action+"/"+name);
                Require(entry.Text("input")==Digest(op.Data) && entry.Items("objects").Any(),"unbound lab fixture");
                foreach (var item in entry.Items("objects"))
                    await Apply(ns,item.DeepClone().AsObject(),stop);
                break;
            case "rollout":
                await Run(null,"rollout","status","deployment/"+name,"--timeout=85s");
                break;
            case "restart":
                await Run(null,"rollout","restart","deployment/"+name);
                break;
            case "configure":
                await Run(null,"set","env","deployment/delegation",name+"="+op.Data!["enabled"]!.GetValue<bool>().ToString().ToLowerInvariant());
                break;
            case "provider" or "migrate":
                var sql=Source(name);
                if (op.Action=="provider") sql=sql.Split("create function public.verify")[0];
                Require(Sha(sql)==op.Data!.Text("sha256"),"changed installation module");
                await Sql(sql);
                break;
            case "check-pods":
                LabEvidence.Runtime(Parse(await Run(null,"get","pods","-o","json"))["items"]!.AsArray(),op.Data!,ns);
                break;
            case "wait" when name=="pg_isready":
                await Run(null,"exec","deployment/db","--","pg_isready","-U","postgres");
                break;
            case "wait" or "assert" or "probe" or "database-check" or "collect":
                var probe=op.Action=="probe"?Source("tests/k3s/"+name+".mjs"):null;
                if (probe!=null) Require(Sha(probe)==op.Data!.Text("sha256"),"changed client fixture");
                var request=ObjOf(new {ns,uid,profile=lab.Text("profile"),op.Action,op.Target,op.Phase,probe,prior=ReceiptDigest});
                var response=Parse(await Run(Encode(request),"exec","-i","deployment/client","--","/lab/check"));
                Require(response.Text("request")==Digest(request) && response["passed"]!.GetValue<bool>(),"lab probe failed");
                if (op.Action=="collect")
                {
                    var profile=lab.Text("profile");
                    LabEvidence.Metrics(profile,response.Obj("result"));
                    Require(response.Text("prior")==ReceiptDigest,"incomplete lab receipt chain");
                }
                receipts.Add(Digest(response));
                break;
            default: throw new InvalidDataException("unknown lab operation");
        }
    }
}
