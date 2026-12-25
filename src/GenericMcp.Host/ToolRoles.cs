using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Tools;
using Microsoft.Extensions.Options;
using Npgsql;

namespace GenericMcp.Host;

[Flags]
internal enum ToolRoles
{
    Reader = 0,
    Analyst = 1,
    Writer = 2,
    Integrations = 4,
    Admin = 8
}

internal interface IToolRoleStore
{
    Task<ToolRoles> LoadAsync(string issuer, Guid subject, CancellationToken ct);
}

internal sealed class PostgresToolRoleStore(IOptions<DatabaseOptions> options) : IToolRoleStore
{
    public async Task<ToolRoles> LoadAsync(string issuer, Guid subject, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(options.Value.ReadOnlyConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            select role_name from mcp_private.tool_roles
            where issuer = @issuer and subject = @subject
            """, connection);
        command.Parameters.AddWithValue("issuer", issuer);
        command.Parameters.AddWithValue("subject", subject);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var roles = ToolRoles.Reader;
        while (await reader.ReadAsync(ct))
            roles |= reader.GetString(0) switch
            {
                "analyst" => ToolRoles.Analyst,
                "writer" => ToolRoles.Writer,
                "integrations" => ToolRoles.Integrations,
                "admin" => ToolRoles.Admin,
                _ => ToolRoles.Reader
            };
        return roles;
    }
}

internal static class ToolAuthorization
{
    // Read grants on every request, including the second MRTR round. Never use user_metadata.
    internal static async Task<ToolRoles> ResolveAsync(
        IServiceProvider services, AuthenticatedPrincipal principal, CancellationToken ct)
    {
        if (principal.IsReadOnly || principal.Claims.FindAll("iss").ToArray() is not [var issuer] ||
            string.IsNullOrWhiteSpace(issuer.Value) || principal.Claims.FindAll("sub").ToArray() is not [var sub] ||
            !Guid.TryParse(sub.Value, out var subject) || subject == Guid.Empty)
            return ToolRoles.Reader;
        return await services.GetRequiredService<IToolRoleStore>().LoadAsync(issuer.Value, subject, ct);
    }

    internal static bool Allows(string name, ToolRoles roles, FeatureOptions features,
        AuthenticatedPrincipal principal, IReadOnlyDictionary<string, (string Name, bool Write)> tables)
    {
        if (name is "list_tables" or "list_views" or "describe_table") return true;
        var generated = tables.TryGetValue(name, out var table);
        if (generated && !table.Write) return true;
        if (!features.Extended || principal.IsReadOnly) return false;
        var admin = roles.HasFlag(ToolRoles.Admin);
        if (generated)
        {
            if (name == "get_order_operation") return features.AtomicOrderWrites && features.Crud.Write &&
                (admin || roles.HasFlag(ToolRoles.Writer));
            if (name == "delete_" + table.Name) return admin;
            return (name == "insert_" + table.Name || name == "update_" + table.Name)
                && (admin || roles.HasFlag(ToolRoles.Writer));
        }

        return name switch
        {
            "run_sql" or "export_table_csv" => admin || roles.HasFlag(ToolRoles.Analyst),
            "list_buckets" or "list_files" or "invoke_function" => admin || roles.HasFlag(ToolRoles.Integrations),
            "auth_list_users" => admin && features.CanListUsers(principal),
            _ => false
        };
    }
}

// Project the same registered tools and authorization rules as tools/list. Never infer
// a capability from a table flag alone, or from a method that was not generated.
internal sealed class CatalogPermissions(IServiceProvider services, FeatureOptions features,
    IReadOnlyDictionary<string, (string Name, bool Write)> tables) : ITablePermissions
{
    public async Task<TablePermissions> ResolveAsync(TableInfo table, AuthenticatedPrincipal principal, CancellationToken ct)
    {
        var roles = features.Extended && features.Crud.Write && table.AllowWrite
            ? await ToolAuthorization.ResolveAsync(services, principal, ct)
            : ToolRoles.Reader;

        bool Allowed(string name, bool write) =>
            tables.TryGetValue(name, out var tool) && tool.Name == table.Name && tool.Write == write &&
            (!write || (features.Crud.Write && table.AllowWrite)) &&
            ToolAuthorization.Allows(name, roles, features, principal, tables);

        return new(table.AllowWrite,
            tables.Keys.Any(name => Allowed(name, false)),
            Allowed("insert_" + table.Name, true),
            Allowed("update_" + table.Name, true),
            Allowed("delete_" + table.Name, true));
    }
}
