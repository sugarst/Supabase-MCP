using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed partial class HttpContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmissionRechecksSnapshotBeforeAuthorization(bool replaceSession)
    {
        await using var a = await Start(renew: true, mode: "enforce");
        var now = DateTimeOffset.UtcNow;
        a.Clock.Fixed = now;
        a.DataLifetime = 80;
        await Post(a, "/link", LinkBody, 204);
        await using var b = await Start(renew: true, mode: "enforce", previous: a);
        b.DataLifetime = 80;
        var id = Guid.NewGuid();
        var request = Call("generic__get_orders", new { id });
        var read = Call("get_orders", new { id });
        a.Clock.Fixed = now.AddSeconds(19);
        a.OnAccount = async () =>
        {
            a.OnAccount = null;
            Assert.Equal(0, a.Reservations);
            a.Clock.Fixed = b.Clock.Fixed = now.AddSeconds(20);
            if (replaceSession)
            {
                using var response = await b.Client.DeleteAsync("/session", Ct);
                Assert.Equal(204, (int)response.StatusCode);
                await Post(b, "/link", LinkBody, 204);
            }
            else
            {
                await Post(b, "/mcp", request, 200);
                Assert.Equal("data-only", await b.Redeem(read, "gateway"));
            }
        };
        await Post(a, "/mcp", request, replaceSession ? 403 : 200);
        Assert.Null(a.OnAccount);
        Assert.Equal(0, a.Reservations);
        Assert.Equal(0, a.Refreshes);
        Assert.Equal(replaceSession ? 0 : 1, b.Refreshes);
        Assert.Equal(replaceSession ? 0 : 1, a.Forwarded);
        Assert.Equal(a.Forwarded, a.Queries.Count);
        if (!replaceSession) Assert.Equal("data-only", await a.Redeem(read, "gateway"));
    }

    [Theory]
    [InlineData(false, "issue")]
    [InlineData(true, "issue")]
    [InlineData(false, "forward")]
    [InlineData(true, "forward")]
    [InlineData(false, "refresh")]
    [InlineData(true, "refresh")]
    [InlineData(false, "logout")]
    [InlineData(true, "logout")]
    public async Task PeerAtRefreshBoundary(bool direct, string phase)
    {
        await using var a = await Start(renew: true, mode: "enforce");
        var now = DateTimeOffset.UtcNow;
        a.Clock.Fixed = now;
        a.DataLifetime = 80;
        await Post(a, "/link", LinkBody, 204);
        await using var b = await Start(renew: true, mode: "enforce", previous: a);
        b.DataLifetime = 80;
        var id = Guid.NewGuid();
        var request = direct ? Call("generic__get_orders", new { id }) : Call("order__check_order", new { orderId = id });
        var read = Call("get_orders", new { id });
        var peer = direct ? "gateway" : "order";
        Task? competing = null;
        async Task Overlap()
        {
            a.Clock.Fixed = b.Clock.Fixed = now.AddSeconds(20);
            competing = Post(b, "/mcp", request, 200);
            await a.Contention.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }
        a.Clock.Fixed = now.AddSeconds(phase == "refresh" ? 20 : 19);
        if (phase == "logout")
        {
            a.OnCapability = async () =>
            {
                Assert.Equal(1, a.Reservations);
                using var response = await b.Client.DeleteAsync("/session", Ct);
                Assert.Equal(204, (int)response.StatusCode);
            };
            await Post(a, "/mcp", request, 403);
            Assert.Equal(0, a.Forwarded);
            Assert.Equal(0, a.Reservations);
            return;
        }
        if (phase == "refresh") a.OnRefresh = Overlap;
        if (phase == "issue") a.OnCapability = Overlap;
        a.OnForward = async _ =>
        {
            a.OnCapability = null;
            if (phase == "forward") await Overlap();
            Assert.Equal("data-only", await a.Redeem(read, peer));
            await Denied(() => a.Redeem(read, peer));
        };
        await Post(a, "/mcp", request, 200);
        Assert.NotNull(competing);
        await competing;
        Assert.Equal("data-only", await b.Redeem(read, peer));
        await Denied(() => b.Redeem(read, peer));
        Assert.Equal(1, a.Refreshes + b.Refreshes);
        Assert.Equal(1, a.Forwarded);
        Assert.Equal(1, b.Forwarded);
        Assert.Equal(0, a.Reservations);
    }
}
