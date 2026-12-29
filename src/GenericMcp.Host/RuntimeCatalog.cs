using System.Text.Json;
using System.Text.RegularExpressions;
using GenericMcp.Core;

namespace GenericMcp.Host;

internal sealed record RuntimeCatalog(ToolCatalog Tools, CatalogGate Gate, IReadOnlyDictionary<string,string> AuditVerifiers);

internal static class RuntimeCatalogRegistration
{
    internal static ToolCatalog Compile(string policy, string projection, FeatureOptions features)
    {
        var profile = ReadCatalog.Parse(projection);
        using var json = JsonDocument.Parse(policy, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = json.RootElement;
        var bindings = new Dictionary<string, (string Target, string Resource)>(StringComparer.Ordinal);
        var catalog = new ToolCatalog(features, profile, bindings);
        foreach (var rule in root.GetProperty("rules").EnumerateArray())
        {
            var target = rule.GetProperty("target").GetString()!;
            var source = rule.GetProperty("tool").GetString()!;
            var table = target == "describe_table" ? rule.GetProperty("table").GetString()! :
                catalog.Find(target) is { Operation: "row.get", Table: { } name } ? name : "";
            if (!profile.Tables.TryGetValue(table, out var resource) || resource.Shape?.Nested.ContainsKey(source) != true)
                throw new InvalidDataException("Missing business projection.");
            bindings.Add(source, (target, "public." + table));
        }
        var direct = root.GetProperty("direct").EnumerateArray()
            .ToDictionary(p => p.GetProperty("tool").GetString()!, StringComparer.Ordinal);
        if (direct.Count != catalog.Entries.Count()) throw new InvalidDataException("Incomplete tool set.");
        foreach (var entry in catalog.Entries)
        {
            var descriptor = direct["generic__" + entry.Name];
            if (descriptor.GetProperty("resource").GetString() != (entry.Table == null ? "public" : "public." + entry.Table) ||
                descriptor.GetProperty("operation").GetString() != (entry.Table == null ? "metadata" : entry.Operation))
                throw new InvalidDataException("Mismatched tool binding.");
        }
        return catalog;
    }

    internal static void UseRuntimeCatalog(this WebApplication app, FeatureOptions features, string connection)
    {
        var config = app.Configuration;
        var environment = config["Catalog:Environment"];
        if (!config.GetValue<bool>("Catalog:DelegatedOnly") || config["Catalog:ComparisonOnly"] != null ||
            !Regex.IsMatch(environment ?? "", @"\A[a-z][a-z0-9-]{0,47}\z") ||
            !string.IsNullOrEmpty(config["Mcp:PathBase"]) || config["Catalog:File"] is not { Length: > 0 } file)
            throw new InvalidOperationException("Incomplete governed catalog configuration.");

        var files = new CatalogFiles<ToolCatalog>(Path.GetDirectoryName(Path.GetFullPath(file))!,
            (policy, projection) => Compile(policy, projection, features),
            verifiers: tools => CatalogVerifiers.Load("/proofs", tools.BusinessBindings!.Keys));
        CatalogGate Gate(CatalogVersion<ToolCatalog> v) => new(connection, environment!, v.Policy, v.Projection);
        app.Use(async (ctx, next) =>
        {
            if (ctx.Connection.LocalPort == 8082 || ctx.Request.Path.Value is "/healthz" or "/mcp" or "/internal/capabilities")
            {
                try
                {
                    var version = await files.ResolveAsync((v, ct) => Gate(v).IsActiveAsync(ct), ctx.RequestAborted);
                    ctx.Items[typeof(RuntimeCatalog)] = new RuntimeCatalog(version.Value, Gate(version), version.Verifiers!);
                    if (ctx.Request.Path == "/healthz") files.Report(ctx.Response.Headers, version);
                }
                catch (Exception) when (!ctx.RequestAborted.IsCancellationRequested)
                {
                    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
            }
            await next(ctx);
        });
    }
}
