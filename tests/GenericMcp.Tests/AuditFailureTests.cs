using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.RateLimiting;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

public sealed class AuditFailureTests
{
    internal sealed class Sink(bool failIntent = false) : IDurableAuditSink
    {
        public List<AuditRecord> Events { get; } = [];
        public bool FailResult { get; set; } = true;
        public List<AuditRecord> Persisted { get; } = [];
        public Task WriteAsync(AuditRecord record, CancellationToken ct)
        {
            Events.Add(record);
            if ((record.Phase == "result" && FailResult) || (record.Phase == "intent" && failIntent))
                throw new IOException("sensitive detail");
            Persisted.Add(record);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ReadResultGapDoesNotReplayOrSuppressSubsequentReads()
    {
        var sink = new Sink();
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        var guard = new ToolGuard(sink, limiter);
        var calls = 0;
        Task<int> Read() => guard.RunAsync("get_orders", null, false, _ => Task.FromResult(++calls),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, await Read());
        Assert.Empty(sink.Persisted);
        sink.FailResult = false;
        Assert.Equal(2, await Read());
        Assert.Equal(2, calls);
        Assert.Equal(2, sink.Events.Count);
        Assert.All(sink.Events, e => Assert.True(e.Success));
        var recovered = Assert.Single(sink.Persisted);
        Assert.Equal(sink.Events[1].CallId, recovered.CallId);
        Assert.NotEqual(sink.Events[0].CallId, recovered.CallId);
    }

    [Fact]
    public async Task IntentFailureBlocksWrite()
    {
        var sink = new Sink(true);
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        var executed = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ToolGuard(sink, limiter).RunAsync("update_orders", null, true,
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
        var result = await new ToolGuard(sink, limiter).RunAsync("update_orders", null, true,
            _ => Task.FromResult("committed"), TestContext.Current.CancellationToken, "test-nonce");
        Assert.Equal("committed", result);
        Assert.Equal(2, sink.Events.Count);
        Assert.Equal(sink.Events[0].CallId, sink.Events[1].CallId);
        Assert.True(sink.Events[1].Success);
        Assert.All(sink.Events, e => Assert.NotEqual("test-nonce", e.ConfirmationId));
    }

    [Fact]
    public async Task AuditErrorsNeverMaskOriginalException()
    {
        var sink = new Sink();
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new ToolGuard(sink, limiter).RunAsync("tools/denied", null, false,
                _ => Task.FromException<string>(new UnauthorizedAccessException("sensitive detail")),
                TestContext.Current.CancellationToken));
        Assert.Equal("denied", Assert.Single(sink.Events).Error);
    }
}
