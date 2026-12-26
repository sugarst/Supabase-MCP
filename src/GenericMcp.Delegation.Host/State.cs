using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GenericMcp.Delegation;

internal sealed class Rejected(int status = 403, string? requiredScope = null) : Exception
{
    internal string? RequiredScope => requiredScope;
    public int Status => status;

    public static void Require(bool condition, int status = 403)
    {
        if (!condition) throw new Rejected(status);
    }
}

internal enum AuthenticationSource { OAuth, Delegated, Portal }

internal sealed record Login(string Principal, string LoginKey, string Subject, long Exp, string Scope, bool Pilot, bool Writer,
    long AuthTime = 0, AuthenticationSource Source = AuthenticationSource.OAuth, Guid? Pat = null, TokenRight[]? Rights = null)
{
    internal bool Has(string scope) => Scope.Split(' ').Contains(scope);
    internal bool CanWrite => Pilot && Writer && Has("generic.write");
}
internal sealed record Credentials(string Access, string? Refresh, long Exp)
{
    public override string ToString() => "[credentials]";
}
internal sealed record Session(Guid Id, string Actor, string Sealed, long Generation, long Until, bool Busy);
internal sealed record Grant(Guid Session, long Generation, string Bearer, string Principal, string LoginKey, string Subject,
    string? Tool, string? Policy, string? Argument, string? Fingerprint,
    string? Release = null, string[]? Allowed = null, string[]? Resources = null, string? Kind = null, long? Epoch = null, Guid? Pat = null);
internal sealed record Receipt(Guid Id, string Sealed);

// The key ring is mounted independently of the database. New envelopes always use the active key.
internal sealed class Vault
{
    private readonly Dictionary<string, byte[]> keys;
    private readonly string active;
    internal IEnumerable<string> KeyIds => keys.Keys;

    public Vault(string current, string? previous = null)
    {
        active = Hash(current);
        keys = new[] { current, previous }.OfType<string>().ToDictionary(Hash, Convert.FromHexString);
        if (keys.Values.Any(key => key.Length != 32)) throw new InvalidOperationException("Expected 256-bit keys");
    }

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Key(params string[] fields) => Hash(JsonSerializer.Serialize(fields));

    internal string Seal<T>(string context, T value)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value);
        var bytes = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
        using var cipher = new AesGcm(keys[active], 16);
        cipher.Encrypt(bytes.AsSpan(0, 12), plain, bytes.AsSpan(28), bytes.AsSpan(12, 16), Encoding.UTF8.GetBytes(context));
        CryptographicOperations.ZeroMemory(plain);
        return active + "." + Convert.ToBase64String(bytes);
    }

    internal T Open<T>(string context, string envelope)
    {
        var parts = envelope.Split('.');
        using var cipher = new AesGcm(keys[parts[0]], 16);
        var bytes = Convert.FromBase64String(parts[1]);
        var plain = new byte[bytes.Length - 28];
        cipher.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(context));
        try { return JsonSerializer.Deserialize<T>(plain)!; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}

internal abstract class State
{
    internal abstract Task<T?> Execute<T>(string op, object payload, CancellationToken ct);

    internal Task<bool> Try(string op, object payload, CancellationToken ct) => Execute<bool>(op, payload, ct);
    internal async Task Check(string op, object payload, CancellationToken ct, int code = 403) =>
        Rejected.Require(await Try(op, payload, ct), code);

    internal async Task<Session> Get(Login user, CancellationToken ct) =>
        await Execute<Session>("authorized_session", new { user.Principal, login = user.LoginKey, user.Pat }, ct) ?? throw new Rejected();
}

internal sealed class PostgresState(NpgsqlDataSource db, Settings? cfg = null) : State
{
    internal override async Task<T?> Execute<T>(string op, object payload, CancellationToken ct) where T : default
    {
        using var timing = new Instrumentation.Timing("store." + op);
        // Only 024 provides the guarded entry point. After DBA cutover even old
        // replicas using apply('keys',...) fail readiness instead of downgrading.
        await using var cmd = db.CreateCommand(cfg?.Portal == true && op.StartsWith("portal_", StringComparison.Ordinal)
            ? "select mcp_identity.portal($1,$2)::text"
            : cfg?.Guarded == true
            ? op == "keys"
                ? "select mcp_identity.apply_guarded($1,$2)::text where to_regclass('mcp_identity.read_reservations') is not null"
                : "select mcp_identity.apply_guarded($1,$2)::text"
            : op == "keys"
                ? "select mcp_identity.apply($1,$2)::text where to_regclass('mcp_identity.read_reservations') is not null"
                : "select mcp_identity.apply($1,$2)::text");
        cmd.Parameters.AddWithValue(op);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is string text ? JsonSerializer.Deserialize<T>(text, JsonSerializerOptions.Web) : default;
    }
}
