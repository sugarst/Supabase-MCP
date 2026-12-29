using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core;

namespace GenericMcp.Host;

internal static class ApprovedProjection
{
    internal static ReadCatalog Load(string file, string expected)
    {
        var bytes = File.ReadAllBytes(file);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != expected)
            throw new InvalidOperationException("Generic catalog digest mismatch.");
        var catalog = ReadCatalog.Parse(new UTF8Encoding(false, true).GetString(bytes));
        _ = new ReadSnapshot(catalog);
        return catalog;
    }

    internal static void Verify(string file, string expected)
    {
        var catalog = Load(file, expected);
        var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var tools = new ToolCatalog(new FeatureOptions(), catalog);
        if (Path.GetFileName(file) == "generic.json" && File.Exists(Path.Combine(directory, "delegation.json")))
        {
            var pair = new CatalogFiles<ToolCatalog>(directory,
                (policy, data) => RuntimeCatalogRegistration.Compile(policy, data, new())).Prepare();
            if (pair.Projection != expected) throw new InvalidDataException("Catalog changed during verification.");
            tools = pair.Value;
        }
        Console.WriteLine($"Verified {catalog.ReleaseId}: {tools.Entries.Count()} read tools, SHA256 {expected}");
    }
}
