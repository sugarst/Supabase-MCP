using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Delegation;

namespace GenericMcp.Delegation.Tests;

public sealed class ContractTests
{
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
