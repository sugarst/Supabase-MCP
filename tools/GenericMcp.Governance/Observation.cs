using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

public static class Observation
{
    private static string FilePath(string name) => Path.Combine(AppContext.BaseDirectory, "policies", name);
    private static readonly JsonObject Policy = Read(FilePath("isolation.v1.json"));
    private static readonly JsonObject Unit = Read(FilePath("isolation.tool-v1.json"));
    private static readonly string Prefix = File.ReadAllText(FilePath("service.conf"))
        .ReplaceLineEndings("\n").Split("__AUDIT_LOCATIONS__")[0];

    public static void VerifySources()
    {
        Require(JsonNode.DeepEquals(Policy, Read("catalog/business/isolation.v1.json")) &&
            JsonNode.DeepEquals(Unit, Read("catalog/business/isolation.tool-v1.json")) &&
            File.ReadAllText(FilePath("service.conf")).ReplaceLineEndings("\n") ==
                File.ReadAllText("deploy/k3s/business/service.conf").ReplaceLineEndings("\n"),
            "policy sources changed, rebuild required");
    }

    public static void Hash(string value) => Require(Regex.IsMatch(value, @"\A[a-f0-9]{64}\z"), "expected sha256");

    // Verify measurements independently of the receiver's aggregate pass/fail flag.
    public static void FaultMetrics(JsonObject metrics)
    {
        var burst = metrics.Items("burst").ToArray();
        Require(burst.Length == 16, "incomplete fault waves");
        for (var i = 0; i < burst.Length; i++)
        {
            var ms = burst[i]["ms"]!.GetValue<double>();
            var outcome = burst[i].Text("outcome");
            Require(double.IsFinite(ms) && ms >= 0 && (i != 8 || ms >= 4000), "invalid fault duration");
            // error-200 is an explicit JSON-RPC error inside an HTTP success response.
            Require(i == 0 ? outcome == "aborted" : outcome is "error-200" or "error-502" or "error-503" or "error-504",
                "unexpected fault outcome");
        }
        foreach (var (key, percentile, limit) in new[] { ("samples", "readP95", 500), ("checks", "controlP95", 2000) })
        {
            var values = metrics[key]!.AsArray().Select(v => v!.GetValue<double>()).Order().ToArray();
            Require(values.Length == 20 && values.All(double.IsFinite) && values[0] > 0 &&
                values[18] == metrics[percentile]!.GetValue<double>() && values[18] <= limit, "p95 budget");
        }
    }

    public static void BusinessAccess(JsonObject access, JsonObject platform)
    {
        Require(JsonNode.DeepEquals(access, Parse("""{"desktop":true,"pat":true,"unselectedDenied":4,"missingRead":403}""")),
            "missing business access controls");
        Require(JsonNode.DeepEquals(platform, Parse("""{"old":403,"stale":409,"reauthorized":true,"revoked":401}""")),
            "invalid platform reauthorization");
    }

    public static void RolloutMetrics(JsonObject metrics)
    {
        string[] phases = ["promote", "promote", "during-promote", "rollback", "rollback", "during-rollback", "verified", "verified"];
        var samples = metrics.Items("samples").ToArray();
        Require(metrics.Number("orders") == 8 && metrics.Number("stock") == 8 && metrics.Number("revoked") == 401 &&
            samples.Select(s => s.Text("phase")).SequenceEqual(phases), "incomplete rollout or revocation");
        double previous = 0;
        foreach (var sample in samples)
        {
            var start = sample["start"]!.GetValue<double>();
            var elapsed = sample["elapsed"]!.GetValue<double>();
            Require(start >= previous && elapsed >= 0 && double.IsFinite(start + elapsed), "invalid rollout interval");
            previous = start + elapsed;
        }
    }

