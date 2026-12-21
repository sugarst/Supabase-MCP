using System.Text.Json;
using GenericMcp.Core.Auth;
using Microsoft.Extensions.Options;
using Npgsql;

namespace GenericMcp.Core;

/// <summary>
/// 只读 SQL 执行能力。所有实现都必须先经 <see cref="SqlGuard"/> 校验。
/// </summary>
public interface ISqlExecutor
{
    /// <summary>
    /// 执行只读查询并返回 JSON 字符串。
    /// </summary>
    /// <param name="sql">待执行 SQL，必须是单条 SELECT / WITH 查询。</param>
    /// <param name="principal">用户身份；用户态实现必需。</param>
    Task<string> ExecuteReadOnlyAsync(
        string sql,
        AuthenticatedPrincipal? principal,
        CancellationToken ct = default);
}

/// <summary>
/// 用户态实现：通过 PostgREST RPC 调用 <c>mcp_run_sql</c> 数据库函数。
/// <para>
/// 函数须为 <c>SECURITY INVOKER</c>，以用户 JWT 上下文执行，RLS 自动生效。
/// 这是方案要求的默认路径（JWT 透传 + RLS 兜底）。
/// </para>
/// </summary>
public sealed class PostgrestRpcSqlExecutor : ISqlExecutor
{
    private const string FunctionName = "mcp_run_sql";

    private readonly IPostgrestGateway _gateway;

    public PostgrestRpcSqlExecutor(IPostgrestGateway gateway)
    {
        _gateway = gateway;
    }

    public async Task<string> ExecuteReadOnlyAsync(
        string sql,
        AuthenticatedPrincipal? principal,
        CancellationToken ct = default)
    {
        var guarded = SqlGuard.EnsureSelectOnly(sql);

        if (principal is null)
        {
            throw new UnauthorizedAccessException("用户态 run_sql 需要有效的用户身份。");
        }

        return await _gateway.RpcAsync(
            FunctionName,
            new Dictionary<string, object> { ["p_query"] = guarded },
            principal.RawToken,
            ct);
    }
}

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
