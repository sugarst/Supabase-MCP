using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

// F0 validates the approved read profile. Candidate generation remains an explicit separate operation.
internal static class FrozenProfile
{
    private const string Phase = "deploy/k3s/phase2/";
    private const string Release = "catalog/releases/phase2-readonly-v1/";
    private static JsonObject Resource(string name,string kind) =>
        Catalog.Documents(File.ReadAllText(Phase+name)).Single(d=>d!.Text("kind")==kind)!.AsObject();
    private static string[] Strings(JsonObject parent,string name) =>
        parent[name]!.AsArray().Select(node=>node!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();

    public static JsonObject Check(string evidence)
    {
        Catalog.Baseline(evidence,false);
        var registry = Read("catalog/phase2-readonly.json");
        Registry.Validate(registry);
        var services = registry.Obj("services");
        var tools = registry.Items("tools").ToDictionary(t=>t.Text("publicName"));
        var client = Read(Release+"workbuddy.json");
        var files = Read(Release+"manifest.json");
        Require(Catalog.Hash(File.ReadAllBytes(Release+"manifest.json"))==
            "6c08c7edfac5e8571b5904768049e8e259ea8e09ebf4c3e718eba743039c5665","unexpected frozen release");
        Require(Directory.EnumerateFileSystemEntries(Release).Select(Path.GetFileName).Order(StringComparer.Ordinal)
            .SequenceEqual(files.Obj("sha256").Select(p=>p.Key).Append("manifest.json").Order(StringComparer.Ordinal)),
            "unexpected frozen release files");
        var digest = Digest(registry);
        Require(Catalog.Hash(File.ReadAllBytes("catalog/registry.schema.json"))==
            "0a1a65c01ed71840258ac2bc39779616a1e63609040884bcdca1d0e4a6d3f735","unreviewed schema change");
        Require(Catalog.Hash(File.ReadAllBytes(Release+"manifest.json"))==
            "6c08c7edfac5e8571b5904768049e8e259ea8e09ebf4c3e718eba743039c5665","unreviewed frozen release");
        Require(digest==files.Text("registrySha256") && digest==File.ReadAllText("catalog/phase2-readonly.sha256").Trim(),
            "registry mismatch");
        foreach (var pair in files.Obj("sha256"))
            Require(Catalog.Hash(File.ReadAllBytes(Release+pair.Key))==pair.Value!.ToString(),"changed candidate "+pair.Key);
        Require(tools.Count==8 && tools.Keys.Order(StringComparer.Ordinal).SequenceEqual(Strings(client,"tools")) &&
            client.Text("releaseId")==registry.Text("profile") && Strings(client,"scopes").SequenceEqual(["openid","order.check"]),
            "desktop client mismatch");
        JsonNode Snapshot(string name) => Decode(File.ReadAllText(Path.Combine(evidence,name+".json")));
        var generic = Snapshot("generic").AsObject();
        var order = Snapshot("order").AsObject();
        var reads = Snapshot("delegation").AsArray().Select(t=>t!.GetValue<string>()).Order(StringComparer.Ordinal);
        Require(reads.SequenceEqual(generic.Items("tools").Select(t=>t.Text("name")).Order(StringComparer.Ordinal)) &&
            Deep(Snapshot("generic-extended"),generic),"generic contract drift");
        var rules=Decode(File.ReadAllText(Phase+"rules.json")).AsArray();
        Require(rules.Count==1,"unexpected business rule");
        foreach (var (id,item) in tools)
        {
            var service = item.Text("service");
            var sdk = item.Obj("sdk");
            var name=sdk.Text("name");
            var observed=service=="generic"?generic:order;
            var contract=observed.Items("tools").Single(t=>t.Text("name")==name);
            var sample=observed.Obj("samples").Obj(name);
            var result=item.Text("resultEncoding")=="csv-text" ? JsonValue.Create(sample.Text("text")) : Decode(sample.Text("text"));
            Require(id==service+"__"+name && Deep(contract,sdk) &&
                Deep(item.Obj("sample")["arguments"],sample["arguments"]) && Deep(item.Obj("sample")["result"],result) &&
                Deep(sample["rejectedArguments"],item["rejectedArguments"]),"SDK drift "+id);
            if (service=="generic")
            {
                var auth=generic.Obj("authorization").Obj(name);
                Require(auth.Text("resource")==item.Text("resource") && auth.Text("operation")==item.Text("operation"),"resource drift");
                continue;
            }
            var delegation=item.Obj("delegation");
            var lookup = new JsonObject {["name"]=delegation.Text("target"),
                ["arguments"]=new JsonObject{[delegation.Text("to")]=sample.Obj("arguments")[delegation.Text("from")]!.DeepClone()}};
            var rule = new JsonObject { ["service"]=service, ["audience"]=services.Obj(service).Text("audience"),
                ["tool"]=id,["scope"]=services.Obj(service).Text("gatewayScope"),["from"]=delegation.Text("from"),["target"]=delegation.Text("target") };
            Require(Deep(lookup,sample["lookup"]) && Deep(rule,rules[0]),"business lookup drift");
        }
        var settings=Resource("kustomization.yaml","Kustomization").Items("configMapGenerator").Single(o=>o.Text("name")=="delegation-settings");
        Require(Strings(settings,"files").SequenceEqual(["RULES=rules.json"]) &&
            Strings(settings,"literals").Where(t=>t.StartsWith("ENABLE_MRTR=")).SequenceEqual(["ENABLE_MRTR=false"]),"write settings drift");
        var env=Resource("generic.yaml","Deployment").Obj("spec").Obj("template").Obj("spec").Items("containers").Single(c=>c.Text("name")=="generic")
            .Items("env").Where(e=>e.Text("name").StartsWith("Features__") || e.Text("name")=="Audit__Required")
            .ToDictionary(e=>e.Text("name"),e=>e.Text("value"));
        Require(env.Count==3 && env["Features__Extended"]=="true" && env["Features__Crud__Write"]=="false" && env["Audit__Required"]=="true",
            "deployment defaults");
        Require(Deep(Read("src/GenericMcp.Host/appsettings.json")["Features"],Parse("""
            {"Extended":false,"Crud":{"Read":true,"Write":false},"ExportCsv":true,"RunSql":false,
            "StorageBuckets":[],"ReadOnlyFunctions":[],"DirectorySubjects":[],"AdminTools":false,"OpsTools":false,"Realtime":false}
            """)),"host feature defaults");

        var route=Resource("route.yaml","MCPRoute").Obj("spec");
        var security=route.Obj("securityPolicy");
        var authorization=security.Obj("authorization");
        Require(route.Text("path")=="/mcp" && authorization.Count==2 && authorization.Text("defaultAction")=="Deny" &&
            Strings(security.Obj("oauth").Obj("protectedResourceMetadata"),"scopesSupported").SequenceEqual(["generic.read","order.check"]),
            "gateway security defaults");
        var backends=route.Items("backendRefs").ToDictionary(o=>o.Text("name"));
        Require(backends.Count==services.Count,"backend count");
        var allowed=new Dictionary<string,JsonObject>();
        foreach (var rule in authorization.Items("rules"))
        {
            var target=rule.Obj("target");
            var allow=rule.DeepClone().AsObject();
            allow.Remove("target");
            Require(target.Count==1 && target.Items("tools").Any(),"missing target");
            foreach (var t in target.Items("tools")) allowed.Add(t.Text("backend")+"__"+t.Text("tool"),allow);
        }
        Require(allowed.Count==tools.Count,"unexpected authorizations");
        foreach (var (name,entry) in services)
        {
            var config=entry!.AsObject();
            var backend=backends[name];
            var members=tools.Values.Where(t=>t.Text("service")==name).ToArray();
            Require(backend.Count==6 && backend.Text("group")=="gateway.envoyproxy.io" && backend.Text("kind")=="Backend" &&
                backend.Text("path")==config.Text("path") && Deep(backend["forwardHeaders"],config["forwardHeaders"]) &&
                backend.Obj("toolSelector").Count==1 && Strings(backend.Obj("toolSelector"),"include").SequenceEqual(
                members.Select(t=>t.Obj("sdk").Text("name")).Order(StringComparer.Ordinal)),"invalid backend");
            var expected = new JsonObject { ["action"]="Allow", ["source"]=new JsonObject{
                ["jwt"]=new JsonObject { ["scopes"]=new JsonArray(config.Text("gatewayScope")) }} };
            var cel=string.Join(" && ",config.Obj("requiredClaims").Select(p=>$"request.auth.jwt.claims[{Encode(p.Key)}] == {Encode(p.Value)}"));
            if (cel.Length>0) expected["cel"]=cel;
            Require(members.All(t=>Deep(allowed[t.Text("publicName")],expected)),"gateway authorization drift");
        }
        var audit=Regex.Replace(File.ReadAllText(Phase+"generic.conf"),"#.*$","",RegexOptions.Multiline);
        var locations=Regex.Matches(audit,@"location\s+=\s+(/internal/[^\s{]+)\s*\{\s*if\s*\(\$ssl_client_s_dn\s*!=\s*""CN=([^""]+)""\)\s*\{\s*return 403;\s*\}");
        Require(locations.Count==1 && locations[0].Groups[1].Value==services.Obj("order").Text("auditPath") &&
            locations[0].Groups[2].Value=="order","audit route drift");
        var sql=Regex.Replace(File.ReadAllText("docs/migrations/018_workload_audit.sql"),"--.*$","",RegexOptions.Multiline);
        var seeds=Regex.Matches(sql,@"(?i)insert\s+into\s+mcp_private\.audit_workloads\s+values\s*\(\s*'([^']+)'\s*,\s*'([^']+)'\s*\)\s*;");
        Require(seeds.Count==1 && seeds[0].Groups[1].Value=="order" && seeds[0].Groups[2].Value=="check_order","audit seed drift");
        return new JsonObject { ["status"]="passed", ["differences"]=new JsonArray(), ["profile"]=registry.Text("profile"),
            ["sha256"]=digest, ["candidate"]=files, ["tools"]=new JsonArray(tools.Keys.Order(StringComparer.Ordinal).Select(s=>(JsonNode)s).ToArray()),
            ["rejectedArguments"]=tools.Values.Sum(t=>t["rejectedArguments"]!.AsArray().Count) };
    }
    private static bool Deep(JsonNode? a,JsonNode? b) => JsonNode.DeepEquals(a,b);
}
