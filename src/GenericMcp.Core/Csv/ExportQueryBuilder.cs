using System.Text;
using System.Text.RegularExpressions;

namespace GenericMcp.Core.Csv;

/// <summary>
/// 为导出工具拼装安全的单表查询。
/// <para>
/// 与 <c>run_sql</c> 不同，导出工具不接受自由 SQL：<c>where</c> / <c>orderBy</c> 片段
/// 必须通过严格的词法白名单——只允许本表列名、字面量、比较运算符与少量逻辑关键字，
/// 因此无法写出子查询、函数调用或跨表引用，白名单（<c>mcp_exposed_tables</c>）不会被绕过。
/// </para>
/// </summary>
public static partial class ExportQueryBuilder
{
    /// <summary>where / orderBy 中允许出现的非列名关键字。</summary>
    private static readonly HashSet<string> AllowedKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR", "NOT", "IS", "NULL", "LIKE", "ILIKE", "IN", "BETWEEN", "TRUE", "FALSE", "ASC", "DESC"
    };

    [GeneratedRegex(
        """
        (?<ws>\s+)
        |(?<num>-?\d+(?:\.\d+)?)
        |(?<str>'(?:[^']|'')*')
        |(?<ident>[A-Za-z_][A-Za-z0-9_]*)
        |(?<op><=|>=|<>|!=|=|<|>)
        |(?<punct>[(),])
        """,
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    /// <summary>
    /// 生成导出用的 SELECT 语句。
    /// </summary>
    /// <param name="table">表元数据，列顺序即 CSV 列顺序。</param>
    /// <param name="columns">要导出的列；null 或空表示全部列。</param>
    /// <param name="where">可选过滤条件片段（不含 <c>where</c> 关键字）。</param>
    /// <param name="orderBy">可选排序片段，形式为 <c>列名 [asc|desc]</c>，逗号分隔。</param>
    /// <param name="limit">行数上限。</param>
    /// <exception cref="ArgumentException">列不存在或片段非法。</exception>
    public static string Build(
        TableInfo table,
        IReadOnlyList<string>? columns,
        string? where,
        string? orderBy,
        int limit)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (limit is <= 0 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "limit 必须在 1–10000 之间。");
        }

        var selected = ResolveColumns(table, columns);

        // where / orderBy 允许引用本表任意列（不必在导出列里），但不能引用白名单表以外的东西
        var allColumns = table.Columns.Select(c => c.Name).ToArray();

        var sb = new StringBuilder("select ");
        sb.Append(string.Join(", ", selected.Select(QuoteIdentifier)));
        sb.Append(" from ").Append(QuoteIdentifier(table.Schema)).Append('.').Append(QuoteIdentifier(table.Name));

        if (!string.IsNullOrWhiteSpace(where))
        {
            ValidateFragment(where, allColumns, nameof(where));
            sb.Append(" where (").Append(where.Trim()).Append(')');
        }

        if (!string.IsNullOrWhiteSpace(orderBy))
        {
            sb.Append(" order by ").Append(BuildOrderBy(orderBy, allColumns));
        }

        sb.Append(" limit ").Append(limit);

        return sb.ToString();
    }

    /// <summary>解析并校验导出列，返回按表元数据顺序排列的实际列名。</summary>
    public static IReadOnlyList<string> ResolveColumns(TableInfo table, IReadOnlyList<string>? columns)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (columns is null || columns.Count == 0)
        {
            return table.Columns.Select(c => c.Name).ToArray();
        }

        var byName = table.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var picked = new List<string>(columns.Count);

        foreach (var raw in columns)
        {
            var name = raw.Trim();
            if (!byName.TryGetValue(name, out var column))
            {
                throw new ArgumentException(
                    $"表 {table.Name} 不存在列 {name}，可用列：{string.Join(", ", byName.Keys)}。",
                    nameof(columns));
            }

            if (!picked.Contains(column.Name, StringComparer.Ordinal))
            {
                picked.Add(column.Name);
            }
        }

        return picked;
    }

    private static string BuildOrderBy(string orderBy, IReadOnlyList<string> columns)
    {
        var parts = orderBy.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new ArgumentException("orderBy 不能为空。", nameof(orderBy));
        }

        var result = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var tokens = part.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length is < 1 or > 2)
            {
                throw new ArgumentException($"orderBy 片段非法：{part}。", nameof(orderBy));
            }

            var column = ResolveColumnName(tokens[0], columns)
                         ?? throw new ArgumentException($"orderBy 引用了不存在的列：{tokens[0]}。", nameof(orderBy));

            var direction = "asc";
            if (tokens.Length == 2)
            {
                if (!AllowedKeywords.Contains(tokens[1]) || tokens[1].ToUpperInvariant() is not ("ASC" or "DESC"))
                {
                    throw new ArgumentException($"orderBy 仅支持 asc / desc，收到：{tokens[1]}。", nameof(orderBy));
                }

                direction = tokens[1].ToLowerInvariant();
            }

            result.Add($"{QuoteIdentifier(column)} {direction}");
        }

        return string.Join(", ", result);
    }

    private static void ValidateFragment(string fragment, IReadOnlyList<string> columns, string paramName)
    {
        var position = 0;
        var depth = 0;

        foreach (Match match in TokenPattern().Matches(fragment))
        {
            if (match.Index != position)
            {
                throw new ArgumentException(
                    $"片段含不允许的字符：{fragment[position..match.Index]}。", paramName);
            }

            position = match.Index + match.Length;

            if (match.Groups["punct"].Success)
            {
                var c = match.Value[0];
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                    if (depth < 0)
                    {
                        throw new ArgumentException("片段括号不匹配。", paramName);
                    }
                }

                continue;
            }

            if (!match.Groups["ident"].Success)
            {
                continue;
            }

            var token = match.Value;

            // 关键字或本表列名才放行；其余标识符（函数名、其它表名、SELECT/FROM/UNION 等）一律拒绝
            if (AllowedKeywords.Contains(token) || ResolveColumnName(token, columns) is not null)
            {
                continue;
            }

            throw new ArgumentException($"片段含不允许的标识符：{token}。", paramName);
        }

        if (position != fragment.Length)
        {
            throw new ArgumentException($"片段含不允许的字符：{fragment[position..]}。", paramName);
        }

        if (depth != 0)
        {
            throw new ArgumentException("片段括号不匹配。", paramName);
        }
    }

    private static string? ResolveColumnName(string token, IReadOnlyList<string> columns) =>
        columns.FirstOrDefault(c => string.Equals(c, token, StringComparison.OrdinalIgnoreCase));

    private static string QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
