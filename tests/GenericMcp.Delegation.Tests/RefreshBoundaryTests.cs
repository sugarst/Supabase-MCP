using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed partial class HttpContractTests
{
    [Theory]
    [InlineData(19, false)]
    [InlineData(20, false)]
    [InlineData(21, false)]
    [InlineData(20, true)]
    public async Task RefreshBoundaryDoesNotRotateItsOwnGrant(int elapsed, bool direct)
    {
        await using var f = await Start(renew: true);
        f.Clock.Fixed = DateTimeOffset.UtcNow;
        f.DataLifetime = 80;
        await Post(f, "/link", LinkBody, 204);
        var id = Guid.NewGuid();
        var outer = direct ? Call("generic__get_orders", new { id }) : Call("order__check_order", new { orderId = id });
        var read = Call("get_orders", new { id });
        var peer = direct ? "gateway" : "order";
        await Post(f, "/mcp", outer, 200);
        f.Clock.Fixed = f.Clock.Fixed.Value.AddSeconds(elapsed);
        await Denied(() => f.Redeem(Call("get_orders", new { id = Guid.NewGuid() }), peer));
        Assert.Equal("data-only", await f.Redeem(read, peer));
        await Denied(() => f.Redeem(read, peer));
        Assert.Equal(0, f.Refreshes);
        await Post(f, "/mcp", outer, 200);
        Assert.Equal(elapsed >= 20 ? 1 : 0, f.Refreshes);
        Assert.Equal("data-only", await f.Redeem(read, peer));
    }

    [Theory]
    [InlineData("rotated")]
    [InlineData("logout")]
    [InlineData("expired")]
    [InlineData("tenant")]
    [InlineData("scope")]
    public async Task RefreshBoundaryNeverRebindsOldGrant(string reason)
    {
        await using var f = await Start(renew: true);
        f.Clock.Fixed = DateTimeOffset.UtcNow;
        f.DataLifetime = 80;
        await Post(f, "/link", LinkBody, 204);
        var id = Guid.NewGuid();
        var outer = Call("order__check_order", new { orderId = id });
        await Post(f, "/mcp", outer, 200);
        var original = f.Reference;
        f.Clock.Fixed = f.Clock.Fixed.Value.AddSeconds(reason == "expired" ? 80 : 20);
        if (reason == "rotated")
        {
            await Post(f, "/mcp", outer, 200);
            Assert.Equal(1, f.Refreshes);
            f.Reference = original;
        }
        if (reason == "logout")
        {
            using var response = await f.Client.DeleteAsync("/session", Ct);
            Assert.Equal(204, (int)response.StatusCode);
        }
        if (reason == "tenant") f.Tenant = "south";
        if (reason == "scope") f.Scope = "generic.read";
        await Denied(() => f.Redeem(Call("get_orders", new { id })));
        Assert.Equal(reason == "rotated" ? 1 : 0, f.Refreshes);
    }
}