    public static void RevocationMetrics(JsonObject race, JsonObject audit)
    {
        Require(race.Number("stale") is 401 or 403 && race.Number("blocked") == 403 &&
            !race["patHint"]!.GetValue<bool>() && race["inventory"]!.GetValue<bool>() && race["generic"]!.GetValue<bool>(),
            "revocation must preserve unrelated reads");
        var metrics = audit.Obj("metrics");
        var exception = audit.Obj("exception");
        var gap = metrics.Text("gap");
        Require(metrics["restored"]!.GetValue<bool>() && Regex.IsMatch(gap, @"\A[0-9a-f]{32}\z") &&
            exception.Text("trace") == gap && exception.Number("attempts") == 1, "unmatched audit recovery");
    }
    public static void Image(string value) => Require(Regex.IsMatch(value, @"\A[^\s@]+@sha256:[a-f0-9]{64}\z"), "immutable image required");
    private static bool IsUnit(string name) => Regex.IsMatch(name, @"\A[a-z][a-z0-9]{0,18}unit[12]\z");
    public static JsonObject Isolation(IEnumerable<string> services)
    {
        var names = services.Order(StringComparer.Ordinal).ToArray();
        var units = names.Where(IsUnit).ToArray();
        var w = Policy.Obj("workload");
        Require(names.Distinct().Count() == names.Length &&
            units.All(x => units.Contains(x[..^1] + (x.EndsWith('1') ? "2" : "1"))) &&
            Unit.Text("strategy") == "Recreate" && Unit.Number("maxSurge") == 0 && Unit.Number("replicas") == 1 &&
            Unit.Number("maxConcurrent") == 1 && Unit.Number("permitsPerMinute") == 6, "B15 tool isolation profile");
        Require(new[] { "replicas", "maxSurge", "maxConcurrent", "permitsPerMinute" }.All(key => w.Number(key) > 0),
            "B15 invalid workload budget");
        var pods = checked((names.Length - units.Length) * (w.Number("replicas") + w.Number("maxSurge")));
        int peak = checked(pods * w.Number("maxConcurrent") + units.Length);
        int rate = checked(pods * w.Number("permitsPerMinute") + 2 * units.Length * Unit.Number("permitsPerMinute"));
        Require(Policy.Number("version") == 1 && Policy.Number("reserved") > 0 && Policy.Number("reservedPerMinute") > 0 &&
            (long)peak + Policy.Number("reserved") <= Math.Min(Policy.Number("pool"), Policy.Number("genericConcurrency")) &&
            (long)rate + Policy.Number("reservedPerMinute") <= Policy.Number("genericPerMinute"), "B15 shared capacity exceeded");
        var result = new JsonObject { ["policy"]=Policy.DeepClone(), ["services"]=new JsonArray(names.Select(n => (JsonNode)n).ToArray()), ["peak"]=peak };
        if (units.Length != 0)
        {
            result["units"] = new JsonArray(units.Select(n => (JsonNode)n).ToArray());
            result["unit"] = Unit.DeepClone();
            result["rate"] = rate;
        }
        return result;
    }

    public static void State(JsonObject state)
    {
        var services = state.Obj("services");
        Require(JsonNode.DeepEquals(state["isolation"], Isolation(services.Select(p => p.Key))), "B15 isolation evidence mismatch");
        Require(state.Count == 8 && state.ContainsKey("epoch") &&
            Regex.IsMatch(state.Text("environment"), @"\A[a-z][a-z0-9-]{0,47}\z") && state.Number("revision") > 0 &&
            (state["epoch"] == null || state.Number("epoch") >= 0), "invalid platform observation");
        foreach (var field in new[] { "manifest", "active", "platform" }) Hash(state.Text(field));
        var used = new HashSet<string> { "generic", "delegation", "gateway", "edge", "postgrest" };
        foreach (var (name, entry) in services)
        {
            var item = entry!.AsObject();
            string deployment = item.Text("deployment"), app = item.Text("container");
            Require(item.Count == 7 && Regex.IsMatch(name, @"\A[a-z][a-z0-9]{0,23}\z") &&
                deployment.Length != 0 && app.Length != 0 && used.Add(deployment), "one workload per registered business service");
            Require(name == deployment && name == app || !new[]{name,deployment,app}.Any(IsUnit),"B15 unit identity drift");
            foreach (var field in new[] { "contract","rights","sdk","spec" }) Hash(item.Text(field));
            Image(item.Text("image"));
        }
    }

