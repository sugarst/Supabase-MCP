using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using GenericMcp.Business.Contracts;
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

namespace InventoryMcp.Tests;

public sealed class CatalogTests
{
    private static readonly Guid Id = Guid.Parse("11111111-1111-4111-8111-111111111111");

    // Only the downstream transport is a fixture. Observe the actual nested MCP request.
    private sealed class Audit : IAuditSink
    {
        internal readonly List<AuditRecord> Records = [];
        public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class Lookup(ToolGuard downstream, Task? release = null) : HttpMessageHandler
    {
        internal JsonElement? Call { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("fixture", Assert.Single(request.Headers.GetValues("X-inventory-Grant")));
            Assert.Equal("actor", Assert.Single(request.Headers.GetValues("X-inventory-Subject")));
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
                if (release != null) await release.WaitAsync(ct);
                var text = await downstream.RunAsync("get_stock_items", Actor, false, _ =>
                    Task.FromResult(JsonSerializer.Serialize(new { id = Id, available = 2 })), ct);
                result = new { content = new[] { new { type = "text", text } } };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, result }) };
        }
    }

    private static readonly AuthenticatedPrincipal Actor = new("actor", null, new HashSet<string>(),
        "fixture", new ClaimsPrincipal(new ClaimsIdentity([new Claim("inventory_grant", "fixture")])));

    private sealed class ConcurrentRead(ISingleRead reader, TaskCompletionSource release)
        : IBusinessTool<Guid, StockResult>
    {
        public async Task<StockResult> ExecuteAsync(Guid request, IBusinessContext context, CancellationToken ct)
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ReadAsync<StockFact>(Guid.NewGuid(), ct));
            var first = reader.ReadAsync<StockFact>(request, ct);
            try
            {
                Assert.False(first.IsCompleted);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ReadAsync<StockFact>(request, ct));
            }
            finally { release.TrySetResult(); }
            Assert.Equal(2, (await first)!.Available);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ReadAsync<StockFact>(request, ct));
            return new StockResult("sufficient");
        }
    }

    [Fact]
    public async Task OnlyOneBoundReadCanRunEvenWithAConcurrentCaller()
    {
        using var activity = new System.Diagnostics.Activity("inventory-test").Start();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        var guard = new ToolGuard(new Audit(), limiter);
        using var lookup = new Lookup(guard, release.Task);
        using var http = new HttpClient(lookup) { BaseAddress = new Uri("https://fixture.invalid/mcp") };
        var accessor = new Microsoft.AspNetCore.Http.HttpContextAccessor
            { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
        accessor.HttpContext.Items[typeof(AuthenticatedPrincipal)] = Actor;
        var execution = new BusinessExecution(accessor, new SingleReadClient(http, StockCatalog.Policy), guard, StockCatalog.Policy);
        await execution.RunAsync<Guid, StockResult>(Id, Id, read => new ConcurrentRead(read, release),
            value => value.Result == "sufficient", TestContext.Current.CancellationToken);
        Assert.NotNull(lookup.Call);
    }

    [Fact]
    public async Task CatalogSnapshotOfInventoryTool()
    {
        var ct = TestContext.Current.CancellationToken;
        var audit = new Audit();
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        using var lookup = new Lookup(new ToolGuard(audit, limiter));
        using var http = new HttpClient(lookup) { BaseAddress = new Uri("https://fixture.invalid/mcp") };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions()));
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<IAuditSink>(audit);
        builder.Services.AddSingleton<ToolGuard>();
        builder.Services.AddSingleton(new SingleReadClient(http, StockCatalog.Policy));
        StockCatalog.Register(builder.Services);
        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Items[typeof(AuthenticatedPrincipal)] = Actor;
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
        Assert.Equal("check_stock", tool.Name);
        Dictionary<string, object?>[] rejectedArguments =
        [
            new() { ["itemId"] = Id, ["quantity"] = 0 },
            new() { ["itemId"] = Id, ["quantity"] = -1 },
            new() { ["itemId"] = Guid.Empty, ["quantity"] = 1 }
        ];
        foreach (var invalid in rejectedArguments)
        {
            var rejected = await client.CallToolAsync(tool.Name, invalid, cancellationToken: ct);
            Assert.True(rejected.IsError);
            Assert.Null(lookup.Call);
        }
        Assert.Equal(rejectedArguments.Length, audit.Records.Count);
        Assert.All(audit.Records, r => Assert.False(r.Success));
        audit.Records.Clear();
        var arguments = new Dictionary<string, object?> { ["itemId"] = Id, ["quantity"] = 2 };
        var reply = await client.CallToolAsync(tool.Name, arguments, cancellationToken: ct);
        Assert.False(reply.IsError == true, JsonSerializer.Serialize(reply.Content));
        var value = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(reply.Content)).Text!)!;
        Assert.Equal(2, value.AsObject().Count);
        Assert.Equal("sufficient", value["result"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{32}$", value["traceId"]!.GetValue<string>());
        Assert.Collection(audit.Records,
            record => Assert.Equal("get_stock_items", record.ToolName),
            record => Assert.Equal("check_stock", record.ToolName));
        Assert.NotEqual(audit.Records[0].CallId, audit.Records[1].CallId);
        Assert.All(audit.Records, r =>
        {
            Assert.True(r.Success);
            Assert.Equal("result", r.Phase);
            Assert.Equal(value["traceId"]!.GetValue<string>(), r.TraceId);
        });
        value["traceId"] = "<traceId>";
        var nested = lookup.Call!.Value;
        Assert.Equal("get_stock_items", nested.GetProperty("name").GetString());
        Assert.Single(nested.GetProperty("arguments").EnumerateObject());
        Assert.Equal(Id, nested.GetProperty("arguments").GetProperty("id").GetGuid());
        if (Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            var samples = new Dictionary<string, object> { [tool.Name] = new
            {
                arguments, rejectedArguments, text = value.ToJsonString(), columns = ReadFacts.Columns<StockFact>(),
                lookup = new { name = nested.GetProperty("name"), arguments = nested.GetProperty("arguments") }
            } };
            await File.WriteAllTextAsync(Path.Combine(output, "inventory.json"),
                JsonSerializer.Serialize(new { tools = new[] { tool }, samples,
                    workload = new { service = StockCatalog.Policy.Service, scope = StockCatalog.Policy.Scope } }), ct);
        }
    }

    [Theory]
    [InlineData(2, "sufficient")]
    [InlineData(1, "insufficient")]
    [InlineData(0, "insufficient")]
    public void StockDecision(int available, string expected) =>
        Assert.Equal(expected, CheckStock.Compare(Id, 2, new StockFact(Id, available)));

    [Fact]
    public void RejectsMalformedOrMismatchedRows()
    {
        Assert.Equal("not_visible", CheckStock.Compare(Id, 1, null));
        foreach (var row in new object[] { new { id = Guid.Empty, available = 4 }, new { id = Id },
                     new { id = Id, sku = "hidden", available = 3 }, new { id = Id, available = -1 }, new { id = Id, available = 1.5 } })
            Assert.Throws<InvalidDataException>(() => CheckStock.Compare(Id, 1, BusinessMcp.ReadFacts.Decode<StockFact>(Id, JsonSerializer.Serialize(row))));
    }

    [Fact]
    public void RejectsOrderIdentityAndWrongAudience()
    {
        AuthenticatedPrincipal Token(string aud, string scope) => new(Guid.NewGuid().ToString(), null,
            new HashSet<string> { scope }, "fixture", new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("aud", aud), new Claim("azp", "exchange"), new Claim("jti", "ref")])));
        Assert.Null(StockCatalog.Policy.Bind(Token("order-mcp", "inventory.check"), "exchange"));
        Assert.Null(StockCatalog.Policy.Bind(Token("inventory-mcp", "order.check"), "exchange"));
        Assert.NotNull(StockCatalog.Policy.Bind(Token("inventory-mcp", "inventory.check"), "exchange"));
    }
}
