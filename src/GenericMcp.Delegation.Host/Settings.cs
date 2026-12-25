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
            : Table == null && !Compatibility.Receipts.Contains(Target!) &&
                Regex.IsMatch(Target ?? "", @"^get_[a-z][a-z0-9_]{0,62}\z");
        if (!allowed || (To != null && !Regex.IsMatch(To, @"^[a-zA-Z][a-zA-Z0-9_]{0,63}\z")) ||
            !Regex.IsMatch(Service ?? "", @"^[a-z][a-z0-9]{0,23}\z") ||
            (WorkloadKeyRef != null && WorkloadKeyRef != Service!.ToUpperInvariant() + "_WORKLOAD_KEY" &&
                WorkloadKeyRef != Compatibility.DefaultKey(Service!)) ||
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

internal sealed class Settings(IConfiguration config)
{
    internal string Required(string name) => config[name] is { Length: > 0 } v ? v :
        throw new InvalidOperationException("Missing " + name);
    internal string Issuer => Required("ISSUER");
    internal string Resource => Required("RESOURCE");
    internal string Auth => Required("AUTH_URL");
    internal string Web => Required("WEB_CLIENT");
    internal string Exchange => Required("EXCHANGE_CLIENT");
    internal bool Discovery => config.GetValue<bool>("OAUTH_DISCOVERY_ENABLED");
    // Turning off public discovery must not silently switch the gateway back to external credentials.
    internal bool SignGateway => Discovery || config["GATEWAY_SIGNING_PEM"] != null ||
        config["GATEWAY_TOKEN_ISSUER"] != null || config["GATEWAY_TOKEN_AUDIENCE"] != null ||
        config["GATEWAY_SIGNING_KID"] != null;
    internal string[] AdditionalClients { get; } = config["OAUTH_ADDITIONAL_CLIENTS"]?.Split(',') ?? [];
    internal bool Writes => config.GetValue<bool>("ENABLE_MRTR");
    internal bool AcceptPat => config.GetValue<bool>("PAT_ACCEPT_ENABLED");
    internal bool IssuePat => config.GetValue<bool>("PAT_ISSUANCE_ENABLED");
    internal bool Portal => config.GetValue<bool>("PORTAL_ENABLED");
    internal string PortalClient => Required("PORTAL_CLIENT");
    internal string Origin => Required("PORTAL_ORIGIN");
    internal bool Personal => AcceptPat || IssuePat || Portal;
    internal string PatEnvironment => Required("PAT_ENVIRONMENT");
    internal string? PreviousHmac => config["PAT_PREVIOUS_HMAC_KEY"];
    internal bool Guarded => config.GetValue<bool>("IDENTITY_GUARD");
    internal string? Agent => config["DELEGATED_CLIENT"];
    internal bool Renew => config.GetValue<bool>("RENEW_SESSIONS");
    internal int Limit => config.GetValue("PERMITS_PER_MINUTE", 60);
    internal ReleasePolicy? Candidate { get; } = ReleasePolicy.Load(config);
    internal bool Enforce { get; } = config["CATALOG_MODE"] == "enforce";
    internal bool Governed => Enforce && Candidate?.Revision > 0;
    internal string? EnvironmentName => Governed ? Required("CATALOG_ENVIRONMENT") : null;
    internal string? Projection => Governed ? Required("CATALOG_GENERIC_SHA256") : null;
    internal string? ActiveDigest { get; } = config["CATALOG_MODE"] == "enforce" ? config["CATALOG_SHA256"] : null;
    internal string? Capabilities { get; } = config["CAPABILITIES"];
    private readonly Rule[] legacy = JsonSerializer.Deserialize<Rule[]>(config["RULES"] ?? "[]", JsonSerializerOptions.Web)!;
    internal Rule[] Rules => Enforce ? Candidate!.Rules : legacy;

    internal string Workload(Rule rule) => Required(rule.WorkloadKeyRef ?? Compatibility.DefaultKey(rule.Service));

    internal void Validate()
    {
        foreach (var value in new[] { Issuer, Resource, Auth, Required("GATEWAY"), Required("GENERIC") })
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.UserInfo + url.Query + url.Fragment != "")
                throw new InvalidOperationException("Only fixed HTTPS endpoints are allowed");
        if (Limit is < 1 or > 10000 || Web == Exchange) throw new InvalidOperationException("Invalid limits or client");
        var keys = new HashSet<string> { Required("EXCHANGE_SECRET"), Required("ANON_KEY"), Required("SEAL_KEY") };
        if (keys.Count != 3) throw new InvalidOperationException("Reuse of secrets");
        if (SignGateway) OAuthDiscovery.Validate(this);
        else if (AdditionalClients.Length != 0) throw new InvalidOperationException("Additional clients require discovery.");
        if (Personal)
        {
            if (!Guarded || !Enforce || Writes || !Renew || Agent == null ||
                !Regex.IsMatch(PatEnvironment, @"^[a-z][a-z0-9-]{0,47}\z") ||
                Governed && EnvironmentName != PatEnvironment ||
                !keys.Add(Required("DELEGATED_SECRET")))
                throw new InvalidOperationException("PAT requires guarded, read-only, renewable identities.");
            if (IssuePat && (!Uri.TryCreate(Required("DELEGATED_REDIRECT"), UriKind.Absolute, out var callback) ||
                callback.Scheme != "https" || callback.Fragment + callback.UserInfo + callback.Query != ""))
                throw new InvalidOperationException("Expected a fixed HTTPS callback.");
            foreach (var key in new[] { Required("PAT_HMAC_KEY"), PreviousHmac }.OfType<string>())
                if (!Regex.IsMatch(key, @"^[0-9a-f]{64}\z") || !keys.Add(key) ||
                    string.Equals(key, config["PREVIOUS_SEAL_KEY"], StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, Required("SEAL_KEY"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Expected an independent 256-bit PAT key.");
        }
        if (Agent != null && (!Guarded || string.IsNullOrWhiteSpace(Agent) || Agent == Web || Agent == Exchange))
            throw new InvalidOperationException("Delegated client requires a distinct, guarded identity.");
        if (Guarded)
        {
            _ = IdentityGuard.AdminRoot(Issuer);
            var reader = Required("EVENTS_CLIENT");
            if (reader == Web || reader == Exchange || reader == Agent || !keys.Add(Required("EVENTS_SECRET")))
                throw new InvalidOperationException("Use a dedicated event reader.");
        }
        if (Portal && (!Uri.TryCreate(Origin, UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
            origin.GetLeftPart(UriPartial.Authority) != Origin || origin.UserInfo.Length != 0 ||
            Required("DELEGATED_REDIRECT") != Origin + "/console/agent/callback" ||
            new[] { Web, Exchange, Agent, Required("EVENTS_CLIENT") }.Contains(PortalClient) ||
            !keys.Add(Required("PORTAL_SECRET"))))
            throw new InvalidOperationException("Use a separate portal client and fixed HTTPS origin.");
        var tools = new HashSet<string>(StringComparer.Ordinal);
        var services = new HashSet<string>(StringComparer.Ordinal);
        Compatibility.Check(config, Enforce);
        if (Governed && (!Regex.IsMatch(EnvironmentName!, @"^[a-z][a-z0-9-]{0,47}\z") ||
            !Regex.IsMatch(Projection!, @"^[a-f0-9]{64}\z")) ||
            !Governed && (config["CATALOG_ENVIRONMENT"] != null || config["CATALOG_GENERIC_SHA256"] != null))
            throw new InvalidOperationException("Invalid catalog environment or projection.");
        if (Compatibility.Reads.Count == 0 && legacy.Length != 0)
            throw new InvalidOperationException("Legacy rules are disabled in this build.");
        if (legacy.Any(r => r.To != null || r.WorkloadKeyRef != null))
            throw new InvalidOperationException("Compiled fields require a release policy.");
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
