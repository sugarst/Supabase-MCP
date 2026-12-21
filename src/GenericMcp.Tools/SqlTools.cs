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
    [McpServerTool]
    [Description("执行只读 SQL（仅允许单条 SELECT / WITH 查询），结果以 JSON 返回。" +
                 "受 RLS、statement_timeout、行数上限与调用频率限制。")]
    public async Task<string> RunSql(
        [Description("单条 SELECT 或 WITH 查询，不允许多语句与写操作")] string sql,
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
            parameters: sql,
            rateLimited: true,
            action: innerCt => executor.ExecuteReadOnlyAsync(sql, principal, innerCt),
            ct);
    }
}
