using System.Text.Json;

namespace GenericMcp.Core.Csv;

/// <summary>
/// 把 <c>run_sql</c> / RPC 返回的 JSON 数组转换为 CSV。
/// <para>
/// 列顺序以传入的列名列表为准，不依赖 JSON 对象的键序
/// （PostgreSQL 的 <c>jsonb</c> 会按键长度与字典序重排，直接依赖会得到错乱的表头）。
/// </para>
/// </summary>
public static class JsonToCsv
{
    /// <summary>
    /// 转换 JSON 数组为 CSV 文本。
    /// </summary>
    /// <param name="json">JSON 数组，形如 <c>[{"a":1},{"a":2}]</c>。</param>
    /// <param name="columns">列名与列顺序。</param>
    /// <param name="includeHeader">是否输出表头行。</param>
    /// <param name="neutralizeFormulas">是否中和公式注入。</param>
    /// <exception cref="InvalidOperationException">JSON 不是数组。</exception>
    public static string Convert(
        string json,
        IReadOnlyList<string> columns,
        bool includeHeader = true,
        bool neutralizeFormulas = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        ArgumentNullException.ThrowIfNull(columns);

        using var document = JsonDocument.Parse(json);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                $"期望 JSON 数组，实际为 {document.RootElement.ValueKind}。");
        }

        var rows = new List<IReadOnlyList<string?>>();

        foreach (var element in document.RootElement.EnumerateArray())
        {
            var cells = new string?[columns.Count];

            for (var i = 0; i < columns.Count; i++)
            {
                cells[i] = element.ValueKind == JsonValueKind.Object
                           && element.TryGetProperty(columns[i], out var value)
                    ? CsvWriter.Format(ToClrValue(value))
                    : null;
            }

            rows.Add(cells);
        }

        if (!includeHeader)
        {
            return CsvWriter.Write(columns, rows, includeHeader: false, neutralizeFormulas);
        }

        return CsvWriter.Write(columns, rows, includeHeader: true, neutralizeFormulas);
    }

    private static object? ToClrValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        // 数值保留原始文本，避免 int/long/decimal 精度在往返中丢失
        JsonValueKind.Number => value.GetRawText(),
        _ => value.GetRawText()
    };
}
