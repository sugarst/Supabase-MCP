using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Rule(string Service, string Audience, string Tool, string Scope, string From, string Target,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Table = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? To = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkloadKeyRef = null)
{
    internal string Version => Vault.Hash(JsonSerializer.Serialize(this));
    internal bool Allows(Login user) => user.Pilot && user.Has(Scope);

    internal void Validate()
    {
        // Permit only generated UUID reads or a single approved metadata resource.
        // Write tools, operation receipts and arbitrary MCP method mappings are never targets.
        var allowed = Target == "describe_table"
            ? Regex.IsMatch(Table ?? "", @"^[a-z][a-z0-9_]{0,62}\z")
            : Table == null &&
                Regex.IsMatch(Target ?? "", @"^get_[a-z][a-z0-9_]{0,62}\z");
        if (!allowed || (To != null && !Regex.IsMatch(To, @"^[a-zA-Z][a-zA-Z0-9_]{0,63}\z")) ||
            !Regex.IsMatch(Service ?? "", @"^[a-z][a-z0-9]{0,23}\z") ||
            (WorkloadKeyRef != null && WorkloadKeyRef != Service!.ToUpperInvariant() + "_WORKLOAD_KEY") ||
            Service is "generic" or "gateway" or "delegation" ||
            !Regex.IsMatch(Tool ?? "", "^" + Service + @"__[a-z][a-z0-9_]{0,63}\z") ||
            !Regex.IsMatch(From ?? "", @"^[a-zA-Z][a-zA-Z0-9_]{0,63}\z") ||
            !Regex.IsMatch(Scope ?? "", "^" + Service + @"\.[a-z]+\z") || Audience != Service + "-mcp")
            throw new InvalidOperationException("Unsupported delegation policy");
    }

    internal static void VerifyProof(string proof, string key)
    {
        Require(proof.Length == 64 && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(proof), Encoding.UTF8.GetBytes(key)));
    }

    internal void Verify(JsonElement parameters, string? expectedId)
    {
        var args = parameters.Field("arguments");
        Require(parameters.Text("name") == Target && args.ValueKind == JsonValueKind.Object &&
                args.EnumerateObject().Count() == 1);
        if (Target == "describe_table")
            Require(Table != null && expectedId == Table && args.Text("tableName") == Table);
        else
            Require(Guid.TryParseExact(expectedId, "D", out var id) && id != Guid.Empty &&
                    args.Text(To ?? "id") == id.ToString());
    }
}

