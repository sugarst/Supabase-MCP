using System.ComponentModel;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using ModelContextProtocol.Server;

namespace GenericMcp.Tools;

// Tool-level capabilities only. Row visibility and mutation are still checked at call time.
public sealed record TablePermissions(bool TableAllowWrite, bool CanRead, bool CanInsert, bool CanUpdate, bool CanDelete);

public interface ITablePermissions
{
    Task<TablePermissions> ResolveAsync(TableInfo table, AuthenticatedPrincipal principal, CancellationToken ct);
}

/// <summary>
/// Schema 发现组：让 Agent 先"看懂库"。
/// <para>工具描述与注释均来自数据库 <c>COMMENT ON TABLE/COLUMN</c>，这是"通用也能好用"的关键。</para>
/// </summary>
[McpServerToolType]
public sealed class DiscoveryTools(
    ISchemaIntrospector introspector,
    ICurrentPrincipalAccessor principalAccessor,
    ToolGuard guard,
    ITablePermissions permissions)
{
    [McpServerTool(ReadOnly = true)]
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

    [McpServerTool(ReadOnly = true)]
    [Description("查看字段、类型、注释、主键和当前身份的工具权限。TableAllowWrite 仅表示表配置，CanRead/CanInsert/CanUpdate/CanDelete 表示可用工具，行级访问仍受 RLS 和写入确认约束。未暴露的表返回 null。")]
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
                if (table is null) return "null";
                return JsonSerializer.Serialize(new
                {
                    table.Schema, table.Name, table.Comment, table.Columns,
                    Permissions = await permissions.ResolveAsync(table, principal, innerCt)
                });
            },
            ct);
    }

    [McpServerTool(ReadOnly = true)]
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
