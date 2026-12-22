using System.Globalization;
using System.Text;

namespace GenericMcp.Core.Csv;

/// <summary>
/// RFC 4180 CSV 序列化。
/// <para>
/// 字段含逗号 / 引号 / 换行时加双引号包裹，内部双引号转义为 <c>""</c>。
/// 行分隔统一使用 <c>\r\n</c>，与 Excel / pandas 默认行为一致。
/// </para>
/// </summary>
public static class CsvWriter
{
    private const string LineBreak = "\r\n";

    /// <summary>会触发 Excel / Sheets 公式执行的起始字符。</summary>
    private static readonly char[] FormulaTriggers = ['=', '+', '@'];

    /// <summary>
    /// 写出 CSV 文本。
    /// </summary>
    /// <param name="headers">表头字段名，顺序即列顺序。</param>
    /// <param name="rows">数据行，单元格为 null 时输出空字段。</param>
    /// <param name="includeHeader">是否输出表头行，默认输出。</param>
    /// <param name="neutralizeFormulas">
    /// 是否在潜在公式前加单引号。检查起始控制字符和跳过前导空白后的公式符号。
    /// 正常负数保留原值。默认开启。
    /// </param>
    public static string Write(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        bool includeHeader = true,
        bool neutralizeFormulas = true)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);

        var sb = new StringBuilder();

        if (includeHeader)
        {
            AppendRow(sb, headers, neutralizeFormulas: false);
        }

        foreach (var row in rows)
        {
            if (row.Count != headers.Count)
            {
                throw new ArgumentException(
                    $"数据行字段数 {row.Count} 与表头字段数 {headers.Count} 不一致。", nameof(rows));
            }

            AppendRow(sb, row, neutralizeFormulas);
        }

        return sb.ToString();
    }

    /// <summary>转义单个字段（不含行分隔符）。</summary>
    public static string Escape(string? value, bool neutralizeFormulas = true)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var text = neutralizeFormulas && IsFormulaRisk(value)
            ? "'" + value
            : value;

        var needsQuotes = text.Contains(',')
                          || text.Contains('"')
                          || text.Contains('\n')
                          || text.Contains('\r')
                          || text.StartsWith(' ')
                          || text.EndsWith(' ');

        if (!needsQuotes)
        {
            return text;
        }

        // RFC 4180：字段加双引号包裹，内部双引号转义为 ""
        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>把任意对象格式化为 CSV 单元格文本（不变文化，避免小数点/千分位随区域变化）。</summary>
    public static string? Format(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    private static bool IsFormulaRisk(string value)
    {
        if (value[0] is '\t' or '\r' or '\n')
        {
            return true;
        }

        var cell = value.AsSpan().TrimStart();
        if (cell.IsEmpty)
        {
            return false;
        }

        var first = cell[0];

        if (FormulaTriggers.Contains(first))
        {
            return true;
        }

        if (first != '-')
        {
            return false;
        }

        return !decimal.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    private static void AppendRow(
        StringBuilder sb, IReadOnlyList<string?> cells, bool neutralizeFormulas)
    {
        for (var i = 0; i < cells.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(Escape(cells[i], neutralizeFormulas));
        }

        sb.Append(LineBreak);
    }
}
