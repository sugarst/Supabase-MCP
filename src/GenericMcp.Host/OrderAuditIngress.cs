using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.RateLimiting;

namespace GenericMcp.Host;

internal static class OrderAuditIngress
{
    // Nothing is mapped on the regular MCP listener. Binding 8082 is a separate opt-in.
    internal static void UseOrderAudit(this WebApplication app, string key, IAuditSink audit)
    {
        if (key.Length != 64 || !key.All(char.IsAsciiHexDigit) || audit is not PostgresAuditSink sink)
            throw new InvalidOperationException("Order audit requires a separate workload key and PostgreSQL audit.");
        var expected = Encoding.ASCII.GetBytes("Bearer " + key);
        var limiter = app.Services.GetRequiredService<IRateLimiter>();
        var development = app.Environment.IsDevelopment();
        app.MapWhen(ctx => ctx.Connection.LocalPort == 8082, branch => branch.Run(async context =>
        {
            var request = context.Request;
            if ((!request.IsHttps && !development) || request.Path != "/internal/order-audit" ||
                !HttpMethods.IsPost(request.Method))
            {
                context.Response.StatusCode = 404;
                return;
            }
            if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString())))
            {
                context.Response.StatusCode = 401;
                return;
            }
            if (request.ContentLength is not (> 0 and <= 2048) || !request.HasJsonContentType())
            {
                context.Response.StatusCode = 400;
                return;
            }
            var ct = context.RequestAborted;
            using var lease = await limiter.AcquireAsync("workload/order-audit", ct);
            if (!lease.IsAcquired) { context.Response.StatusCode = 429; return; }
            ReadAuditResult? value;
            try { value = await request.ReadFromJsonAsync<ReadAuditResult>(ct); }
            catch (System.Text.Json.JsonException) { value = null; }
            if (value is null || value.CallId == Guid.Empty || !Hex(value.TraceId, 32) || !Hex(value.SpanId, 16)
                || !Hex(value.ActorRef, 64) || value.DurationMs is < 0 or > 60000
                || value.Outcome is not ("ok" or "failed" or "denied" or "rate_limited" or "cancelled"))
            {
                context.Response.StatusCode = 400;
                return;
            }
            await sink.RecordOrderAsync(value, ct);
            context.Response.StatusCode = 204;
        }));
    }

    private static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(char.IsAsciiHexDigitLower);
}
