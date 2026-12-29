using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GenericMcp.Core;

/// <summary>Approved public read resources shared by the generator and the Generic host.</summary>
public sealed record ReadCatalog(string ReleaseId, Dictionary<string, ReadResource> Tables,
    Dictionary<string, string[]> Views)
{
    public static ReadCatalog Parse(string json)
    {
        var catalog = JsonSerializer.Deserialize<ReadCatalog>(json, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true
        }) ?? throw new JsonException("Missing read catalog.");
        if (!Regex.IsMatch(catalog.ReleaseId, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,95}\z"))
            throw new JsonException("Invalid catalog release.");
        foreach (var (name, table) in catalog.Tables)
        {
            if (!Identifier(name) || name == "mcp_exposed_tables" || catalog.Views.ContainsKey(name) ||
                table is null || table.Columns.Length == 0 || !table.Columns.All(Identifier) ||
                table.Columns.Distinct(StringComparer.Ordinal).Count() != table.Columns.Length)
                throw new JsonException($"Invalid table or columns: {name}");
            CheckScopes(table.MetadataScopes);
            foreach (var (op, scopes) in table.Operations)
            {
                if (op is not ("row.get" or "row.list" or "row.count" or "row.export"))
                    throw new JsonException($"Unknown read operation: {op}");
                CheckScopes(scopes);
            }
        }
        foreach (var (name, scopes) in catalog.Views)
        {
            if (!Identifier(name) || name == "mcp_exposed_tables") throw new JsonException("Invalid view.");
            CheckScopes(scopes);
        }
        return catalog;
    }

    private static void CheckScopes(string[]? scopes)
    {
        if (scopes is not { Length: > 0 } || scopes.Any(s => s is null || !Regex.IsMatch(s, @"\A[a-zA-Z0-9._:-]{1,128}\z")) ||
            scopes.Distinct(StringComparer.Ordinal).Count() != scopes.Length)
            throw new JsonException("Invalid or duplicate scope.");
    }

    // A projection is a list of literal identifiers, never a PostgREST expression.
    public static bool Identifier(string? name) =>
        name is not null && Regex.IsMatch(name, @"\A[a-zA-Z_][a-zA-Z0-9_]{0,62}\z");
}


public sealed record ReadResource(string[] Columns, string[] MetadataScopes, Dictionary<string, string[]> Operations,
    ReadShape? Shape = null)
{
    public TableInfo Project(TableInfo source)
    {
        var available = source.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        if (source.Schema != "public" || Columns.Any(c => !available.ContainsKey(c)))
            throw new InvalidOperationException($"Missing approved columns for {source.Name}.");
        var columns = Columns.Select(c => available[c]).ToArray();
        var keys = source.Columns.Where(c => c.IsPrimaryKey).ToArray();
        if (keys.Any(k => !Columns.Contains(k.Name, StringComparer.Ordinal)) ||
            (Operations.ContainsKey("row.get") && keys.Length != 1))
            throw new InvalidOperationException($"Incomplete or unsupported primary key for {source.Name}.");
        return source with { Columns = columns, AllowWrite = false };
    }
}
