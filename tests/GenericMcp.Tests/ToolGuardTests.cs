using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.RateLimiting;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

/// <summary>
/// 工具守卫测试：验证审计记录（成功/失败/限流）与限流行为。
/// </summary>
public class ToolGuardTests
{
    private sealed class CollectingAuditSink : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private static ToolRateLimiter CreateLimiter(int permitsPerMinute, int maxConcurrent = 8) =>
        new(Options.Create(new RateLimitOptions
        {
            Enabled = true,
            PermitsPerMinute = permitsPerMinute,
            MaxConcurrent = maxConcurrent
        }));

    [Fact]
    public async Task DurationMetric_OnlyExposesToolAndClassifiedOutcome()
    {
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        listener.InstrumentPublished = (instrument, receiver) =>
        {
            if (instrument.Meter.Name == "GenericMcp.Core" && instrument.Name == "mcp.tool.duration")
                receiver.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            var fields = tags.ToArray();
            if (fields.Any(t => t.Key == "tool" && Equals(t.Value, "metric_probe")))
                events.Enqueue(string.Join(",", fields.Select(t => $"{t.Key}={t.Value}")));
        });
        listener.Start();
        using var limiter = CreateLimiter(1);
        var guard = new ToolGuard(new CollectingAuditSink(), limiter);
        var ct = TestContext.Current.CancellationToken;
        await guard.RunAsync("metric_probe", null, true, _ => Task.FromResult("secret"), ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.RunAsync("metric_probe", null, true, _ => Task.FromResult("secret"), ct));
        Assert.Equal(["tool=metric_probe,outcome=ok", "tool=metric_probe,outcome=rate_limited"], events.ToArray());
    }

    [Fact]
    public async Task RunAsync_WritesSuccessAudit()
    {
        var sink = new CollectingAuditSink();
        using var limiter = CreateLimiter(60);
        var guard = new ToolGuard(sink, limiter);

        var result = await guard.RunAsync(
            "run_sql",
            principal: null,
            rateLimited: false,
            action: _ => Task.FromResult("ok"),
            ct: TestContext.Current.CancellationToken);

        Assert.Equal("ok", result);

        var record = Assert.Single(sink.Records);
        Assert.True(record.Success);
        Assert.Equal("run_sql", record.ToolName);
        Assert.Null(record.Error);
    }

    [Fact]
    public async Task RunAsync_WritesFailureAuditAndRethrows()
    {
        var sink = new CollectingAuditSink();
        using var limiter = CreateLimiter(60);
        var guard = new ToolGuard(sink, limiter);

        Func<CancellationToken, Task<string>> boom = _ => throw new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.RunAsync("run_sql", principal: null, rateLimited: false, action: boom,
                ct: TestContext.Current.CancellationToken));

        var record = Assert.Single(sink.Records);
        Assert.False(record.Success);
        Assert.Equal("failed", record.Error);
    }

    [Fact]
    public async Task RunAsync_RejectsWhenRateLimitExceeded()
    {
        var sink = new CollectingAuditSink();
        using var limiter = CreateLimiter(permitsPerMinute: 1);
        var guard = new ToolGuard(sink, limiter);
        var ct = TestContext.Current.CancellationToken;

        // 第一次通过
        await guard.RunAsync("run_sql", null, rateLimited: true, _ => Task.FromResult("ok"), ct);

        // 第二次应被限流
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            guard.RunAsync("run_sql", null, rateLimited: true, _ => Task.FromResult("ok"), ct));

        Assert.Contains("频繁", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, sink.Records.Count);
        Assert.False(sink.Records[1].Success);
        Assert.Contains("rate_limited", sink.Records[1].Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_RejectsWhenConcurrencyExceeded()
    {
        var sink = new CollectingAuditSink();
        using var limiter = CreateLimiter(permitsPerMinute: 100, maxConcurrent: 1);
        var guard = new ToolGuard(sink, limiter);
        var ct = TestContext.Current.CancellationToken;

        // 占用唯一并发名额
        var release = new TaskCompletionSource();
        var running = guard.RunAsync(
            "run_sql",
            null,
            rateLimited: true,
            action: async actionCt =>
            {
                await release.Task.WaitAsync(actionCt);
                return "ok";
            },
            ct: ct);

        try
        {
            // 并发已满，第二次应立即被拒
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                guard.RunAsync("run_sql", null, rateLimited: true, _ => Task.FromResult("ok"), ct));
        }
        finally
        {
            release.SetResult();
            await running;
        }
    }

    [Fact]
    public async Task RunAsync_DoesNotLimitWhenDisabled()
    {
        var sink = new CollectingAuditSink();
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions { Enabled = false }));
        var guard = new ToolGuard(sink, limiter);
        var ct = TestContext.Current.CancellationToken;

        for (var i = 0; i < 5; i++)
        {
            await guard.RunAsync("run_sql", null, rateLimited: true, _ => Task.FromResult("ok"), ct);
        }

        Assert.Equal(5, sink.Records.Count);
        Assert.All(sink.Records, r => Assert.True(r.Success));
    }

    [Fact]
    public void AuditContractDoesNotAcceptParameters()
    {
        Assert.Null(typeof(AuditRecord).GetProperty("Parameters"));
        Assert.DoesNotContain(typeof(ToolGuard).GetMethods().SelectMany(m => m.GetParameters()),
            parameter => parameter.Name == "parameters");
    }

    [Fact]
    public void RateLimitOptions_RejectsInvalidValues()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new RateLimitOptions { PermitsPerMinute = 0 }.Validate());

        Assert.Throws<InvalidOperationException>(() =>
            new RateLimitOptions { MaxConcurrent = 0 }.Validate());
    }
}
