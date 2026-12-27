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

    public static void Baseline(string directory, bool businessOnly)
    {
        var expected = Read("catalog/business/baseline.v1.json");
        foreach (var (file,digest) in expected.Obj("snapshots"))
        {
            if (businessOnly && file is not ("inventory.json" or "order.json")) continue;
            Require(Digest(Decode(File.ReadAllText(Path.Combine(directory,file)))) == digest!.ToString(),file + " SDK drift");
        }
        foreach (var (file,digest) in expected.Obj("contracts"))
            Require(Digest(Decode(File.ReadAllText(file))) == digest!.ToString(),file + " policy drift");
        var stock = Read(Path.Combine(directory,"inventory.json")).Obj("samples").Obj("check_stock");
        var lookup = new JsonObject { ["name"]="get_stock_items", ["arguments"]=new JsonObject { ["id"]=stock.Obj("arguments")["itemId"]!.DeepClone() } };
        Require(JsonNode.DeepEquals(lookup,stock["lookup"]) && JsonNode.DeepEquals(Parse(stock.Text("text")),
            new JsonObject { ["result"]="sufficient", ["traceId"]="<traceId>" }),"stock sample mismatch");
    }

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
        Require(tools.SequenceEqual(client["tools"]!.AsArray().Select(t=>t!.GetValue<string>())) &&
            tools.SequenceEqual(result.Obj("contracts.json").Select(p=>p.Key).Order(StringComparer.Ordinal)) &&
            client["retryOnSession404"]!.AsArray().All(t=>tools.Contains(t!.GetValue<string>())),"tool policy drift");
        Delivery.Images(result);
        return result;
    }

    internal static void CheckWorkloadBindings(JsonArray objects, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            var spec = objects.Single(o=>o!.Text("kind")=="Deployment" && o!.Obj("metadata").Text("name")==name)!.Obj("spec");
            var app = spec.Obj("template").Obj("spec").Items("containers").Single(c=>c.Text("name")==name);
            Require(app.Items("volumeMounts").Single(v=>v.Text("mountPath")=="/identity" && v["readOnly"]?.GetValue<bool>()==true)
                .Text("name")=="keys","invalid identity mount");
            if (Regex.IsMatch(name,@"\A[a-z][a-z0-9]{0,18}unit[12]\z"))
            {
                var selector = new JsonObject { ["app"]=name };
                var service = objects.Single(o=>o!.Text("kind")=="Service" && o!.Obj("metadata").Text("name")==name)!;
                var env = app.Items("env").Where(e=>e.Text("name").StartsWith("Audit__Tools__",StringComparison.Ordinal)).ToArray();
                var proof = app.Items("env").Where(e=>e.Text("name")=="Delegation__WorkloadKey").ToArray();
                Require(JsonNode.DeepEquals(spec.Obj("selector")["matchLabels"],selector) &&
                    JsonNode.DeepEquals(service.Obj("spec")["selector"],selector) && env.Length==1 &&
                    proof.Length==1 && env.Concat(proof)
                        .All(e=>e.Obj("valueFrom").Obj("secretKeyRef").Text("name")==name+"-proof"),"unit isolation drift");
            }
        }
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
                ["deployment"]=name, ["container"]=name, ["image"]=image, ["sdk"]=sdk.Text(name), ["spec"]=Digest(spec),
                ["contract"]=Digest(contracts), ["rights"]=Digest(new JsonObject { ["rules"]=rules, ["workload"]=workload.DeepClone() })
            });
        }
        Require(services.Count == sdk.Count && deployments.Keys.ToHashSet().SetEquals(services.Select(p=>p.Key)
            .Concat(["generic","gateway","delegation"])),"unexpected services");
        CheckWorkloadBindings(objects,services.Select(s=>s.Key));
        var state = new JsonObject
        {
            ["environment"]=request.Text("environment"), ["manifest"]=trusted, ["isolation"]=bundle["isolation.json"]!.DeepClone(),
            ["epoch"]=request["epoch"]?.DeepClone(), ["revision"]=policy.Number("revision"),
            ["active"]=archive.Obj("sha256").Text("delegation.json"), ["platform"]=Digest(normalized), ["services"]=services
        };
        Observation.Live(state,objects);
        if (approved != null)
        {
            foreach (var (name,item) in services)
            {
                var image = approved.Obj("services").Obj(name).Text("image");
                Observation.Image(image);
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
