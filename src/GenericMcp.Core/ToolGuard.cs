using System.Diagnostics;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;

namespace GenericMcp.Core;

/// <summary>
/// 工具调用守卫：统一处理限流与审计，让工具方法只关注业务逻辑。
/// <para>
/// 审计记录调用标识、耗时和结果类别，排除参数与异常原文。
/// 限流避免单个用户或并发把数据库打满。
/// </para>
/// </summary>
public sealed class ToolGuard(IAuditSink audit, IRateLimiter rateLimiter)
{
    /// <summary>
    /// 执行工具逻辑并记录审计。
    /// </summary>
    /// <param name="toolName">工具名，写入审计记录。</param>
    /// <param name="principal">调用者身份，可为 null（未认证场景）。</param>
    /// <param name="parameters">保留接口兼容，默认不记录。</param>
    /// <param name="rateLimited">是否对该工具启用限流（run_sql 等重操作应启用）。</param>
    /// <param name="action">实际业务逻辑。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="confirmationId">写操作确认流水号（MRTR 确认通过后的 nonce），写入审计记录；读操作为 null。</param>
    /// <exception cref="InvalidOperationException">触发限流时抛出。</exception>
    public Task<string> RunAsync(
        string toolName,
        AuthenticatedPrincipal? principal,
        string? parameters,
        bool rateLimited,
        Func<CancellationToken, Task<string>> action,
        CancellationToken ct = default,
        string? confirmationId = null) =>
        RunAsync<string>(toolName, principal, parameters, rateLimited, action, ct, confirmationId);

    public async Task<T> RunAsync<T>(
        string toolName,
        AuthenticatedPrincipal? principal,
        string? parameters,
        bool rateLimited,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default,
        string? confirmationId = null)
    {
        var started = Stopwatch.GetTimestamp();
        using var span = ActivitySource.StartActivity("mcp.tool");
        span?.SetTag("mcp.tool.name", toolName);
        var userId = principal?.UserId;
        var reference = confirmationId is null ? null :
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(confirmationId)));
        var record = new AuditRecord(toolName, userId, principal?.TenantId, null, false, 0,
            null, DateTimeOffset.UtcNow, reference) { Issuer = principal?.Claims.FindFirst("iss")?.Value };

        using var lease = rateLimited ? await rateLimiter.AcquireAsync(userId ?? "anonymous", ct) : null;
        if (lease is { IsAcquired: false })
        {
            await ReportAsync(record with { Error = "rate_limited", DurationMs = ElapsedMs(started) });
            throw new InvalidOperationException($"调用过于频繁，请 {lease.RetryAfter.TotalSeconds:F0} 秒后重试。");
        }

        if (reference is not null && audit is IDurableAuditSink)
        {
            // Fail closed before consuming the confirmation or sending DML.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(AuditTimeout);
            try
            {
                await audit.WriteAsync(record with { Phase = "intent" }, deadline.Token).WaitAsync(deadline.Token);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                Failures.Add(1);
                span?.SetStatus(ActivityStatusCode.Error, "audit_unavailable");
                Duration.Record(ElapsedMs(started), new("tool", toolName), new("outcome", "audit_unavailable"));
                throw new InvalidOperationException("写入审计不可用，操作未执行。");
            }
        }

        T result;
        try
        {
            ct.ThrowIfCancellationRequested();
            result = await action(ct);
        }
        catch (Exception ex)
        {
            var code = ex switch
            {
                UnauthorizedAccessException => "denied",
                OperationCanceledException => "cancelled",
                _ => "failed"
            };
            span?.SetStatus(ActivityStatusCode.Error, code);
            await ReportAsync(record with { Error = reference is null ? code : "outcome_unknown",
                Timestamp = DateTimeOffset.UtcNow, DurationMs = ElapsedMs(started) });
            throw;
        }

        // Never reclassify completed business operations as failures if the audit sink fails.
        await ReportAsync(record with { Success = true, Timestamp = DateTimeOffset.UtcNow, DurationMs = ElapsedMs(started) });
        return result;
    }

    /// <summary>记录守卫执行前的身份拒绝或依赖故障，不读取请求参数。</summary>
    public Task ReportAccessFailureAsync(bool unavailable, AuthenticatedPrincipal? principal = null) =>
        ReportAsync(new AuditRecord("auth/access", principal?.UserId, principal?.TenantId, null, false,
            0, unavailable ? "unavailable" : "denied", DateTimeOffset.UtcNow)
            { Issuer = principal?.Claims.FindFirst("iss")?.Value });

    private static readonly ActivitySource ActivitySource = new("GenericMcp.Core");
    private static readonly System.Diagnostics.Metrics.Meter Meter = new("GenericMcp.Core");
    private static readonly System.Diagnostics.Metrics.Counter<long> Failures =
        Meter.CreateCounter<long>("mcp.audit.failures");
    private static readonly System.Diagnostics.Metrics.Histogram<double> Duration =
        Meter.CreateHistogram<double>("mcp.tool.duration", "ms");
    private static readonly TimeSpan AuditTimeout = TimeSpan.FromSeconds(2);

    private async Task ReportAsync(AuditRecord record)
    {
        var outcome = record.Success ? "ok" : record.Error ?? "failed";
        Duration.Record(record.DurationMs, new("tool", record.ToolName), new("outcome", outcome));
        using var deadline = new CancellationTokenSource(AuditTimeout);
        try
        {
            await audit.WriteAsync(record, deadline.Token).WaitAsync(deadline.Token);
        }
        catch (Exception)
        {
            Failures.Add(1);
            Activity.Current?.AddEvent(new ActivityEvent("audit.delivery_failed"));
            Trace.TraceWarning("MCP audit delivery failed call={0}", record.CallId);
        }
    }

    private static long ElapsedMs(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
