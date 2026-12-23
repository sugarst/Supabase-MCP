using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.RateLimiting;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

public sealed class AuditFailureTests
{
    private sealed class Sink(bool failIntent = false) : IDurableAuditSink
    {
        public List<AuditRecord> Events { get; } = [];
        public Task WriteAsync(AuditRecord record, CancellationToken ct)
        {
            Events.Add(record);
            if (record.Phase == "result" || failIntent) throw new IOException("sensitive detail");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task IntentFailureBlocksWrite()
    {
        var sink = new Sink(true);
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        var executed = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ToolGuard(sink, limiter).RunAsync("update_orders", null, "secret", true,
                _ => { executed = true; return Task.FromResult("ok"); },
                TestContext.Current.CancellationToken, "test-nonce"));
        Assert.False(executed);
        Assert.DoesNotContain("sensitive", error.Message);
        Assert.Equal("intent", Assert.Single(sink.Events).Phase);
    }

    [Fact]
    public async Task ResultSinkFailureCannotInvalidateSuccessfulWrite()
    {
        var sink = new Sink();
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        var result = await new ToolGuard(sink, limiter).RunAsync("update_orders", null, "secret", true,
            _ => Task.FromResult("committed"), TestContext.Current.CancellationToken, "test-nonce");
        Assert.Equal("committed", result);
        Assert.Equal(2, sink.Events.Count);
        Assert.Equal(sink.Events[0].CallId, sink.Events[1].CallId);
        Assert.True(sink.Events[1].Success);
        Assert.All(sink.Events, e => { Assert.Null(e.Parameters); Assert.NotEqual("test-nonce", e.ConfirmationId); });
    }

    [Fact]
    public async Task AuditErrorsNeverMaskOriginalException()
    {
        var sink = new Sink();
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new ToolGuard(sink, limiter).RunAsync("tools/denied", null, null, false,
                _ => Task.FromException<string>(new UnauthorizedAccessException("sensitive detail")),
                TestContext.Current.CancellationToken));
        Assert.Equal("denied", Assert.Single(sink.Events).Error);
    }
}
