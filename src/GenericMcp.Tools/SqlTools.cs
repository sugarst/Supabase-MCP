using System.ComponentModel;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace GenericMcp.Tools;

/// <summary>
/// 只读查询组：给 Agent 一个"逃生口"，但受限流、审计与只读守卫约束。
/// </summary>
[McpServerToolType]
public sealed class SqlTools(
    ISqlExecutor executor,
    ICurrentPrincipalAccessor principalAccessor,
    ToolGuard guard,
    IOptions<FeatureOptions> features)
{
    [McpServerTool(Name = "run_sql", ReadOnly = true)]
    [Description("执行只读 SQL（仅允许白名单单表 SELECT），结果以 JSON 返回。" +
                 "受 RLS、statement_timeout、行数上限与调用频率限制。")]
    public async Task<string> RunSql(
        [Description("SELECT 列、* 或 count(*) FROM 表，可选 WHERE 列比较常量（AND）、ORDER BY 和 LIMIT")] string sql,
        CancellationToken ct = default)
    {
        if (!features.Value.RunSql)
        {
            throw new InvalidOperationException("run_sql 功能组已关闭（Features:RunSql=false）。");
        }

        // 先取身份：确保未认证请求在解析 SQL 之前即被拒绝
        var principal = await principalAccessor.GetRequiredAsync(ct);

        return await guard.RunAsync(
            toolName: "run_sql",
            principal,
            parameters: $"length={sql.Length}",
            rateLimited: true,
            action: innerCt => executor.ExecuteReadOnlyAsync(sql, principal, innerCt),
            ct);
    }
}
