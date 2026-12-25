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
        internal JsonElement? Call { get; private set; }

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
                var text = JsonSerializer.Serialize(new { id = Id, amount = 12.50m, status = "paid" });
                result = new { content = new[] { new { type = "text", text } } };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, result }) };
        }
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
        var arguments = new Dictionary<string, object?> { ["orderId"] = Id, ["expectedAmount"] = "12.50", ["expectedStatus"] = "paid" };
        var reply = await client.CallToolAsync(tool.Name, arguments, cancellationToken: ct);
        Assert.False(reply.IsError == true, JsonSerializer.Serialize(reply.Content));
        var value = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text!)!;
        Assert.Equal("match", value["result"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{32}$", value["traceId"]!.GetValue<string>());
        value["traceId"] = "<traceId>";
        var nested = lookup.Call!.Value;
        Assert.Equal("get_orders", nested.GetProperty("name").GetString());
        Assert.Equal(Id, nested.GetProperty("arguments").GetProperty("id").GetGuid());
        if (Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            var samples = new Dictionary<string, object> { [tool.Name] = new
            {
                arguments, rejectedArguments, text = value.ToJsonString(),
                lookup = new { name = nested.GetProperty("name"), arguments = nested.GetProperty("arguments") }
            } };
            await File.WriteAllTextAsync(Path.Combine(output, "order.json"),
                JsonSerializer.Serialize(new { tools = new[] { tool }, samples,
                    workload = new { service = OrderCatalog.Policy.Service, scope = OrderCatalog.Policy.Scope } }), ct);
        }
    }
}
