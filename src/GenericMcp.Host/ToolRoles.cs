using GenericMcp.Core;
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
