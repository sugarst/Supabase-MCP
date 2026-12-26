using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;

namespace BusinessMcp;

public static partial class WorkloadHost
{
    public static void Run(WebApplicationBuilder builder, Workload workload,
        Action<IServiceCollection> register, string? legacyKey = null)
        => Start(builder, workload, register, legacyKey, null);

    private static void Start(WebApplicationBuilder builder, Workload workload,
        Action<IServiceCollection> register, string? legacyKey, ReadSuite? suite)
    {
        if (builder.Configuration["SecretsDirectory"] is { } directory)
            builder.Configuration.AddKeyPerFile(directory, optional: false, reloadOnChange: false);

        // Only export our bounded tool dimensions. Never auto-collect URLs, headers or request bodies.
        if (builder.Configuration.GetValue<bool>("Telemetry:Enabled"))
            builder.Services.AddOpenTelemetry()
                .ConfigureResource(resource => resource.AddService(workload.Service))
                .WithTracing(t => t.AddSource("GenericMcp.Core").AddOtlpExporter())
                .WithMetrics(m => m.AddMeter("GenericMcp.Core").AddOtlpExporter());

        var config = builder.Configuration;
        var auth = new AuthOptions();
        auth.Supabase.Issuer = config["Delegation:Issuer"] ?? "";
        auth.Supabase.JwksUrl = config["Delegation:JwksUrl"] ?? "";
        auth.Supabase.Audience = workload.Service + "-mcp";
        auth.Validate();
        var endpoint = new Uri(config["Delegation:Endpoint"] ?? "", UriKind.Absolute);
        if (endpoint.Scheme != "https" || endpoint.AbsolutePath != "/mcp" ||
            endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
            throw new InvalidOperationException("Expected an internal HTTPS /mcp endpoint.");

        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(auth));
        builder.Services.AddSingleton<IAuthProvider, SupabaseAuthProvider>();
        builder.Services.AddHttpContextAccessor();
        var legacy = legacyKey == null ? null : config[legacyKey];
        var scoped = config[$"Audit:Tools:{workload.Tool}:Key"];
        if (legacy != null && scoped != null)
            throw new InvalidOperationException("Configure exactly one audit path.");
        var auditKey = scoped ?? legacy;
        if (suite == null && (auditKey is not { Length: 64 } || !auditKey.All(char.IsAsciiHexDigit)))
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
        var limits = config.GetSection(RateLimitOptions.SectionName).Get<RateLimitOptions>() ?? new();
        limits.Validate();
        if (!limits.Enabled)
            throw new InvalidOperationException("Workload rate limiting is required.");
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(limits));
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<ToolGuard>();
        var exchangeClient = config["Delegation:ExchangeClient"];
        var workloadKey = config["Delegation:WorkloadKey"];
        if (string.IsNullOrWhiteSpace(exchangeClient) || workloadKey is not { Length: 64 }
            || !workloadKey.All(char.IsAsciiHexDigit) || workloadKey.Equals(auditKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configure an exchange client and an independent workload credential.");
        void ConfigureRead(HttpClient http)
        {
            http.BaseAddress = endpoint;
            http.DefaultRequestHeaders.Add($"X-{workload.Service}-Workload", workloadKey);
        }
        if (suite is null)
        {
            builder.Services.AddSingleton<IAuditSink>(sp => new WorkloadAuditSink(sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<LoggingAuditSink>(), workload, auditKey!, legacy != null));
            builder.Services.AddSingleton(workload);
            builder.Services.AddHttpClient<SingleReadClient>(ConfigureRead).ConfigurePrimaryHttpMessageHandler(WorkloadHandler);
        }
        else
        {
            suite.ConfigureAudit(builder.Services, config, workloadKey);
            builder.Services.AddHttpClient(ReadSuite.Client, ConfigureRead).ConfigurePrimaryHttpMessageHandler(WorkloadHandler);
        }
        register(builder.Services);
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
                    var bound = workload.Bind(user, exchangeClient);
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
    }
}
