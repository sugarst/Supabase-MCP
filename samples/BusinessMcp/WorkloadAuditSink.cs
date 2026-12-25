using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Core.Auditing;

namespace BusinessMcp;

internal sealed class WorkloadAuditSink(IHttpClientFactory clients, LoggingAuditSink log, Workload workload,
    string key, bool legacy = false) : IAuditSink
{
    public async Task WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        await log.WriteAsync(record, ct);
        if (record.ToolName != workload.Tool || record.Phase != "result" || record.UserId is null
            || record.TraceId is null || record.SpanId is null)
            throw new InvalidOperationException("Unexpected workload audit event.");
        var actor = HMACSHA256.HashData(Convert.FromHexString(key),
            JsonSerializer.SerializeToUtf8Bytes(new[] { record.Issuer, record.UserId, record.TenantId }));
        var result = new ReadAuditResult(record.CallId, record.TraceId, record.SpanId,
            Convert.ToHexStringLower(actor), record.DurationMs, record.Success ? "ok" : record.Error ?? "failed");
        using var http = clients.CreateClient("audit");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/internal/{workload.Service}-audit" +
            (legacy ? "" : "/" + workload.Tool));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(result));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
    }
}
