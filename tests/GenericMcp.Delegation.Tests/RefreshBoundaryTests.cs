using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed partial class HttpContractTests
{
    [Theory]
    [InlineData(19, false)]
    [InlineData(20, false)]
    [InlineData(21, false)]
    [InlineData(19, true)]
    [InlineData(20, true)]
    [InlineData(21, true)]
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
    [InlineData("disabled")]
    [InlineData("capability")]
    public async Task RefreshBoundaryNeverRebindsOldGrant(string reason)
    {
        await using var f = await Start(renew: true, mode: "enforce");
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
        if (reason == "disabled") f.Active = false;
        if (reason == "capability") f.Capability = q => new(q.ReleaseId, [], []);
        await Denied(() => f.Redeem(Call("get_orders", new { id })));
        Assert.Equal(reason == "rotated" ? 1 : 0, f.Refreshes);
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("rotate")]
    [InlineData("expire")]
    public async Task RefreshBoundaryRechecksAfterAuthorization(string change)
    {
        await using var f = await Start(renew: true, mode: "enforce");
        f.Clock.Fixed = DateTimeOffset.UtcNow;
        f.DataLifetime = 80;
        await Post(f, "/link", LinkBody, 204);
        var id = Guid.NewGuid();
        var outer = Call("order__check_order", new { orderId = id });
        await Post(f, "/mcp", outer, 200);
        await using var peer = await Start(renew: true, mode: "enforce", previous: f);
        peer.Clock.Fixed = f.Clock.Fixed = f.Clock.Fixed.Value.AddSeconds(20);
        // Interleave the change after Current checked the pinned session and
        // before the final live check. Both replicas share the same store.
        var changed = false;
        f.OnCapability = async () =>
        {
            if (change == "logout")
            {
                using var response = await peer.Client.DeleteAsync("/session", Ct);
                Assert.Equal(204, (int)response.StatusCode);
            }
            else if (change == "rotate") await Post(peer, "/mcp", outer, 200);
            else f.Clock.Fixed = f.Clock.Fixed.Value.AddSeconds(60);
            changed = true;
        };
        var read = Call("get_orders", new { id });
        await Denied(() => f.Redeem(read));
        Assert.True(changed);
        Assert.Equal(0, f.Refreshes);
        Assert.Equal(change == "rotate" ? 1 : 0, peer.Refreshes);
        await Denied(() => f.Redeem(read));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshBoundaryCapsGrantAtShortRenewedDataExpiry(bool direct)
    {
        await using var f = await Start(renew: true);
        f.Clock.Fixed = DateTimeOffset.UtcNow;
        f.DataLifetime = 80;
        await Post(f, "/link", LinkBody, 204);
        f.Clock.Fixed = f.Clock.Fixed.Value.AddSeconds(20);
        f.DataLifetime = 15;
        var id = Guid.NewGuid();
        var outer = direct ? Call("generic__get_orders", new { id }) : Call("order__check_order", new { orderId = id });
        await Post(f, "/mcp", outer, 200);
        Assert.Equal(f.Clock.Fixed.Value.ToUnixTimeSeconds() + 15, f.GrantUntil);
        f.Clock.Fixed = f.Clock.Fixed.Value.AddSeconds(15);
        await Denied(() => f.Redeem(Call("get_orders", new { id }), direct ? "gateway" : "order"));
        Assert.Equal(1, f.Refreshes);
    }
}
