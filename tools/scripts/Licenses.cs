#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

// Run after all solution restores. Resolve inputs relative to this file, not the SDK cache.
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: dotnet run --file tools/scripts/Licenses.cs");
    return 2;
}

try
{
    var root = Repository();
    var rows = new HashSet<(string Ecosystem, string Name, string Version, string License)>();
    foreach (var scope in new[] { "src", "tests", "tools", "samples", "sdk" })
    {
        foreach (var project in Projects(Path.Combine(root, scope)))
        {
            var directory = Path.GetDirectoryName(project)!;
            var locked = Read(Path.Combine(directory, "packages.lock.json")).GetProperty("dependencies");
            var assets = Read(Path.Combine(directory, "obj", "project.assets.json"));
            var folders = assets.GetProperty("packageFolders").EnumerateObject().Select(pair => pair.Name).ToArray();
            foreach (var target in locked.EnumerateObject())
            foreach (var package in target.Value.EnumerateObject())
            {
                var name = package.Name;
                if (string.Equals(Required(package.Value, "type"), "project", StringComparison.OrdinalIgnoreCase)
                    || name == "GenericMcp.Core" || name.StartsWith("GenericMcp.Business.", StringComparison.Ordinal))
                    continue;

                var version = Required(package.Value, "resolved");
                rows.Add(("nuget", name, version, NuGetLicense(folders, name, version)));
            }
        }
    }

    foreach (var manifest in new[] { "site/package-lock.json", "tools/GenericMcp.Catalog/package-lock.json" })
    {
        foreach (var package in Read(Path.Combine(root, manifest)).GetProperty("packages").EnumerateObject())
        {
            if (package.Name == "") continue;
            var name = package.Name.Split("node_modules/")[^1];
            var license = package.Value.TryGetProperty("license", out var declaration)
                ? declaration.GetString() ?? "" : "UNKNOWN";
            rows.Add(("npm", name, Required(package.Value, "version"), license));
        }
    }

    // Validate all inputs before emitting the first byte. Match csv.writer with lineterminator='\n'.
    using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n" };
    output.WriteLine("ecosystem,name,version,declared_license");
    foreach (var row in rows.OrderBy(r => r.Ecosystem, StringComparer.Ordinal)
        .ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Version, StringComparer.Ordinal)
        .ThenBy(r => r.License, StringComparer.Ordinal))
        output.WriteLine($"{row.Ecosystem},{Csv(row.Name)},{Csv(row.Version)},{Csv(row.License)}");
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
    or System.Xml.XmlException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
{
    Console.Error.WriteLine($"License inventory failed: {error.Message}");
    return 1;
}

static string Repository([CallerFilePath] string source = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../.."));

static IEnumerable<string> Projects(string directory)
{
    foreach (var project in Directory.EnumerateFiles(directory, "*.csproj"))
        yield return project;
    foreach (var child in Directory.EnumerateDirectories(directory))
    {
        if (Path.GetFileName(child) is "bin" or "obj" or "node_modules" or "artifacts") continue;
        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
        foreach (var project in Projects(child)) yield return project;
    }
}

static JsonElement Read(string path) => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));

static string Required(JsonElement entry, string field) =>
    entry.GetProperty(field).GetString() ?? throw new InvalidDataException($"Missing {field}.");

static string NuGetLicense(string[] folders, string name, string version)
{
    var id = name.ToLowerInvariant();
    foreach (var folder in folders)
    {
        var path = Path.Combine(folder, id, version.ToLowerInvariant(), id + ".nuspec");
        if (!File.Exists(path)) continue;
        var root = XElement.Load(path);
        var ns = root.Name.Namespace;
        var metadata = root.Element(ns + "metadata") ?? throw new InvalidDataException($"Missing metadata in {path}");
        if (metadata.Element(ns + "license") is { } license)
            return ((string?)license.Attribute("type") == "file" ? "file:" : "") + license.Value;
        return (string?)metadata.Element(ns + "licenseUrl") ?? "UNKNOWN";
    }
    throw new FileNotFoundException($"Missing nuspec for {name} {version}. Restore the project first.");
}

static string Csv(string value) => value.IndexOfAny([',', '"', '\n']) == -1
    ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
