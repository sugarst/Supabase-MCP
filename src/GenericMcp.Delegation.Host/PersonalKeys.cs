using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

internal sealed record TokenRight(string Name, string[] Resources)
{
    internal static TokenRight[] Available(ReleasePolicy policy, Decision live)
    {
        var result = new List<TokenRight>();
        foreach (var tool in live.Tools.Order(StringComparer.Ordinal))
        {
            var rule = policy.Rules.SingleOrDefault(r => r.Tool == tool);
            var direct = policy.Direct.SingleOrDefault(t => t.Tool == (rule == null ? tool : "generic__" + rule.Target));
            if (direct == null) continue;
            var resource = rule?.Table != null ? "public." + rule.Table : direct.Resource;
            var resources = resource == "public" ? live.Resources :
                live.Resources.Where(r => r == resource).ToArray();
            if (resources.Length != 0) result.Add(new(tool, resources));
        }
        return result.ToArray();
    }

    internal static void Validate(TokenRight[] rights, TokenRight[] available)
    {
        Require(rights.Length is > 0 and <= 128 && rights.All(r => r != null)
            && rights.Select(r => r.Name).Distinct().Count() == rights.Length, 400);
        foreach (var right in rights)
        {
            var allowed = available.SingleOrDefault(r => r.Name == right.Name);
            Require(allowed != null && right.Resources is { Length: > 0 } &&
                right.Resources.Distinct().Count() == right.Resources.Length &&
                !right.Resources.Except(allowed.Resources).Any());
        }
    }

    // Do not union resource sets for direct calls. In particular a metadata grant
    // must not inherit the tables selected for a different tool or a nested edge.
    internal static Decision Restrict(Decision live, TokenRight[] rights, string? requested)
    {
        var selected = rights.Where(r => live.Tools.Contains(r.Name) &&
            r.Resources.Intersect(live.Resources).Any() && (requested == null || requested == r.Name)).ToArray();
        var resources = selected.SelectMany(r => r.Resources).Intersect(live.Resources).ToArray();
        // describe_table computes CanRead from the visible row tools. Preserve
        // sibling permissions on this resource, never add a different resource.
        var visible = rights.Where(r => live.Tools.Contains(r.Name) && r.Resources.Intersect(resources).Any());
        return new(visible.Select(r => r.Name).ToHashSet(StringComparer.Ordinal), resources, live.Epoch);
    }
}

internal sealed partial class PersonalKeys
{
    internal sealed record Proof(string Principal, string Verifier, string KeyId)
    {
        public override string ToString() => "[PAT verifier]";
    }

    private readonly Dictionary<string,byte[]> ring;
    private readonly string current;
    private readonly string environment;
    private readonly string resource;
    internal IEnumerable<string> Ids => ring.Keys;

    public PersonalKeys(Settings cfg)
    {
        var active = cfg.Required("PAT_HMAC_KEY");
        current = Vault.Hash(active);
        ring = new[] {active, cfg.PreviousHmac}.OfType<string>().ToDictionary(Vault.Hash, Convert.FromHexString);
        environment = cfg.PatEnvironment;
        resource = cfg.Resource;
    }

    [GeneratedRegex(@"^mcp_pat_v1_([0-9a-f]{32})\.[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Format();

    internal static Guid Parse(string text)
    {
        Require(text.Length == 108, 401);
        var match = Format().Match(text);
        Require(match.Success, 401);
        return Guid.ParseExact(match.Groups[1].Value, "N");
    }

    private byte[] Compute(string text, byte[] key) =>
        HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(new[] { "v1", environment, resource, text }));

    internal (Guid Id, string Token, string KeyId, string Verifier) Generate()
    {
        var id = new Guid(RandomNumberGenerator.GetBytes(16));
        var token = $"mcp_pat_v1_{id:N}." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        return (id, token, current, Convert.ToHexStringLower(Compute(token, ring[current])));
    }

    internal Proof Verify(string text, Proof? row)
    {
        var known = ring.TryGetValue(row?.KeyId ?? "", out var key);
        var expected = row == null ? new byte[32] : Convert.FromHexString(row.Verifier);
        var valid = CryptographicOperations.FixedTimeEquals(Compute(text, key ?? ring[current]), expected);
        Require(valid && known && row != null, 401);
        return row!;
    }
}
