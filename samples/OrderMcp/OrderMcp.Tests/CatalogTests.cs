using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using BusinessMcp;

namespace OrderMcp.Tests;

public sealed class CatalogTests
{
    private static readonly Guid Id = Guid.Parse("11111111-1111-4111-8111-111111111111");

    // Only the downstream transport is a fixture. Observe the actual nested MCP request.
    private sealed class Lookup : HttpMessageHandler
    {
        internal JsonElement? Call { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var rpc = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            if (!rpc.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result;
            if (rpc.GetProperty("method").GetString() == "server/discover")
            {
                result = new { supportedVersions = new[] { "2026-07-28" }, capabilities = new { tools = new { } },
                    serverInfo = new { name = "fixture", version = "1" }, ttlMs = 0, cacheScope = "private" };
            }
            else if (rpc.GetProperty("method").GetString() == "initialize")
            {
                result = new { protocolVersion = rpc.GetProperty("params").GetProperty("protocolVersion"),
                    capabilities = new { tools = new { } }, serverInfo = new { name = "fixture", version = "1" } };
            }
            else
            {
                Assert.Equal("tools/call", rpc.GetProperty("method").GetString());
                Assert.Null(Call);
                Call = rpc.GetProperty("params");
                var requested = Call.Value.GetProperty("arguments").GetProperty("id").GetGuid();
                var text = requested == Id ? JsonSerializer.Serialize(new { id = Id, amount = 12.50m, status = "paid" }) : "null";
                result = new { content = new[] { new { type = "text", text } } };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, result }) };
        }
    }

    private sealed record Comparison(Guid Order, string? Amount, string? Status, string Result,
        string[] Checked, string[] Differences);

    private static void Verify(Comparison expected, JsonNode value, HashSet<string> traces)
    {
        Assert.Equal(expected.Result, value["result"]?.GetValue<string>());
        Assert.Equal(expected.Checked, value["checked"]?.Deserialize<string[]>());
        Assert.Equal(expected.Differences, value["differences"]?.Deserialize<string[]>());
        var trace = value["traceId"]?.GetValue<string>();
        Assert.Matches(@"\A[0-9a-f]{32}\z", trace);
        Assert.True(traces.Add(trace!), "Repeated order trace");
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("status")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("reversed")]
    public void RejectsIncompleteComparison(string defect)
    {
        var expected = new Comparison(Id, "10.00", "cancelled", "mismatch", ["amount", "status"], ["amount", "status"]);
        var value = JsonNode.Parse("""
            {"result":"mismatch","checked":["amount","status"],"differences":["amount","status"],
             "traceId":"0123456789abcdef0123456789abcdef"}
            """)!;
        var traces = new HashSet<string>();
        Verify(expected, value, traces);
        if (defect != "duplicate") traces.Clear();
        switch (defect)
        {
            case "amount": value["differences"] = new JsonArray("status"); break;
            case "status": value["differences"] = new JsonArray("amount"); break;
            case "missing": value.AsObject().Remove("checked"); break;
            case "reversed": value["differences"] = new JsonArray("status", "amount"); break;
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Verify(expected, value, traces));
    }

    [Fact]
    public async Task CatalogSnapshotOfOrderTool()
    {
        var ct = TestContext.Current.CancellationToken;
        using var lookup = new Lookup();
        using var http = new HttpClient(lookup) { BaseAddress = new Uri("https://fixture.invalid/mcp") };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions()));
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
        builder.Services.AddSingleton<ToolGuard>();
        builder.Services.AddSingleton(new SingleReadClient(http, OrderCatalog.Policy));
        OrderCatalog.Register(builder.Services);
        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Items[typeof(AuthenticatedPrincipal)] = new AuthenticatedPrincipal("fixture", null, new HashSet<string>(),
                "fixture", new ClaimsPrincipal(new ClaimsIdentity([new Claim("order_grant", "fixture")])));
            await next(ctx);
        });
        app.MapMcp("/mcp");
        await app.StartAsync(ct);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Urls.Single() + "/mcp"), TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        var tool = Assert.Single(await client.ListToolsAsync(cancellationToken: ct)).ProtocolTool;
        Assert.Equal("check_order", tool.Name);
        Dictionary<string, object?>[] rejectedArguments =
        [
            new() { ["orderId"] = Id },
            new() { ["orderId"] = Id, ["expectedAmount"] = "1.001" },
            new() { ["orderId"] = Id, ["expectedStatus"] = "unknown" },
            new() { ["orderId"] = Guid.Empty, ["expectedStatus"] = "paid" }
        ];
        foreach (var invalid in rejectedArguments)
        {
            var rejected = await client.CallToolAsync(tool.Name, invalid, cancellationToken: ct);
            Assert.True(rejected.IsError);
            Assert.Null(lookup.Call);
        }
        var foreign = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var missing = Guid.Parse("33333333-3333-4333-8333-333333333333");
        string[] both = ["amount", "status"];
        Comparison[] cases =
        [
            new(Id, "12.50", "paid", "match", both, []),
            new(Id, "12.51", "paid", "mismatch", both, ["amount"]),
            new(Id, "12.50", "cancelled", "mismatch", both, ["status"]),
            new(Id, "12.49", "created", "mismatch", both, both),
            new(Id, "12.5", null, "match", ["amount"], []),
            new(Id, null, "paid", "match", ["status"], []),
            new(foreign, "12.50", "paid", "not_found_or_not_visible", [], []),
            new(missing, "12.50", "paid", "not_found_or_not_visible", [], [])
        ];
        var traces = new HashSet<string>();
        async Task<(Dictionary<string, object?> Arguments, JsonNode Value, JsonElement Nested)> Check(Comparison expected)
        {
            lookup.Call = null;
            var args = new Dictionary<string, object?> { ["orderId"] = expected.Order };
            if (expected.Amount != null) args.Add("expectedAmount", expected.Amount);
            if (expected.Status != null) args.Add("expectedStatus", expected.Status);
            var reply = await client.CallToolAsync(tool.Name, args, cancellationToken: ct);
            Assert.False(reply.IsError == true, JsonSerializer.Serialize(reply.Content));
            var data = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text!)!;
            Verify(expected, data, traces);
            var call = lookup.Call!.Value;
            Assert.Equal("get_orders", call.GetProperty("name").GetString());
            Assert.Equal(expected.Order, call.GetProperty("arguments").GetProperty("id").GetGuid());
            return (args, data, call);
        }
        var (arguments, value, nested) = await Check(cases[0]);
        foreach (var item in cases.Skip(1)) await Check(item);
        Assert.Equal(8, traces.Count);
        value["traceId"] = "<traceId>";
        if (Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            var samples = new Dictionary<string, object> { [tool.Name] = new
            {
                arguments, rejectedArguments, text = value.ToJsonString(), columns = BusinessMcp.ReadFacts.Columns<OrderMcp.Host.OrderFact>(),
                lookup = new { name = nested.GetProperty("name"), arguments = nested.GetProperty("arguments") }
            } };
            await File.WriteAllTextAsync(Path.Combine(output, "order.json"),
                JsonSerializer.Serialize(new { tools = new[] { tool }, samples,
                    workload = new { service = OrderCatalog.Policy.Service, scope = OrderCatalog.Policy.Scope } }), ct);
        }
    }
}