internal sealed class Settings(IConfiguration config, CatalogVersion<ReleasePolicy>? initial = null)
{
    internal string Required(string name) => config[name] is { Length: > 0 } v ? v :
        throw new InvalidOperationException("Missing " + name);
    internal bool Native { get; } = config["AUTH_MODE"] switch
    {
        null or "Supabase" => true,
        "Keycloak" => false,
        _ => throw new InvalidOperationException("AUTH_MODE must be Supabase or Keycloak.")
    };
    internal string Issuer => Native ? DataIssuer : Required("ISSUER");
    internal string DataIssuer => config["SUPABASE_ISSUER"] ?? Auth;
    internal string KeycloakEndpoint => config["KEYCLOAK_BACKCHANNEL"] ?? Issuer;
    internal string WorkloadIssuer => Required("WORKLOAD_TOKEN_ISSUER");
    internal string Resource => Required("RESOURCE");
    internal string Auth => Required("AUTH_URL");
    internal string Web => Required("WEB_CLIENT");
    internal string Exchange => Native ? "mcp-delegation" : Required("EXCHANGE_CLIENT");
    internal bool Discovery => config.GetValue<bool>("OAUTH_DISCOVERY_ENABLED");
    internal string[] AdditionalClients { get; } = config["OAUTH_ADDITIONAL_CLIENTS"]?.Split(',') ?? [];
    internal bool Writes => config.GetValue<bool>("ENABLE_MRTR");
    internal bool AcceptPat => config.GetValue<bool>("PAT_ACCEPT_ENABLED");
    internal bool IssuePat => config.GetValue<bool>("PAT_ISSUANCE_ENABLED");
    internal bool Portal => config.GetValue<bool>("PORTAL_ENABLED");
    internal string PortalClient => Native ? "mcp-console" : Required("PORTAL_CLIENT");
    internal string Origin => Required("PORTAL_ORIGIN");
    internal bool Personal => AcceptPat || IssuePat || Portal;
    internal string PatEnvironment => Required("PAT_ENVIRONMENT");
    internal string? PreviousHmac => config["PAT_PREVIOUS_HMAC_KEY"];
    internal bool Guarded => config.GetValue<bool>("IDENTITY_GUARD");
    internal string? Agent => Native ? "mcp-personal" : config["DELEGATED_CLIENT"];
    internal bool Renew => config.GetValue<bool>("RENEW_SESSIONS");
    internal int Limit => config.GetValue("PERMITS_PER_MINUTE", 60);
    private readonly AsyncLocal<CatalogVersion<ReleasePolicy>?> request = new();
    private readonly ReleasePolicy? startup = initial?.Value ?? ReleasePolicy.Load(config);
    internal ReleasePolicy? Candidate => request.Value?.Value ?? startup;
    internal void Pin(CatalogVersion<ReleasePolicy>? version) => request.Value = version;
    internal bool Enforce { get; } = config["CATALOG_MODE"] == "enforce";
    internal bool Governed => Enforce && Candidate?.Revision > 0;
    internal string EnvironmentName => Required("CATALOG_ENVIRONMENT");
    internal string? MountedProjection => (request.Value ?? initial)?.Projection;
    internal string Projection => MountedProjection ?? Required("CATALOG_GENERIC_SHA256");
    internal string? ActiveDigest => request.Value?.Policy ?? initial?.Policy ?? (Enforce ? config["CATALOG_SHA256"] : null);
    internal string? Capabilities { get; } = config["CAPABILITIES"];
    internal Rule[] Rules => Candidate?.Rules ?? [];
    private IReadOnlyDictionary<string,string>? Verifiers => (request.Value ?? initial)?.Verifiers;
    private string Workload(Rule rule) => Verifiers != null ? Verifiers[rule.Service] :
        Required(rule.WorkloadKeyRef ?? throw new InvalidOperationException("Missing credential binding."));
    internal void VerifyWorkload(Rule rule, string proof)
    {
        if (Verifiers == null) Rule.VerifyProof(proof, Workload(rule));
        else Rejected.Require(Verifiers.TryGetValue(rule.Service, out var hash) && CatalogVerifiers.Matches(proof, hash));
    }

