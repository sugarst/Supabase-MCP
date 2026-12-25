using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace GenericMcp.Host;

// The metadata login can only read the current epoch and applicable denials, never release history.
internal sealed class CatalogGate(string connection, string environment, string policy, string projection)
{
    private sealed record Snapshot(long Epoch, string[] Denied);

    internal static void Register(IServiceCollection services, IConfiguration config, string connection)
    {
        var environment = config["Catalog:Environment"];
        var policy = config["Catalog:DelegationSha256"];
        if (environment == null && policy == null) return; // unversioned compatibility profile
        if (!config.GetValue<bool>("Catalog:DelegatedOnly") || config.GetValue<bool>("Catalog:ComparisonOnly") ||
            !Regex.IsMatch(environment ?? "", @"^[a-z][a-z0-9-]{0,47}\z") ||
            !Regex.IsMatch(policy ?? "", @"^[a-f0-9]{64}\z") ||
            !Regex.IsMatch(config["Catalog:Sha256"] ?? "", @"^[a-f0-9]{64}\z"))
            throw new InvalidOperationException("Incomplete governed catalog configuration.");
        services.AddSingleton(new CatalogGate(connection, environment!, policy!, config["Catalog:Sha256"]!));
    }

    internal async Task CheckAsync(CapabilityRequest? request, CancellationToken ct)
    {
        if (request?.Epoch is not > 0 || request.Policy != policy || request.Environment != environment ||
            (request.Kind == "nested") != (request.Source != null))
            throw new UnauthorizedAccessException();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.Subject.ToLowerInvariant())));
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("select mcp_private.catalog_state($1,$2,$3,$4)::text", db);
        cmd.CommandTimeout = 2;
        foreach (var field in new[] { environment, policy, projection, hash }) cmd.Parameters.AddWithValue(field);
        var raw = await cmd.ExecuteScalarAsync(ct) as string ?? throw new InvalidOperationException("Inactive catalog.");
        var current = JsonSerializer.Deserialize<Snapshot>(raw, JsonSerializerOptions.Web);
        if (current is not { Epoch: > 0, Denied: not null } || current.Epoch != request.Epoch)
            throw new UnauthorizedAccessException();
        var denied = current.Denied.ToHashSet(StringComparer.Ordinal);
        if (denied.Contains("subject") || denied.Contains("service:generic") ||
            request.Tools.Any(t => denied.Contains("tool:" + t)) ||
            request.Resources.Any(r => denied.Contains("resource:" + r)) ||
            (request.Source is { } source && (denied.Contains("tool:" + source) ||
                denied.Contains("service:" + source.Split("__", StringSplitOptions.None)[0]))))
            throw new UnauthorizedAccessException();
    }
}
