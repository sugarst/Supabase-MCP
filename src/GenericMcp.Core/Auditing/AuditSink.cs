using Microsoft.Extensions.Logging;

namespace GenericMcp.Core.Auditing;

/// <summary>
/// 工具调用审计记录。
/// <para>记录"谁在什么时候调了什么工具、参数摘要、耗时与结果"，用于安全追溯与用量分析。</para>
/// </summary>
/// <param name="ToolName">工具名（如 <c>run_sql</c>）。</param>
/// <param name="UserId">调用者用户 ID，未认证为 null。</param>
/// <param name="TenantId">租户 ID。</param>
/// <param name="Parameters">参数摘要（已截断与脱敏）。</param>
/// <param name="Success">是否成功。</param>
/// <param name="DurationMs">耗时（毫秒）。</param>
/// <param name="Error">失败原因摘要。</param>
/// <param name="Timestamp">发生时间（UTC）。</param>
/// <param name="ConfirmationId">写操作确认流水号（nonce）；读操作或未确认时为 null。</param>
public sealed record AuditRecord(
    string ToolName,
    string? UserId,
    string? TenantId,
    string? Parameters,
    bool Success,
    long DurationMs,
    string? Error,
    DateTimeOffset Timestamp,
    string? ConfirmationId = null)
{
    /// <summary>参数摘要最大长度，超出部分截断。</summary>
    public const int MaxParameterLength = 200;

    /// <summary>生成参数摘要：单行化并截断，避免审计日志被超长 SQL 淹没。</summary>
    public static string Summarize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= MaxParameterLength
            ? normalized
            : string.Concat(normalized.AsSpan(0, MaxParameterLength), "…");
    }
}

/// <summary>审计落地接口。默认实现写结构化日志；可替换为落库、消息队列等。</summary>
public interface IAuditSink
{
    /// <summary>写入一条审计记录。</summary>
    Task WriteAsync(AuditRecord record, CancellationToken ct = default);
}

/// <summary>
/// 默认审计实现：写结构化日志。
/// <para>成功用 Information，失败用 Warning，便于在日志平台按级别告警。</para>
/// </summary>
public sealed class LoggingAuditSink(ILogger<LoggingAuditSink> logger) : IAuditSink
{
    public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        if (record.Success)
        {
            logger.LogInformation(
                "mcp.tool tool={Tool} user={UserId} tenant={TenantId} ok={Success} durationMs={DurationMs} confirmationId={ConfirmationId} params={Parameters}",
                record.ToolName,
                record.UserId ?? "-",
                record.TenantId ?? "-",
                record.Success,
                record.DurationMs,
                record.ConfirmationId ?? "-",
                record.Parameters ?? "-");
        }
        else
        {
            logger.LogWarning(
                "mcp.tool tool={Tool} user={UserId} tenant={TenantId} ok={Success} durationMs={DurationMs} confirmationId={ConfirmationId} params={Parameters} error={Error}",
                record.ToolName,
                record.UserId ?? "-",
                record.TenantId ?? "-",
                record.Success,
                record.DurationMs,
                record.ConfirmationId ?? "-",
                record.Parameters ?? "-",
                record.Error ?? "-");
        }

        return Task.CompletedTask;
    }
}