    internal void Validate()
    {
        if (config["ANON_KEY"] != null || !Regex.IsMatch(Required("PUBLISHABLE_KEY"), @"\Asb_publishable_[a-zA-Z0-9_-]+\z") ||
            !Guarded || !Renew || !Governed || config["RULES"] != null || config["WORKLOAD_KEY"] != null || Writes)
            throw new InvalidOperationException("A governed read-only release with explicit workload keys is required.");
        foreach (var value in new[] { Issuer, Resource, Auth, DataIssuer, KeycloakEndpoint, Required("GATEWAY"), Required("GENERIC") })
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.UserInfo + url.Query + url.Fragment != "")
                throw new InvalidOperationException("Only fixed HTTPS endpoints are allowed");
        if (Limit is < 1 or > 10000 || !Native && Web == Exchange) throw new InvalidOperationException("Invalid limits or client");
        var keys = new HashSet<string> { Required("PUBLISHABLE_KEY"), Required("SEAL_KEY") };
        if (keys.Count != 2 || !Native && !keys.Add(Required("EXCHANGE_SECRET")))
            throw new InvalidOperationException("Reuse of secrets");
        if (Native)
        {
            string[] enterprise = ["KEYCLOAK_BACKCHANNEL", "ISSUER", "WEB_CLIENT", "EXCHANGE_CLIENT", "EXCHANGE_SECRET",
                "EVENTS_CLIENT", "EVENTS_SECRET", "PORTAL_CLIENT", "PORTAL_SECRET", "DELEGATED_CLIENT",
                "DELEGATED_SECRET", "DELEGATED_REDIRECT", "OAUTH_ADDITIONAL_CLIENTS"];
            if (Discovery || enterprise.Any(name => config[name] != null))
                throw new InvalidOperationException("Supabase requires native credentials only. Set AUTH_MODE=Keycloak for OIDC.");
            if (!Uri.TryCreate(WorkloadIssuer, UriKind.Absolute, out var issuer) ||
                issuer.Scheme != "https" || issuer.Query + issuer.UserInfo + issuer.Fragment != "" ||
                issuer.AbsoluteUri.TrimEnd('/') != WorkloadIssuer ||
                new[] { Issuer, Resource, Required("GATEWAY_TOKEN_ISSUER"), Required("GATEWAY_TOKEN_AUDIENCE") }.Contains(WorkloadIssuer) ||
                !Regex.IsMatch(Required("WORKLOAD_SIGNING_KID"), @"^[a-zA-Z0-9_-]{1,64}\z") ||
                !keys.Add(Required("WORKLOAD_SIGNING_PEM")))
                throw new InvalidOperationException("Expected a dedicated workload issuer and signing key.");
        }
        else if (config["WORKLOAD_TOKEN_ISSUER"] != null || config["WORKLOAD_SIGNING_PEM"] != null ||
            config["WORKLOAD_SIGNING_KID"] != null || Issuer == Auth || Issuer == DataIssuer)
            throw new InvalidOperationException("Use distinct Keycloak and Supabase endpoints and Keycloak token exchange.");
        OAuthDiscovery.Validate(this);
        if (Personal)
        {
            if (!Guarded || !Enforce || Writes || !Renew || Agent == null ||
                !Regex.IsMatch(PatEnvironment, @"^[a-z][a-z0-9-]{0,47}\z") ||
                Governed && EnvironmentName != PatEnvironment ||
                !Native && !keys.Add(Required("DELEGATED_SECRET")))
                throw new InvalidOperationException("PAT requires guarded, read-only, renewable identities.");
            if (!Native && IssuePat && (!Uri.TryCreate(Required("DELEGATED_REDIRECT"), UriKind.Absolute, out var callback) ||
                callback.Scheme != "https" || callback.Fragment + callback.UserInfo + callback.Query != ""))
                throw new InvalidOperationException("Expected a fixed HTTPS callback.");
            foreach (var key in new[] { Required("PAT_HMAC_KEY"), PreviousHmac }.OfType<string>())
                if (!Regex.IsMatch(key, @"^[0-9a-f]{64}\z") || !keys.Add(key) ||
                    string.Equals(key, config["PREVIOUS_SEAL_KEY"], StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, Required("SEAL_KEY"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Expected an independent 256-bit PAT key.");
        }
        if (!Native && Agent != null && (!Guarded || string.IsNullOrWhiteSpace(Agent) || Agent == Web || Agent == Exchange))
            throw new InvalidOperationException("Delegated client requires a distinct, guarded identity.");
        if (!Native && Guarded)
        {
            _ = IdentityGuard.AdminRoot(Issuer);
            _ = IdentityGuard.AdminRoot(KeycloakEndpoint);
            if (new Uri(Issuer).AbsolutePath != new Uri(KeycloakEndpoint).AbsolutePath)
                throw new InvalidOperationException("The Keycloak backchannel must target the configured realm.");
            var reader = Required("EVENTS_CLIENT");
            if (reader == Web || reader == Exchange || reader == Agent || !keys.Add(Required("EVENTS_SECRET")))
                throw new InvalidOperationException("Use a dedicated event reader.");
        }
        if (Portal && (!Uri.TryCreate(Origin, UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
            origin.GetLeftPart(UriPartial.Authority) != Origin || origin.UserInfo.Length != 0 ||
            !Native && (Required("DELEGATED_REDIRECT") != Origin + "/console/agent/callback" ||
            new[] { Web, Exchange, Agent, Required("EVENTS_CLIENT") }.Contains(PortalClient) ||
            !keys.Add(Required("PORTAL_SECRET")))))
            throw new InvalidOperationException("Use a separate portal client and fixed HTTPS origin.");
        var tools = new HashSet<string>(StringComparer.Ordinal);
        var services = new HashSet<string>(StringComparer.Ordinal);
        if (Governed && (!Regex.IsMatch(EnvironmentName!, @"^[a-z][a-z0-9-]{0,47}\z") ||
            !Regex.IsMatch(Projection!, @"^[a-f0-9]{64}\z")) ||
            !Governed && (config["CATALOG_ENVIRONMENT"] != null || config["CATALOG_GENERIC_SHA256"] != null))
            throw new InvalidOperationException("Invalid catalog environment or projection.");
        foreach (var rule in Rules)
        {
            rule.Validate();
            if (!tools.Add(rule.Tool)) throw new InvalidOperationException("Duplicate workload tool");
            if (services.Add(rule.Service) &&
                (!Regex.IsMatch(Workload(rule), @"^[0-9a-f]{64}\z") || !keys.Add(Workload(rule))))
                throw new InvalidOperationException("Invalid or reused workload secret");
        }
    }
}
