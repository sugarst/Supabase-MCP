using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.RateLimiting;

namespace GenericMcp.Host;

internal interface IWorkloadAuditSink : IAuditSink
{
    Task RecordWorkloadAsync(string service, string tool, ReadAuditResult value, CancellationToken ct);
}

internal static class WorkloadAuditIngress
{
    // Nothing is mapped on the regular MCP listener. Binding 8082 is a separate opt-in.
    internal static void UseWorkloadAudit(this WebApplication app, IAuditSink audit)
    {
        var registry = new Dictionary<string, (string Service, string Tool, byte[] Proof)>(StringComparer.Ordinal);
        var identities = new HashSet<(string, string)>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Register(string service, string? tool, string? key, bool scoped = false)
        {
            if (service is "generic" || !System.Text.RegularExpressions.Regex.IsMatch(service, @"^[a-z][a-z0-9]{0,23}\z")
                || !System.Text.RegularExpressions.Regex.IsMatch(tool ?? "", @"^[a-z][a-z0-9_]{0,63}\z")
                || key is not { Length: 64 } || !key.All(char.IsAsciiHexDigit) || !keys.Add(key) || !identities.Add((service, tool!)))
                throw new InvalidOperationException("Invalid audit workload or reused key.");
            var path = "/internal/" + service + "-audit" + (scoped ? "/" + tool : "");
            registry.Add(path, (service, tool!, Encoding.ASCII.GetBytes("Bearer " + key)));
        }
        if (app.Configuration["Audit:OrderIngressKey"] is { } legacy)
            Register("order", "check_order", legacy);
        foreach (var item in app.Configuration.GetSection("Audit:Workloads").GetChildren())
        {
            if (item["Tool"] != null || item["Key"] != null)
                Register(item.Key, item["Tool"], item["Key"]);
            var tools = item.GetSection("Tools").GetChildren().ToArray();
            if (tools.Length == 0 && item["Tool"] == null)
                throw new InvalidOperationException("Missing audit workload tool.");
            foreach (var tool in tools)
                Register(item.Key, tool.Key, tool["Key"], scoped: true);
        }
        if (registry.Count == 0) return;
        if (audit is not IWorkloadAuditSink sink)
            throw new InvalidOperationException("Workload audit requires PostgreSQL audit.");
        var limiter = app.Services.GetRequiredService<IRateLimiter>();
        var development = app.Environment.IsDevelopment();
        app.MapWhen(ctx => ctx.Connection.LocalPort == 8082, branch => branch.Run(async context =>
        {
            var request = context.Request;
            if ((!request.IsHttps && !development) || !registry.TryGetValue(request.Path.Value ?? "", out var workload) ||
                !HttpMethods.IsPost(request.Method))
            {
                context.Response.StatusCode = 404;
                return;
            }
            if (!CryptographicOperations.FixedTimeEquals(workload.Proof, Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString())))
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
            using var lease = await limiter.AcquireAsync("workload/" + workload.Service + "-audit", ct);
            if (!lease.IsAcquired) { context.Response.StatusCode = 429; return; }
            ReadAuditResult? value;
            try { value = await request.ReadFromJsonAsync<ReadAuditResult>(EventJson, ct); }
            catch (System.Text.Json.JsonException) { value = null; }
            if (value is null || value.CallId == Guid.Empty || !Hex(value.TraceId, 32) || !Hex(value.SpanId, 16)
                || !Hex(value.ActorRef, 64) || value.DurationMs is < 0 or > 60000
                || value.Outcome is not ("ok" or "failed" or "denied" or "rate_limited" or "cancelled"))
            {
                context.Response.StatusCode = 400;
                return;
            }
            await sink.RecordWorkloadAsync(workload.Service, workload.Tool, value, ct);
            context.Response.StatusCode = 204;
        }));
    }

    private static readonly System.Text.Json.JsonSerializerOptions EventJson = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };

    private static bool Hex(string? value, int length) =>
        value?.Length == length && value.All(char.IsAsciiHexDigitLower);
}
