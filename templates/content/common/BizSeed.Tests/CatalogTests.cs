using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

public class CatalogTests
{
    private sealed record Binding(string Name, string From, string Target, string To, int MaxCalls, bool ReadOnly,
        Dictionary<string,string> Columns, string[] Results, int DeadlineMs);
    private sealed record Profile(string Service, string Scope, Binding[] Tools);

    [Fact]
    public async Task DiscoverCallAndCaptureActualBindings()
    {
        var ct = TestContext.Current.CancellationToken;
        var profile = JsonSerializer.Deserialize<Profile>(
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "capabilities.lock.json"), ct),
            JsonSerializerOptions.Web)!;
        Assert.Equal(BusinessTools.Service, profile.Service);
        Assert.Equal(BusinessTools.Scope, profile.Scope);
        Assert.Equal(profile.Service + ".check", profile.Scope);
        Assert.Matches("^[a-z][a-z0-9]{0,23}$", profile.Service);
        Assert.DoesNotContain(profile.Service, new[] { "generic", "gateway", "delegation" });
        Assert.Distinct(profile.Tools.Select(t => t.From.ToLowerInvariant()));
        var reads = new List<JsonElement>();
        var boundaryId = Guid.Parse("55555555-5555-4555-8555-555555555555");
        using var wire = new FixtureWire((target, id) => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = id, [profile.Tools.First(t => t.Target == target).Columns.Single(p => p.Value == "integer").Key] = id == boundaryId ? 5 : 10
        }))
            { Observe = reads.Add };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = wire.Build(builder);
        await app.StartAsync(ct);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Urls.Single() + "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = false
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        var tools = (await client.ListToolsAsync(cancellationToken: ct)).Select(t => t.ProtocolTool)
            .OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
        Assert.Equal(profile.Tools.Select(t => t.Name).Order(StringComparer.Ordinal), tools.Select(t => t.Name));
        var samples = new Dictionary<string, object>();
        // External rule vectors are independent of the frozen SDK examples.
        var boundary = Environment.GetEnvironmentVariable("MCP_FIXTURE_SCORE_FIVE") is { Length: > 0 } json
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(json) : null;
        if (boundary != null)
            Assert.Equal(tools.Select(t => t.Name), boundary.Keys.Order(StringComparer.Ordinal));
        foreach (var binding in profile.Tools)
        {
            Assert.Equal(binding.Columns.OrderBy(p => p.Key, StringComparer.Ordinal),
                BusinessTools.Projection(binding.Name).OrderBy(p => p.Key, StringComparer.Ordinal));
            Assert.True(binding.ReadOnly);
            Assert.Equal(6000, binding.DeadlineMs);
            Assert.Equal(["positiveSeed", "negativeSeed", "not_visible"], binding.Results);
            Assert.Equal(1, binding.MaxCalls);
            Assert.Equal("id", binding.To);
            var tool = tools.Single(t => t.Name == binding.Name);
            Assert.True(tool.Annotations!.ReadOnlyHint);
            var property = Assert.Single(tool.InputSchema.GetProperty("properties").EnumerateObject());
            Assert.Equal(binding.From, property.Name);
            Assert.Equal("uuid", property.Value.GetProperty("format").GetString());
            Assert.Equal(binding.From, Assert.Single(tool.InputSchema.GetProperty("required").EnumerateArray()).GetString());
            var id = Guid.Parse("11111111-1111-4111-8111-111111111111");
            var other = profile.Tools.FirstOrDefault(t => t != binding)?.From ?? "_unexpected";
            Dictionary<string, object?>[] rejectedArguments = [
                new() { [other] = id }, new() { [binding.From] = id, [other] = id }, new() { [binding.From] = Guid.Empty }];
            reads.Clear();
            foreach (var invalid in rejectedArguments)
            {
                var ex = await Assert.ThrowsAsync<McpProtocolException>(() =>
                    client.CallToolAsync(tool.Name, invalid, cancellationToken: ct).AsTask());
                Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            }
            Assert.Empty(reads);
            var arguments = new Dictionary<string, object?> { [binding.From] = id };
            var reply = await client.CallToolAsync(tool.Name, arguments, cancellationToken: ct);
            Assert.False(reply.IsError == true, JsonSerializer.Serialize(reply.Content));
            var value = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text!)!;
            Assert.Equal(2, value.AsObject().Count);
            Assert.Equal("positiveSeed", value["result"]!.GetValue<string>());
            Assert.Matches("^[0-9a-f]{32}$", value["traceId"]!.GetValue<string>());
            value["traceId"] = "<traceId>";
            var call = Assert.Single(reads);
            Assert.Equal(binding.Target, call.GetProperty("name").GetString());
            Assert.Single(call.GetProperty("arguments").EnumerateObject());
            Assert.Equal(id, call.GetProperty("arguments").GetProperty("id").GetGuid());
            samples.Add(tool.Name, new { arguments, rejectedArguments, text = value.ToJsonString(),
                columns = BusinessTools.Projection(binding.Name),
                lookup = new { name = call.GetProperty("name"), arguments = call.GetProperty("arguments") } });
            if (boundary != null)
            {
                reads.Clear();
                var probe = await client.CallToolAsync(tool.Name,
                    new Dictionary<string, object?> { [binding.From] = boundaryId }, cancellationToken: ct);
                Assert.False(probe.IsError == true);
                var body = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(probe.Content)).Text!)!;
                Assert.Equal(boundary[tool.Name], body["result"]!.GetValue<string>());
                var lookup = Assert.Single(reads);
                Assert.Equal(binding.Target, lookup.GetProperty("name").GetString());
                Assert.Equal(boundaryId, lookup.GetProperty("arguments").GetProperty("id").GetGuid());
            }
        }
        if (Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            var workload = new { service = BusinessTools.Service, scope = BusinessTools.Scope };
            await File.WriteAllTextAsync(Path.Combine(output, workload.service + ".json"),
                JsonSerializer.Serialize(new { tools, samples, workload }), ct);
        }
    }
}
