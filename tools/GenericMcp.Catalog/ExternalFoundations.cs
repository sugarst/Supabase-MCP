using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;
using static Candidate;

internal sealed partial class ColdStart
{
    // Service ports are used by clients. NetworkPolicy targets the actual Pod port after DNAT.
    private sealed record Endpoint(string Namespace, string Host, string App, int Port, int TargetPort)
    {
        internal string Origin => "https://" + Host + (Port == 443 ? "" : ":" + Port);

        internal JsonObject Egress() => ObjOf(new
        {
            to = new[] { new {
                namespaceSelector = new { matchLabels = new Dictionary<string,string> {
                    ["kubernetes.io/metadata.name"] = Namespace } },
                podSelector = new { matchLabels = new { app = App } }
            } },
            ports = new[] { new { port = TargetPort, protocol = "TCP" } }
        });
    }

    private sealed record Foundations(Endpoint Database, string DatabaseName, Endpoint Api, string DataIssuer,
        Endpoint? Keycloak, string? Issuer, string? Exchange)
    {
        internal string Realm => new Uri(Issuer!).AbsolutePath;
    }

    private Foundations ParseFoundations(JsonObject input)
    {
        static void Fields(JsonObject obj, string names) =>
            Require(obj.Select(p => p.Key).ToHashSet().SetEquals(names.Split(' ')) && obj.All(p => p.Value != null),
                "unexpected foundation fields");
        Endpoint Service(JsonObject group, string name)
        {
            var obj = group.Obj(name);
            Fields(obj, "service app port targetPort");
            var space = Label(group.Text("namespace"));
            var service = Label(obj.Text("service"));
            Require(space != ns && space != "default" && !space.StartsWith("kube-", StringComparison.Ordinal)
                && char.IsAsciiLetterLower(service[0]), "expected a separate foundation namespace and service");
            var host = Domain(service + "." + space + ".svc." + config.Text("clusterDomain"));
            var port = obj.Number("port");
            var target = obj.Number("targetPort");
            Require(port is > 0 and <= 65535 && target is > 0 and <= 65535, "invalid foundation port");
            return new(space, host, Label(obj.Text("app")), port, target);
        }
        string Issuer(JsonObject group, bool realm)
        {
            var value = group.Text("issuer");
            var uri = new Uri(value, UriKind.Absolute);
            Require(uri.Scheme == "https" && uri.HostNameType == UriHostNameType.Dns && uri.Port > 0 &&
                uri.UserInfo + uri.Query + uri.Fragment == "" && uri.GetLeftPart(UriPartial.Path) == value &&
                uri.Host != origin.Host && (realm
                    ? Regex.IsMatch(uri.AbsolutePath, @"\A/realms/[A-Za-z0-9_-]{1,128}\z")
                    : uri.AbsolutePath == "/auth/v1"), "invalid public foundation issuer");
            Domain(uri.Host);
            return value;
        }

        Fields(input, native ? "supabase" : "supabase keycloak");
        var sb = input.Obj("supabase");
        Fields(sb, "namespace issuer api database databaseName");
        var db = Service(sb, "database");
        var api = Service(sb, "api");
        var database = sb.Text("databaseName");
        Require(Regex.IsMatch(database, @"\A[a-z_][a-z0-9_]{0,62}\z") && db.Host != api.Host &&
            db.App != api.App, "expected separate authenticated API and PostgreSQL services");
        var dataIssuer = Issuer(sb, false);
        if (native) return new(db, database, api, dataIssuer, null, null, null);
        var kc = input.Obj("keycloak");
        Fields(kc, "namespace issuer api exchangeClient");
        var identity = Service(kc, "api");
        var exchange = kc.Text("exchangeClient");
        Require(identity.Namespace != db.Namespace && Regex.IsMatch(exchange, @"\A[a-zA-Z0-9._-]{1,80}\z"),
            "expected an independent Keycloak namespace and exchange client");
        return new(db, database, api, dataIssuer, identity, Issuer(kc, true), exchange);
    }

    private string WorkloadIssuer => external!.Issuer ?? config.Text("origin") + "/internal/workload";

