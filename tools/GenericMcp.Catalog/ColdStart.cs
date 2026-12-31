using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;
using static Candidate;

// Bind a verified catalog offline. Normal releases consume existing provider Services.
// The approval covers the final resources. Secret material is never read or rendered.
internal sealed partial class ColdStart
{
    private readonly JsonObject config, images;
    private readonly string ns, dns, suffix, entryIp, jwks;
    private readonly Uri origin;
    private readonly List<JsonObject> resources = [];
    private readonly bool native;
    private readonly Foundations? external;
    private IEnumerable<string> Dependencies => external != null ? ["entry", "docs"] : Foundation.Where(name => !native || name != "kc");
    private static readonly string[] Foundation = ["db", "api", "kc", "entry", "docs"];

    private static string Label(string value)
    {
        Require(Regex.IsMatch(value, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z"), "invalid DNS label");
        return value;
    }

    internal static string Ip(string value)
    {
        Require(IPAddress.TryParse(value, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            address.ToString() == value && !IPAddress.IsLoopback(address) && address.GetAddressBytes()[0] is > 0 and < 224,
            "expected a unicast cluster IPv4 address");
        return value;
    }

    internal static string Domain(string value)
    {
        Require(value.Length <= 253 && value.Split('.').All(l => Label(l) == l), "invalid service domain");
        return value;
    }

    private ColdStart(JsonObject input, string environment, JsonObject pins)
    {
        config = input;
        native = !input.ContainsKey("authMode") || input.Text("authMode") switch
        {
            "Supabase" => true,
            "Keycloak" => false,
            _ => throw new InvalidDataException("Expected Supabase or Keycloak authentication.")
        };
        var lab = input.ContainsKey("layout") && input.Text("layout") == "IsolatedLab";
        var fields = "dns clusterDomain origin gatewayNamespace gatewayName listener configRevision images signingKid signingModulus delegationCertificateSha256";
        Require(config.Select(p => p.Key).Where(k => k != "authMode").ToHashSet().SetEquals(
            (fields + (lab ? " layout entryIp" : " foundations")).Split()),
            "unexpected runtime fields");
        ns = Label(environment);
        Require(ns is not ("default" or "supabase" or "keycloak" or "infra") && !ns.StartsWith("kube-", StringComparison.Ordinal),
            "isolated application namespace required");
        suffix = Domain(ns + ".svc." + input.Text("clusterDomain"));
        dns = Ip(input.Text("dns"));
        entryIp = lab ? Ip(input.Text("entryIp")) : "";
        Require(entryIp != dns, "entry and DNS addresses must differ");
        origin = new Uri(input.Text("origin"), UriKind.Absolute);
        Require(origin.Scheme == "https" && origin.UserInfo.Length == 0 && origin.HostNameType == UriHostNameType.Dns &&
            origin.GetLeftPart(UriPartial.Authority) == input.Text("origin") && origin.Port is > 0 and not (8090 or 8445),
            "expected canonical HTTPS origin");
        Domain(origin.Host);
        foreach (var key in new[] { "gatewayNamespace", "gatewayName", "listener", "configRevision" })
            Label(input.Text(key));
        Observation.Hash(input.Text("delegationCertificateSha256"));

        images = input.Obj("images");
        if (!lab) external = ParseFoundations(input.Obj("foundations"));
        var expected = pins.Select(p => p.Key).Append("docs").ToHashSet();
        if (lab) expected.UnionWith(native ? ["db","auth"] : ["db","auth","kc"]);
        else expected.Remove("postgrest");
        Require(images.Select(p => p.Key).ToHashSet().SetEquals(expected),
            "incomplete runtime image set");
        foreach (var (name, _) in images)
        {
            var reference = images.Text(name);
            Observation.Repository(reference);
            Require(!pins.ContainsKey(name) || reference.EndsWith("@"+pins.Text(name), StringComparison.Ordinal),
                "runtime image is not locked to the candidate");
        }

        var kid = input.Text("signingKid");
        var n = input.Text("signingModulus");
        Require(Regex.IsMatch(kid, @"\A[a-zA-Z0-9_-]{1,64}\z") && Regex.IsMatch(n, @"\A[A-Za-z0-9_-]{512,1366}\z"),
            "expected the public RSA signing key");
        var modulus = Convert.FromBase64String(n.Replace('-', '+').Replace('_', '/').PadRight((n.Length+3)/4*4, '='));
        Require(modulus[0] >= 128 && (modulus[^1] & 1) == 1 &&
            System.Buffers.Text.Base64Url.EncodeToString(modulus) == n, "invalid RSA modulus");
        jwks = Encode(ObjOf(new { keys = new[] { new { kid, n, kty="RSA", alg="RS256", use="sig", e="AQAB" } } }));
    }

    private string Bind(string text) => text.Replace("__CLUSTER_DNS__", dns)
        .Replace("__SERVICE_DOMAIN__", suffix).Replace("__ORIGIN__", origin.GetLeftPart(UriPartial.Authority))
        .Replace("__AUTHORITY__", origin.Authority).Replace("__PORT__", origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))
        .Replace("https://mcp.example.invalid/mcp", origin.GetLeftPart(UriPartial.Authority)+"/mcp")
        .Replace("\"__PUBLIC_JWKS__\"", jwks);

    private void Add(string version, string kind, string name, object spec) =>
        resources.Add(ObjOf(new { apiVersion=version, kind, metadata=new { name }, spec }));

    private void Map(string name, object data) =>
        resources.Add(ObjOf(new { apiVersion="v1", kind="ConfigMap", metadata=new { name }, data }));

    private string EntryConfig() => Source("deploy/k3s/entry/entry.conf")
        .Replace("__IDENTITY_LISTENERS__", external != null ? ExternalListener(external) : Source(native ? "deploy/k3s/entry/supabase.conf" : "deploy/k3s/entry/keycloak.conf"))
        .Replace("__IDENTITY_ROUTES__", external != null || native ? "" : Source("deploy/k3s/entry/keycloak-routes.conf"));

    private void Infrastructure(string app)
    {
        var directory = app == "entry" ? "entry" : "infrastructure";
        var path = $"deploy/k3s/{directory}/{app}";
        var pod = Catalog.Documents(Bind(Source(path+".yaml"))).Single()!.AsObject();
        var labels = new { app };
        var group = app switch { "db" => 100, "kc" => 1000, _ => 1654 };
        pod["automountServiceAccountToken"] = false;
        pod["enableServiceLinks"] = false;
        pod["securityContext"] = ObjOf(new { fsGroup=group, runAsNonRoot=true, seccompProfile=new { type="RuntimeDefault" } });
        foreach (var container in pod.Items("containers").Concat(app == "api" ? pod.Items("initContainers") : []))
        {
            var key = container.Text("name");
            var uid = key switch { "db" => 100, "kc" or "auth" => 1000, "edge" or "docs" => 101, "wait-db" => 1654,
                _ => throw new InvalidDataException("unexpected foundation container") };
            container["securityContext"] = ObjOf(new { runAsUser=uid, allowPrivilegeEscalation=false, capabilities=new { drop=new[]{"ALL"} } });
            container["image"] = images.Text(key == "wait-db" ? "psql" : key);
        }
        if (app is "api" or "entry")
            Map(app+"-nginx", new Dictionary<string,string> {
                ["nginx.conf"]=Bind(Source("deploy/k3s/phase2/nginx.conf")), ["locations.conf"]=Bind(app=="entry" ? EntryConfig() : Source(path+".conf")) });
        var deployment = ObjOf(new { replicas=1, strategy=new { type="Recreate" },
            selector=new { matchLabels=labels }, template=new { metadata=new { labels }, spec=pod } });
        if (app == "docs")
        {
            deployment["minReadySeconds"] = 5;
            deployment["strategy"] = ObjOf(new { type="RollingUpdate", rollingUpdate=new { maxSurge=1, maxUnavailable=0 } });
        }
        Add("apps/v1", "Deployment", app, deployment);
        static object Port(int port, int target) => new { name="tcp-"+port, port, targetPort=target };
        object[] ports = app switch
        {
            "entry" when native || external != null => [Port(8445,8445), Port(8090,8090)],
            "entry" => [Port(origin.Port,8443), Port(8445,8445), Port(8090,8090)],
            "api" => [Port(443,8443)],
            "db" => [Port(5432,5432)],
            _ => [Port(8080,8080)]
        };
        var service = ObjOf(new { selector=labels, ports });
        if (app=="entry" && external == null) service["clusterIP"]=entryIp;
        Add("v1", "Service", app, service);
    }


    private void Policies(string[] business)
    {
        const string version = "networking.k8s.io/v1";
        Add(version,"NetworkPolicy","deny-unmatched",new { podSelector=new {}, policyTypes=new[]{"Ingress","Egress"} });
        var dnsRule = Parse("""
            {"to":[{"namespaceSelector":{"matchLabels":{"kubernetes.io/metadata.name":"kube-system"}},
             "podSelector":{"matchLabels":{"k8s-app":"kube-dns"}}}],"ports":[{"port":53,"protocol":"UDP"},{"port":53,"protocol":"TCP"}]}
            """);
        foreach (var app in Dependencies)
            Add(version,"NetworkPolicy",app,new { podSelector=new {matchLabels=new {app}},
                policyTypes=new[]{"Ingress","Egress"}, ingress=new JsonArray(), egress=new[]{dnsRule} });
        var policies = resources.Where(r=>r.Text("kind")=="NetworkPolicy" && r.Obj("metadata").Text("name")!="deny-unmatched")
            .ToDictionary(r=>r.Obj("spec").Obj("podSelector").Obj("matchLabels").Text("app"),r=>r.Obj("spec"));
        static object Peer(string app) => new {podSelector=new {matchLabels=new {app}}};
        void Allow(string from,string to,int port)
        {
            var ports = new[]{new {port}};
            policies[from]["egress"]!.AsArray().Add(ObjOf(new {to=new[]{Peer(to)},ports}));
            // Entry -> Delegation already has an ingress rule in the base policy.
            if (to!="delegation")
                policies[to]["ingress"]!.AsArray().Add(ObjOf(new {from=new[]{Peer(from)},ports}));
        }
        if (external != null) ExternalEgress(policies, external);
        else
        {
            foreach (var app in new[]{"api","generic","delegation","delegation-cleanup"}) Allow(app,"db",5432);
            foreach (var app in new[]{"generic","delegation"}) Allow(app,"api",8443);
            if (!native)
            {
                Allow("kc","db",5432);
                Allow("delegation","entry",8443);
                Allow("entry","kc",8080);
            }
        }
        foreach (var app in business) Allow(app,"entry",8445);
        Allow("entry","docs",8080);
        Allow("entry","delegation",8081);
        policies["entry"]["ingress"]!.AsArray().Add(ObjOf(new
        {
            from=new[]{new {
                namespaceSelector=new {matchLabels=new Dictionary<string,string>{{"kubernetes.io/metadata.name",config.Text("gatewayNamespace")}}},
                podSelector=new {matchLabels=new Dictionary<string,string>{{"app.kubernetes.io/name","traefik"}}}
            }},
            ports=new[]{new {port=8090}}
        }));
    }

    // Delivery compares unbound shared Deployment specs before binding either layout.
    // Add the admin listener only to a sidecar that will actually run.
    internal static void BindPostgrestReadiness(JsonObject rest)
    {
        Require(rest.Text("name") == "postgrest" &&
            !rest.Items("env").Any(e => e.Text("name").StartsWith("PGRST_ADMIN_SERVER_", StringComparison.Ordinal)),
            "unexpected PostgREST admin configuration");
        var env = rest["env"]!.AsArray();
        env.Add(ObjOf(new {name="PGRST_ADMIN_SERVER_HOST",value="127.0.0.1"}));
        env.Add(ObjOf(new {name="PGRST_ADMIN_SERVER_PORT",value="3001"}));
    }

    private void BindLabPostgrest(JsonObject pod, JsonObject rest)
    {
        // Construct the only allowed platform init container after rejecting supplied ones.
        // Both libpq clients use the same login. Never put the password in a URI or argv.
        Require(external == null && !pod.ContainsKey("initContainers"), "unexpected PostgREST sidecar");
        BindPostgrestReadiness(rest);
        var wait = Catalog.Documents(Source("deploy/k3s/infrastructure/postgrest-wait.yaml")).Single()!.AsObject();
        wait["image"] = images.Text("psql");
        pod["initContainers"] = new JsonArray(wait.DeepClone());
        pod["volumes"]!.AsArray().Add(ObjOf(new {name="ca",configMap=new {name="identity-db-ca"}}));
        rest["volumeMounts"] = wait["volumeMounts"]!.DeepClone();
        var env = rest["env"]!.AsArray();
        env.Add(ObjOf(new {name="PGRST_DB_URI",value="postgresql://db:5432/postgres?sslmode=verify-full&sslrootcert=/db/ca.crt"}));
    }

    private void BindPod(JsonObject workload,string[] business)
    {
        var app = workload.Obj("metadata").Text("name");
        var spec = workload.Obj("spec");
        if (workload.Text("kind")=="CronJob")
        {
            spec["suspend"]=false;
            spec=spec.Obj("jobTemplate").Obj("spec");
        }
        var template = spec.Obj("template");
        var pod = template.Obj("spec");
        pod["enableServiceLinks"]=false;
        pod["imagePullSecrets"]=new JsonArray(ObjOf(new {name="harbor"}));
        if (external != null) BindExternalPod(app,pod,business,external);
        else if ((!native && app=="delegation") || business.Contains(app))
            pod["hostAliases"]=new JsonArray(ObjOf(new {ip=entryIp,hostnames=new[]{origin.Host}}));
        if (!Foundation.Contains(app))
        {
            Require(!pod.ContainsKey("initContainers"),"unexpected platform init container");
            foreach (var container in pod.Items("containers"))
            {
                var key=container.Text("name");
                container["image"]=images.Text(key);
                container.Obj("securityContext")["runAsUser"]=1654;
                if (key=="postgrest")
                {
                    Require(app == "generic", "unexpected PostgREST workload");
                    BindLabPostgrest(pod, container);
                }
            }
        }
        var maps=resources.Where(r=>r.Text("kind")=="ConfigMap").ToDictionary(r=>r.Obj("metadata").Text("name"));
        var mounted=new JsonObject();
        foreach (var volume in pod.ContainsKey("volumes") ? pod.Items("volumes") : [])
            if (volume["configMap"] is JsonObject map && map.Text("name") != "catalog-live" &&
                maps.TryGetValue(map.Text("name"),out var resource))
                mounted[map.Text("name")]=resource.Obj("data").DeepClone();
        if (app=="generic") mounted["verification"]=maps["catalog-verification"].Obj("data").DeepClone();
        if (app=="delegation")
        {
            var settings = pod.Items("containers").Single().Items("envFrom").Single().Obj("configMapRef").Text("name");
            mounted["delegation-settings"] = maps[settings].Obj("data").DeepClone();
        }
        // A rotation of client configuration must not restart PostgreSQL.
        if (app=="db") return;
        template.Obj("metadata")["annotations"]=ObjOf(new Dictionary<string,string>
        {
            ["mcp/config-sha256"]=Digest(mounted),
            ["mcp/config-revision"]=config.Text("configRevision")
        });
    }

    private JsonObject Assemble(JsonArray rendered)
    {
        var routes=0;
        foreach (var item in rendered)
        {
            var resource=item!.DeepClone().AsObject();
            var kind=resource.Text("kind");
            Require(kind is "Deployment" or "ConfigMap" or "Service" or "NetworkPolicy" or "CronJob",
                "unexpected platform object");
            if (kind=="ConfigMap")
            {
                var data=resource.Obj("data");
                if (data.ContainsKey("IDENTITY_GUARD"))
                    data["AUTH_MODE"] = native ? "Supabase" : "Keycloak";
                foreach (var file in new[]{"nginx.conf","locations.conf","route.yaml"})
                {
                    if (!data.ContainsKey(file)) continue;
                    var raw=data.Text(file);
                    if (file=="route.yaml")
                    {
                        Require(raw.Contains("__PUBLIC_JWKS__") && raw.Contains("https://mcp.example.invalid/mcp"),"missing route bindings");
                        routes++;
                    }
                    data[file]=Bind(raw);
                }
            }
            resources.Add(resource);
        }
        Require(routes==1,"expected one gateway route");
        Add("policy/v1","PodDisruptionBudget","gateway",new {
            maxUnavailable=1,selector=new {matchLabels=new {app="gateway"}}
        });
        var business=resources.Where(r=>r.Text("kind")=="Deployment").Select(r=>r.Obj("metadata").Text("name"))
            .Except(["delegation","gateway","generic"]).Order(StringComparer.Ordinal).ToArray();
        Require(!business.Intersect(Foundation.Concat(["auth","deny-unmatched","delegation-cleanup"])).Any(),
            "reserved infrastructure name");
        Map("catalog-approval",new {environment=ns});
        Map("catalog-verification",new {delegationCertificateSha256=config.Text("delegationCertificateSha256")});
        if (external == null)
            Add("v1","PersistentVolumeClaim","pgdata",new {accessModes=new[]{"ReadWriteOnce"},
                storageClassName="local-path",resources=new {requests=new {storage="2Gi"}}});
        else if (business.Length > 0)
            Map("workload-identity",new {
                Delegation__Issuer=WorkloadIssuer,
                Delegation__JwksUrl="https://entry:8445/internal/workload/jwks",
                Delegation__ExchangeClient=external.Exchange ?? "mcp-delegation"
            });
        foreach (var app in Dependencies) Infrastructure(app);
        Policies(business);
        // The lab owns its hostname. Entry must reject unknown paths itself, otherwise
        // they can reach an unrelated wildcard backend on the shared Gateway.
        string[] exact = external == null ? [] :
            ["/", "/mcp", "/healthz", "/.well-known/oauth-protected-resource/mcp", "/link", "/session"];
        string[] prefixes = external == null ? ["/"] : ["/console","/docs"];
        var matches = exact.Select(value => new { path=new {type="Exact",value} })
            .Concat(prefixes.Select(value => new { path=new {type="PathPrefix",value} }));
        Add("gateway.networking.k8s.io/v1","HTTPRoute","generic-mcp",new {
            parentRefs=new[]{new {name=config.Text("gatewayName"),@namespace=config.Text("gatewayNamespace"),sectionName=config.Text("listener")}},
            hostnames=new[]{origin.Host},
            rules=new[]{new {matches,backendRefs=new[]{new {name="entry",port=8090}}}}
        });
        var ids=new HashSet<(string,string)>();
        foreach (var resource in resources)
        {
            var kind=resource.Text("kind");
            var metadata=resource.Obj("metadata");
            Require(ids.Add((kind,metadata.Text("name"))),"duplicate runtime object");
            metadata["namespace"]=ns;
            if (kind is "Deployment" or "CronJob") BindPod(resource,business);
        }
        string Batch(JsonObject r) => r.Text("kind") switch
        {
            "NetworkPolicy" => "network",
            "Deployment" => r.Obj("metadata").Text("name") switch
            {
                "docs" when external != null => "internal-entry",
                var name when external != null && business.Contains(name) => "business-" + name,
                "db"=>"database", "api" or "kc" or "docs"=>"identity", "entry"=>"internal-entry", _=>"platform"
            },
            "CronJob"=>"maintenance",
            "HTTPRoute"=>"public-entry",
            _=>"prerequisites"
        };
        Observation.CheckResources(new JsonArray(resources.Select(r=>r.DeepClone()).ToArray()),
            business.Select(name=>(name,name)),suffix,external != null);
        var steps=new (string Name, string Gate, int Timeout)[] {
            ("network","policies-enforced",60), ("prerequisites","services-and-external-config",120),
            ("database","database-ready-and-schema-approved",600), ("identity",native ? "auth-sessions-and-docs-ready" : "auth-realm-and-docs-ready",360),
            ("internal-entry",native ? "internal-entry-and-catalog-activation" : "internal-issuer-and-catalog-activation",180), ("platform","workloads-ready-and-catalog-verified",300),
            ("maintenance","cleanup-succeeded",240), ("public-entry","route-accepted-and-smoke-tested",180)
        };
        if (external != null)
            steps = [
                ("network","policies-enforced",60), ("prerequisites","services-and-external-config",120),
                ("internal-entry","entry-docs-and-catalog-activation",180),
                ("platform","shared-workloads-ready-and-catalog-verified",300),
                .. business.Select(name => ("business-" + name,"business-ready-and-authorized",300)),
                ("maintenance","cleanup-succeeded",240), ("public-entry","route-accepted-and-smoke-tested",180)
            ];
        var batches=steps.Select(s=>new {name=s.Name, gate=s.Gate, timeoutSeconds=s.Timeout,
            resources=new {apiVersion="v1",kind="List",items=resources.Where(r=>Batch(r)==s.Name).ToArray()}});
        var result=ObjOf(new {configRevision=config.Text("configRevision"),batches});
        if (external != null)
        {
            result["serviceDomain"] = suffix;
            result["foundations"] = config["foundations"]!.DeepClone();
            result["preflight"] = ObjOf(new {
                requiredBeforeApply = true,
                checks = new[] { "database-tls-and-platform-schema", "supabase-jwks-and-user",
                    "rest-mcp-gateway-and-rls", "provider-network-policies-and-capacity",
                    native ? "native-session-status" : "keycloak-realm-exchange-and-events" }
            });
        }
        else result["layout"] = "IsolatedLab";
        Require(!Regex.IsMatch(Encode(result),@"__[A-Z][A-Z_]+__|mcp\.example\.invalid|registry\.example\.invalid/"),
            "unresolved runtime template");
        return result;
    }

    internal static JsonObject Render(JsonObject input,string environment,JsonArray rendered,JsonObject pins) =>
        new ColdStart(input,environment,pins).Assemble(rendered);
}
