using System.Text;
using System.Text.Json.Nodes;
using static Canonical;

internal static class Overlays
{
    private const string Frozen = "catalog/releases/phase2-readonly-v1";
    public static void Check()
    {
        var manifest=Read(Path.Combine(Frozen,"manifest.json"));
        var hashes=manifest.Obj("sha256");
        var registry=Read("catalog/phase2-readonly.json");
        Require(manifest.Text("registrySha256")==Digest(registry) &&
            Digest(registry)==File.ReadAllText("catalog/phase2-readonly.sha256").Trim(),"registry drift");
        Require(Directory.EnumerateFileSystemEntries(Frozen).Select(Path.GetFileName).ToHashSet()
            .SetEquals(hashes.Select(p=>p.Key).Append("manifest.json")),"unexpected frozen files");
        foreach (var (file,digest) in hashes)
        {
            Require(Path.GetFileName(file)==file && Catalog.Hash(File.ReadAllBytes(Path.Combine(Frozen,file)))==digest!.ToString(),
                "frozen release drift");
        }
        Verify("shadow",Frozen,hashes);
        Verify("enforce","deploy/k3s/phase2-enforce",hashes);
    }

    private static void Verify(string mode,string directory,JsonObject hashes)
    {
        var resources=Catalog.Render(directory).Select(n=>n!.AsObject()).ToArray();
        JsonObject Find(string kind,string name) => resources.Single(o=>o.Text("kind")==kind && o.Obj("metadata").Text("name")==name);
        JsonObject Spec(string name) => Find("Deployment",name).Obj("spec").Obj("template").Obj("spec");
        JsonObject Container(string name,string? app=null) => Spec(name).Items("containers").Single(c=>c.Text("name")== (app??name));
        JsonObject Env(string name,string? app=null)
        {
            var result=new JsonObject();
            foreach(var e in Container(name,app).Items("env"))
                result.Add(e.Text("name"),(e["value"] ?? e["valueFrom"])!.DeepClone());
            return result;
        }
        JsonObject Config(string name,string path,string? app=null)
        {
            var mount=Container(name,app).Items("volumeMounts").Single(m=>m.Text("mountPath")==path);
            Require(mount["readOnly"]!.GetValue<bool>(),"writable configuration");
            var volume=Spec(name).Items("volumes").Single(v=>v.Text("name")==mount.Text("name"));
            return Find("ConfigMap",volume.Obj("configMap").Text("name")).Obj("data");
        }
        void CheckHash(string text,string file) => Require(Catalog.Hash(Encoding.UTF8.GetBytes(text))==hashes.Text(file),file+" drift");
        var policy=Read("catalog/business/isolation.v1.json");
        var w=policy.Obj("workload");
        var order=Env("order");
        var peak=(w.Number("replicas")+w.Number("maxSurge"))*w.Number("maxConcurrent");
        Require(order.Text("RateLimit__Enabled")=="true" &&
            order.Text("RateLimit__MaxConcurrent")==w["maxConcurrent"]!.ToString() &&
            order.Text("RateLimit__PermitsPerMinute")==w["permitsPerMinute"]!.ToString() &&
            peak+policy.Number("reserved")<=int.Parse(Env("generic","postgrest").Text("PGRST_DB_POOL")) &&
            Config("order","/config","edge").Text("locations.conf").Contains($"limit_conn business_reads {w.Number("maxConcurrent")};"),
            "workload budget drift");
        var route=Config("gateway","/config").Text("route.yaml");
        CheckHash(route,"route.yaml");
        const string jwks = """{"keys":[]}""";
        Require(Catalog.Documents(route.Replace("__PUBLIC_JWKS__",jwks)).First(o=>o!.Text("kind")=="ConfigMap")!
            .Obj("data").Text("jwks")==jwks,"missing verification keys");
        CheckHash(Config("gateway","/config","edge").Text("locations.conf"),"gateway.conf");
        var generic=Env("generic");
        var delegation=Env("delegation");
        CheckHash(Config("generic","/catalog").Text("generic.json"),"generic.json");
        CheckHash(Config("delegation","/catalog").Text("delegation.json"),"delegation.json");
        Require(generic.Text("Catalog__Sha256")==hashes.Text("generic.json") &&
            delegation.Text("CATALOG_SHA256")==hashes.Text("delegation.json") &&
            generic.Text("Catalog__ComparisonOnly")== (mode=="shadow"?"true":"false") &&
            generic.Text("Catalog__DelegatedOnly")== (mode=="enforce"?"true":"false") &&
            generic.Text("Kestrel__Endpoints__Capabilities__ClientCertificateMode")=="RequireCertificate" &&
            generic.Obj("Catalog__DelegationCertificateSha256").Obj("configMapKeyRef").Text("name")=="catalog-verification" &&
            delegation.Text("CATALOG_MODE")==mode && delegation.Text("CAPABILITIES")=="https://generic:8445/internal/capabilities",
            "unexpected delegation settings");
        Require(mode=="enforce" ? delegation.Text("GENERIC")=="https://generic:8445/mcp" &&
            delegation.Obj("CATALOG_APPROVED_SHA256").Obj("configMapKeyRef").Text("name")=="catalog-approval"
            : !delegation.ContainsKey("CATALOG_APPROVED_SHA256") && !delegation.ContainsKey("GENERIC"),"unexpected approval mode");
        Require(Find("Service","generic").Obj("spec").Items("ports").Select(p=>p.Number("port")).Order()
            .SequenceEqual([8443,8444,8445]),"service port drift");
        var incoming=Find("NetworkPolicy","generic").Obj("spec").Items("ingress").Single(e=>e.Items("ports").Any(p=>p.Number("port")==8445));
        Require(JsonNode.DeepEquals(incoming,Parse("""{"from":[{"podSelector":{"matchLabels":{"app":"delegation"}}}],"ports":[{"port":8445}]}""")),
            "unexpected capabilities ingress");
        Console.WriteLine($"PASS {mode} listener, policies, proxy, router and NetworkPolicy");
    }
}
