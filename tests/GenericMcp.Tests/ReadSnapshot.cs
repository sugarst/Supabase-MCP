using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Tools;
using ModelContextProtocol.Protocol;

namespace GenericMcp.Tests;

// Offline trial only. Neither the production approval gate nor the compiled catalog is replaced.
internal sealed class ReadSnapshot : ITablePermissions
{
    internal sealed record Binding(string Table, string[] Filters, string[] Export,
        string? Source = null, string[]? Nested = null);

    // A registered source can only use its own frozen subset of the direct projection.
    internal sealed record Read(string Table, string Operation, ColumnInfo[] Columns, ColumnInfo[] Filters,
        string[] Scopes, Tool Description, string? Source, ColumnInfo[] Nested)
    {
        public bool Allows(AuthenticatedPrincipal user) => Scopes.All(user.HasScope);
    }

    private readonly FrozenDictionary<string, TableInfo> tables;
    private readonly FrozenDictionary<string, string[]> metadata;
    internal FrozenDictionary<string, Read> Reads { get; }
    internal string Digest { get; }

    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // Structure and operation restrictions are independent approval inputs. A catalog hash alone
    // cannot attest the effective read permissions or the type of a newly introduced field.
    internal static string Evidence(string json, TableInfo[] schema, Binding[] bindings) =>
        Hash(JsonSerializer.Serialize(new
        {
            catalog = Hash(json),
            tables = ReadCatalog.Parse(json).Tables.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => p.Value.Project(schema.Single(t => t.Name == p.Key && t.Schema == "public"))),
            bindings = bindings.OrderBy(b => b.Table, StringComparer.Ordinal)
        }));

    internal ReadSnapshot(string json, TableInfo[] schema, Binding[] bindings, string approved)
    {
        // Detach from the caller's mutable buffers before verification.
        schema = schema.Select(t => t with { Columns = t.Columns.ToArray() }).ToArray();
        bindings = bindings.Select(b => b with
            { Filters = [.. b.Filters], Export = [.. b.Export], Nested = b.Nested?.ToArray() }).ToArray();
        Digest = Evidence(json, schema, bindings);
        Check(Digest == approved);
        var catalog = ReadCatalog.Parse(json);
        Check(catalog.Views.Count == 0 && bindings.Length == catalog.Tables.Count &&
              bindings.DistinctBy(b => b.Table).Count() == bindings.Length);
        var visible = new Dictionary<string, TableInfo>(StringComparer.Ordinal);
        var reads = new Dictionary<string, Read>(StringComparer.Ordinal);
        foreach (var (name, rule) in catalog.Tables)
        {
            Check(Identifier(name) && rule.Columns.Length <= 128 && rule.Columns.All(Identifier));
            Check(rule.MetadataScopes.Contains("generic.read") && rule.Operations.Count > 0);
            var source = schema.Single(t => t.Name == name && t.Schema == "public");
            Check(!source.AllowWrite);
            var table = rule.Project(source);
            var columns = table.Columns.ToArray();
            Check(columns.Single(c => c.IsPrimaryKey) is { Name: "id", DataType: "uuid", IsNullable: false });
            Check(columns.All(c => c.DataType is "integer" or "uuid" or "text"));
            visible.Add(name, table);
            var policy = bindings.Single(b => b.Table == name);
            var filters = Select(columns, policy.Filters);
            var export = Select(columns, policy.Export);
            var nested = Select(columns, policy.Nested ?? []);
            Check(filters.All(c => c.Name is not ("limit" or "offset" or "select" or "order")));
            Check((policy.Source == null && nested.Length == 0) ||
                  (policy.Source is { Length: > 0 } && nested.Any(c => c.Name == "id") && rule.Operations.ContainsKey("row.get")));
            Check((filters.Length == 0 || rule.Operations.ContainsKey("row.list")) &&
                  (export.Length > 0) == rule.Operations.ContainsKey("row.export"));
            foreach (var (op, scopes) in rule.Operations)
            {
                Check(rule.MetadataScopes.All(scopes.Contains));
                if (op == "row.export") Check(scopes.Except(rule.MetadataScopes).Any());
                var key = op[4..] + "_" + name + (op == "row.export" ? "_csv" : "");
                Check(key.Length <= 64 && key is not ("list_views" or "list_tables"));
                var args = op == "row.list" ? filters : [];
                var description = Describe(key, op, args);
                reads.Add(key, new(name, op, op == "row.export" ? export : columns, args, scopes,
                    description, op == "row.get" ? policy.Source : null, op == "row.get" ? nested : []));
            }
        }
        Check(reads.Count + 3 <= 128);
        tables = visible.ToFrozenDictionary(StringComparer.Ordinal);
        metadata = catalog.Tables.ToFrozenDictionary(t => t.Key, t => t.Value.MetadataScopes, StringComparer.Ordinal);
        Reads = reads.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static bool Identifier(string name) => Regex.IsMatch(name, @"\A[a-z][a-z0-9_]{0,62}\z");

    private static ColumnInfo[] Select(ColumnInfo[] columns, string[] names)
    {
        Check(names.Distinct(StringComparer.Ordinal).Count() == names.Length);
        Check(names.All(n => columns.Any(c => c.Name == n)));
        return names.Select(n => columns.Single(c => c.Name == n)).ToArray();
    }

    private static Tool Describe(string name, string op, ColumnInfo[] filters)
    {
        var properties = new Dictionary<string, object>();
        if (op == "row.get") properties.Add("id", new { type = "string", format = "uuid" });
        if (op is "row.list" or "row.export")
            properties.Add("limit", new { type = "integer", minimum = 1, maximum = 1000 });
        if (op == "row.list") properties.Add("offset", new { type = "integer", minimum = 0 });
        foreach (var col in filters)
            properties.Add(col.Name, col.DataType switch
            {
                "integer" => new { type = "integer" },
                "uuid" => new { type = "string", format = "uuid" },
                _ => new { type = "string" }
            });
        return new Tool
        {
            Name = name, Annotations = new() { ReadOnlyHint = true },
            InputSchema = JsonSerializer.SerializeToElement(new
            {
                type = "object", properties, additionalProperties = false,
                required = op == "row.get" ? new[] { "id" } : []
            })
        };
    }

    public TableInfo? VisibleTable(TableInfo? live, AuthenticatedPrincipal principal) =>
        live != null && Matches(live) && metadata[live.Name].All(principal.HasScope) ? tables[live.Name] : null;

    public bool VisibleView(string name, AuthenticatedPrincipal principal) => false;

    public Task<TablePermissions> ResolveAsync(TableInfo table, AuthenticatedPrincipal principal, CancellationToken ct) =>
        Task.FromResult(new TablePermissions(false, Reads.Values.Any(r => r.Table == table.Name && r.Allows(principal)),
            false, false, false));

    internal bool Matches(TableInfo live) => live.Schema == "public" && !live.AllowWrite &&
        tables.TryGetValue(live.Name, out var expected) &&
        expected.Columns.All(live.Columns.Contains) && live.Columns.Count(c => c.IsPrimaryKey) == 1;

    internal static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid read projection or stale approval.");
    }
}
