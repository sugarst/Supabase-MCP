using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace GenericMcp.Core.RateLimiting;

/// <summary>限流配置，绑定 <c>RateLimit</c> 配置节。</summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    /// <summary>是否启用限流。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>每个用户每分钟允许的调用次数（滑动窗口）。</summary>
    public int PermitsPerMinute { get; set; } = 60;

    /// <summary>全局最大并发调用数，超出立即拒绝，不排队。</summary>
    public int MaxConcurrent { get; set; } = 8;

    public void Validate()
    {
        if (PermitsPerMinute is <= 0 or > 10_000)
        {
            throw new InvalidOperationException("RateLimit:PermitsPerMinute 必须在 1–10000 之间。");
        }

        if (MaxConcurrent is <= 0 or > 1_000)
        {
            throw new InvalidOperationException("RateLimit:MaxConcurrent 必须在 1–1000 之间。");
        }
    }
}

/// <summary>
/// 限流许可：持有期间占用一个并发名额，Dispose 时归还。
/// 刻意命名为 <c>ToolRateLimitLease</c>，避免与 BCL 的
/// <c>System.Threading.RateLimiting.RateLimitLease</c> 在同时引入两个命名空间时产生歧义。
/// </summary>
public sealed class ToolRateLimitLease : IDisposable
{
    private readonly SemaphoreSlim? _concurrency;
    private bool _disposed;

    internal ToolRateLimitLease(bool isAcquired, TimeSpan retryAfter, SemaphoreSlim? concurrency)
    {
        IsAcquired = isAcquired;
        RetryAfter = retryAfter;
        _concurrency = concurrency;
    }

    /// <summary>是否获得许可。</summary>
    public bool IsAcquired { get; }

    /// <summary>被拒时建议的重试等待时间。</summary>
    public TimeSpan RetryAfter { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _concurrency?.Release();
    }
}

/// <summary>工具级限流接口，按调用者分区。</summary>
public interface IRateLimiter
{
    /// <summary>为指定 key（通常是用户 ID）申请一次调用许可。</summary>
    ValueTask<ToolRateLimitLease> AcquireAsync(string key, CancellationToken ct = default);
}

/// <summary>
/// 基于 <see cref="PartitionedRateLimiter{TResource}"/> 的实现：
/// 每用户滑动窗口频率限制 + 全局并发上限（不排队，超出即拒）。
/// </summary>
public sealed class ToolRateLimiter : IRateLimiter, IDisposable
{
    private readonly RateLimitOptions _options;
    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly SemaphoreSlim _concurrency;

    public ToolRateLimiter(IOptions<RateLimitOptions> options)
    {
        _options = options.Value;
        _options.Validate();

        _limiter = PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = _options.PermitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0,
                AutoReplenishment = true
            }));

        _concurrency = new SemaphoreSlim(_options.MaxConcurrent, _options.MaxConcurrent);
    }

    public async ValueTask<ToolRateLimitLease> AcquireAsync(string key, CancellationToken ct = default)
    {
        if (!_options.Enabled)
        {
            return new ToolRateLimitLease(true, TimeSpan.Zero, concurrency: null);
        }

        using var rateLease = await _limiter.AcquireAsync(key, 1, ct);
        if (!rateLease.IsAcquired)
        {
            var retryAfter = rateLease.TryGetMetadata(MetadataName.RetryAfter, out var metadata)
                ? metadata
                : TimeSpan.FromSeconds(1);

            return new ToolRateLimitLease(false, retryAfter, concurrency: null);
        }

        // 并发上限：立即返回，不排队，避免请求堆积
        if (!await _concurrency.WaitAsync(0, ct))
        {
            return new ToolRateLimitLease(false, TimeSpan.FromSeconds(1), concurrency: null);
        }

        return new ToolRateLimitLease(true, TimeSpan.Zero, _concurrency);
    }

    public void Dispose()
    {
        _limiter.Dispose();
        _concurrency.Dispose();
    }
}