    private string ExternalListener(Foundations f) => f.Keycloak == null
        ? Source("deploy/k3s/entry/supabase.conf")
        : Source("deploy/k3s/entry/external-keycloak.conf")
            .Replace("__IDENTITY_SERVICE__", f.Keycloak.Host)
            .Replace("__IDENTITY_PORT__", f.Keycloak.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("__REALM_PATH__", f.Realm);

    private void BindExternalPod(string app, JsonObject pod, string[] business, Foundations f)
    {
        var containers = pod["containers"]!.AsArray();
        JsonObject Container(string name) => pod.Items("containers").Single(c => c.Text("name") == name);
        void Set(string name, string value)
        {
            var env = Container(app == "delegation-cleanup" ? "psql" : app)["env"]!.AsArray();
            var existing = env.SingleOrDefault(v => v!.Text("name") == name);
            if (existing != null) env.Remove(existing);
            env.Add(ObjOf(new {name, value}));
        }
        JsonObject Keys() => pod.Items("volumes").Single(v => v.Text("name") == "keys");

        var port = f.Database.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (app is "generic" or "delegation")
        {
            Set("MCP_DATABASE_HOST", f.Database.Host);
            Set("MCP_DATABASE_PORT", port);
            Set("MCP_DATABASE_NAME", f.DatabaseName);
        }
        if (app == "generic")
        {
            containers.Remove(Container("postgrest"));
            Set("Supabase__UsePostgrestSidecar", "false");
            Set("Supabase__Url", f.Api.Origin);
            Set("Auth__Mode", "Supabase");
            Set("Auth__Supabase__Issuer", f.DataIssuer);
            Set("Auth__Supabase__JwksUrl", f.Api.Origin + "/auth/v1/.well-known/jwks.json");
            // Never allow KeyPerFile to replace the approved endpoints.
            var secret = Keys().Obj("secret");
            foreach (var item in secret.Items("items").Where(i => i.Text("key") is
                "Supabase__Url" or "Auth__Supabase__Issuer" or "Auth__Supabase__JwksUrl").ToArray())
                secret["items"]!.AsArray().Remove(item);
        }
        else if (app == "delegation")
        {
            Set("RESOURCE", config.Text("origin") + "/mcp");
            Set("AUTH_URL", f.Api.Origin + "/auth/v1");
            Set("SUPABASE_ISSUER", f.DataIssuer);
            if (f.Keycloak != null)
            {
                Set("ISSUER", f.Issuer!);
                Set("KEYCLOAK_BACKCHANNEL", f.Keycloak.Origin + f.Realm);
                Set("EXCHANGE_CLIENT", f.Exchange!);
            }
            else if (business.Length > 0) Set("WORKLOAD_TOKEN_ISSUER", WorkloadIssuer);
        }
        else if (app == "delegation-cleanup")
        {
            // Only import credentials. Other libpq environment keys could redirect the connection.
            var psql = Container("psql");
            psql.Remove("envFrom");
            foreach (var name in new[] { "PGUSER", "PGPASSWORD" })
                psql["env"]!.AsArray().Add(ObjOf(new {
                    name, valueFrom = new { secretKeyRef = new { name = "maintenance-env", key = name } }
                }));
            Set("PGHOST", f.Database.Host);
            Set("PGPORT", port);
            Set("PGDATABASE", f.DatabaseName);
        }
        else if (business.Contains(app))
        {
            var keys = Keys();
            var items = keys.Obj("secret")["items"]!.DeepClone();
            keys.Remove("secret");
            keys["configMap"] = ObjOf(new { name = "workload-identity", defaultMode = 288, items });
        }
    }

    private static void ExternalEgress(Dictionary<string,JsonObject> policies, Foundations f)
    {
        void Grant(string from, Endpoint endpoint) => policies[from]["egress"]!.AsArray().Add(endpoint.Egress());
        foreach (var app in new[]{"generic","delegation","delegation-cleanup"}) Grant(app, f.Database);
        foreach (var app in new[]{"generic","delegation"}) Grant(app, f.Api);
        if (f.Keycloak != null)
        {
            Grant("delegation", f.Keycloak);
            Grant("entry", f.Keycloak);
        }
    }
}
