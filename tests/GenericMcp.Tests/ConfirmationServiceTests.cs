using GenericMcp.Core.Confirmation;

namespace GenericMcp.Tests;

/// <summary>确认令牌服务测试：签名、绑定（用户/工具/参数/租户）、过期与一次性消费。</summary>
public class ConfirmationServiceTests
{
    private const string Secret = "unit-test-secret-0123456789abcdef0123456789abcdef";

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static (ConfirmationService Service, FakeTimeProvider Time) Create()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-22T00:00:00Z"));
        var service = new ConfirmationService(
            new ConfirmationOptions { Secret = Secret, TtlSeconds = 120 },
            time);
        return (service, time);
    }

    [Fact]
    public void Validate_ValidToken_ReturnsConfirmationId()
    {
        var (service, _) = Create();
        var token = service.CreateToken("user-1", "delete_orders", "{\"id\":1}", "tenant-a");

        var result = service.ValidateAndConsume(token, "user-1", "delete_orders", "{\"id\":1}", "tenant-a");

        Assert.True(result.IsValid);
        Assert.Null(result.Reason);
        Assert.False(string.IsNullOrWhiteSpace(result.ConfirmationId));
    }

    [Fact]
    public void Validate_ExpiredToken_Rejected()
    {
        var (service, time) = Create();
        var token = service.CreateToken("user-1", "delete_orders", "{\"id\":1}", "tenant-a");
        time.UtcNow = time.UtcNow.AddSeconds(121);

        var result = service.ValidateAndConsume(token, "user-1", "delete_orders", "{\"id\":1}", "tenant-a");

        Assert.False(result.IsValid);
        Assert.Contains("过期", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReplayedToken_RejectedAfterFirstUse()
    {
        var (service, _) = Create();
        var token = service.CreateToken("user-1", "delete_orders", "{\"id\":1}", "tenant-a");

        var first = service.ValidateAndConsume(token, "user-1", "delete_orders", "{\"id\":1}", "tenant-a");
        var second = service.ValidateAndConsume(token, "user-1", "delete_orders", "{\"id\":1}", "tenant-a");

        Assert.True(first.IsValid);
        Assert.False(second.IsValid);
        Assert.Contains("已被使用", second.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_TamperedSignature_Rejected()
    {
        var (service, _) = Create();
        var token = service.CreateToken("user-1", "delete_orders", "{\"id\":1}", "tenant-a");
        var dot = token.IndexOf('.');
        var last = token[^1] == 'A' ? 'B' : 'A';
        var tampered = token[..dot] + "." + token[(dot + 1)..^1] + last;

        var result = service.ValidateAndConsume(tampered, "user-1", "delete_orders", "{\"id\":1}", "tenant-a");

        Assert.False(result.IsValid);
        Assert.Contains("签名", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_NonCanonicalSignature_DoesNotConsumeOriginal()
    {
        var (service, _) = Create();
        var token = service.CreateToken("user-1", "delete_orders", "{}", "tenant-a");

        var padded = service.ValidateAndConsume(token + "=", "user-1", "delete_orders", "{}", "tenant-a");
        Assert.False(padded.IsValid);
        Assert.True(service.ValidateAndConsume(token, "user-1", "delete_orders", "{}", "tenant-a").IsValid);
    }

    [Fact]
    public void Validate_TamperedPayload_Rejected()
    {
        var (service, _) = Create();
        var token = service.CreateToken("user-1", "delete_orders", "{\"id\":1}", "tenant-a");
        var dot = token.IndexOf('.');
        var payload = token[..dot];
        var flipped = (payload[0] == 'e' ? 'f' : 'e') + payload[1..];

        var result = service.ValidateAndConsume(
            flipped + token[dot..], "user-1", "delete_orders", "{\"id\":1}", "tenant-a");

        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("user-2", "delete_orders", "{\"id\":1}", "tenant-a", "用户")]
    [InlineData("user-1", "update_orders", "{\"id\":1}", "tenant-a", "工具")]
    [InlineData("user-1", "delete_orders", "{\"id\":2}", "tenant-a", "参数")]
    [InlineData("user-1", "delete_orders", "{\"id\":1}", "tenant-b", "租户")]
    public void Validate_BindingMismatch_Rejected(
        string userId, string toolName, string parameters, string? tenantId, string expectedReason)
    {
        var (service, _) = Create();
        var token = service.CreateToken("user-1", "delete_orders", "{\"id\":1}", "tenant-a");

        var result = service.ValidateAndConsume(token, userId, toolName, parameters, tenantId);

        Assert.False(result.IsValid);
        Assert.Contains(expectedReason, result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-token")]
    [InlineData("a.b.c")]
    [InlineData("!!!.???")]
    public void Validate_MalformedToken_Rejected(string? token)
    {
        var (service, _) = Create();

        var result = service.ValidateAndConsume(token, "user-1", "delete_orders", "{}", null);

        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    public void Constructor_RejectsShortSecret()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new ConfirmationService(new ConfirmationOptions { Secret = "too-short" }));
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(900, true)]
    [InlineData(901, false)]
    public void Options_Validate_ChecksTtlRange(int ttlSeconds, bool valid)
    {
        var options = new ConfirmationOptions { Secret = Secret, TtlSeconds = ttlSeconds };

        if (valid)
        {
            options.Validate();
        }
        else
        {
            Assert.Throws<InvalidOperationException>(options.Validate);
        }
    }
}
