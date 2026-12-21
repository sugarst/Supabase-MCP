using System.ComponentModel;
using System.Text.Json;
using GenericMcp.Core;
using ModelContextProtocol.Server;

namespace GenericMcp.Tools;

/// <summary>
/// Schema 发现组：让 Agent 先"看懂库"。
/// <para>工具描述与注释均来自数据库 <c>COMMENT ON TABLE/COLUMN</c>，这是"通用也能好用"的关键。</para>
/// </summary>
[McpServerToolType]
public sealed class DiscoveryTools(ISchemaIntrospector introspector)
{
    [McpServerTool]
    [Description("列出当前允许暴露的数据库表及其注释。仅返回白名单（mcp_exposed_tables）内的表。")]
    public async Task<string> ListTables(CancellationToken ct = default)
    {
        var tables = await introspector.ListTablesAsync(ct);

        var result = tables.Select(t => new
        {
            t.Schema,
            t.Name,
            t.Comment,
            ColumnCount = t.Columns.Count
        });

        return JsonSerializer.Serialize(result);
    }

    [McpServerTool]
    [Description("查看指定表的字段、类型、注释与主键。表不在白名单内时返回 null。")]
    public async Task<string> DescribeTable(
        [Description("表名，不含 schema 前缀")] string tableName,
        CancellationToken ct = default)
    {
        var table = await introspector.DescribeTableAsync(tableName, ct);
        return JsonSerializer.Serialize(table);
    }

    [McpServerTool]
    [Description("列出白名单内允许暴露的视图。")]
    public async Task<string> ListViews(CancellationToken ct = default)
    {
        var views = await introspector.ListViewsAsync(ct);
        return JsonSerializer.Serialize(views);
    }
}
