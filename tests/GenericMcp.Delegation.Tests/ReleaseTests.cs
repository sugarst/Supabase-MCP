using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.Extensions.Configuration;
using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed partial class HttpContractTests
{
    private static readonly object ListRequest = new { jsonrpc = "2.0", id = 9, method = "tools/list" };
    private static MeterListener Observe(ConcurrentQueue<string> events)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == Instrumentation.Name && instrument.Name == "mcp.delegation.policy.comparisons")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var values = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
            events.Enqueue(values.Count == 2 ? values["stage"] + "/" + values["outcome"] : "unexpected labels");
        });
        listener.Start();
        return listener;
    }
    private const string Page = """{"jsonrpc":"2.0","id":9,"result":{"tools":[{"name":"generic__list_orders"},{"name":"generic__get_orders"},{"name":"order__check_order"},{"name":"extra"}],"nextCursor":"abc"}}""";

    [Fact]
    public async Task ShadowCannotGrantDenyOrBreakLegacyTraffic()
    {
        var events = new ConcurrentQueue<string>();
        using var listener = Observe(events);
        await using var f = await Start(mode:"shadow");
        await Post(f, "/link", LinkBody, 204);
        f.Capability = q => new(q.ReleaseId, [], []);
        await Post(f, "/mcp", Call("generic__list_orders", new { }), 200);
        Assert.Equal("data-only", await f.Redeem(Call("list_orders", new { }), "gateway"));
        Assert.Null(f.LastContext);
        Assert.Equal(2, f.Queries.Count);
        f.Capability = _ => throw new HttpRequestException();
        await Post(f, "/mcp", Call("generic__list_orders", new { }), 200);
        await Post(f, "/mcp", Call("generic__not_registered", new { }), 403);
        f.GatewayContent = () => new StringContent(Page, Encoding.UTF8, "application/json");
        using var response = await f.Client.PostAsJsonAsync("/mcp", ListRequest, Ct);
        Assert.Equal(Page, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(5, f.Queries.Count);
        Assert.Equal(["issue/narrower", "redeem/narrower", "issue/unavailable", "issue/unavailable",
            "issue/unavailable"], events.ToArray());
    }

    [Theory]
    [InlineData("shadow")]
    [InlineData("enforce")]
    public async Task AllExistingReadsAndBusinessDependencyRemainUsable(string mode)
    {
        var events = new ConcurrentQueue<string>();
        using var listener = Observe(events);
        await using var f = await Start(mode:mode);
        await Post(f, "/link", LinkBody, 204);
        foreach (var name in Delegation.Reads)
        {
            var arguments = new { };
            await Post(f, "/mcp", Call("generic__" + name, arguments), 200);
            Assert.Equal("data-only", await f.Redeem(Call(name, arguments), "gateway"));
            Assert.Equal(mode == "enforce", f.LastContext != null);
            if (f.LastContext != null) Assert.Contains("generic__" + name, f.LastContext.Tools);
        }
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("order__check_order", new { orderId = id, expectedStatus = "paid" }), 200);
        Assert.Equal("data-only", await f.Redeem(Call("get_orders", new { id })));
        Assert.Equal(16, f.Queries.Count);
        Assert.Equal("nested", f.Queries.Last().Kind);
        if (mode == "shadow")
            Assert.Equal(Enumerable.Range(0, 8).SelectMany(_ => new[] { "issue/same", "redeem/same" }), events.ToArray());
        else
            Assert.Empty(events);
    }

    [Fact]
    public async Task DiscoveryGrantCannotBeUsedForACallOrExpandDuringRedemption()
    {
        await using var f = await Start(mode:"enforce");
        await Post(f, "/link", LinkBody, 204);
        f.GatewayContent = () => new StringContent(Page, Encoding.UTF8, "application/json");
        f.Capability = q => new(q.ReleaseId, ["generic__list_orders"], q.Resources);
        await Post(f, "/mcp", ListRequest, 200);
        await Denied(() => f.Redeem(Call("list_orders", new { }), "gateway"));
        f.Capability = q => new(q.ReleaseId, q.Tools, q.Resources);
        Assert.Equal("data-only", await f.Redeem(ListRequest, "gateway"));
        Assert.Equal(["generic__list_orders"], f.LastContext!.Tools);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EffectiveDirectoryChecksClaimsTargetAndPagination(bool sse)
    {
        await using var f = await Start(mode:"enforce");
        await Post(f, "/link", LinkBody, 204);
        const string notification = "event: message\r\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}\r\n\r\n";
        f.GatewayContent = () => sse
            ? new StringContent(notification+"id: stream-1\r\ndata: "+Page.Replace(",\"result\"",",\r\ndata: \"result\"")+"\r\n\r\n", Encoding.UTF8, "text/event-stream")
            : new StringContent(Page, Encoding.UTF8, "application/json");
        async Task<string> List()
        {
            using var response = await f.Client.PostAsJsonAsync("/mcp", ListRequest, Ct);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("session", response.Headers.GetValues("mcp-session-id").Single());
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Contains("\"nextCursor\":\"abc\"", body);
            Assert.Contains("\"id\":9", body);
            Assert.Contains("generic__list_orders", body);
            Assert.DoesNotContain("extra", body);
            if (sse)
            {
                Assert.Contains("notifications/tools/list_changed", body);
                Assert.Contains("id: stream-1", body);
            }
            return body;
        }

        Assert.Contains("order__check_order", await List());
        Assert.True(f.Exchanged);
        f.Pilot = false;
        Assert.DoesNotContain("order__check_order", await List());
        Assert.False(f.Exchanged);
        f.Pilot = true;
        f.Capability = q => new(q.ReleaseId, ["generic__list_orders"], q.Resources);
        var narrowed = await List();
        Assert.DoesNotContain("generic__get_orders", narrowed);
        Assert.DoesNotContain("order__check_order", narrowed);
        Assert.False(f.Exchanged);
        await Post(f, "/mcp", Call("order__check_order", new { orderId = Guid.NewGuid() }), 403);
        await Post(f, "/mcp", Call("generic__get_orders", new { id = Guid.NewGuid() }), 403);
        Assert.Equal(3, f.Forwarded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AggregatedDirectoryDropsGatewayCacheHintsAfterFiltering(bool sse)
    {
        await using var f = await Start(mode:"enforce");
        await Post(f, "/link", LinkBody, 204);
        var aggregate = Page.Replace("\"tools\":", "\"ttlMs\":60000,\"cacheScope\":\"public\",\"tools\":");
        f.GatewayContent = () => sse
            ? new StringContent($"event: message\nid: 1\ndata: {aggregate}\n\n", Encoding.UTF8, "text/event-stream")
            : new StringContent(aggregate, Encoding.UTF8, "application/json");
        using var response = await f.Client.PostAsJsonAsync("/mcp", ListRequest, Ct);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("generic__list_orders", body);
        Assert.Contains("\"nextCursor\":\"abc\"", body);
        Assert.DoesNotContain("extra", body);
        Assert.DoesNotContain("cacheScope", body);
        Assert.DoesNotContain("ttlMs", body);
    }

    [Fact]
    public async Task UnknownGatewayResultFieldsStillRejectTheEntirePage()
    {
        await using var f = await Start(mode:"enforce");
        await Post(f, "/link", LinkBody, 204);
        f.GatewayContent = () => new StringContent(
            Page.Replace("\"tools\":", "\"ttlMs\":1,\"unknown\":true,\"tools\":"), Encoding.UTF8, "application/json");
        using var response = await f.Client.PostAsJsonAsync("/mcp", ListRequest, Ct);
        Assert.Equal(System.Net.HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task CapabilityRecheckedAtRedemptionAndBoundToOneNestedTarget()
    {
        await using var f = await Start(mode:"enforce");
        await Post(f, "/link", LinkBody, 204);
        var id = Guid.NewGuid();
        var call = Call("order__check_order", new { orderId = id, expectedAmount = "1" });
        var nested = Call("get_orders", new { id });
        await Post(f, "/mcp", Call("order__check_order", new { orderId = "bad" }), 400);
        await Post(f, "/mcp", call, 200);
        await Denied(() => f.Redeem(Call("get_orders", new { id, extra = 1 })));
        Assert.Equal("data-only", await f.Redeem(nested));
        Assert.Equal("nested", f.Queries.Last().Kind);
        Assert.Equal(["generic__get_orders"], f.LastContext!.Tools);
        Assert.Equal(["public.orders"], f.LastContext.Resources);
        await Denied(() => f.Redeem(nested));
        await Post(f, "/mcp", call, 200);
        f.Capability = q => new(q.ReleaseId, [], []);
        await Denied(() => f.Redeem(nested));
        f.Capability = q => new(q.ReleaseId, q.Tools, q.Resources);
        await Denied(() => f.Redeem(nested));

        await Post(f, "/mcp", Call("generic__get_orders", new { id }), 200);
        await Denied(() => f.Redeem(Call("get_orders", new { id = Guid.NewGuid() }), "gateway"));
        f.Capability = q => new(q.ReleaseId, q.Tools, []);
        await Denied(() => f.Redeem(nested, "gateway"));
        await Post(f, "/mcp", Call("generic__insert_orders", new { }), 403);
        f.Client.DefaultRequestHeaders.Add("X-Mcp-Context", "forged");
        await Post(f, "/mcp", ListRequest, 400);
    }

    [Fact]
    public async Task InvalidOrUnavailableCapabilitiesNeverFallBackToLegacy()
    {
        await using var f = await Start(mode:"enforce");
        await Post(f, "/link", LinkBody, 204);
        f.Capability = q => new("stale", q.Tools, q.Resources);
        await Post(f, "/mcp", ListRequest, 503);
        f.Capability = q => new(q.ReleaseId, ["generic__insert_orders"], q.Resources);
        await Post(f, "/mcp", ListRequest, 503);
        f.Capability = q => new(q.ReleaseId, q.Tools, ["public.other"]);
        await Post(f, "/mcp", ListRequest, 503);
        f.Capability = q => new(q.ReleaseId, [q.Tools[0], q.Tools[0]], q.Resources);
        await Post(f, "/mcp", ListRequest, 503);
        f.Capability = _ => throw new HttpRequestException();
        await Post(f, "/mcp", Call("generic__count_orders", new { }), 503);
        Assert.Equal(0, f.Forwarded);
    }

    [Theory]
    [InlineData("application/json", """{"jsonrpc":"2.0","id":8,"result":{"tools":[{"name":"secret"}]}}""")]
    [InlineData("application/json", """{"jsonrpc":"2.0","id":9,"result":{"tools":[],"tools":[{"name":"secret"}]}}""")]
    [InlineData("application/json", """{"jsonrpc":"2.0","id":9,"result":{"tools":[{"name":"secret"},{"name":"secret"}]}}""")]
    [InlineData("text/event-stream", "data: secret\n\n")]
    [InlineData("text/plain", "secret")]
    public async Task UnverifiedDirectoryIsNeverPassedThrough(string type, string body)
    {
        await using var f = await Start(mode:"enforce");
        await Post(f, "/link", LinkBody, 204);
        f.GatewayContent = () => new StringContent(body, Encoding.UTF8, type);
        using var response = await f.Client.PostAsJsonAsync("/mcp", ListRequest, Ct);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public void ReleaseRequiresExplicitApprovalAndExactTargetContract()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var text = File.ReadAllText(ReleaseFile);
        cfg["CATALOG_MODE"] = "enforce";
        cfg["CATALOG_FILE"] = ReleaseFile;
        cfg["GENERIC"] = "https://generic:8445/mcp";
        cfg["CAPABILITIES"] = "https://generic:8445/internal/capabilities";
        cfg["CATALOG_SHA256"] = Vault.Hash(text);
        Assert.Throws<InvalidOperationException>(() => ReleasePolicy.Load(cfg));
        cfg["CATALOG_APPROVED_SHA256"] = cfg["CATALOG_SHA256"];
        var release = ReleasePolicy.Load(cfg)!;
        var rule = Assert.Single(release.Rules);
        Assert.Throws<InvalidOperationException>(() => (release with { Rules = [rule with { To = "wrong" }] }).Validate());
        Assert.Throws<InvalidOperationException>(() => (release with { Rules = [rule with { Target = "list_orders" }] }).Validate());
        Assert.Throws<InvalidOperationException>(() => (release with { Direct = [..release.Direct, release.Direct[0]] }).Validate());
        cfg["CATALOG_SHA256"] = cfg["CATALOG_APPROVED_SHA256"] = Vault.Hash(text + " ");
        Assert.Throws<InvalidOperationException>(() => ReleasePolicy.Load(cfg));
    }
}
