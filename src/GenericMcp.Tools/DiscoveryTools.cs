using System.ComponentModel;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using ModelContextProtocol.Server;

namespace GenericMcp.Tools;

/// <summary>
/// Schema 发现组：让 Agent 先"看懂库"。
/// <para>工具描述与注释均来自数据库 <c>COMMENT ON TABLE/COLUMN</c>，这是"通用也能好用"的关键。</para>
/// </summary>
[McpServerToolType]
public sealed class DiscoveryTools(
    ISchemaIntrospector introspector,
    ICurrentPrincipalAccessor principalAccessor,
    ToolGuard guard)
{
    [McpServerTool]
    [Description("列出当前允许暴露的数据库表及其注释。仅返回白名单（mcp_exposed_tables）内的表。")]
    public async Task<string> ListTables(CancellationToken ct = default)
    {
        var principal = await principalAccessor.GetRequiredAsync(ct);

        return await guard.RunAsync(
            toolName: "list_tables",
            principal,
            parameters: null,
            rateLimited: true,
            action: async innerCt =>
            {
                var tables = await introspector.ListTablesAsync(innerCt);

                var result = tables.Select(t => new
                {
                    t.Schema,
                    t.Name,
                    t.Comment,
                    ColumnCount = t.Columns.Count
                });

                return JsonSerializer.Serialize(result);
            },
            ct);
    }

    [McpServerTool]
    [Description("查看指定表的字段、类型、注释与主键。表不在白名单内时返回 null。")]
    public async Task<string> DescribeTable(
        [Description("表名，不含 schema 前缀")] string tableName,
        CancellationToken ct = default)
    {
        var principal = await principalAccessor.GetRequiredAsync(ct);

        return await guard.RunAsync(
            toolName: "describe_table",
            principal,
            parameters: tableName,
            rateLimited: true,
            action: async innerCt =>
            {
                var table = await introspector.DescribeTableAsync(tableName, innerCt);
                return JsonSerializer.Serialize(table);
            },
            ct);
    }

    [McpServerTool]
    [Description("列出白名单内允许暴露的视图。")]
    public async Task<string> ListViews(CancellationToken ct = default)
    {
        var principal = await principalAccessor.GetRequiredAsync(ct);

        return await guard.RunAsync(
            toolName: "list_views",
            principal,
            parameters: null,
            rateLimited: true,
            action: async innerCt =>
            {
                var views = await introspector.ListViewsAsync(innerCt);
                return JsonSerializer.Serialize(views);
            },
            ct);
    }
}
