using System.Text;

namespace GenericMcp.Generator;

/// <summary>把数据库标识符 / 类型映射为 C# 可编译的命名与类型。</summary>
internal static class Naming
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while"
    };

    /// <summary>把 <c>snake_case</c> / <c>kebab-case</c> 标识符转为 PascalCase。</summary>
    public static string ToPascal(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Table";
        }

        var parts = raw.Split(['_', '-', '.', ' '], StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder(raw.Length);

        foreach (var part in parts)
        {
            sb.Append(char.ToUpperInvariant(part[0]));
            if (part.Length > 1)
            {
                sb.Append(part[1..]);
            }
        }

        if (sb.Length == 0)
        {
            return "Table";
        }

        if (char.IsDigit(sb[0]))
        {
            sb.Insert(0, 'T');
        }

        return sb.ToString();
    }

    /// <summary>转 camelCase。</summary>
    public static string ToCamel(string raw)
    {
        var pascal = ToPascal(raw);
        return char.ToLowerInvariant(pascal[0]) + pascal[1..];
    }

    /// <summary>C# 关键字加 <c>@</c> 前缀。</summary>
    public static string Escape(string name) => Keywords.Contains(name) ? "@" + name : name;

    /// <summary>转义 XML 文档注释内容（并压平换行）。</summary>
    public static string EscapeXmlDoc(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : text.Replace("&", "&amp;")
                  .Replace("<", "&lt;")
                  .Replace(">", "&gt;")
                  .Replace("\r", " ")
                  .Replace("\n", " ");

    /// <summary>转义 C# 普通字符串字面量。</summary>
    public static string EscapeStringLiteral(string text) =>
        text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>压平并截断描述文本（用于 <c>[Description]</c>）。</summary>
    public static string FlattenDescription(string? text, int maxLength = 240)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (flat.Contains("  ", StringComparison.Ordinal))
        {
            flat = flat.Replace("  ", " ", StringComparison.Ordinal);
        }

        return flat.Length <= maxLength ? flat : flat[..maxLength] + "…";
    }

    /// <summary>PostgreSQL <c>information_schema.data_type</c> → C# 类型。</summary>
    public static (string Type, bool IsValueType) MapColumnType(string dataType) =>
        dataType.ToLowerInvariant() switch
        {
            "uuid" => ("Guid", true),
            "integer" or "int4" => ("int", true),
            "bigint" or "int8" => ("long", true),
            "smallint" or "int2" => ("short", true),
            "boolean" or "bool" => ("bool", true),
            "numeric" or "decimal" or "money" => ("decimal", true),
            "real" or "float4" => ("float", true),
            "double precision" or "float8" => ("double", true),
            "timestamp with time zone" or "timestamp without time zone" or "timestamp" => ("DateTime", true),
            "date" => ("DateOnly", true),
            "time without time zone" or "time with time zone" or "time" => ("TimeOnly", true),
            "text" or "character varying" or "character" or "citext" or "name"
                or "json" or "jsonb" or "bytea" or "inet" or "cidr" or "macaddr" => ("string", false),
            // 未识别类型按原始文本处理，保持可编译
            _ => ("string", false)
        };
}
