using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

// Recompute the complete plan from an immutable pair of archived bundles. This does not
// establish provenance of a new candidate. No activation SQL is produced for offline inputs.
public static class Delivery
{
    private static string[] Strings(JsonNode? array) =>
        array?.AsArray().Select(n => n!.GetValue<string>()).ToArray() ?? [];
    private static JsonArray Sorted(IEnumerable<string> items) =>
        new(items.Order(StringComparer.Ordinal).Select(s => (JsonNode)s).ToArray());
    private static JsonArray Except(IEnumerable<string> left, IEnumerable<string> right) =>
        Sorted(left.Except(right,StringComparer.Ordinal));

    private sealed record Fact(string[] Permissions, JsonObject Binding, string Contract);

    private static Dictionary<string,Fact> Facts(JsonObject? bundle)
    {
        var result = new Dictionary<string,Fact>(StringComparer.Ordinal);
        if (bundle == null) return result;
        var policy = bundle.Obj("delegation.json");
        var tables = bundle.Obj("generic.json").Obj("tables");
        void Add(JsonObject item, IEnumerable<string> permissions, JsonObject binding)
        {
            var name = item.Text("tool");
            result.Add(name,new Fact(permissions.Distinct().Order(StringComparer.Ordinal).ToArray(),
                binding,Digest(bundle.Obj("contracts.json")[name])));
        }
        foreach (var item in policy.Items("direct"))
        {
            var resource = item.Text("resource");
            var table = resource.StartsWith("public.",StringComparison.Ordinal) ? tables[resource[7..]] : null;
            var binding = new JsonObject();
            foreach (var key in new[] { "resource","operation","key" })
                if (item.ContainsKey(key)) binding.Add(key,item[key]?.DeepClone());
            Add(item,Strings(item["scopes"]).Concat(Strings(table?["operations"]?[item.Text("operation")])),binding);
        }
        foreach (var rule in policy.Items("rules"))
        {
            var permissions = result["generic__"+rule.Text("target")].Permissions.Append(rule.Text("scope")).Append("pilot=enabled");
            if (rule["table"] != null)
            {
                var table = rule.Text("table");
                permissions = permissions.Concat(Strings(policy["metadata"]![table])).Concat(Strings(tables[table]!["metadataScopes"]));
            }
            Add(rule,permissions,rule);
        }
        return result;
    }

    private sealed record Resource(string Type, string[] Columns, string[] Metadata, JsonNode? Shape);
    private static Dictionary<string,Resource> Resources(JsonObject? bundle)
    {
        var map = new Dictionary<string,Resource>();
        if (bundle == null) return map;
        var generic = bundle.Obj("generic.json");
        var metadata = bundle.Obj("delegation.json")["metadata"];
        foreach (var key in new[] { "tables","views" })
        foreach (var (name,value) in generic.Obj(key))
        {
            var table = key=="tables";
            var required = Strings(table ? value!["metadataScopes"] : value).Concat(Strings(metadata?[name]));
            map.Add("public."+name,new Resource(table?"table":"view",table?Strings(value!["columns"]):[],
                required.Distinct().Order(StringComparer.Ordinal).ToArray(), table ? value!["shape"] : null));
        }
        return map;
    }

    private static JsonArray ResourceChanges(JsonObject? previous, JsonObject current)
    {
        var before = Resources(previous);
        var after = Resources(current);
        var changes = new JsonArray();
        foreach (var name in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var old = before.GetValueOrDefault(name);
            var next = after.GetValueOrDefault(name);
            if (old != null && next != null && old.Type==next.Type && old.Columns.SequenceEqual(next.Columns)
                && old.Metadata.SequenceEqual(next.Metadata) && JsonNode.DeepEquals(old.Shape,next.Shape)) continue;
            changes.Add(new JsonObject
            {
                ["name"]=name, ["from"]=old?.Type, ["to"]=next?.Type,
                ["columnsAdded"]=Except(next?.Columns??[],old?.Columns??[]),
                ["columnsRemoved"]=Except(old?.Columns??[],next?.Columns??[]),
                ["shapeBefore"]=old?.Shape?.DeepClone(),
                ["shapeAfter"]=next?.Shape?.DeepClone(),
                ["requirementsDropped"]=Except(old?.Metadata??[],next?.Metadata??[]),
                ["requirementsAdded"]=Except(next?.Metadata??[],old?.Metadata??[])
            });
        }
        return changes;
    }

