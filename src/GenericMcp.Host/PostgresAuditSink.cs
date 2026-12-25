using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core.Auditing;
using Npgsql;
using NpgsqlTypes;

namespace GenericMcp.Host;

// Use a dedicated append-only role. Neither SQL arguments nor raw subjects go to storage.
internal sealed class PostgresAuditSink : IDurableAuditSink, IWorkloadAuditSink, IAsyncDisposable
{
    private readonly NpgsqlDataSource _db;
    private readonly byte[] _key;
    private readonly LoggingAuditSink _log;

    internal PostgresAuditSink(string connection, string? key, bool development, LoggingAuditSink log)
    {
        var options = new NpgsqlConnectionStringBuilder(connection) { MaxPoolSize = 3, Timeout = 2, CommandTimeout = 2 };
        if (options.Username != "mcp_audit_login" || (!development && options.SslMode != SslMode.VerifyFull) ||
            string.IsNullOrWhiteSpace(key) || key.Length < 32)
            throw new InvalidOperationException("审计需要专用登录、生产 VerifyFull 和至少 32 字符的独立关联密钥。");
        _key = Encoding.UTF8.GetBytes(key);
        _db = NpgsqlDataSource.Create(options.ConnectionString);
        _log = log;
    }

    public Task WriteAsync(AuditRecord record, CancellationToken ct = default) =>
        AppendAsync("generic", record, ct);

    public Task RecordWorkloadAsync(string service, string tool, ReadAuditResult value, CancellationToken ct) =>
        AppendAsync(service, new AuditRecord(tool, value.ActorRef, null, null, value.Outcome == "ok",
            value.DurationMs, value.Outcome, DateTimeOffset.UtcNow)
        {
            CallId = value.CallId, TraceId = value.TraceId, SpanId = value.SpanId, Issuer = service
        }, ct);

    private async Task AppendAsync(string service, AuditRecord record, CancellationToken ct)
    {
        var actor = record.UserId is null ? null : Convert.ToHexString(HMACSHA256.HashData(_key,
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[] { record.Issuer, record.UserId, record.TenantId })));
        await using var command = _db.CreateCommand("""
            insert into mcp_private.audit_events
                (service,call_id,phase,occurred_at,trace_id,span_id,tool,actor_ref,confirmation_ref,outcome,duration_ms)
            values (@service,@id,@phase,@time,@trace,@span,@tool,@actor,@confirmation,@outcome,@duration)
            on conflict do nothing
            """);
        command.Parameters.AddWithValue("service", service);
        command.Parameters.AddWithValue("id", record.CallId);
        command.Parameters.AddWithValue("phase", record.Phase);
        command.Parameters.AddWithValue("time", record.Timestamp.ToUniversalTime());
        command.Parameters.AddWithValue("tool", record.ToolName);
        command.Parameters.AddWithValue("duration", record.DurationMs);
        command.Parameters.AddWithValue("outcome", record.Phase == "intent" ? "intent" :
            record.Success ? "ok" : record.Error ?? "failed");
        void Text(string name, string? value) =>
            command.Parameters.Add(name, NpgsqlDbType.Text).Value = (object?)value ?? DBNull.Value;
        Text("trace", record.TraceId);
        Text("span", record.SpanId);
        Text("actor", actor);
        Text("confirmation", record.ConfirmationId);
        await command.ExecuteNonQueryAsync(ct);
        await _log.WriteAsync(record, ct);
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}
