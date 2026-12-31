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

    // Catalog rendering has no status. Require live evidence when the ledger accepts
    // a bound release. A business rollout must not depend on unrelated Pod readiness.
    public static void VerifyRollout(JsonObject state, JsonArray snapshot, string? target = null)
    {
        if (!state.ContainsKey("runtime")) return;
        foreach (var (name, _) in state.Obj("services"))
        {
            if (target != null && name != target) continue;
            var deployment = snapshot.OfType<JsonObject>().Single(o => o.Text("kind") == "Deployment" &&
                o.Obj("metadata").Text("name") == name);
            var metadata = deployment.Obj("metadata");
            var spec = deployment.Obj("spec");
            var replicas = spec.Number("replicas");
            Require(deployment["status"] is JsonObject && metadata["generation"] != null,
                "missing live deployment status");
            var status = deployment.Obj("status");
            Require(metadata.Number("generation") > 0 && metadata["deletionTimestamp"] == null &&
                JsonNode.DeepEquals(status["observedGeneration"],metadata["generation"]) &&
                new[]{"replicas","updatedReplicas","readyReplicas","availableReplicas"}
                    .All(k => JsonNode.DeepEquals(status[k],replicas)), "deployment rollout incomplete");

            var pods = snapshot.OfType<JsonObject>().Where(o => o.Text("kind") == "Pod" &&
                o["metadata"]?["labels"]?["app"]?.ToString() == name).ToArray();
            Require(pods.Length == replicas,"missing business Pods or old Pods still draining");
            Require(pods.Select(p=>p.Obj("metadata").Text("uid")).Distinct().Count()==pods.Length,"duplicate Pod");
            foreach (var pod in pods) _ = RuntimeIdentity(snapshot,deployment,pod);
        }
    }

    private static string Controller(JsonObject obj,string kind)
    {
        var parent=obj.Obj("metadata").Items("ownerReferences").Single(r=>r["controller"]?.GetValue<bool>()==true);
        Require(parent.Text("kind")==kind && !string.IsNullOrWhiteSpace(parent.Text("uid")),"invalid rollout owner");
        return parent.Text("uid");
    }

    private static JsonObject RuntimeIdentity(JsonArray snapshot,JsonObject deployment,JsonObject pod)
    {
        var meta=deployment.Obj("metadata");
        var podMeta=pod.Obj("metadata");
        var setId=Controller(pod,"ReplicaSet");
        var set=snapshot.OfType<JsonObject>().Single(o=>o.Text("kind")=="ReplicaSet" && o.Obj("metadata").Text("uid")==setId);
        Require(Controller(set,"Deployment")==meta.Text("uid") && !string.IsNullOrWhiteSpace(meta.Text("uid")) &&
            podMeta.Text("namespace")==meta.Text("namespace") && set.Obj("metadata").Text("namespace")==meta.Text("namespace") &&
            !string.IsNullOrWhiteSpace(podMeta.Text("uid")) && podMeta["deletionTimestamp"]==null &&
            pod.Obj("status").Text("phase")=="Running" &&
            pod.Obj("status").Items("conditions").Single(c=>c.Text("type")=="Ready").Text("status")=="True",
            "missing live ownership or readiness");
        var actual=new JsonObject();
        var expected=Pod(deployment.Obj("spec")).Items("containers").ToArray();
        var statuses=pod.Obj("status").Items("containerStatuses").ToArray();
        Require(expected.Length==statuses.Length && pod.Obj("spec").Items("containers").Count()==expected.Length,
            "container membership changed");
        foreach(var container in expected)
        {
            var name=container.Text("name");
            var image=container.Text("image");
            Image(image);
            var status=statuses.Single(s=>s.Text("name")==name);
            var digest=image.Split('@')[1];
            var live=status.Text("imageID");
            Require((live==digest || live.EndsWith("@"+digest,StringComparison.Ordinal)) &&
                pod.Obj("spec").Items("containers").Single(c=>c.Text("name")==name).Text("image")==image &&
                status["ready"]!.GetValue<bool>() && status.Number("restartCount")>=0 &&
                !string.IsNullOrWhiteSpace(status.Obj("state").Obj("running").Text("startedAt")),"running image or readiness drift");
            actual.Add(name,new JsonObject {["imageID"]=live,["restarts"]=status.Number("restartCount"),
                ["startedAt"]=status.Obj("state").Obj("running").Text("startedAt")});
        }
        return new JsonObject { ["deployment"]=meta.Text("uid"),["replicaSet"]=setId,["containers"]=actual };
    }

    public static JsonObject Continuity(JsonArray snapshot)
    {
        var evidence=new JsonObject();
        foreach(var name in new[]{"generic","delegation","gateway"})
        {
            var deployment=snapshot.OfType<JsonObject>().Single(o=>o.Text("kind")=="Deployment" && o.Obj("metadata").Text("name")==name);
            var spec=deployment.Obj("spec");
            Require(deployment.Obj("metadata")["deletionTimestamp"]==null,"shared deployment is draining");
            var pods=snapshot.OfType<JsonObject>().Where(o=>o.Text("kind")=="Pod" &&
                o["metadata"]?["labels"]?["app"]?.ToString()==name).ToArray();
            Require(spec.Number("replicas")>0 && pods.Length==spec.Number("replicas"),"missing shared replicas");
            var identities=new JsonObject();
            foreach(var pod in pods) identities.Add(pod.Obj("metadata").Text("uid"),RuntimeIdentity(snapshot,deployment,pod));
            evidence.Add(name,new JsonObject { ["spec"]=SpecDigest(spec),["pods"]=identities });
        }
        return evidence;
    }

    public static void CheckReplicas(JsonObject delivery,JsonArray snapshot,JsonObject evidence)
    {
        var record=delivery.Obj("record");
        var continuity=Continuity(snapshot);
        var pods=evidence.Obj("pods");
        var ids=continuity.SelectMany(p=>p.Value!.Obj("pods").Select(v=>v.Key)).ToArray();
        Require(ids.Length==pods.Count && ids.Distinct().Count()==ids.Length && evidence.Number("builds")==0 &&
            evidence.Number("pushes")==0 && evidence.Number("rollouts")==0,"unexpected deployment activity");
        foreach(var id in ids)
        {
            var pod=pods.Obj(id);
            Require(pod.Text("policy")==record.Text("policySha256") && pod.Text("projection")==record.Text("genericSha256") &&
                pod.Number("revision")==record.Number("revision"),"replica on wrong revision");
        }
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
    public static string Repository(string image)
    {
        var match = Regex.Match(image, @"\A(?<repo>[a-z0-9][a-z0-9.-]*(?::[0-9]{1,5})?/(?:[a-z0-9]+(?:[._-][a-z0-9]+)*/)*[a-z0-9]+(?:[._-][a-z0-9]+)*)(?::[\w.-]+)?@sha256:[a-f0-9]{64}\z");
        Require(match.Success, "expected fully qualified immutable image");
        return match.Groups["repo"].Value;
    }

    private static bool IsUnit(string name) => Regex.IsMatch(name, @"\A[a-z][a-z0-9]{0,18}unit[12]\z");
    // Reserve one full snapshot for the candidate while the previous one is serving.
    // The discovery ceiling is an admission budget, not an estimate of wire latency.
    public static void CatalogBudget(int direct, int projectionBytes, int policyBytes, int discoveryBytes)
    {
        Require(direct is >= 3 and <= 128 && projectionBytes>0 && policyBytes>0 &&
            (long)projectionBytes+policyBytes<=1_000_000 && discoveryBytes is >0 and <=1_000_000,
            "catalog exceeds operation, projected volume or discovery budget");
    }

    public static JsonObject Capacity(IEnumerable<string> services)
    {
        var isolation=Calculate(services,Policy,out var rate);
        return new JsonObject { ["isolationSha256"]=Digest(isolation),
            ["concurrency"]=checked(isolation.Number("peak")+Policy.Number("reserved")),
            ["perMinute"]=checked(rate+Policy.Number("reservedPerMinute")) };
    }

    // Proposed capacity is review-only. Admission always uses the packaged budget.
    public static JsonObject ReviewCapacity(IEnumerable<string> services,JsonObject budget,string approvedDigest)
    {
        Require(Digest(budget)==approvedDigest && budget.Number("version")>Policy.Number("version") &&
            budget.Count==Policy.Count && JsonNode.DeepEquals(budget["workload"],Policy["workload"]) &&
            budget.Number("reserved")>=Policy.Number("reserved") &&
            budget.Number("reservedPerMinute")>=Policy.Number("reservedPerMinute"),"unapproved capacity change");
        return Calculate(services,budget,out _);
    }

    public static JsonObject Isolation(IEnumerable<string> services) => Calculate(services,Policy,out _);

    private static JsonObject Calculate(IEnumerable<string> services,JsonObject budget,out int rate)
    {
        var names = services.Order(StringComparer.Ordinal).ToArray();
        var units = names.Where(IsUnit).ToArray();
        var w = budget.Obj("workload");
        Require(names.Distinct().Count() == names.Length &&
            units.All(x => units.Contains(x[..^1] + (x.EndsWith('1') ? "2" : "1"))) &&
            Unit.Text("strategy") == "Recreate" && Unit.Number("maxSurge") == 0 && Unit.Number("replicas") == 1 &&
            Unit.Number("maxConcurrent") == 1 && Unit.Number("permitsPerMinute") == 6, "B15 tool isolation profile");
        Require(new[] { "replicas", "maxSurge", "maxConcurrent", "permitsPerMinute" }.All(key => w.Number(key) > 0),
            "B15 invalid workload budget");
        var pods = checked((names.Length - units.Length) * (w.Number("replicas") + w.Number("maxSurge")));
        int peak = checked(pods * w.Number("maxConcurrent") + units.Length);
        rate = checked(pods * w.Number("permitsPerMinute") + 2 * units.Length * Unit.Number("permitsPerMinute"));
        Require(budget.Number("version") > 0 && budget.Number("reserved") > 0 && budget.Number("reservedPerMinute") > 0 &&
            (long)peak + budget.Number("reserved") <= Math.Min(budget.Number("pool"), budget.Number("genericConcurrency")) &&
            (long)rate + budget.Number("reservedPerMinute") <= budget.Number("genericPerMinute"), "B15 shared capacity exceeded");
        var result = new JsonObject { ["policy"]=budget.DeepClone(), ["services"]=new JsonArray(names.Select(n => (JsonNode)n).ToArray()), ["peak"]=peak };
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
        var bound = state.ContainsKey("runtime");
        if (bound)
        {
            var runtime = state.Obj("runtime");
            Hash(runtime.Text("sha256"));
            var domain = runtime.Text("serviceDomain");
            Require(runtime.Count == 2 && state.Number("epoch") > 0 &&
                domain.StartsWith(state.Text("environment") + ".svc.", StringComparison.Ordinal) &&
                domain.Length <= 253 && domain.Split('.').All(s => Regex.IsMatch(s, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")),
                "invalid runtime identity");
        }
        Require(state.Count == (bound ? 9 : 8) && state.ContainsKey("epoch") &&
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
            if (bound)
            {
                Require(name == deployment && name == app && name is not ("docs" or "entry"), "invalid bound service");
                Repository(item.Text("image"));
            }
            else Image(item.Text("image"));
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

    // Compare managed fields. Only strip known API defaults, never arbitrary injected settings.
    public static string SpecDigest(JsonObject original)
    {
        static void Default(JsonObject obj, string field, JsonNode value)
        {
            if (JsonNode.DeepEquals(obj[field],value)) obj.Remove(field);
        }
        var spec = original.DeepClone().AsObject();
        Default(spec,"progressDeadlineSeconds",600);
        Default(spec,"revisionHistoryLimit",10);
        if (spec["strategy"] is JsonObject strategy) Default(strategy,"type","RollingUpdate");
        if (spec["template"]?["metadata"] is JsonObject meta && meta["creationTimestamp"] == null)
            meta.Remove("creationTimestamp");
        var pod = Pod(spec);
        Default(pod,"restartPolicy","Always");
        Default(pod,"terminationGracePeriodSeconds",30);
        Default(pod,"dnsPolicy","ClusterFirst");
        Default(pod,"schedulerName","default-scheduler");
        foreach (var volume in pod.ContainsKey("volumes") ? pod.Items("volumes") : [])
        foreach (var source in new[]{"configMap","secret"})
            if (volume[source] is JsonObject map) Default(map,"defaultMode",420);
        foreach (var container in pod.Items("containers"))
        {
            Default(container,"imagePullPolicy","IfNotPresent");
            Default(container,"terminationMessagePath","/dev/termination-log");
            Default(container,"terminationMessagePolicy","File");
            foreach (var key in new[]{"startupProbe","livenessProbe","readinessProbe"})
            {
                if (container[key] is not JsonObject probe) continue;
                Default(probe,"timeoutSeconds",1);
                Default(probe,"successThreshold",1);
                Default(probe,"failureThreshold",3);
                Default(probe,"periodSeconds",10);
                if (probe["httpGet"] is JsonObject http) Default(http,"scheme","HTTP");
            }
        }
        return Digest(spec);
    }

    // The release snapshot contains the managed resources and optional live Pods.
    // Only registered application images vary independently of the platform fingerprint.
    public static string Platform(JsonObject state, JsonArray snapshot)
    {
        var managed = new JsonObject();
        foreach (var node in snapshot)
        {
            var resource = node!.DeepClone().AsObject();
            var metadata = resource.Obj("metadata");
            Require(metadata.Text("namespace") == state.Text("environment"), "unexpected namespace");
            var kind = resource.Text("kind");
            if (kind=="Pod") continue;
            if (kind=="ReplicaSet")
            {
                var owner=Controller(resource,"Deployment");
                Require(snapshot.OfType<JsonObject>().Any(d=>d.Text("kind")=="Deployment" &&
                    d.Obj("metadata")["uid"]?.ToString()==owner),"unmanaged ReplicaSet");
                continue;
            }
            var name = metadata.Text("name");
            foreach (var key in new[]{"uid","resourceVersion","generation","creationTimestamp","managedFields"})
                metadata.Remove(key);
            if (metadata["annotations"] is JsonObject annotations)
            {
                annotations.Remove("deployment.kubernetes.io/revision");
                annotations.Remove("kubectl.kubernetes.io/last-applied-configuration");
                if (annotations.Count == 0) metadata.Remove("annotations");
            }
            resource.Remove("status");
            if (kind == "Deployment")
            {
                var spec = resource.Obj("spec");
                if (state.Obj("services")[name] is JsonObject service)
                    Require(App(spec,service.Text("container")).Remove("image"),"missing business image");
                resource["spec"] = SpecDigest(spec);
            }
            managed.Add(kind + "/" + name,resource);
        }
        return Digest(managed);
    }

    public static int Match(JsonObject deployment, JsonObject item)
    {
        Require(deployment.Text("kind") == "Deployment" && deployment.Obj("metadata").Text("name") == item.Text("deployment"),"deployment mismatch");
        var spec = deployment.Obj("spec").DeepClone().AsObject();
        var app = App(spec,item.Text("container"));
        Require(app.Text("image") == item.Text("image") && app.Remove("image") && SpecDigest(spec) == item.Text("spec"),"live deployment drift");
        return app.GetElementIndex();
    }

    public static void Live(JsonObject state, JsonArray snapshot)
    {
        State(state);
        var services = state.Obj("services").Select(k => k.Value!.AsObject()).ToArray();
        var runtime = state["runtime"] as JsonObject;
        CheckResources(snapshot,services.Select(i => (i.Text("deployment"),i.Text("container"))),
            runtime?.Text("serviceDomain") ?? "__SERVICE_DOMAIN__",runtime != null);
        if (runtime != null) Require(Platform(state,snapshot) == state.Text("platform"),"managed platform drift");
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
        var gateway = Find("gateway").Obj("spec");
        var rolling = gateway.Obj("strategy").Obj("rollingUpdate");
        Require(gateway.Number("replicas") == 2 && rolling.Number("maxSurge") == 1 &&
            rolling.Number("maxUnavailable") == 0 && Pod(gateway).Number("terminationGracePeriodSeconds") >= 50,
            "gateway requires an approved fixed pair and bounded drain");
        var service = objects.Single(o => o.Text("kind") == "Service" && o.Obj("metadata").Text("name") == "gateway").Obj("spec");
        var port = service.Items("ports").Single();
        Require((service["type"]?.ToString() ?? "ClusterIP") == "ClusterIP" &&
            (service["sessionAffinity"]?.ToString() ?? "None") == "None" &&
            !service.ContainsKey("externalIPs") && port.Number("port") == 8443 && port.Number("targetPort") == 8443 &&
            JsonNode.DeepEquals(service["selector"], JsonNode.Parse("""{"app":"gateway"}""")),
            "gateway must use only the internal mTLS service without session affinity");
        var budgets = objects.Where(o => o.Text("kind") == "PodDisruptionBudget").ToArray();
        if (serviceDomain != "__SERVICE_DOMAIN__" || budgets.Length != 0)
        {
            var budget = budgets.Single();
            var spec = budget.Obj("spec");
            Require(budget.Text("apiVersion") == "policy/v1" && budget.Obj("metadata").Text("name") == "gateway" &&
                spec.Number("maxUnavailable") == 1 && !spec.ContainsKey("minAvailable") &&
                JsonNode.DeepEquals(spec["selector"], JsonNode.Parse("""{"matchLabels":{"app":"gateway"}}""")),
                "unexpected disruption budget");
        }
        var shared = Find("generic").Obj("spec");
        var generic = App(shared,"generic");
        if (external)
        {
            Require(Pod(shared)["initContainers"] is null or JsonArray { Count:0 } &&
                Pod(shared).Items("containers").Select(c => c.Text("name")).Order().SequenceEqual(["edge","generic"]),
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
        else
        {
            var rest = App(shared,"postgrest");
            Env(generic,"Supabase__UsePostgrestSidecar","true");
            Env(rest,"PGRST_DB_POOL",Policy["pool"]!.ToString());
            if (serviceDomain != "__SERVICE_DOMAIN__")
            {
                Env(rest,"PGRST_ADMIN_SERVER_HOST","127.0.0.1");
                Env(rest,"PGRST_ADMIN_SERVER_PORT","3001");
            }
        }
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