    private static JsonObject Pod(JsonObject spec) => spec.Obj("template").Obj("spec");
    private static JsonObject App(JsonObject spec, string name) => Pod(spec).Items("containers").Single(c => c.Text("name") == name);
    private static void Env(JsonObject app, string key, string value)
    {
        var actual = app.Items("env").Single(e => e.Text("name").Replace(":","__").Equals(key, StringComparison.OrdinalIgnoreCase));
        Require(actual.Count == 2 && actual.Text("name") == key && actual.Text("value") == value,"B15 environment drift");
    }
    private static void Workload(JsonObject spec, string name, bool external)
    {
        var unit = IsUnit(name);
        var w = unit ? Unit : Policy.Obj("workload");
        var strategy = spec.Obj("strategy");
        Require(spec.Number("replicas") == w.Number("replicas") && (unit
            ? strategy.Count == 1 && strategy.Text("type") == "Recreate"
            : (strategy["type"]?.ToString() ?? "RollingUpdate") == "RollingUpdate" &&
            JsonNode.DeepEquals(strategy["rollingUpdate"],new JsonObject { ["maxSurge"]=w.Number("maxSurge"),["maxUnavailable"]=0 })),
            "B15 replica or surge drift");
        var pod = Pod(spec);
        var app = App(spec, name);
        Require(new[] { "args","command","envFrom" }.All(k => app[k] is null or JsonArray { Count:0 }) &&
            pod["initContainers"] is null or JsonArray { Count:0 } && pod.Items("containers").Count() == 2 &&
            JsonNode.DeepEquals(app.Obj("resources")["limits"],new JsonObject { ["cpu"]=w.Text("cpu"), ["memory"]=w.Text("memory") }),
            "B15 resource limits or overrides");
        Env(app,"RateLimit__Enabled","true");
        Env(app,"RateLimit__MaxConcurrent",w["maxConcurrent"]!.ToString());
        Env(app,"RateLimit__PermitsPerMinute",w["permitsPerMinute"]!.ToString());
        Env(app,"SecretsDirectory","/identity");
        var volume = pod.Items("volumes").Single(v => v.Text("name") == "keys");
        var projection = volume.Obj(external ? "configMap" : "secret");
        if (external)
        {
            Require(volume.Count == 2 && projection.Text("name") == "workload-identity" &&
                projection.Count == 3 && projection.Number("defaultMode") == 288,
                "B15 invalid workload identity projection");
        }
        var expected = new JsonArray();
        foreach (var key in new[] { "Delegation__Issuer","Delegation__JwksUrl","Delegation__ExchangeClient" })
            expected.Add(new JsonObject { ["key"]=key, ["path"]=key });
        Require(JsonNode.DeepEquals(projection["items"], expected),"B15 unbounded workload identity projection");
    }

    public static int Match(JsonObject deployment, JsonObject item)
    {
        Require(deployment.Text("kind") == "Deployment" && deployment.Obj("metadata").Text("name") == item.Text("deployment"),"deployment mismatch");
        var spec = deployment.Obj("spec").DeepClone().AsObject();
        var app = App(spec,item.Text("container"));
        Require(app.Text("image") == item.Text("image") && app.Remove("image") && Digest(spec) == item.Text("spec"),"live deployment drift");
        return app.GetElementIndex();
    }

    public static void Live(JsonObject state, JsonArray snapshot)
    {
        State(state);
        var services = state.Obj("services").Select(k => k.Value!.AsObject()).ToArray();
        CheckResources(snapshot,services.Select(i => (i.Text("deployment"),i.Text("container"))));
        foreach (var item in services)
            Match(snapshot.Single(o => o!.Text("kind")=="Deployment" &&
                o!.Obj("metadata").Text("name")==item.Text("deployment"))!.AsObject(),item);
    }

