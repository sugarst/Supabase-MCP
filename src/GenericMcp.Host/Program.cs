using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Host;
using GenericMcp.Tools;
using GenericMcp;

if (Environment.GetEnvironmentVariable("MCP_RUNTIME") == "gateway")
{
    await GenericMcp.Gateway.Aggregation.RunAsync(args);
    return;
}

if (args.FirstOrDefault() == "--verify-projection")
{
    try
    {
        if (args.Length != 3) throw new InvalidOperationException("Expected a catalog file and SHA256.");
        ApprovedProjection.Verify(args[1], args[2]);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
        Console.Error.WriteLine($"Projection rejected: {error.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration["SecretsDirectory"] is { } directory)
    builder.Configuration.AddKeyPerFile(directory, optional: false, reloadOnChange: false);

// Only export our bounded tool dimensions. Never auto-collect URLs, headers or request bodies.
if (builder.Configuration.GetValue<bool>("Telemetry:Enabled"))
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService("generic"))
        .WithTracing(t => t.AddSource("GenericMcp.Core").AddOtlpExporter())
        .WithMetrics(m => m.AddMeter("GenericMcp.Core").AddOtlpExporter());

builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<SupabaseOptions>(builder.Configuration.GetSection(SupabaseOptions.SectionName));
builder.Services.Configure<RateLimitOptions>(builder.Configuration.GetSection(RateLimitOptions.SectionName));

var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new();
var supabase = builder.Configuration.GetSection(SupabaseOptions.SectionName).Get<SupabaseOptions>() ?? new();
var database = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new();
var features = builder.Configuration.GetSection(FeatureOptions.SectionName).Get<FeatureOptions>() ?? new();
var rateLimit = builder.Configuration.GetSection(RateLimitOptions.SectionName).Get<RateLimitOptions>() ?? new();
if (builder.Configuration["Supabase:AnonKey"] != null || features.Extended || features.Crud.Write || features.WriteAdapter != null ||
    builder.Configuration["Features:AtomicOrderWrites"] != null)
    throw new InvalidOperationException("Only approved read projections are supported.");
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(features));
auth.Validate();
supabase.Validate();
database.Validate();
rateLimit.Validate();

void VerifyTarget(Npgsql.NpgsqlConnectionStringBuilder connection) =>
    PostgresConnection.VerifyTarget(connection, builder.Configuration["MCP_DATABASE_HOST"],
        builder.Configuration["MCP_DATABASE_PORT"], builder.Configuration["MCP_DATABASE_NAME"]);

var connection = PostgresConnection.Configure(database.ReadOnlyConnectionString, builder.Environment.IsDevelopment());
VerifyTarget(connection);
if (string.IsNullOrWhiteSpace(connection.Host) || connection.Host.Contains('<') ||
    string.IsNullOrWhiteSpace(connection.Username) || connection.Username.Contains('<') ||
    connection.Password == "<password>")
{
    throw new InvalidOperationException("Database:ReadOnlyConnectionString 必须配置实际连接。");
}

if (!builder.Environment.IsDevelopment() &&
    connection.Username != "mcp_readonly" && !connection.Username.StartsWith("mcp_readonly.", StringComparison.Ordinal))
{
    throw new InvalidOperationException("生产环境必须使用 mcp_readonly 角色及 TLS 连接进行内省。");
}

database.ReadOnlyConnectionString = connection.ConnectionString;
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(database));

if (!rateLimit.Enabled)
{
    throw new InvalidOperationException("Host 要求启用 RateLimit。");
}

switch (auth.Mode)
{
    case AuthMode.Supabase:
        builder.Services.AddSingleton<IAuthProvider, SupabaseAuthProvider>();
        break;
    case AuthMode.Keycloak:
        builder.Services.AddSingleton<IAuthProvider, KeycloakAuthProvider>();
        break;
}

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient(SupabaseClientProvider.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<SupabaseClientProvider>();
builder.Services.AddSingleton<IPostgrestTableGateway, SupabaseTableGateway>();
builder.Services.AddSingleton<LoggingAuditSink>();
var auditConnection = builder.Configuration["Audit:ConnectionString"];
var auditKey = builder.Configuration["Audit:CorrelationKey"];
if (auditConnection is not null || auditKey is not null || builder.Configuration.GetValue<bool>("Audit:Required"))
{
    if (string.IsNullOrWhiteSpace(auditConnection))
        throw new InvalidOperationException("持久审计缺少独立连接配置。");
    VerifyTarget(PostgresConnection.Configure(auditConnection, builder.Environment.IsDevelopment()));
    builder.Services.AddSingleton<IAuditSink>(sp => new PostgresAuditSink(auditConnection, auditKey,
        builder.Environment.IsDevelopment(), sp.GetRequiredService<LoggingAuditSink>()));
}
else
    builder.Services.AddSingleton<IAuditSink>(sp => sp.GetRequiredService<LoggingAuditSink>());
builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
builder.Services.AddSingleton<ToolGuard>();
builder.Services.AddSingleton<ISchemaIntrospector, SchemaIntrospector>();
builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
builder.Services.AddScoped(sp => (RuntimeCatalog)sp.GetRequiredService<IHttpContextAccessor>()
    .HttpContext!.Items[typeof(RuntimeCatalog)]!);
builder.Services.AddScoped(sp => sp.GetRequiredService<RuntimeCatalog>().Tools);
builder.Services.AddScoped<ICatalogGate>(sp => sp.GetRequiredService<RuntimeCatalog>().Gate);
builder.Services.AddHttpClient<SnapshotReader>("published-read", client =>
{
    client.BaseAddress = new Uri(supabase.UsePostgrestSidecar ? "http://127.0.0.1:3000/" : supabase.Url.TrimEnd('/') + "/");
    client.DefaultRequestHeaders.Add("apikey", supabase.PublishableKey);
    client.Timeout = TimeSpan.FromMilliseconds(database.StatementTimeoutMs);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers();
builder.Services.AddRuntimeCatalog(features);
var app = builder.Build();
app.UseRuntimeCatalog(features, database.ReadOnlyConnectionString);
app.UseCapabilities();
var audit = app.Services.GetRequiredService<IAuditSink>();
app.UseWorkloadAudit(audit);
app.MapGet("/healthz", ([Microsoft.AspNetCore.Mvc.FromServices] ToolCatalog tools) =>
{
    var registered = tools.Entries.Select(t => t.Operation).ToHashSet();
    return Results.Ok(new
    {
        status = "ok",
        authMode = auth.Mode.ToString(),
        supabaseTokenValidation = auth.Mode == AuthMode.Supabase ? auth.Supabase.TokenValidation.ToString() : null,
        features = new
        {
            crudRead = registered.Overlaps(["row.get", "row.list", "row.count", "row.export"]),
            crudWrite = registered.Overlaps(["row.insert", "row.update", "row.delete"]),
            runSql = registered.Contains("sql.read"),
            exportCsv = registered.Contains("row.export"),
            exportTableCsv = registered.Contains("sql.export"),
            storage = registered.Contains("storage.buckets"),
            functions = registered.Contains("function.read"),
            adminTools = registered.Contains("directory.read")
        }
    });
});
app.MapAuthenticatedMcp("/mcp");
app.Run();
