using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.Extensions.Configuration;

namespace GenericMcp.Delegation.Tests;

public sealed class ContractTests
{
    [Fact]
    public async Task CatalogSnapshotOfDirectReads()
    {
        var reads = Delegation.Reads.Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(reads.Length, reads.Distinct(StringComparer.Ordinal).Count());
        Assert.All(reads, name => Assert.False(Delegation.Write(name)));
        if (Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(Path.Combine(output, "delegation.json"),
                JsonSerializer.Serialize(reads), TestContext.Current.CancellationToken);
        }
    }

    private static string Key() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private static Rule Order => new("order", "order-mcp", "order__check_order", "order.check", "orderId", "get_orders");

    [Fact]
    public void OldKeyCanReadButNeverReencryptPreviousEnvelopes()
    {
        var key = Key();
        var old = new Vault(key);
        var active = new Vault(Key(), key);
        var secret = Key();
        var sealedText = old.Seal("session/1", secret);
        Assert.DoesNotContain(secret, sealedText);
        Assert.Equal(secret, active.Open<string>("session/1", sealedText));
        Assert.ThrowsAny<CryptographicException>(() => active.Open<string>("session/2", sealedText));
        Assert.Throws<KeyNotFoundException>(() => old.Open<string>("session/1", active.Seal("session/1", secret)));
        Assert.NotEqual(sealedText, old.Seal("session/1", secret));
    }

    [Fact]
    public void ReadinessAdvertisesOnlyConfiguredKeyIds()
    {
        var current = Key();
        var previous = Key();
        var ring = new Vault(current, previous);
        Assert.Equal(2, ring.KeyIds.Count());
        Assert.Contains(Vault.Hash(current), ring.KeyIds);
        Assert.Contains(Vault.Hash(previous), ring.KeyIds);
        Assert.DoesNotContain(current, ring.KeyIds);
        Assert.DoesNotContain(Vault.Hash(previous), new Vault(current).KeyIds);
    }

    [Fact]
    public void ConfirmationBindsAllFieldsAndIgnoresDictionaryOrder()
    {
        static string Fingerprint(string source) => Delegation.Fingerprint(JsonSerializer.Deserialize<JsonElement>(source));
        var first = Fingerprint("""{"arguments":{"a":2,"b":3},"requestState":"ref","inputResponses":{"ok":false}}""");
        Assert.Equal(first, Fingerprint("""{"arguments":{"b":3,"a":2},"requestState":"ref","inputResponses":{"ok":false}}"""));
        Assert.NotEqual(first, Fingerprint("""{"arguments":{"a":2,"b":3},"requestState":"ref","inputResponses":{"ok":true}}"""));
        Assert.NotEqual(first, Fingerprint("""{"arguments":{"a":2,"b":3},"inputResponses":{"ok":false}}"""));
        Assert.NotEqual(first, Fingerprint("""{"arguments":{"a":5,"b":3},"requestState":"ref","inputResponses":{"ok":false}}"""));
    }

    [Fact]
    public void PolicyRequiresTheExactResourceAndWorkload()
    {
        var rule = Order;
        rule.Validate();
        var id = Guid.NewGuid().ToString();
        var key = Key();
        var call = JsonSerializer.SerializeToElement(new { name = "get_orders", arguments = new { id } });
        Rule.VerifyProof(key, key);
        rule.Verify(call, id);
        Assert.Throws<Rejected>(() => rule.Verify(call, Guid.NewGuid().ToString()));
        Assert.Throws<Rejected>(() => Rule.VerifyProof(Key(), key));
        var extra = JsonSerializer.SerializeToElement(new { name = "get_orders", arguments = new { id, select = "*" } });
        Assert.Throws<Rejected>(() => rule.Verify(extra, id));
        Assert.Throws<InvalidOperationException>(() => (rule with { Target = "run_sql" }).Validate());
        Assert.Throws<InvalidOperationException>(() => (rule with { Service = "generic" }).Validate());
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Rule>("""{"url":"https://example.invalid"}"""));
    }

    [Theory]
    [InlineData("get_order_operation")]
    [InlineData("get_")]
    [InlineData("get_products\n")]
    [InlineData("delete_products")]
    [InlineData("list_products")]
    [InlineData("describe_table")]
    public void UnsupportedTargetsAreRejected(string target) =>
        Assert.Throws<InvalidOperationException>(() => (Order with { Target = target }).Validate());

    [Fact]
    public void MetadataRequiresApprovedTableAndExactArguments()
    {
        var rule = new Rule("review", "review-mcp", "review__schema", "review.read", "resource",
            "describe_table", "inventory");
        rule.Validate();
        var parameters = JsonSerializer.SerializeToElement(new { name = "describe_table",
            arguments = new { tableName = "inventory" } });
        rule.Verify(parameters, "inventory");
        Assert.Throws<Rejected>(() => rule.Verify(parameters, "orders"));
        Assert.Throws<Rejected>(() => rule.Verify(JsonSerializer.SerializeToElement(new
            { name = "describe_table", arguments = new { tableName = "orders" } }), "inventory"));
        Assert.Throws<InvalidOperationException>(() => (rule with { Table = "../orders" }).Validate());
        Assert.Throws<InvalidOperationException>(() => (rule with { Target = "get_inventory" }).Validate());
    }

    [Fact]
    public void WorkloadCanRegisterTwoPoliciesButNotDuplicateToolsOrShareKeys()
    {
        var read = new Rule("inventory", "inventory-mcp", "inventory__verify", "inventory.read", "sku", "get_products");
        var second = read with { Tool = "inventory__lookup", Target = "get_stock" };
        var key = Key();
        void Validate(params Rule[] rules)
        {
            var values = new Dictionary<string, string?> {
                ["ISSUER"]="https://example.invalid", ["RESOURCE"]="https://example.invalid/mcp",
                ["AUTH_URL"]="https://auth.invalid", ["GATEWAY"]="https://gateway.invalid",
                ["GENERIC"]="https://generic.invalid", ["WEB_CLIENT"]="app", ["EXCHANGE_CLIENT"]="exchange",
                ["EXCHANGE_SECRET"]=Key(), ["SEAL_KEY"]=Key(), ["ANON_KEY"]=Key(),
                ["INVENTORY_WORKLOAD_KEY"]=key, ["WORKLOAD_KEY"]=key, ["RULES"]=JsonSerializer.Serialize(rules)
            };
            new Settings(new ConfigurationBuilder().AddInMemoryCollection(values).Build()).Validate();
        }
        Validate(read,second);
        var id = Guid.NewGuid().ToString();
        var request = JsonSerializer.SerializeToElement(new { name = "get_products", arguments = new { id } });
        read.Verify(request,id);
        Assert.Throws<Rejected>(() => second.Verify(request,id));
        Assert.NotEqual(read.Version,second.Version);
        Assert.NotEqual(read.Version,(read with { Target = "get_stock" }).Version);
        Assert.Throws<InvalidOperationException>(() => Validate(read,second with { Tool = read.Tool }));
        Assert.Throws<InvalidOperationException>(() => Validate(read,Order));
    }

    [Fact]
    public void RequiredScopesAreExactAndWithdrawalIsEffective()
    {
        var user = new Login("principal", "login", "subject", 100, "generic.read order.check generic.write", true, true);
        Assert.True(Order.Allows(user));
        Assert.True(user.CanWrite);
        Assert.False(Order.Allows(user with { Pilot = false }));
        Assert.False(Order.Allows(user with { Scope = "generic.read order.check.more" }));
        Assert.False((user with { Writer = false }).CanWrite);
        Assert.False((user with { Scope = "generic.read" }).CanWrite);
    }
}
