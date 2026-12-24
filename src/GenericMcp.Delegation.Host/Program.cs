using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using static GenericMcp.Delegation.Rejected;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
if (config["SecretsDirectory"] is { } path) config.AddKeyPerFile(path, optional: false, reloadOnChange: false);
var cfg = new Settings(config);
cfg.Validate();
var certDir = cfg.Required("CERTIFICATE_DIRECTORY");
var cert = X509Certificate2.CreateFromPemFile(Path.Combine(certDir, "tls.crt"), Path.Combine(certDir, "tls.key"));
var db = new NpgsqlConnectionStringBuilder(cfg.Required("IDENTITY_DB"))
{
    MaxPoolSize = 8, Timeout = 3, CommandTimeout = 4, IncludeErrorDetail = false, PersistSecurityInfo = false
};
if (db.SslMode != SslMode.VerifyFull) throw new InvalidOperationException("Identity DB requires VerifyFull");

builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 65536;
    k.ListenAnyIP(8081, listen => listen.UseHttps(cert));
    k.ListenAnyIP(8080, listen => listen.UseHttps(tls =>
    {
        tls.ServerCertificate = cert;
        tls.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
    }));
});
builder.Services.AddSingleton(cfg);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new Vault(cfg.Required("SEAL_KEY"), config["PREVIOUS_SEAL_KEY"]));
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(db.ConnectionString));
builder.Services.AddSingleton<State>();
builder.Services.AddSingleton<Identity>();
builder.Services.AddSingleton<Delegation>();
foreach (var name in new[] { "identity", "upstream" })
    builder.Services.AddHttpClient(name, c => c.Timeout = TimeSpan.FromSeconds(name == "identity" ? 4 : 12))
        .ConfigurePrimaryHttpMessageHandler(() =>
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            if (name == "upstream") handler.ClientCertificates.Add(cert);
            return handler;
        }).RemoveAllLoggers();

Instrumentation.Profile = config.GetValue<bool>("Telemetry:Profile");
const string source = Instrumentation.Name;
var duration = Instrumentation.Metrics.CreateHistogram<double>("mcp.delegation.duration", "ms");
if (config.GetValue<bool>("Telemetry:Enabled"))
    builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService("delegation"))
        .WithTracing(t => t.AddSource(source).AddOtlpExporter())
        .WithMetrics(m => m.AddMeter(source).AddOtlpExporter());

var app = builder.Build();
var service = app.Services.GetRequiredService<Delegation>();
var auth = app.Services.GetRequiredService<Identity>();
var http = app.Services.GetRequiredService<IHttpClientFactory>();
app.Run(async context =>
{
    var begin = Stopwatch.GetTimestamp();
    var req = context.Request;
    var res = context.Response;
    var redeem = context.Connection.LocalPort == 8080;
    var operation = redeem ? "redeem" : req.Path == "/link" ? "link" : "entry";
    using var span = Instrumentation.Traces.StartActivity(operation);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    timeout.CancelAfter(TimeSpan.FromSeconds(20));
    var ct = timeout.Token;
    try
    {
        if (!redeem && req.Method == "GET" && req.Path == "/healthz")
        {
            await using var check = app.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
                "select has_function_privilege(current_user,'mcp_identity.apply(text,jsonb)','execute')");
            Require(await check.ExecuteScalarAsync(ct) is true, 503);
            res.StatusCode = 204;
            return;
        }
        Require(!req.QueryString.HasValue && (redeem ? req.Path.Value is "/mcp" or "/generic" :
            req.Path.Value is "/mcp" or "/link" or "/session"), 404);
        Require(redeem ? req.Method == "POST" : req.Method is "POST" or "GET" or "DELETE", 405);
        Require(!req.Headers.ContainsKey("Content-Encoding"), 400);
        if (!redeem) Require(!req.Headers.Keys.Any(h => h.StartsWith("x-", StringComparison.OrdinalIgnoreCase)), 400);
        using var buffer = new MemoryStream();
        await req.Body.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        JsonElement body;
        try
        {
            body = req.Method == "POST" ? JsonSerializer.Deserialize<JsonElement>(bytes,
                new JsonSerializerOptions { AllowDuplicateProperties = false }) : default;
        }
        catch (JsonException) { throw new Rejected(400); }
        using var message = new HttpRequestMessage(new HttpMethod(req.Method), cfg.Required(redeem ? "GENERIC" : "GATEWAY"));
        if (req.Method == "POST")
        {
            message.Content = new ByteArrayContent(bytes);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        foreach (var key in new[] { "accept", "mcp-method", "mcp-name", "mcp-protocol-version" })
            if (req.Headers.TryGetValue(key, out var values)) message.Headers.TryAddWithoutValidation(key, values.ToArray());

        if (redeem)
        {
            var peer = context.Connection.ClientCertificate?.GetNameInfo(X509NameType.DnsName, false);
            var token = await service.Redeem(req, body, peer ?? "", ct);
            message.Headers.Authorization = new("Bearer", token);
        }
        else
        {
            var header = req.Headers.Authorization.ToString();
            Require(header.StartsWith("Bearer ", StringComparison.Ordinal), 401);
            var token = header[7..];
            var user = await auth.Inspect(token, ct);
            if (req.Path == "/session")
            {
                Require(req.Method == "DELETE", 405);
                await service.Logout(user, ct);
                res.StatusCode = 204;
                return;
            }
            if (req.Path == "/link")
            {
                if (req.Method == "DELETE") await service.Unlink(user, ct);
                else
                {
                    Require(req.Method == "POST" && req.HasJsonContentType(), 400);
                    await service.Link(user, body, ct);
                }
                res.StatusCode = 204;
                return;
            }
            var (session, _) = await service.Current(user, null, ct);
            message.Headers.Authorization = new("Bearer", token);
            foreach (var key in new[] { "mcp-session-id", "last-event-id" })
                if (req.Headers.TryGetValue(key, out var values)) message.Headers.TryAddWithoutValidation(key, values.ToArray());
            if (req.Method == "POST") await service.Issue(req, message, body, user, token, session, ct);
        }
        using var timing = new Instrumentation.Timing(redeem ? "generic" : "gateway");
        using var client = http.CreateClient("upstream");
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        res.StatusCode = (int)response.StatusCode;
        res.ContentType = response.Content.Headers.ContentType?.ToString();
        foreach (var key in new[] { "mcp-session-id", "mcp-protocol-version", "www-authenticate", "retry-after", "cache-control" })
            if (response.Headers.TryGetValues(key, out var v)) res.Headers[key] = v.ToArray();
        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
        await response.Content.CopyToAsync(res.Body, ct);
    }
    catch (Exception error)
    {
        var status = error switch
        {
            Rejected r => r.Status,
            HttpRequestException => 503,
            BadHttpRequestException bad => bad.StatusCode,
            _ => 503
        };
        if (res.HasStarted) context.Abort();
        else res.StatusCode = status;
        app.Logger.LogWarning("Delegation {Operation} rejected {Status} ({Category})",
            operation, status, error.GetType().Name);
    }
    finally
    {
        duration.Record(Stopwatch.GetElapsedTime(begin).TotalMilliseconds,
            new("operation", operation), new("status", res.StatusCode));
    }
});
app.Run();
