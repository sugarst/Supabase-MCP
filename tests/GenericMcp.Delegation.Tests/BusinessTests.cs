using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GenericMcp.Delegation;
using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed partial class HttpContractTests
{
    private static ReleasePolicy Business => JsonSerializer.Deserialize<ReleasePolicy>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "business-policy.json")), ReleasePolicy.Json)!;

    private static async Task<HttpFixture> Activate(int revision = 2, HttpFixture? previous = null, bool review = false,
        bool twoRows = false)
    {
        var file = Path.GetTempFileName();
        try
        {
            var profile = Business;
            if (!review) profile.Metadata!.Remove("lab_inventory");
            profile = profile with
            {
                Revision = revision,
                Rules = profile.Rules.Where(r => (review || r.Service != "review") &&
                    (revision != 3 || r.Service != "inventory")).ToArray()
            };
            if (twoRows)
                profile = profile with { Rules = profile.Rules.Select(r => r.Service != "review" ? r :
                    r.Tool == "review__visible" ? r with { Tool = "review__order_seen", From = "orderId" } :
                    r with { Tool = "review__stock_seen", From = "itemId", Target = "get_stock_items", To = "id", Table = null }).ToArray() };
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(profile, ReleasePolicy.Json), Ct);
            var f = await Start(mode: "enforce", policy: file, previous: previous);
            if (previous == null)
            {
                f.Scope = "generic.read order.check inventory.read inventory.check inventory.export review.read";
                await Post(f, "/link", LinkBody, 204);
            }
            return f;
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("inventory.check", true)]
    [InlineData("inventory.read", true)]
    [InlineData("inventory.read inventory.check", false)]
    [InlineData("inventory.read inventory.check inventory.export order.check", true)]
    public async Task ExactDirectoryUsesBothResourceAndBusinessPermissions(string extra, bool pilot)
    {
        await using var f = await Activate();
        f.Scope = "generic.read " + extra;
        f.Pilot = pilot;
        var registered = Business.Direct.Select(t => t.Tool).Concat(Business.Rules.Select(t => t.Tool)).ToArray();
        f.GatewayContent = () => new StringContent(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 9, result = new { tools = registered.Select(name => new { name }) }
        }), Encoding.UTF8, "application/json");
        using var response = await f.Client.PostAsJsonAsync("/mcp", ListRequest, Ct);
        response.EnsureSuccessStatusCode();
        var directory = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var names = directory.Field("result").Field("tools").EnumerateArray().Select(t => t.Need("name")).Order().ToArray();
        var expected = HttpFixture.Reads.Select(t => "generic__" + t).ToList();
        if (extra.Contains("inventory.read"))
        {
            expected.AddRange(["generic__get_stock_items", "generic__list_stock_items", "generic__count_stock_items"]);
            if (extra.Contains("inventory.export")) expected.Add("generic__export_stock_items_csv");
            if (pilot && extra.Contains("inventory.check")) expected.Add("inventory__check_stock");
        }
        if (pilot && extra.Contains("order.check")) expected.Add("order__check_order");
        Assert.Equal(expected.Order(), names);
        Assert.Equal(extra.Contains("inventory.read"), f.Queries.Single().Resources.Contains("public.stock_items"));
        await Post(f, "/mcp", Call("inventory__check_stock", new { itemId = Guid.NewGuid(), quantity = 1 }),
            expected.Contains("inventory__check_stock") ? 200 : 403);
    }

    [Fact]
    public async Task InventoryProofSubjectAndSingleArgumentAreBoundBeforeConsumption()
    {
        await using var f = await Activate();
        var id = Guid.NewGuid();
        var read = Call("get_stock_items", new { id });
        await Post(f, "/mcp", Call("inventory__check_stock", new { itemId = id, quantity = 1 }), 200);
        await Denied(() => f.Redeem(read, "order"));
        await Denied(() => f.Redeem(read, "inventory", f.ReviewProof));
        await Denied(() => f.Redeem(read, "inventory", subject: "other"));
        await Denied(() => f.Redeem(Call("get_orders", new { id }), "inventory"));
        await Denied(() => f.Redeem(Call("get_stock_items", new { id, quantity = 1 }), "inventory"));
        await Denied(() => f.Redeem(Call("get_stock_items", new { id = Guid.NewGuid() }), "inventory"));
        Assert.Equal("data-only", await f.Redeem(read, "inventory"));
        Assert.Equal(["generic__get_stock_items"], f.LastContext!.Tools);
        Assert.Equal(["public.stock_items"], f.LastContext.Resources);
        await Denied(() => f.Redeem(read, "inventory"));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("check")]
    [InlineData("pilot")]
    [InlineData("resource")]
    public async Task RecheckPermissionsAfterIssue(string revoke)
    {
        await using var f = await Activate();
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("inventory__check_stock", new { itemId = id, quantity = 1 }), 200);
        if (revoke == "pilot") f.Pilot = false;
        else if (revoke == "resource") f.Capability = q => new(q.ReleaseId, q.Tools, []);
        else f.Scope = f.Scope.Replace("inventory." + revoke, "");
        await Denied(() => f.Redeem(Call("get_stock_items", new { id }), "inventory"));
    }

    [Fact]
    public async Task TwoToolsOnOneServiceCannotSwapRulesOrMetadataTables()
    {
        await using var f = await Activate(review: true);
        var id = Guid.NewGuid();
        var describe = Call("describe_table", new { tableName = "lab_inventory" });
        var read = Call("get_orders", new { id });
        await Post(f, "/mcp", Call("review__schema", new { resource = "orders" }), 400);
        await Post(f, "/mcp", Call("review__schema", new { resource = "lab_inventory" }), 200);
        await Denied(() => f.Redeem(read, "review"));
        await Denied(() => f.Redeem(Call("describe_table", new { tableName = "orders" }), "review"));
        Assert.Equal("data-only", await f.Redeem(describe, "review"));
        Assert.Equal(["public.lab_inventory"], f.LastContext!.Resources);
        await Post(f, "/mcp", Call("review__visible", new { item = id }), 200);
        await Denied(() => f.Redeem(describe, "review"));
        Assert.Equal("data-only", await f.Redeem(read, "review"));
        f.Capability = q => new(q.ReleaseId, q.Tools, ["public.orders"]);
        await Post(f, "/mcp", Call("review__schema", new { resource = "lab_inventory" }), 403);
    }

    [Theory]
    [InlineData("order_seen", "orderId", "get_orders", "get_stock_items")]
    [InlineData("stock_seen", "itemId", "get_stock_items", "get_orders")]
    public async Task SharedWorkloadDoesNotShareRowGrants(string tool, string field, string target, string other)
    {
        await using var f = await Activate(review: true, twoRows: true);
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("review__" + tool, new Dictionary<string, Guid> { [field] = id }), 200);
        await Denied(() => f.Redeem(Call(other, new { id }), "review"));
        await Denied(() => f.Redeem(Call(target, new { id = Guid.NewGuid() }), "review"));
        await Denied(() => f.Redeem(Call(target, new { id, extra = true }), "review"));
        Assert.Equal("data-only", await f.Redeem(Call(target, new { id }), "review"));
        await Denied(() => f.Redeem(Call(target, new { id }), "review"));
    }

    [Fact]
    public void SelectionSurvivesOnlyWhileTheApprovedToolAndResourceStayAvailable()
    {
        var policy = Business;
        var resources = new[] { "public.orders", "public.stock_items" };
        var live = new Decision(policy.Direct.Select(t => t.Tool).Concat(policy.Rules.Select(t => t.Tool))
            .ToHashSet(StringComparer.Ordinal), resources, 2);
        var available = TokenRight.Available(policy, live);
        string[] names = ["inventory__check_stock", "order__check_order"];
        var selected = available.Where(t => names.Contains(t.Name)).ToArray();
        Assert.Equal(names, selected.Select(t => t.Name));
        TokenRight.Validate(selected, available);
        var restricted = TokenRight.Restrict(live, selected, null);
        Assert.Equal(names, restricted.Tools.Order());
        foreach (var right in selected)
            Assert.Equal(right.Resources, TokenRight.Restrict(live, selected, right.Name).Resources);
        foreach (var name in new[] { "generic__get_orders", "generic__export_orders_csv",
                     "generic__get_stock_items", "generic__export_stock_items_csv" })
            Assert.Empty(TokenRight.Restrict(live, selected, name).Tools);

        var changed = live with { Epoch = 3, Resources = ["public.stock_items"] };
        Assert.Equal("inventory__check_stock", Assert.Single(TokenRight.Restrict(changed, selected, null).Tools));
        Assert.Throws<Rejected>(() => TokenRight.Validate(selected, TokenRight.Available(policy, changed)));
        Assert.Contains("generic__get_orders", live.Tools);
        var issue = new PersonalManagement.Issue("selection", Vault.Hash("revision-2"), selected);
        issue.Validate(Vault.Hash("revision-2"));
        Assert.Equal(409, Assert.Throws<Rejected>(() => (issue with { ReleaseDigest = null! }).Validate(null)).Status);
        Assert.Equal(409, Assert.Throws<Rejected>(() => (issue with { ReleaseDigest = "" }).Validate("")).Status);
        Assert.Equal(409, Assert.Throws<Rejected>(() => issue.Validate(Vault.Hash("revision-3"))).Status);
        var renewal = issue with { ReleaseDigest = Vault.Hash("revision-3"), Tools = [selected[0]] };
        renewal.Validate(Vault.Hash("revision-3"));
        TokenRight.Validate(renewal.Tools, TokenRight.Available(policy, changed));
    }

    [Fact]
    public async Task PartnerExitRevokesBothLookupsWithoutWithdrawingOtherServices()
    {
        await using var active = await Activate(review: true, twoRows: true);
        var id = Guid.NewGuid();
        var read = Call("get_orders", new { id });
        var order = Call("review__order_seen", new { orderId = id });
        var stock = Call("review__stock_seen", new { itemId = id });
        await Post(active, "/mcp", Call("review__order_seen", new { itemId = id }), 400);
        await Post(active, "/mcp", stock, 200);
        await Denied(() => active.Redeem(read, "review"));
        Assert.Equal("data-only", await active.Redeem(Call("get_stock_items", new { id }), "review"));
        await Post(active, "/mcp", order, 200);
        await using var retired = await Activate(4, active);
        await Denied(() => retired.Redeem(read, "review"));
        await Post(retired, "/mcp", order, 403);
        await Post(retired, "/mcp", stock, 403);
        await Post(retired, "/mcp", Call("generic__get_orders", new { id }), 200);
        Assert.Equal("data-only", await retired.Redeem(read, "gateway"));
        await Post(retired, "/mcp", Call("inventory__check_stock", new { itemId = id, quantity = 2 }), 200);
        Assert.Equal("data-only", await retired.Redeem(Call("get_stock_items", new { id }), "inventory"));
    }

    [Fact]
    public async Task TimedOutWorkloadReleasesReservationAndAllowsRecovery()
    {
        await using var f = await Activate();
        var id = Guid.NewGuid();
        var request = Call("order__check_order", new { orderId = id, expectedStatus = "paid" });
        f.OnForward = _ => throw new TaskCanceledException();
        await Post(f, "/mcp", request, 503);
        Assert.Equal(0, f.Reservations);
        f.OnForward = null;
        await Post(f, "/mcp", Call("inventory__check_stock", new { itemId = id, quantity = 2 }), 200);
        Assert.Equal("data-only", await f.Redeem(Call("get_stock_items", new { id }), "inventory"));
        await Post(f, "/mcp", request, 200);
        Assert.Equal("data-only", await f.Redeem(Call("get_orders", new { id })));
    }

    [Fact]
    public async Task RemovingOneServiceAndRollingBackNeverRevivesAnOldGrant()
    {
        await using var active = await Activate();
        var id = Guid.NewGuid();
        var request = Call("inventory__check_stock", new { itemId = id, quantity = 2 });
        var read = Call("get_stock_items", new { id });
        await Post(active, "/mcp", request, 200);
        await using var retired = await Activate(3, active);
        await Denied(() => retired.Redeem(read, "inventory"));
        await Post(retired, "/mcp", request, 403);
        await Post(retired, "/mcp", Call("generic__get_stock_items", new { id }), 200);
        Assert.Equal("data-only", await retired.Redeem(read, "gateway"));
        await Post(retired, "/mcp", Call("order__check_order", new { orderId = id, expectedStatus = "paid" }), 200);
        Assert.Equal("data-only", await retired.Redeem(Call("get_orders", new { id })));
        await using var rollback = await Activate(4, active);
        await Denied(() => rollback.Redeem(read, "inventory"));
        await Post(rollback, "/mcp", request, 200);
        Assert.Equal("data-only", await rollback.Redeem(read, "inventory"));
    }

    [Fact]
    public void RejectsLegacyKeysAndAmbiguousExchangePolicies()
    {
        var profile = Business;
        var rules = profile.Rules;
        var order = rules.Single(r => r.Service == "order");
        var schema = rules.Single(r => r.Table != null);
        foreach (var bad in new[] { order with { WorkloadKeyRef = "WORKLOAD_KEY" },
            order with { WorkloadKeyRef = "INVENTORY_WORKLOAD_KEY" }, schema with { Scope = "review.other" },
            schema with { Table = "anything" }, schema with { To = "id" } })
        {
            var invalid = profile with { Rules = rules.Select(r => r.Tool == bad.Tool ? bad : r).ToArray() };
            Assert.Throws<InvalidOperationException>(() => invalid.Validate());
        }
    }
}