    internal static JsonObject Difference(JsonObject? previous, JsonObject current)
    {
        var before = Facts(previous);
        var after = Facts(current);
        static JsonObject Permissions(Dictionary<string,Fact> facts) =>
            new(facts.Select(f => KeyValuePair.Create<string,JsonNode?>(f.Key,Sorted(f.Value.Permissions))));
        static JsonObject Projection(JsonObject? bundle) => bundle==null ? new() : new()
        {
            ["resources"]=bundle["generic.json"]!["tables"]!.DeepClone(),
            ["views"]=bundle["generic.json"]!["views"]!.DeepClone(),
            ["metadata"]=bundle["delegation.json"]!["metadata"]!.DeepClone()
        };
        var result = new JsonObject
        {
            ["added"]=Except(after.Keys,before.Keys), ["removed"]=Except(before.Keys,after.Keys),
            ["before"]=Permissions(before), ["after"]=Permissions(after),
            ["resources"]=ResourceChanges(previous,current),
            ["projection"]=Projection(current), ["previousProjection"]=Projection(previous)
        };
        foreach (var key in new[] { "expanded","restricted","remapped","contracts" }) result[key]=new JsonArray();
        foreach (var (name,item) in after)
        {
            if (!before.TryGetValue(name,out var old)) continue;
            if (old.Permissions.Except(item.Permissions).Any()) result["expanded"]!.AsArray().Add(name);
            if (item.Permissions.Except(old.Permissions).Any()) result["restricted"]!.AsArray().Add(name);
            if (!JsonNode.DeepEquals(old.Binding,item.Binding)) result["remapped"]!.AsArray().Add(name);
            if (old.Contract!=item.Contract) result["contracts"]!.AsArray().Add(name);
        }
        return result;
    }

    internal static JsonObject Images(JsonObject bundle)
    {
        var images = new JsonObject();
        foreach (var image in bundle.Obj("kustomization").Items("images"))
        {
            var name = image.Text("name").Split('/')[^1];
            var digest = image.Text("digest");
            Require(Regex.IsMatch(name,@"\A[a-z][a-z0-9]{0,23}\z") &&
                Regex.IsMatch(digest,@"\Asha256:[0-9a-f]{64}\z"),"invalid image lock");
            images.Add(name,digest);
        }
        return images;
    }

    public static void Review(string file, JsonObject report)
    {
        var commit = report.Text("sourceBase");
        Require(report["offlineOnly"]!.GetValue<bool>() && Regex.IsMatch(commit,@"\A[0-9a-f]{40}\z"),"offline report required");
        foreach (var profile in new[] { "business","inventory-only" })
        {
            JsonObject? previous = null;
            string? priorDigest = null;
            int revision = 0;
            foreach (var stage in report.Obj("profiles").Items(profile))
            {
                var dir = Path.Combine(Path.GetDirectoryName(file)!,profile,"r"+(++revision));
                var expected = stage.Obj("plan");
                var hash = expected.Obj("record").Text("manifestSha256");
                var current = Catalog.Verify(dir,hash);
                var actual=Build(dir,current,hash,previous,priorDigest,profile,revision,commit,"rehearsal",true);
                Require(JsonNode.DeepEquals(stage,actual),$"{profile} revision {revision}: review drift");
                priorDigest=hash;
                previous=current;
            }
            Require(revision==(profile=="business"?4:3),"incomplete rehearsal");
        }
    }

