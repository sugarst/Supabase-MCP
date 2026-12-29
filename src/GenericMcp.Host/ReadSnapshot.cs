using System.Collections.Frozen;
using System.Text.RegularExpressions;
using GenericMcp.Core;
using ModelContextProtocol.Protocol;

namespace GenericMcp.Host;

// Descriptors and executable projections come from the same approved catalog. Never infer
// a table name from the incoming MCP name, nor business columns from the direct projection.
internal sealed class ReadSnapshot
{
    internal sealed record Read(string Table, string Operation, ColumnInfo[] Columns, ColumnInfo[] Filters,
        Tool Description, FrozenDictionary<string, ColumnInfo[]> Nested);

    private readonly FrozenDictionary<string, ColumnInfo[]> tables;
    internal FrozenDictionary<string, Read> Reads { get; }

    internal ReadSnapshot(ReadCatalog catalog)
    {
        Check(catalog.Views.Count == 0);
        var visible = new Dictionary<string, ColumnInfo[]>(StringComparer.Ordinal);
        var reads = new Dictionary<string, Read>(StringComparer.Ordinal);
        foreach (var (name, rule) in catalog.Tables)
        {
            Check(Identifier(name) && rule.Columns.Length <= 128 && rule.Columns.All(Identifier));
            Check(rule.Operations.Count > 0);
            var policy = rule.Shape ?? throw new InvalidDataException("Missing approved column types.");
            policy.Validate(rule.Columns, rule.Operations.Keys);
            var columns = rule.Columns.Select(n =>
            {
                string type = policy.Types[n];
                return new ColumnInfo(n, type.EndsWith('?') ? type[..^1] : type, type.EndsWith('?'), n == "id", null);
            }).ToArray();
            visible.Add(name, columns);
            var filters = Select(columns, policy.Filters);
            var export = Select(columns, policy.Export);
            var nested = policy.Nested.ToFrozenDictionary(p => p.Key, p => Select(columns, p.Value), StringComparer.Ordinal);
            foreach (var op in rule.Operations.Keys)
            {
                var key = op[4..] + "_" + name + (op == "row.export" ? "_csv" : "");
                Check(key.Length <= 64 && key is not ("list_views" or "list_tables"));
                var args = op == "row.list" ? filters : [];
                var description = new Tool
                {
                    Name = key, Annotations = new() { ReadOnlyHint = true }, InputSchema = policy.Arguments(op)
                };
                reads.Add(key, new(name, op, op == "row.export" ? export : columns, args, description,
                    op == "row.get" ? nested : FrozenDictionary<string, ColumnInfo[]>.Empty));
            }
        }
        Check(reads.Count + 3 <= 128);
        tables = visible.ToFrozenDictionary(StringComparer.Ordinal);
        Reads = reads.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static bool Identifier(string name) => Regex.IsMatch(name, @"\A[a-z][a-z0-9_]{0,62}\z");

    private static ColumnInfo[] Select(ColumnInfo[] columns, string[] names)
    {
        Check(names.Distinct(StringComparer.Ordinal).Count() == names.Length);
        Check(names.All(n => columns.Any(c => c.Name == n)));
        return names.Select(n => columns.Single(c => c.Name == n)).ToArray();
    }

    internal bool Matches(TableInfo live) => live.Schema == "public" && !live.AllowWrite &&
        tables.TryGetValue(live.Name, out var expected) && live.Columns.Count(c => c.IsPrimaryKey) == 1 &&
        expected.All(e => live.Columns.Any(c => c.Name == e.Name && c.DataType == e.DataType &&
            c.IsNullable == e.IsNullable && c.IsPrimaryKey == e.IsPrimaryKey));

    internal static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid read projection or data contract.");
    }
}