    public static void CheckResources(JsonArray snapshot, IEnumerable<(string Deployment, string Container)> workloads,
        string serviceDomain = "__SERVICE_DOMAIN__", bool external = false)
    {
        var services = workloads.ToArray();
        var objects = snapshot.Select(n => n!.AsObject()).ToArray();
        var deployments = objects.Where(o => o.Text("kind") == "Deployment").ToArray();
        Require(!objects.Any(o => o.Text("kind") == "HorizontalPodAutoscaler"),"B15 unbudgeted autoscaling");
        foreach (var obj in deployments.Where(o => !services.Any(i => i.Deployment == o.Obj("metadata").Text("name"))))
        foreach (var c in Pod(obj.Obj("spec")).Items("containers"))
            Require(c["env"] == null || !c.Items("env").Any(e => e.Text("name").Equals("Delegation__WorkloadKey", StringComparison.OrdinalIgnoreCase)),
                "B15 unregistered business deployment");
        JsonObject Find(string name) => deployments.Single(o => o.Obj("metadata").Text("name") == name);
        var shared = Find("generic").Obj("spec");
        var generic = App(shared,"generic");
        if (external)
        {
            Require(Pod(shared).Items("containers").Select(c => c.Text("name")).Order().SequenceEqual(["edge","generic"]),
                "B15 unexpected container in external Generic pod");
            Env(generic,"Supabase__UsePostgrestSidecar","false");
            Env(generic,"Auth__Mode","Supabase");
            if (services.Length > 0)
            {
                var identity = objects.Single(o => o.Text("kind") == "ConfigMap" &&
                    o.Obj("metadata").Text("name") == "workload-identity").Obj("data");
                Require(identity.Count == 3 && identity.Text("Delegation__JwksUrl") == "https://entry:8445/internal/workload/jwks" &&
                    identity.Text("Delegation__Issuer").StartsWith("https://", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(identity.Text("Delegation__ExchangeClient")),
                    "B15 invalid public workload verification settings");
            }
        }
        else Env(App(shared,"postgrest"),"PGRST_DB_POOL",Policy["pool"]!.ToString());
        Env(generic,"RateLimit__Enabled","true");
        Env(generic,"RateLimit__MaxConcurrent",Policy["genericConcurrency"]!.ToString());
        Env(generic,"RateLimit__PermitsPerMinute",Policy["genericPerMinute"]!.ToString());
        var keys = Pod(shared).Items("volumes").Single(v => v.Text("name")=="keys").Obj("secret").Items("items").ToArray();
        Require(keys.Length > 0 && keys.All(k => !k.Text("path").Contains("ratelimit",StringComparison.OrdinalIgnoreCase)),
            "B15 unbounded Generic secret projection");
        foreach (var (name, container) in services)
        {
            var target = Find(name);
            var spec = target.Obj("spec");
            Workload(spec,container,external);
            var w = IsUnit(name) ? Unit : Policy.Obj("workload");
            var running = objects.Where(o => o.Text("kind")=="Pod" && o["metadata"]?["labels"]?["app"]?.ToString()==name).ToArray();
            Require(running.Length <= w.Number("replicas") + w.Number("maxSurge"),"B15 excess live Pods including drain");
            foreach (var pod in running)
            {
                var actual = spec.DeepClone().AsObject();
                actual["template"] = pod.DeepClone();
                Workload(actual,container,external);
            }
            Require(App(spec,"edge").Items("volumeMounts").Any(m => m["readOnly"]?.GetValue<bool>() == true &&
                m.Text("name") == "edge" && m.Text("mountPath") == "/config"),"B15 edge mount");
            var config = Pod(spec).Items("volumes").Single(v => v.Text("name") == "edge").Obj("configMap").Text("name");
            var proxy = objects.Single(o => o.Text("kind") == "ConfigMap" && o.Obj("metadata").Text("name") == config).Obj("data");
            Require(Prefix.Contains($"limit_conn business_reads {w.Number("maxConcurrent")};",StringComparison.Ordinal) &&
                proxy.Text("locations.conf").StartsWith(Prefix.Replace("__SERVICE__",name)
                    .Replace("__SERVICE_DOMAIN__",serviceDomain),StringComparison.Ordinal) &&
                proxy.Text("nginx.conf").Contains("proxy_next_upstream off;",StringComparison.Ordinal),"B15 workload proxy drift");
        }
    }
}
