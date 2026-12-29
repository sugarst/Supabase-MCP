using BusinessMcp;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;

public class CatalogTests
{
    private static readonly string OrderKey = new('a', 64), StockKey = new('b', 64), Proof = new('c', 64);
    private static IConfiguration Keys(string stock) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Audit:Tools:order_seen:Key"] = OrderKey,
            ["Audit:Tools:stock_seen:Key"] = stock }).Build();

    [Fact]
    public void DenyAmbiguousBindings()
    {
        foreach (var invalid in new[] { Proof, OrderKey.ToUpperInvariant(), "" })
            Assert.Throws<InvalidOperationException>(() => PartnerTools.Suite.ConfigureAudit(new ServiceCollection(), Keys(invalid), Proof));
        Assert.Throws<ArgumentException>(() => new ReadSuite("partner", "partner.check", PartnerTools.Order, PartnerTools.Order));
        Assert.Throws<ArgumentException>(() => new ReadSuite("partner", "order.check", PartnerTools.Order, PartnerTools.Stock));
        Assert.Throws<InvalidOperationException>(() => new ReadSuite("partner", "partner.check", PartnerTools.Order,
            PartnerTools.Stock with { From = "orderId" }).Register<PartnerTools>(new ServiceCollection()));
        Assert.False(PartnerTools.Order.Valid(new("stock_visible")));
        Assert.False(PartnerTools.Stock.Valid(new("order_visible")));
    }

    private sealed class Wire : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://fixture.invalid/mcp") };
        public List<JsonElement> Reads { get; } = [];
        public List<(string Path, string? Key)> Audits { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var rpc = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            if (request.RequestUri!.AbsolutePath != "/mcp")
            {
                Audits.Add((request.RequestUri.AbsolutePath, request.Headers.Authorization?.Parameter));
                return new(HttpStatusCode.OK);
            }
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("fixture", Assert.Single(request.Headers.GetValues("X-partner-Grant")));
            Assert.Equal("actor", Assert.Single(request.Headers.GetValues("X-partner-Subject")));
            if (!rpc.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result;
            switch (rpc.GetProperty("method").GetString())
            {
                case "server/discover":
                    result = new { supportedVersions = new[] { "2026-07-28" }, capabilities = new { tools = new { } },
                        serverInfo = new { name = "fixture", version = "1" }, ttlMs = 0, cacheScope = "private" };
                    break;
                case "initialize":
                    result = new { protocolVersion = rpc.GetProperty("params").GetProperty("protocolVersion"),
                        capabilities = new { tools = new { } }, serverInfo = new { name = "fixture", version = "1" } };
                    break;
                default:
                    Assert.Equal("tools/call", rpc.GetProperty("method").GetString());
                    var call = rpc.GetProperty("params");
                    Reads.Add(call);
                    var text = call.GetProperty("arguments").GetRawText();
                    result = new { content = new[] { new { type = "text", text } } };
                    break;
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, result }) };
        }
    }

    [Fact]
    public async Task CatalogSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        using var wire = new Wire();
        var services = builder.Services;
        services.AddSingleton<IHttpClientFactory>(wire);
        services.AddHttpContextAccessor();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new RateLimitOptions()));
        services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        services.AddSingleton<LoggingAuditSink>();
        services.AddSingleton<ToolGuard>();
        PartnerTools.Suite.ConfigureAudit(services, Keys(StockKey), Proof);
        PartnerTools.Suite.Register<PartnerTools>(services);
        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Items[typeof(AuthenticatedPrincipal)] = new AuthenticatedPrincipal("actor", null, new HashSet<string>(),
                "fixture", new ClaimsPrincipal(new ClaimsIdentity([new Claim("partner_grant", "fixture")])));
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
        var tools = (await client.ListToolsAsync(cancellationToken: ct)).Select(t => t.ProtocolTool).OrderBy(t => t.Name).ToArray();
        Assert.Equal(["order_seen", "stock_seen"], tools.Select(t => t.Name));
        var samples = new Dictionary<string, object>();
        foreach (var (tool, from, other, target, expected, key, id) in new[]
        {
            ("order_seen", "orderId", "itemId", "get_orders", "order_visible", OrderKey, Guid.Parse("11111111-1111-4111-8111-111111111111")),
            ("stock_seen", "itemId", "orderId", "get_stock_items", "stock_visible", StockKey, Guid.Parse("22222222-2222-4222-8222-222222222222"))
        })
        {
            wire.Reads.Clear();
            wire.Audits.Clear();
            Dictionary<string, object?>[] rejectedArguments = [
                new() { [other] = id }, new() { [from] = id, [other] = id }, new() { [from] = Guid.Empty }];
            foreach (var invalid in rejectedArguments)
            {
                var ex = await Assert.ThrowsAsync<McpProtocolException>(() => client.CallToolAsync(tool, invalid, cancellationToken: ct).AsTask());
                Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            }
            Assert.Empty(wire.Reads);
            Assert.Empty(wire.Audits);
            var arguments = new Dictionary<string, object?> { [from] = id };
            var reply = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
            Assert.False(reply.IsError == true, JsonSerializer.Serialize(reply.Content));
            var value = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text!)!;
            Assert.Equal(2, value.AsObject().Count);
            Assert.Equal(expected, value["result"]!.GetValue<string>());
            Assert.Matches("^[0-9a-f]{32}$", value["traceId"]!.GetValue<string>());
            value["traceId"] = "<traceId>";
            var lookup = Assert.Single(wire.Reads);
            Assert.Equal(target, lookup.GetProperty("name").GetString());
            Assert.Single(lookup.GetProperty("arguments").EnumerateObject());
            Assert.Equal(id, lookup.GetProperty("arguments").GetProperty("id").GetGuid());
            Assert.Equal(("/internal/partner-audit/" + tool, key), Assert.Single(wire.Audits));
            samples.Add(tool, new { arguments, rejectedArguments, text = value.ToJsonString(),
                columns = BusinessMcp.ReadFacts.Columns<VisibleRow>(),
                lookup = new { name = target, arguments = lookup.GetProperty("arguments") } });
        }
        if (Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(Path.Combine(output, "partner.json"),
                JsonSerializer.Serialize(new { tools, samples, workload = new { service = "partner", scope = "partner.check" } }), ct);
        }
    }
}
