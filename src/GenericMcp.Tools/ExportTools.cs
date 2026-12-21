using System.ComponentModel;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Csv;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace GenericMcp.Tools;

/// <summary>
/// 导出组：把白名单内的表导出为 CSV 文本，完成"问库 → 出数 → 导出"闭环的最后一步。
/// <para>
/// 复用 <see cref="ISqlExecutor"/>，因此 RLS、只读守卫、statement_timeout 与限流全部照常生效；
/// 表名必须命中 <c>mcp_exposed_tables</c> 白名单，<c>where</c> / <c>orderBy</c> 走词法白名单，
/// 不接受自由 SQL，无法绕过白名单访问其它表。
/// </para>
/// </summary>
[McpServerToolType]
public sealed class ExportTools(
    ISchemaIntrospector introspector,
    ISqlExecutor executor,
    ICurrentPrincipalAccessor principalAccessor,
    ToolGuard guard,
    IOptions<FeatureOptions> features,
    IOptions<DatabaseOptions> database)
{
    [McpServerTool]
    [Description("把白名单内的表导出为 CSV 文本。" +
                 "列顺序以表元数据为准；where / orderBy 只接受本表列名、字面量与比较运算符，" +
                 "不支持子查询、函数与跨表引用。受 RLS、行数上限与调用频率限制。")]
    public async Task<string> ExportTableCsv(
        [Description("表名，不含 schema 前缀，必须在白名单内")] string tableName,
        [Description("要导出的列，逗号分隔；留空导出全部列")] string? columns = null,
        [Description("过滤条件片段，不含 where 关键字，例如 status = 'paid' and amount > 100")] string? where = null,
        [Description("排序片段，形式为 列名 [asc|desc]，逗号分隔")] string? orderBy = null,
        [Description("最大导出行数，默认取 Database:MaxRows")] int? limit = null,
        [Description("是否输出表头行，默认 true")] bool includeHeader = true,
        CancellationToken ct = default)
    {
        if (!features.Value.ExportCsv)
        {
            throw new InvalidOperationException("CSV 导出功能组已关闭（Features:ExportCsv=false）。");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        var maxRows = database.Value.MaxRows;
        var effectiveLimit = limit ?? maxRows;
        if (effectiveLimit <= 0 || effectiveLimit > maxRows)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit), $"limit 必须在 1–{maxRows} 之间。");
        }

        var principal = await principalAccessor.GetRequiredAsync(ct);

        var parameterSummary = string.Join(
            " | ",
            new[]
            {
                $"table={tableName}",
                columns is null ? null : $"columns={columns}",
                where is null ? null : $"where={where}",
                orderBy is null ? null : $"orderBy={orderBy}",
                $"limit={effectiveLimit}"
            }.Where(p => p is not null));

        return await guard.RunAsync(
            toolName: "export_table_csv",
            principal,
            parameters: parameterSummary,
            rateLimited: true,
            action: async innerCt =>
            {
                var table = await introspector.DescribeTableAsync(tableName, innerCt)
                            ?? throw new InvalidOperationException(
                                $"表 {tableName} 不在暴露白名单内（public.mcp_exposed_tables），" +
                                "请先执行 docs/SOP-新增暴露表.md 中的步骤。");

                var columnList = string.IsNullOrWhiteSpace(columns)
                    ? null
                    : columns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                var selected = ExportQueryBuilder.ResolveColumns(table, columnList);
                var sql = ExportQueryBuilder.Build(table, columnList, where, orderBy, effectiveLimit);

                var json = await executor.ExecuteReadOnlyAsync(sql, principal, innerCt);

                return JsonToCsv.Convert(json, selected, includeHeader);
            },
            ct);
    }
}
