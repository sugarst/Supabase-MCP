using Microsoft.Extensions.Logging;

namespace GenericMcp.Core.Auditing;

/// <summary>
/// 工具调用审计记录。
/// <para>守卫传递分类结果及调用标识。写入端必须对身份脱敏。</para>
/// </summary>
/// <param name="ToolName">工具名（如 <c>run_sql</c>）。</param>
/// <param name="UserId">调用者用户 ID，未认证为 null。</param>
/// <param name="TenantId">租户 ID。</param>
/// <param name="Parameters">兼容旧调用方，守卫不采集参数。</param>
/// <param name="Success">是否成功。</param>
/// <param name="DurationMs">耗时（毫秒）。</param>
/// <param name="Error">失败类别，不包含异常原文。</param>
/// <param name="Timestamp">发生时间（UTC）。</param>
/// <param name="ConfirmationId">确认流水的 SHA-256 摘要，读操作或未确认时为 null。</param>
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
    /// <summary>同一次调用的意图和结果共用的关联编号。</summary>
    public Guid CallId { get; init; } = Guid.NewGuid();
    public string? Issuer { get; init; }
    public string? TraceId { get; init; } = System.Diagnostics.Activity.Current?.TraceId.ToString();
    public string? SpanId { get; init; } = System.Diagnostics.Activity.Current?.SpanId.ToString();
    public string Phase { get; init; } = "result";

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

/// <summary>开启持久审计后，已确认的写调用必须先记录意图。</summary>
public interface IDurableAuditSink : IAuditSink { }

/// <summary>跨服务只读调用完成事件。服务和工具由接收端绑定，主体由调用端预先脱敏。</summary>
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record ReadAuditResult(Guid CallId, string TraceId, string SpanId,
    string ActorRef, long DurationMs, string Outcome);

/// <summary>日志只保留调用分类与关联编号。主体、参数、异常和确认值不进入日志。</summary>
public sealed class LoggingAuditSink(ILogger<LoggingAuditSink> logger) : IAuditSink
{
    public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        logger.Log(record.Success || record.Phase == "intent" ? LogLevel.Information : LogLevel.Warning,
            "mcp.tool tool={Tool} ok={Success} phase={Phase} call={CallId} trace={TraceId} durationMs={DurationMs} confirmed={Confirmed}",
            record.ToolName, record.Success, record.Phase, record.CallId, record.TraceId, record.DurationMs,
            record.ConfirmationId is not null);
        return Task.CompletedTask;
    }
}
