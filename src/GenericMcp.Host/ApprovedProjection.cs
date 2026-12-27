using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core;
using GenericMcp.Tools;

namespace GenericMcp.Host;

internal static class ApprovedProjection
{
    internal static ReadCatalog Load(string file, string expected)
    {
        var bytes = File.ReadAllBytes(file);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != expected)
            throw new InvalidOperationException("Generic catalog digest mismatch.");

        var catalog = ReadCatalog.Parse(new UTF8Encoding(false, true).GetString(bytes));
        var assembly = typeof(ToolCatalog).Assembly;
        var compiled = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == "Projection")?.Value;
        if (compiled != (catalog.Tables.Count == 0 ? null : expected))
            throw new InvalidOperationException("The compiled projection and the approved catalog must match.");

        var contracts = assembly.GetTypes().Select(t => t.GetCustomAttribute<GeneratedTableContractAttribute>())
            .OfType<GeneratedTableContractAttribute>().ToArray();
        if (contracts.Length != catalog.Tables.Count || contracts.Any(c =>
            c.CatalogRelease != catalog.ReleaseId || !catalog.Tables.ContainsKey(c.TableName)))
            throw new InvalidOperationException("Unregistered or stale compiled table.");
        return catalog;
    }

    internal static void Verify(string file, string expected)
    {
        var catalog = Load(file, expected);
        var tools = new ToolCatalog(new FeatureOptions(), catalog, typeof(ToolCatalog).Assembly.GetTypes());
        var count = 3 + catalog.Tables.Values.Sum(resource => resource.Operations.Count);
        if (tools.Entries.Count() != count)
            throw new InvalidOperationException("Incomplete compiled read catalog.");
        Console.WriteLine($"Verified {catalog.ReleaseId}: {count} read tools, SHA256 {expected}");
    }
}
