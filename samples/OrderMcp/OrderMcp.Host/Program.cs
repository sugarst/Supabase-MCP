using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OrderMcp.Host;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration["SecretsDirectory"] is { } directory)
    builder.Configuration.AddKeyPerFile(directory, optional: false, reloadOnChange: false);

// Only export our bounded tool dimensions. Never auto-collect URLs, headers or request bodies.
if (builder.Configuration.GetValue<bool>("Telemetry:Enabled"))
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService("order"))
        .WithTracing(t => t.AddSource("GenericMcp.Core").AddOtlpExporter())
        .WithMetrics(m => m.AddMeter("GenericMcp.Core").AddOtlpExporter());

var config = builder.Configuration;
var auth = new AuthOptions();
auth.Supabase.Issuer = config["Delegation:Issuer"] ?? "";
auth.Supabase.JwksUrl = config["Delegation:JwksUrl"] ?? "";
auth.Supabase.Audience = "order-mcp";
auth.Validate();
var endpoint = new Uri(config["Delegation:Endpoint"] ?? "", UriKind.Absolute);
if (endpoint.Scheme != "https" || endpoint.AbsolutePath != "/mcp" ||
    endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
    throw new InvalidOperationException("Expected an internal HTTPS /mcp endpoint.");

builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(auth));
builder.Services.AddSingleton<IAuthProvider, SupabaseAuthProvider>();
builder.Services.AddHttpContextAccessor();
var auditKey = config["Audit:OrderIngressKey"];
if (auditKey is not { Length: 64 } || !auditKey.All(char.IsAsciiHexDigit))
    throw new InvalidOperationException("An independent audit workload key is required.");
builder.Services.AddSingleton<LoggingAuditSink>();
var tls = config["Delegation:CertificateDirectory"];
if (tls is null && !builder.Environment.IsDevelopment())
    throw new InvalidOperationException("A workload certificate directory is required.");
HttpClientHandler WorkloadHandler()
{
    var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
    if (tls != null)
        handler.ClientCertificates.Add(System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(
            Path.Combine(tls, "tls.crt"), Path.Combine(tls, "tls.key")));
    return handler;
}
builder.Services.AddHttpClient("audit", http => http.BaseAddress = endpoint)
    .ConfigurePrimaryHttpMessageHandler(WorkloadHandler);
builder.Services.AddSingleton<IAuditSink>(sp => new OrderAuditSink(sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<LoggingAuditSink>(), auditKey));
var limits = config.GetSection(RateLimitOptions.SectionName).Get<RateLimitOptions>() ?? new();
limits.Validate();
if (!limits.Enabled)
    throw new InvalidOperationException("Order rate limiting is required.");
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(limits));
builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
builder.Services.AddSingleton<ToolGuard>();
var exchangeClient = config["Delegation:ExchangeClient"];
var workloadKey = config["Delegation:WorkloadKey"];
if (exchangeClient != null || workloadKey != null)
{
    if (string.IsNullOrWhiteSpace(exchangeClient) || workloadKey is not { Length: 64 }
        || !workloadKey.All(char.IsAsciiHexDigit) || workloadKey == auditKey)
        throw new InvalidOperationException("Configure an exchange client and an independent workload credential.");
}
else if (!builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Token exchange is required outside Development.");
builder.Services.AddHttpClient<GenericOrdersClient>(http =>
    {
        http.BaseAddress = endpoint;
        if (workloadKey != null) http.DefaultRequestHeaders.Add("X-Order-Workload", workloadKey);
    })
    .ConfigurePrimaryHttpMessageHandler(WorkloadHandler);
builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true)
    .WithTools<OrderTools>()
    .WithRequestFilters(f => f.AddCallToolFilter(next => (context, ct) =>
    {
        if (context.Params.Arguments?.Keys.Any(k => k is not ("orderId" or "expectedAmount" or "expectedStatus")) == true)
            throw new McpProtocolException("Unexpected comparison field.", McpErrorCode.InvalidParams);
        return next(context, ct);
    }));
var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/mcp"))
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = 401;
            return;
        }
        try
        {
            var user = await context.RequestServices.GetRequiredService<IAuthProvider>()
                .ValidateAsync(header[7..].Trim(), context.RequestAborted);
            var bound = OrderGrant.Bind(user, exchangeClient);
            if (bound is null)
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Items[typeof(AuthenticatedPrincipal)] = bound;
        }
        catch (UnauthorizedAccessException) { context.Response.StatusCode = 401; return; }
        catch (HttpRequestException) { context.Response.StatusCode = 503; return; }
    }
    await next(context);
});
app.MapGet("/healthz", () => Results.Ok());
app.MapMcp("/mcp");
app.Run();

[McpServerToolType]
internal sealed class OrderTools(IHttpContextAccessor http, GenericOrdersClient orders, ToolGuard guard)
{
    [McpServerTool(Name = "check_order", ReadOnly = true)]
    [Description("核对本人一笔订单的金额和状态。至少给出一个预期值，金额为十进制字符串。")]
    public Task<string> CheckOrder(Guid orderId, string? expectedAmount = null, string? expectedStatus = null,
        CancellationToken ct = default)
    {
        var principal = (AuthenticatedPrincipal)http.HttpContext!.Items[typeof(AuthenticatedPrincipal)]!;
        return guard.RunAsync("check_order", principal, null, true, async token =>
        {
            var check = OrderCheck.Parse(orderId, expectedAmount, expectedStatus);
            var result = check.Compare(await orders.GetAsync(principal, check.Id, token));
            return JsonSerializer.Serialize(new { result = result.Result, differences = result.Differences,
                @checked = result.Checked, traceId = Activity.Current?.TraceId.ToString() });
        }, ct);
    }
}
