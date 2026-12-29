using GenericMcp.Core.Auth;
using Microsoft.Extensions.Options;

namespace GenericMcp.Core;

/// <summary>
/// 只读 SQL 执行能力。Host 使用单表 SELECT 子集，校验结果必须绑定白名单。
/// </summary>
public interface ISqlExecutor
{
    Task<string> ExecuteReadOnlyAsync(
        string sql,
        AuthenticatedPrincipal? principal,
        CancellationToken ct = default);
}

/// <summary>用户态结构化查询，保留 PostgREST 的用户 JWT 与数据库 RLS。</summary>
public sealed class PostgrestRpcSqlExecutor(
    IPostgrestGateway gateway,
    ISchemaIntrospector schema,
    IOptions<DatabaseOptions> options) : ISqlExecutor
{
    public async Task<string> ExecuteReadOnlyAsync(
        string sql,
        AuthenticatedPrincipal? principal,
        CancellationToken ct = default)
    {
        if (principal is null) throw new UnauthorizedAccessException("缺少用户身份。");
        var query = SelectQuery.Parse(sql, options.Value.MaxRows);
        var table = await schema.DescribeTableAsync(query.Table, ct)
            ?? throw new InvalidOperationException("表未开放或未启用 RLS。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Value.StatementTimeoutMs);
        return await gateway.RpcAsync("mcp_select_rows",
            new Dictionary<string, object> { ["p_spec"] = query.Bind(table) }, principal.RawToken, timeout.Token);
    }
}
