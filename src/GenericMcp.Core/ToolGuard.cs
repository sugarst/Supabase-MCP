using System.Diagnostics;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;

namespace GenericMcp.Core;

/// <summary>
/// 工具调用守卫：统一处理限流与审计，让工具方法只关注业务逻辑。
/// <para>
/// 审计保证"谁调了什么、参数摘要、耗时、结果"可追溯；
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
    /// <param name="parameters">参数摘要来源，内部会截断与单行化。</param>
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
        var summary = AuditRecord.Summarize(parameters);
        var userId = principal?.UserId;
        var tenantId = principal?.TenantId;

        ToolRateLimitLease? lease = null;
        if (rateLimited)
        {
            lease = await rateLimiter.AcquireAsync(userId ?? "anonymous", ct);
            if (!lease.IsAcquired)
            {
                var retryAfter = lease.RetryAfter;

                await audit.WriteAsync(
                    new AuditRecord(
                        toolName,
                        userId,
                        tenantId,
                        summary,
                        Success: false,
                        ElapsedMs(started),
                        $"rate limited (retry after {retryAfter.TotalSeconds:F0}s)",
                        DateTimeOffset.UtcNow,
                        confirmationId),
                    ct);

                throw new InvalidOperationException(
                    $"调用过于频繁，请 {retryAfter.TotalSeconds:F0} 秒后重试。");
            }
        }

        try
        {
            var result = await action(ct);

            await audit.WriteAsync(
                new AuditRecord(
                    toolName,
                    userId,
                    tenantId,
                    summary,
                    Success: true,
                    ElapsedMs(started),
                    Error: null,
                    DateTimeOffset.UtcNow,
                    confirmationId),
                ct);

            return result;
        }
        catch (Exception ex)
        {
            await audit.WriteAsync(
                new AuditRecord(
                    toolName,
                    userId,
                    tenantId,
                    summary,
                    Success: false,
                    ElapsedMs(started),
                    ex.Message,
                    DateTimeOffset.UtcNow,
                    confirmationId),
                ct);

            throw;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private static long ElapsedMs(long started) =>
        (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