    internal static JsonObject Build(string dir,JsonObject current,string hash,JsonObject? previous,string? priorDigest,
        string profile,int revision,string commit,string environment,bool dirty,JsonObject? requested=null,string? registrySha256=null,
        JsonObject? runtime=null,string? previousDirectory=null)
    {
        Require(Regex.IsMatch(commit,@"\A[0-9a-f]{40}\z") && Regex.IsMatch(environment,@"\A[a-z][a-z0-9-]{0,47}\z"),
            "invalid commit or environment");
        var manifest = current.Obj("manifest");
        var identity = current.Obj("identity-plan.json");
        var isolation = current.Obj("isolation.json");
        var images = Images(current);
        var priorImages = previous==null ? new JsonObject() : Images(previous);
        var generic = current.Obj("generic.json");
        var visibility = requested?.DeepClone().AsObject() ?? new JsonObject();
        if (requested==null && profile=="inventory-only" && revision==1)
            foreach (var entry in generic.Obj("tables")) visibility[entry.Key]=true;
        static string[] Names(JsonObject? b) =>
            b?.Obj("identity-plan.json").Items("workloads").Select(w=>w.Text("name")).ToArray() ?? [];
        static string[] Paths(JsonObject? b) =>
            b?.Obj("identity-plan.json").Items("workloads").SelectMany(w=>w.Items("audit")).Select(a=>a.Text("path")).ToArray() ?? [];
        var workloads = Names(current);
        var rendered = Catalog.Render(dir,out var renderedSha256);
        Catalog.Verify(dir,hash);
        var deployments = rendered.Where(o=>o!.Text("kind")=="Deployment").Select(o=>o!.AsObject()).ToArray();
        Require(deployments.Select(o=>o.Obj("metadata").Text("name")).Order(StringComparer.Ordinal)
            .SequenceEqual(workloads.Concat(["delegation","gateway","generic"]).Order(StringComparer.Ordinal)),"workload drift");
        Observation.CheckResources(rendered,workloads.Select(name=>(name,name)));
        Catalog.CheckWorkloadBindings(rendered,current.Obj("delegation.json"));
        var maintenance=rendered.Single(o=>o!.Text("kind")=="CronJob")!.Obj("spec").Obj("jobTemplate").Obj("spec")
            .Obj("template").Obj("spec").Items("containers").Single();
        Require(maintenance.Text("name")=="psql","unexpected maintenance container");
        var containers = deployments.SelectMany(d=>d.Obj("spec").Obj("template").Obj("spec").Items("containers")).Append(maintenance).ToArray();
        Require(containers.Select(c=>c.Text("name")).ToHashSet().SetEquals(images.Select(p=>p.Key)) &&
            containers.All(c=>c.Text("image")=="registry.example.invalid/mcp/"+c.Text("name")+"@"+images.Text(c.Text("name"))),
            "rehearsal image drift");
        Observation.Isolation(Names(previous).Union(workloads));
        Require(current.Obj("delegation.json").Number("revision")==revision &&
            JsonNode.DeepEquals(Observation.Isolation(workloads),isolation),"invalid offline transition");
        Require(JsonNode.DeepEquals(Sorted(identity.Items("retired").Select(p=>p.Text("path"))),
            Except(Paths(previous),Paths(current))),"unexpected retirement");
        if (previous!=null && JsonNode.DeepEquals(previous["generic.json"],generic) && !Paths(previous).SequenceEqual(Paths(current)))
            foreach (var name in new[] { "generic","delegation","gateway","edge","postgrest","psql" })
                Require(images.Text(name)==priorImages.Text(name),"unexpected shared image change");
        if (previous!=null) Require(previous.Obj("delegation.json").Number("revision")<revision,"non-monotonic transition");
        foreach (var (table,enabled) in visibility)
        {
            Require(Regex.IsMatch(table,@"\A[a-z][a-z0-9_]{0,62}\z") && enabled is JsonValue flag && flag.TryGetValue<bool>(out var shown)
                && (generic.Obj("tables").ContainsKey(table) || !shown && previous?.Obj("generic.json").Obj("tables").ContainsKey(table)==true),
                "invalid visibility");
        }
        var record = new JsonObject
        {
            ["environment"]=environment, ["releaseId"]=manifest.Text("releaseId"), ["revision"]=revision,
            ["previousId"]=previous?.Obj("manifest").Text("releaseId"), ["previousManifestSha256"]=priorDigest,
            ["manifestSha256"]=hash, ["policySha256"]=manifest.Obj("sha256").Text("delegation.json"),
            ["genericSha256"]=manifest.Obj("sha256").Text("generic.json"), ["sourceCommit"]=commit, ["visibility"]=visibility
        };
        var plan = new JsonObject
        {
            ["record"]=record, ["dirty"]=dirty, ["profile"]=profile, ["isolation"]=isolation.DeepClone(),
            ["images"]=images, ["previousImages"]=priorImages, ["changes"]=Difference(previous,current),
            ["retired"]=identity["retired"]!.DeepClone(), ["identity"]=identity.DeepClone()
        };
        if (profile=="registered")
        {
            Observation.Hash(registrySha256 ?? throw new InvalidDataException("missing registration approval"));
            plan["registrySha256"]=registrySha256;
        }
        if (runtime != null)
        {
            var binding = ColdStart.Render(runtime, environment, rendered, images);
            plan["runtime"] = binding;
            if (binding.ContainsKey("foundations"))
            {
                plan["runtimeSha256"] = Digest(binding);
                if (previous != null && previousDirectory != null)
                {
                    var priorObjects = Catalog.Render(previousDirectory, out _);
                    Catalog.Verify(previousDirectory, priorDigest!);
                    // Compare rendered Pod templates, not kustomization.yaml. Adding a Service,
                    // NetworkPolicy or new Deployment changes the latter by construction.
                    var oldNames = Names(previous);
                    var added = workloads.Except(oldNames).Order(StringComparer.Ordinal).ToArray();
                    var removed = oldNames.Except(workloads).Order(StringComparer.Ordinal).ToArray();
                    foreach (var deployment in deployments)
                    {
                        var app = deployment.Obj("metadata").Text("name");
                        if (added.Contains(app)) continue;
                        var prior = priorObjects.Single(o => o!.Text("kind") == "Deployment" &&
                            o!.Obj("metadata").Text("name") == app)!.AsObject();
                        Require(JsonNode.DeepEquals(prior["spec"], deployment["spec"]),
                            "retained Deployment changed during catalog update: " + app);
                    }
                    Require(images.All(p=>!priorImages.ContainsKey(p.Key) || priorImages.Text(p.Key)==images.Text(p.Key)),
                        "image change requires a separate release");
                    var targets = new JsonObject();
                    foreach (var app in binding.Items("batches").Single(b => b.Text("name") == "platform")
                        .Obj("resources").Items("items"))
                    {
                        var name = app.Obj("metadata").Text("name");
                        var spec = app.Obj("spec");
                        var replicas = spec.Number("replicas");
                        Require(replicas > 0, "missing shared replicas");
                        targets[name] = Candidate.ObjOf(new { replicas, templateSha256 = Digest(spec["template"]) });
                    }
                    Require(targets.Select(t => t.Key).ToHashSet().SetEquals(["generic","delegation","gateway"]),
                        "missing catalog recipients");
                    foreach (var name in added)
                    {
                        var app = binding.Items("batches").Single(b => b.Text("name") == "business-" + name)
                            .Obj("resources").Items("items").Single();
                        var spec = app.Obj("spec");
                        var contracts = new JsonObject();
                        foreach (var (key,tool) in current.Obj("contracts.json"))
                            if (key.StartsWith(name+"__",StringComparison.Ordinal)) contracts.Add(key,tool!.DeepClone());
                        Require(contracts.Count > 0 && spec.Number("replicas") > 0, "missing business workload");
                        targets[name] = Candidate.ObjOf(new { replicas=spec.Number("replicas"),
                            templateSha256=Digest(spec["template"]), contractSha256=Digest(contracts) });
                    }
                    var route = binding.Items("batches").SelectMany(b => b.Obj("resources").Items("items"))
                        .Single(r => r.Text("kind") == "ConfigMap" && r.Obj("data").ContainsKey("route.yaml"));
                    plan["inPlace"] = Candidate.ObjOf(new {
                        map = "catalog-live", targets, added, removed,
                        capacity = Observation.Capacity(oldNames.Union(workloads)),
                        imageReplacements = Array.Empty<string>(),
                        routeSha256 = Candidate.Sha(route.Obj("data").Text("route.yaml")),
                        priorPolicy = previous.Obj("manifest").Obj("sha256").Text("delegation.json"),
                        priorProjection = previous.Obj("manifest").Obj("sha256").Text("generic.json")
                    });
                }
            }
        }
        plan["planSha256"]=Digest(plan);
        return Candidate.ObjOf(new {plan, tools=current["workbuddy.json"]!["tools"], renderedSha256,files=manifest.Obj("sha256").Count});
    }
}
