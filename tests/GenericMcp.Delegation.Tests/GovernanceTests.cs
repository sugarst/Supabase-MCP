using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GenericMcp.Delegation;
using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed partial class HttpContractTests
{
    [Theory]
    [InlineData("service:inventory", true)]
    [InlineData("tool:inventory__check_stock", true)]
    [InlineData("tool:generic__get_stock_items", false)]
    [InlineData("resource:public.stock_items", false)]
    public async Task CurrentDenyRemovesDependentToolsAndBlocksCachedCalls(string denial, bool canRead)
    {
        await using var f = await Activate();
        f.Status = new(5, [denial]);
        var registered = Business.Direct.Select(t => t.Tool).Concat(Business.Rules.Select(t => t.Tool));
        f.GatewayContent = () => new StringContent(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 9, result = new { tools = registered.Select(name => new { name }) }
        }), Encoding.UTF8, "application/json");
        using var list = await f.Client.PostAsJsonAsync("/mcp", ListRequest, Ct);
        list.EnsureSuccessStatusCode();
        var directory = await list.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var names = directory.Field("result").Field("tools").EnumerateArray().Select(t => t.Need("name")).ToArray();
        Assert.DoesNotContain("inventory__check_stock", names);
        Assert.Equal(canRead, names.Contains("generic__get_stock_items"));
        Assert.Contains("order__check_order", names);
        Assert.Equal(5, f.Queries.Single().Epoch);
        if (denial.StartsWith("resource:", StringComparison.Ordinal))
            Assert.DoesNotContain("public.stock_items", f.Queries.Single().Resources);
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("inventory__check_stock", new { itemId = id, quantity = 1 }), 403);
        await Post(f, "/mcp", Call("generic__get_stock_items", new { id }), canRead ? 200 : 403);
    }

    [Fact]
    public async Task OneGrantHasASingleWinnerAcrossIndependentRequestContexts()
    {
        // Functional invariant only. One in-memory barrier; no repeated traffic against a service.
        await using var f = await Activate();
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("inventory__check_stock", new { itemId = id, quantity = 1 }), 200);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0,100).Select(async _ =>
        {
            await gate.Task.WaitAsync(Ct);
            try { return await f.Redeem(Call("get_stock_items",new { id }), "inventory"); }
            catch (Rejected denial) when (denial.Status == 403) { return "denied"; }
        }).ToArray();
        Assert.All(attempts, attempt => Assert.False(attempt.IsCompleted));
        gate.SetResult();
        var outcomes = await Task.WhenAll(attempts);
        Assert.Single(outcomes, o => o == "data-only");
        Assert.Equal(99, outcomes.Count(o => o == "denied"));
        Assert.Single(f.Queries, q => q.Kind=="nested");
    }

    [Fact]
    public async Task UnblockRequiresANewGrantAndBindsTheExactSource()
    {
        await using var f = await Activate();
        var id = Guid.NewGuid();
        var request = Call("inventory__check_stock", new { itemId = id, quantity = 2 });
        var read = Call("get_stock_items", new { id });
        await Post(f, "/mcp", request, 200);
        f.Status = new(2, ["subject"]);
        await Post(f, "/mcp", request, 403);
        f.Status = new(3, []);
        await Denied(() => f.Redeem(read, "inventory"));
        await Post(f, "/mcp", request, 200);
        Assert.Equal("data-only", await f.Redeem(read, "inventory"));
        Assert.Equal("inventory__check_stock", f.LastContext!.Source);
        Assert.Equal(3, f.LastContext.Epoch);
        Assert.Equal("fixture", f.LastContext.Environment);
        Assert.Equal(f.Queries.Last().Policy, f.LastContext.Policy);
    }

    [Fact]
    public async Task DirectoryInFlightCannotReturnEntriesFromAPreviousGeneration()
    {
        await using var f = await Activate();
        f.GatewayContent = () => new StringContent(
            """{"jsonrpc":"2.0","id":9,"result":{"tools":[{"name":"generic__get_stock_items"}]}}""",
            Encoding.UTF8, "application/json");
        f.OnForward = _ =>
        {
            f.Status = new(2, ["resource:public.stock_items"]);
            return Task.CompletedTask;
        };
        using var response = await f.Client.PostAsJsonAsync("/mcp", ListRequest, Ct);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("stock_items", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task AFailingStatusSourceNeverReusesTheLastDecision()
    {
        await using var f = await Activate();
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("generic__get_stock_items", new { id }), 200);
        f.Status = null;
        await Post(f, "/mcp", Call("generic__get_stock_items", new { id }), 503);
        await Post(f, "/mcp", ListRequest, 503);
        Assert.Equal(1, f.Forwarded);
    }

    [Fact]
    public async Task AChangeDuringCapabilityCheckPreventsBothIssuanceAndForwarding()
    {
        await using var f = await Activate();
        var id = Guid.NewGuid();
        var request = Call("generic__get_stock_items", new { id });
        f.Capability = q =>
        {
            f.Status = new(q.Epoch!.Value + 1, ["resource:public.stock_items"]);
            return new(q.ReleaseId, q.Tools, q.Resources);
        };
        await Post(f, "/mcp", request, 403);
        Assert.Equal(0, f.Forwarded);
        f.Status = new(3, []);
        f.Capability = q => new(q.ReleaseId, q.Tools, q.Resources);
        await Post(f, "/mcp", request, 200);
        f.Capability = q =>
        {
            f.Status = new(4, ["subject"]);
            return new(q.ReleaseId, q.Tools, q.Resources);
        };
        await Denied(() => f.Redeem(Call("get_stock_items", new { id }), "gateway"));
    }
}
