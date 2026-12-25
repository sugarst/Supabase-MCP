using GenericMcp.Core;

namespace GenericMcp.Generator;

/// <summary>单个列在生成代码中的映射结果。</summary>
internal sealed record ColumnPlan(
    string ColumnName,
    string PropertyName,
    string ParamName,
    string ClrType,
    bool IsValueType,
    bool IsNullable,
    bool IsPrimaryKey,
    string? Comment);

/// <summary>单个表的生成计划（列名去重、主键识别、命名冲突消解）。</summary>
internal sealed class TablePlan
{
    /// <summary>用于类型/方法名的 PascalCase 表名，如 <c>Products</c>。</summary>
    public required string PascalName { get; init; }

    public required string TableName { get; init; }

    public string? Comment { get; init; }

    /// <summary>白名单 <c>allow_write</c>：为 true 时生成需用户确认（MRTR）的写工具。</summary>
    public bool AllowWrite { get; init; }

    public required IReadOnlyList<ColumnPlan> Columns { get; init; }

    /// <summary>单一主键列；无主键或联合主键时为 null（不生成按主键查询工具）。</summary>
    public ColumnPlan? SinglePrimaryKey { get; init; }

    public string? CatalogRelease { get; init; }

    public static TablePlan From(TableInfo table, ReadCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (catalog != null)
            table = catalog.Tables[table.Name].Project(table);
        if (!ReadCatalog.Identifier(table.Name) || table.Columns.Count == 0 ||
            table.Columns.Any(c => !ReadCatalog.Identifier(c.Name)) ||
            table.Columns.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != table.Columns.Count)
            throw new InvalidOperationException("表和列必须使用唯一、可直接投影的 SQL 标识符。");

        var usedProperties = new HashSet<string>(StringComparer.Ordinal);
        var usedParams = new HashSet<string>(StringComparer.Ordinal)
        {
            "limit", "offset", "ct", "server", "context", "writer", "principal", "arguments", "row",
        };
        var columns = new List<ColumnPlan>(table.Columns.Count);

        foreach (var column in table.Columns)
        {
            var property = Unique(Naming.ToPascal(column.Name), usedProperties);
            var param = Naming.Escape(Unique(Naming.ToCamel(column.Name), usedParams));
            var (clrType, isValueType) = Naming.MapColumnType(column.DataType);

            columns.Add(new ColumnPlan(
                column.Name,
                property,
                param,
                clrType,
                isValueType,
                column.IsNullable,
                column.IsPrimaryKey,
                column.Comment));
        }

        var pks = columns.Where(c => c.IsPrimaryKey).ToList();

        return new TablePlan
        {
            PascalName = Naming.ToPascal(table.Name),
            TableName = table.Name,
            CatalogRelease = catalog?.ReleaseId,
            Comment = table.Comment,
            AllowWrite = table.AllowWrite,
            Columns = columns,
            SinglePrimaryKey = pks.Count == 1 ? pks[0] : null
        };
    }

    private static string Unique(string candidate, HashSet<string> used)
    {
        if (used.Add(candidate))
        {
            return candidate;
        }

        for (var i = 2; ; i++)
        {
            var next = candidate + i.ToString();
            if (used.Add(next))
            {
                return next;
            }
        }
    }
}
