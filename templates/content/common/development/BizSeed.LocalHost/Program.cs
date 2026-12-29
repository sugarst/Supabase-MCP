using System.Text.Json;

var builder = WebApplication.CreateBuilder();
builder.Configuration.Sources.Clear();
builder.WebHost.ConfigureKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
using var profile = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "capabilities.lock.json")));
var targets = profile.RootElement.GetProperty("tools").EnumerateArray()
    .GroupBy(t => t.GetProperty("target").GetString()!, StringComparer.Ordinal)
    .ToDictionary(g => g.Key, g => g.Select(
        t => t.GetProperty("columns").EnumerateObject().Single(p => p.Value.GetString() == "integer").Name).Distinct(StringComparer.Ordinal).Single(),
        StringComparer.Ordinal);
var rows = JsonSerializer.Deserialize<JsonElement[]>(
    File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "records.json")))!
    .ToDictionary(row => row.GetProperty("id").GetGuid());
using var wire = new FixtureWire((target, id) =>
{
    if (!targets.TryGetValue(target, out var field)) throw new InvalidOperationException("Unknown fixture target.");
    return rows.TryGetValue(id, out var row) ? JsonSerializer.Serialize(new Dictionary<string,object> { ["id"] = id, [field] = row.GetProperty("score") }) : "null";
});
await using var app = wire.Build(builder);
await app.StartAsync();
Console.WriteLine($"LocalMock fixtures/records.json {app.Urls.Single()}/mcp");
await app.WaitForShutdownAsync();
