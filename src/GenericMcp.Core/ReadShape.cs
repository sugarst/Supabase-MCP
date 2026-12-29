using System.Text.Json;
using System.Text.RegularExpressions;

namespace GenericMcp.Core;

// Shared by the candidate compiler and the serving host. No reflection or per-table binaries.
public sealed record ReadShape(Dictionary<string, string> Types, string[] Filters, string[] Export,
    Dictionary<string, string[]> Nested)
{
    public void Validate(string[] columns, IEnumerable<string> operations)
    {
        static void Require(bool allowed)
        {
            if (!allowed) throw new InvalidDataException("Invalid approved data shape.");
        }
        var ops = operations.ToHashSet(StringComparer.Ordinal);
        var allowed = columns.ToHashSet(StringComparer.Ordinal);
        Require(allowed.Count == columns.Length && allowed.Count is > 0 and <= 128 &&
            allowed.SetEquals(Types.Keys) && Types.GetValueOrDefault("id") == "uuid");
        foreach (var column in columns)
        {
            Require(Regex.IsMatch(column, @"\A[a-z][a-z0-9_]{0,62}\z"));
            var type = Types[column];
            Require((type.EndsWith('?') ? type[..^1] : type) is "integer" or "uuid" or "text" or "bigint" or
                "smallint" or "boolean" or "character varying" or "numeric" or "date" or
                "timestamp with time zone" or "timestamp without time zone");
        }
        bool Subset(string[] names) => names.All(allowed.Contains) && names.Distinct().Count() == names.Length;
        Require(Subset(Filters) && Subset(Export) && (ops.Contains("row.export") == (Export.Length > 0)) &&
            (Filters.Length == 0 || ops.Contains("row.list")) &&
            Filters.All(n => n is not ("limit" or "offset" or "select" or "order" or "and" or "or")));
        foreach (var (source, fields) in Nested)
            Require(Regex.IsMatch(source, @"\A[a-z][a-z0-9]{0,23}__[a-z][a-z0-9_]{0,63}\z") &&
                fields.Contains("id") && Subset(fields));
    }

    public JsonElement Arguments(string op)
    {
        var properties = new Dictionary<string, object>();
        if (op == "row.get") properties.Add("id", new { type = "string", format = "uuid" });
        if (op is "row.list" or "row.export")
            properties.Add("limit", new { type = "integer", minimum = 1, maximum = 1000 });
        if (op == "row.list")
        {
            properties.Add("offset", new { type = "integer", minimum = 0 });
            foreach (var name in Filters)
                properties.Add(name, Types[name].TrimEnd('?') switch
                {
                    "integer" or "bigint" or "smallint" => new { type = "integer" },
                    "numeric" => new { type = "number" },
                    "boolean" => new { type = "boolean" },
                    "uuid" => new { type = "string", format = "uuid" },
                    _ => new { type = "string" }
                });
        }
        return JsonSerializer.SerializeToElement(new
        {
            type = "object", properties, additionalProperties = false,
            required = op == "row.get" ? new[] { "id" } : []
        });
    }
}
