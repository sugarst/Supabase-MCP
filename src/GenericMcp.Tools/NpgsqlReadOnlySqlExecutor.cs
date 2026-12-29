using System.Text.Json;
using GenericMcp.Core.Auth;
using Microsoft.Extensions.Options;
using Npgsql;

namespace GenericMcp.Core;

/// <summary>
/// 运维态实现：Npgsql + 只读角色直连。
/// <para>
/// 用于未部署 RPC 函数的场景；不经过 PostgREST，因此不享受 RLS，
/// 安全性依赖只读角色 + <see cref="SqlGuard"/> + <c>statement_timeout</c>。
/// </para>
/// </summary>
public sealed class NpgsqlReadOnlySqlExecutor : ISqlExecutor
{
    private readonly DatabaseOptions _options;

    public NpgsqlReadOnlySqlExecutor(IOptions<DatabaseOptions> options)
    {
        _options = options.Value;
    }

    public async Task<string> ExecuteReadOnlyAsync(
        string sql,
        AuthenticatedPrincipal? principal,
        CancellationToken ct = default)
    {
        var guarded = SqlGuard.EnsureSelectOnly(sql);

        await using var conn = new NpgsqlConnection(_options.ReadOnlyConnectionString);
        await conn.OpenAsync(ct);

        // 会话级超时，避免慢查询拖垮连接
        await using (var timeoutCmd = new NpgsqlCommand(
                         $"set statement_timeout = {_options.StatementTimeoutMs};", conn))
        {
            await timeoutCmd.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = new NpgsqlCommand(guarded, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        return await ReadAsJsonAsync(reader, _options.MaxRows, ct);
    }

    private static async Task<string> ReadAsJsonAsync(
        NpgsqlDataReader reader, int maxRows, CancellationToken ct)
    {
        var rows = new List<Dictionary<string, object?>>();
        var fieldCount = reader.FieldCount;

        while (rows.Count < maxRows && await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>(fieldCount, StringComparer.Ordinal);
            for (var i = 0; i < fieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return JsonSerializer.Serialize(rows);
    }
}
