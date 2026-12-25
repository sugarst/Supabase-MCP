using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Confirmation;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Host;
using GenericMcp.Tools;
using Npgsql;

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
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<RateLimitOptions>(builder.Configuration.GetSection(RateLimitOptions.SectionName));

var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new();
var supabase = builder.Configuration.GetSection(SupabaseOptions.SectionName).Get<SupabaseOptions>() ?? new();
var database = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new();
var features = builder.Configuration.GetSection(FeatureOptions.SectionName).Get<FeatureOptions>() ?? new();
var rateLimit = builder.Configuration.GetSection(RateLimitOptions.SectionName).Get<RateLimitOptions>() ?? new();
BuildProfile.Configure(builder.Configuration, features);
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(features));
auth.Validate();
supabase.Validate();
database.Validate();
rateLimit.Validate();

var connection = new NpgsqlConnectionStringBuilder(database.ReadOnlyConnectionString);
if (string.IsNullOrWhiteSpace(connection.Host) || connection.Host.Contains('<') ||
    string.IsNullOrWhiteSpace(connection.Username) || connection.Username.Contains('<') ||
    connection.Password == "<password>")
{
    throw new InvalidOperationException("Database:ReadOnlyConnectionString 必须配置实际连接。");
}

if (!builder.Environment.IsDevelopment() &&
    ((connection.Username != "mcp_readonly" && !connection.Username.StartsWith("mcp_readonly.", StringComparison.Ordinal)) ||
     connection.SslMode is not (SslMode.Require or SslMode.VerifyCA or SslMode.VerifyFull)))
{
    throw new InvalidOperationException("生产环境必须使用 mcp_readonly 角色及 TLS 连接进行内省。");
}

if (!rateLimit.Enabled)
{
    throw new InvalidOperationException("Host 要求启用 RateLimit。");
}

switch (auth.Mode)
{
    case AuthMode.Supabase when auth.Supabase.TokenValidation == SupabaseTokenValidation.AuthServer:
        builder.Services.AddHttpClient<IAuthProvider, SupabaseServerAuthProvider>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 128 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        });
        break;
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
    builder.Services.AddSingleton<IAuditSink>(sp => new PostgresAuditSink(auditConnection, auditKey,
        builder.Environment.IsDevelopment(), sp.GetRequiredService<LoggingAuditSink>()));
}
else
    builder.Services.AddSingleton<IAuditSink>(sp => sp.GetRequiredService<LoggingAuditSink>());
if (BuildProfile.Select(features) != null && string.IsNullOrWhiteSpace(auditConnection))
    throw new InvalidOperationException("原子写入需要持久化审计。");
builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
builder.Services.AddSingleton<ToolGuard>();
builder.Services.AddSingleton<ISchemaIntrospector, SchemaIntrospector>();
builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
if (features.Extended)
{
    features.ValidateExtended(auth);
    builder.Services.AddSingleton<IToolRoleStore, PostgresToolRoleStore>();
    builder.Services.AddSingleton<IPostgrestGateway, SupabasePostgrestGateway>();
    builder.Services.AddSingleton<ISqlExecutor, PostgrestRpcSqlExecutor>();
    builder.Services.AddSingleton<IStorageGateway, SupabaseStorageGateway>();
    builder.Services.AddSingleton<IFunctionsGateway, SupabaseFunctionsGateway>();
    builder.Services.AddHttpClient(UserDirectory.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    builder.Services.AddSingleton<IUserDirectory, UserDirectory>();
    if (features.Crud.Write)
    {
        var confirmation = builder.Configuration.GetSection(ConfirmationOptions.SectionName).Get<ConfirmationOptions>() ?? new();
        confirmation.Validate();
        builder.Services.AddSingleton<IConfirmationService>(new ConfirmationService(confirmation));
        builder.Services.AddSingleton<WriteToolExecutor>();
    }
}
if (builder.Configuration.GetValue<bool>("Catalog:DelegatedOnly") && builder.Configuration["Catalog:Sha256"] == null)
    throw new InvalidOperationException("Delegated MCP requires a pinned read catalog.");
var catalogText = builder.Configuration["Catalog:File"] is { } file ? File.ReadAllText(file) : null;
if (builder.Configuration["Catalog:Sha256"] is { } digest && (catalogText == null ||
    Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(catalogText))) != digest))
    throw new InvalidOperationException("Generic catalog digest mismatch.");
var catalog = catalogText == null ? null : ReadCatalog.Parse(catalogText);
if (builder.Configuration.GetValue<bool>("Catalog:ComparisonOnly"))
    builder.Services.AddToolCatalog(features, comparison: catalog ?? throw new InvalidOperationException("Missing comparison catalog."));
else
    builder.Services.AddToolCatalog(features, catalog);

CatalogGate.Register(builder.Services, builder.Configuration, database.ReadOnlyConnectionString);
var app = builder.Build();
app.UseCapabilities();
var audit = app.Services.GetRequiredService<IAuditSink>();
app.UseWorkloadAudit(audit);
var pathBase = builder.Configuration["Mcp:PathBase"]?.TrimEnd('/') ?? "";
if (pathBase.Length > 0 && (!pathBase.StartsWith('/') || pathBase.Length == 1 ||
    !pathBase.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
    throw new InvalidOperationException("Mcp:PathBase 必须是单段路径，例如 /extended。");
var registered = app.Services.GetRequiredService<ToolCatalog>().Entries.Select(t => t.Operation).ToHashSet();
app.MapGet(pathBase + "/healthz", () => Results.Ok(new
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
}));
app.MapAuthenticatedMcp(pathBase + "/mcp");
app.Run();
