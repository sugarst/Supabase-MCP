namespace GenericMcp.Core;

/// <summary>字段信息。</summary>
public sealed record ColumnInfo(
    string Name,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey,
    string? Comment);

/// <summary>表信息。注释取自 <c>COMMENT ON TABLE/COLUMN</c>，即工具 docstring 的来源。</summary>
public sealed record TableInfo(
    string Schema,
    string Name,
    string? Comment,
    IReadOnlyList<ColumnInfo> Columns,
    bool AllowWrite = false);

/// <summary>
/// Schema 发现能力：读 <c>information_schema</c> + <c>pg_description</c>，
/// 并按 <c>mcp_exposed_tables</c> 白名单过滤，让 Agent 先"看懂库"。
/// </summary>
public interface ISchemaIntrospector
{
    /// <summary>列出白名单内允许暴露的表。</summary>
    Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default);

    /// <summary>查看指定表的字段、类型、注释与主键；表不在白名单内时返回 null。</summary>
    Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default);

    async Task<bool> IsTableExposedAsync(string tableName, CancellationToken ct = default) =>
        await DescribeTableAsync(tableName, ct) is not null;

    async Task<IReadOnlyList<string>> ListExposedTableNamesAsync(CancellationToken ct = default) =>
        (await ListTablesAsync(ct)).Select(table => table.Name).ToArray();

    async Task<IReadOnlyDictionary<string, bool>> ListTableAccessAsync(CancellationToken ct = default) =>
        (await ListTablesAsync(ct)).ToDictionary(table => table.Name, table => table.AllowWrite);

    /// <summary>列出白名单内允许暴露的视图。</summary>
    Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default);
}
