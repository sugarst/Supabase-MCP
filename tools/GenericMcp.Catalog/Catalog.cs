using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using static Canonical;

public static class Catalog
{
    internal static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    internal static JsonArray Documents(string source)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(source));
        var remaining = 250000;
        var anchors = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
        var aliases = 0;
        JsonNode? ConvertNode(YamlNode node, int depth)
        {
            Require(--remaining >= 0 && depth < 64,"invalid YAML structure");
            if (!node.Anchor.IsEmpty && !anchors.Add(node)) Require(++aliases <= 32,"too many YAML aliases");
            if (node is YamlMappingNode map)
            {
                var obj = new JsonObject();
                foreach (var (key,value) in map.Children)
                {
                    Require(key is YamlScalarNode && key.ToString() != "<<","invalid mapping key");
                    obj.Add(((YamlScalarNode)key).Value!, ConvertNode(value,depth+1));
                }
                return obj;
            }
            if (node is YamlSequenceNode list)
                return new JsonArray(list.Children.Select(child => ConvertNode(child,depth+1)).ToArray());
            var scalar = (YamlScalarNode)node;
            var text = scalar.Value ?? "";
            if (scalar.Style == ScalarStyle.Plain)
            {
                if (text is "" or "~" or "null" or "Null" or "NULL") return null;
                if (bool.TryParse(text,out var boolean)) return boolean;
                if (int.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var number)) return number;
            }
            return text;
        }
        return new JsonArray(yaml.Documents.Select(doc => ConvertNode(doc.RootNode,0)).ToArray());
    }

    internal static JsonArray Render(string directory) => Render(directory,out _);
    internal static JsonArray Render(string directory,out string digest)
    {
        var info = new ProcessStartInfo("kubectl") { RedirectStandardOutput=true, UseShellExecute=false,
            StandardOutputEncoding=Encoding.UTF8 };
        info.ArgumentList.Add("kustomize");
        info.ArgumentList.Add(Path.GetFullPath(directory));
        using var child = Process.Start(info)!;
        var text = child.StandardOutput.ReadToEndAsync();
        if (!child.WaitForExit(60000)) { child.Kill(true); throw new TimeoutException(); }
        Require(child.ExitCode == 0,"offline rendering failed");
        var yaml = text.GetAwaiter().GetResult();
        digest=Hash(Encoding.UTF8.GetBytes(yaml));
        return Documents(yaml);
    }

    public static JsonObject Verify(string directory, string trusted)
    {
        Require(!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint),"expected a release directory");
        byte[] FileBytes(string name)
        {
            Require(Regex.IsMatch(name,@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z"),"invalid release filename");
            var path = Path.Combine(directory,name);
            Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint),"linked release file");
            return File.ReadAllBytes(path);
        }
        var raw = FileBytes("manifest.json");
        Require(Hash(raw) == trusted,"untrusted release manifest");
        var manifest = Parse(Encoding.UTF8.GetString(raw));
        var names = manifest.Obj("sha256");
        var actual = Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Require(actual.SequenceEqual(names.Select(p=>p.Key).Append("manifest.json").Order(StringComparer.Ordinal)),"unexpected release files");
        var result = new JsonObject { ["manifest"]=manifest };
        foreach (var (file,digest) in names)
        {
            var data = FileBytes(file);
            Require(Hash(data)==digest!.ToString(),"release drift: "+file);
            if (file.EndsWith(".json",StringComparison.Ordinal)) result.Add(file,Parse(Encoding.UTF8.GetString(data)));
            if (file=="kustomization.yaml") result.Add("kustomization",Documents(Encoding.UTF8.GetString(data)).Single()!.DeepClone());
        }
        var policy = result.Obj("delegation.json");
        var client = result.Obj("workbuddy.json");
        var id = manifest.Text("releaseId");
        Require(id==policy.Text("releaseId")+"-r"+policy.Number("revision") && id==client.Text("releaseId") &&
            id==result.Obj("identity-plan.json").Text("releaseId") && policy.Text("releaseId")==result.Obj("generic.json").Text("releaseId"),
            "release identity drift");
        var tools = policy.Items("direct").Concat(policy.Items("rules")).Select(item=>item.Text("tool")).Order(StringComparer.Ordinal).ToArray();
        var identity = result.Obj("identity-plan.json");
        var scopes = policy.Items("direct").SelectMany(t=>Candidate.Strings(t["scopes"]!))
            .Concat(policy.Obj("metadata").SelectMany(p=>Candidate.Strings(p.Value!)))
            .Concat(policy.Items("rules").Select(r=>r.Text("scope")))
            .Where(scope=>scope!=policy.Text("entryScope")).Distinct().Order(StringComparer.Ordinal).ToArray();
        var retries = Candidate.Strings(client["retryOnSession404"]!);
        Require(scopes.SequenceEqual(Candidate.Strings(identity["optionalScopes"]!)) &&
            scopes.Prepend("openid").SequenceEqual(Candidate.Strings(client["scopes"]!)) &&
            Candidate.Strings(identity["defaultScopes"]!).SequenceEqual([policy.Text("entryScope")]),"client scope drift");
        Require(tools.SequenceEqual(Candidate.Strings(client["tools"]!)) &&
            tools.SequenceEqual(result.Obj("contracts.json").Select(p=>p.Key).Order(StringComparer.Ordinal)) &&
            retries.Distinct().Count()==retries.Length && retries.All(tools.Contains),"tool policy drift");
        Delivery.Images(result);
        return result;
    }

    internal static void CheckProofs(Dictionary<string,JsonObject> env, Dictionary<string,(string Service,string Key)> expected)
    {
        var actual=env.Keys.Where(key=>
        {
            var k=key.Replace(":","__",StringComparison.Ordinal);
            return k.StartsWith("Audit__Tools__",StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith("Audit__Workloads__",StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Delegation__WorkloadKey",StringComparison.OrdinalIgnoreCase) ||
                k.EndsWith("_WORKLOAD_KEY",StringComparison.OrdinalIgnoreCase);
        }).ToHashSet(StringComparer.Ordinal);
        Require(actual.SetEquals(expected.Keys),"unexpected workload credential set");
        foreach (var (name,(service,key)) in expected)
        {
            var value=env[name];
            Require(value.Count==2 && value["valueFrom"] is JsonObject {Count:1} source &&
                source["secretKeyRef"] is JsonObject {Count:2} secret &&
                secret["name"]?.ToString()==service+"-proof" && secret["key"]?.ToString()==key,
                "wrong workload or per-tool audit credential");
        }
    }

    internal static void CheckWorkloadBindings(JsonArray objects, JsonObject policy)
    {
        var deployments=objects.OfType<JsonObject>().Where(o=>o.Text("kind")=="Deployment");
        Dictionary<string,JsonObject> EnvironmentOf(string app)=>deployments.Single(o=>o.Obj("metadata").Text("name")==app)
            .Obj("spec").Obj("template").Obj("spec").Items("containers").Single(c=>c.Text("name")==app)
            .Items("env").ToDictionary(e=>e.Text("name"));
        var host=EnvironmentOf("generic");
        var delegation=EnvironmentOf("delegation");
        Require(!host.ContainsKey("Features__Extended") && host["Features__Crud__Write"].Text("value")=="false" &&
            host["Catalog__DelegatedOnly"].Text("value")=="true" && host["Audit__Required"].Text("value")=="true" &&
            delegation["CATALOG_MODE"].Text("value")=="enforce" && !delegation.ContainsKey("RULES") &&
            delegation["GATEWAY_TOKEN_ISSUER"].Text("value")=="https://delegation.internal" &&
            delegation["GATEWAY_TOKEN_AUDIENCE"].Text("value")=="https://gateway.internal/mcp","invalid governed settings");
        foreach (var app in new[]{"generic","delegation","gateway"})
        {
            var pod=deployments.Single(o=>o.Obj("metadata").Text("name")==app).Obj("spec").Obj("template").Obj("spec");
            var mounts=pod.Items("containers").Single(c=>c.Text("name")==app).Items("volumeMounts");
            Require(mounts.Any(m=>m.Text("name")=="catalog-live" && m.Text("mountPath")=="/catalog" &&
                !m.ContainsKey("subPath") && m["readOnly"]!.GetValue<bool>()) &&
                pod.Items("volumes").Single(v=>v.Text("name")=="catalog-live").Obj("configMap").Text("name")=="catalog-live",
                "invalid projected directory");
            if (app=="gateway")
            {
                Require(EnvironmentOf(app)["MCP_RUNTIME"].Text("value")=="gateway" &&
                    !mounts.Any(m=>m.Text("mountPath")=="/proofs"),"unexpected gateway role");
                continue;
            }
            var secret=app=="generic" ? "catalog-audit-verifiers" : "catalog-workload-verifiers";
            Require(mounts.Any(m=>m.Text("name")=="catalog-verifiers" && m.Text("mountPath")=="/proofs" &&
                m["readOnly"]!.GetValue<bool>() && !m.ContainsKey("subPath")) &&
                pod.Items("volumes").Single(v=>v.Text("name")=="catalog-verifiers").Obj("secret").Text("secretName")==secret,
                "wrong verifier binding");
        }
        foreach (var group in policy.Items("rules").GroupBy(r=>r.Text("service"),StringComparer.Ordinal))
        {
            var name=group.Key;
            var sender=new Dictionary<string,(string,string)> { ["Delegation__WorkloadKey"]=(name,"workload") };
            var reference=name.ToUpperInvariant()+"_WORKLOAD_KEY";
            foreach (var rule in group)
            {
                var full=rule.Text("tool");
                Require(rule.Text("workloadKeyRef")==reference && full.StartsWith(name+"__",StringComparison.Ordinal),
                    "wrong workload identity");
                var tool=full[(name.Length+2)..];
                sender.Add($"Audit__Tools__{tool}__Key",(name,"audit-"+tool));
            }
            CheckProofs(EnvironmentOf(name),sender);
            var spec = objects.Single(o=>o!.Text("kind")=="Deployment" && o!.Obj("metadata").Text("name")==name)!.Obj("spec");
            var app = spec.Obj("template").Obj("spec").Items("containers").Single(c=>c.Text("name")==name);
            Require(app.Items("volumeMounts").Single(v=>v.Text("mountPath")=="/identity" && v["readOnly"]?.GetValue<bool>()==true)
                .Text("name")=="keys","invalid identity mount");
            if (Regex.IsMatch(name,@"\A[a-z][a-z0-9]{0,18}unit[12]\z"))
            {
                var selector = new JsonObject { ["app"]=name };
                var service = objects.Single(o=>o!.Text("kind")=="Service" && o!.Obj("metadata").Text("name")==name)!;
                Require(JsonNode.DeepEquals(spec.Obj("selector")["matchLabels"],selector) &&
                    JsonNode.DeepEquals(service.Obj("spec")["selector"],selector) && group.Count()==1,"unit isolation drift");
            }
        }
        CheckProofs(host,new());
        CheckProofs(delegation,new());
    }

    public static JsonObject Implementation(JsonObject request, JsonObject? approved = null)
    {
        Require(request.ContainsKey("epoch"),"explicit archive epoch required");
        var directory = request.Text("directory");
        var trusted = request.Text("manifest");
        var bundle = Verify(directory,trusted);
        var objects = Render(directory);
        Verify(directory,trusted);
        var policy = bundle.Obj("delegation.json");
        var archive = bundle.Obj("manifest");
        var identity = bundle.Obj("identity-plan.json");
        var sdk = request.Obj("sdk");
        var images = Delivery.Images(bundle);
        JsonObject? binding = null;
        if (request.ContainsKey("runtime") || request.ContainsKey("runtimeSha256"))
        {
            var runtime = request.Obj("runtime");
            Require(runtime.ContainsKey("foundations"), "independent releases require pre-existing foundations");
            binding = ColdStart.Render(runtime,request.Text("environment"),objects,images);
            Require(Digest(binding) == request.Text("runtimeSha256"), "unapproved runtime configuration");
            objects = new JsonArray(binding.Items("batches").SelectMany(b => b.Obj("resources").Items("items"))
                .Select(o => o.DeepClone()).ToArray());
        }
        var services = new JsonObject();
        var normalized = objects.DeepClone().AsArray();
        var deployments = normalized.Where(o => o!.Text("kind")=="Deployment").ToDictionary(o=>o!.Obj("metadata").Text("name"),o=>o!.Obj("spec"));
        foreach (var workload in identity.Items("workloads"))
        {
            var name = workload.Text("name");
            var rules = new JsonArray();
            var contracts = new JsonArray();
            foreach (var rule in policy.Items("rules").Where(r=>r.Text("service")==name))
            {
                rules.Add(rule.DeepClone());
                contracts.Add(bundle.Obj("contracts.json")[rule.Text("tool")]!.DeepClone());
            }
            Require(rules.Count>0,"missing rules");
            var spec = deployments[name];
            var app = spec.Obj("template").Obj("spec").Items("containers").Single(c=>c.Text("name")==name);
            var image = app.Text("image");
            Require(image.Split('@').Last()==images.Text(name) && app.Remove("image"),"image lock drift");
            services.Add(name,new JsonObject
            {
                ["deployment"]=name, ["container"]=name, ["image"]=image, ["sdk"]=sdk.Text(name), ["spec"]=Observation.SpecDigest(spec),
                ["contract"]=Digest(contracts), ["rights"]=Digest(new JsonObject { ["rules"]=rules, ["workload"]=workload.DeepClone() })
            });
        }
        Require(services.Count == sdk.Count && deployments.Keys.ToHashSet().SetEquals(services.Select(p=>p.Key)
            .Concat(["generic","gateway","delegation"]).Concat(binding == null ? [] : new[] {"entry","docs"})),"unexpected services");
        CheckWorkloadBindings(objects,policy);
        var state = new JsonObject
        {
            ["environment"]=request.Text("environment"), ["manifest"]=trusted, ["isolation"]=bundle["isolation.json"]!.DeepClone(),
            ["epoch"]=request["epoch"]?.DeepClone(), ["revision"]=policy.Number("revision"),
            ["active"]=archive.Obj("sha256").Text("delegation.json"), ["platform"]=Digest(normalized), ["services"]=services
        };
        if (binding != null)
        {
            state["runtime"] = new JsonObject { ["sha256"]=request.Text("runtimeSha256"), ["serviceDomain"]=binding.Text("serviceDomain") };
            state["platform"] = Observation.Platform(state,objects);
        }
        Observation.Live(state,objects);
        if (approved != null)
        {
            foreach (var (name,item) in services)
            {
                var image = approved.Obj("services").Obj(name).Text("image");
                Observation.Image(image);
                if (binding != null)
                    Require(Observation.Repository(image)==Observation.Repository(item!.Text("image")),"business repository drift");
                item!["image"]=image;
                var spec = objects.Single(o=>o!.Text("kind")=="Deployment" && o!.Obj("metadata").Text("name")==name)!.Obj("spec");
                spec.Obj("template").Obj("spec").Items("containers").Single(c=>c.Text("name")==name)["image"]=image;
            }
            Require(JsonNode.DeepEquals(state,approved),"incompatible implementation");
            Observation.Live(state,objects);
        }
        return new JsonObject { ["state"]=state, ["objects"]=objects, ["renderedSha256"]=Digest(objects) };
    }
}
