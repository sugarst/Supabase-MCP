using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Rule(string Service, string Audience, string Tool, string Scope, string From, string Target)
{
    internal string Version => Vault.Hash(JsonSerializer.Serialize(this));
    internal bool Allows(Login user) => user.Pilot && user.Has(Scope);

    internal void Validate()
    {
        if (!Regex.IsMatch(Service, "^[a-z][a-z0-9]{0,23}$") || Service == "generic" ||
            !Regex.IsMatch(Tool, "^" + Service + "__[a-z][a-z0-9_]+$") ||
            !Regex.IsMatch(From, "^[a-zA-Z][a-zA-Z0-9_]+$") ||
            !Regex.IsMatch(Scope, "^" + Service + @"\.[a-z]+$") || Audience != Service + "-mcp" ||
            Target != "get_orders")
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
                args.EnumerateObject().Count() == 1 && Guid.TryParseExact(expectedId, "D", out var id) &&
                args.Text("id") == id.ToString());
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
    internal bool Writes => config.GetValue<bool>("ENABLE_MRTR");
    internal bool Renew => config.GetValue<bool>("RENEW_SESSIONS");
    internal int Limit => config.GetValue("PERMITS_PER_MINUTE", 60);
    internal Rule[] Rules { get; } = JsonSerializer.Deserialize<Rule[]>(config["RULES"] ?? "[]", JsonSerializerOptions.Web)!;

    internal string Workload(Rule rule) => Required(rule.Service == "order" ? "WORKLOAD_KEY" :
        rule.Service.ToUpperInvariant() + "_WORKLOAD_KEY");

    internal void Validate()
    {
        foreach (var value in new[] { Issuer, Resource, Auth, Required("GATEWAY"), Required("GENERIC") })
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.UserInfo + url.Query + url.Fragment != "")
                throw new InvalidOperationException("Only fixed HTTPS endpoints are allowed");
        if (Limit is < 1 or > 10000 || Web == Exchange) throw new InvalidOperationException("Invalid limits or client");
        var keys = new HashSet<string> { Required("EXCHANGE_SECRET"), Required("ANON_KEY"), Required("SEAL_KEY") };
        if (keys.Count != 3) throw new InvalidOperationException("Reuse of secrets");
        foreach (var rule in Rules)
        {
            rule.Validate();
            if (!Regex.IsMatch(Workload(rule), "^[0-9a-f]{64}$") || !keys.Add(Workload(rule)) ||
                Rules.Count(r => r.Service == rule.Service) != 1)
                throw new InvalidOperationException("Duplicate service or workload secret");
        }
    }
}
