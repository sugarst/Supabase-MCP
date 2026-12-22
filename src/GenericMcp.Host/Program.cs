using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Host;
using GenericMcp.Tools;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<SupabaseOptions>(builder.Configuration.GetSection(SupabaseOptions.SectionName));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<FeatureOptions>(builder.Configuration.GetSection(FeatureOptions.SectionName));
builder.Services.Configure<RateLimitOptions>(builder.Configuration.GetSection(RateLimitOptions.SectionName));

var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new();
var supabase = builder.Configuration.GetSection(SupabaseOptions.SectionName).Get<SupabaseOptions>() ?? new();
var database = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new();
var features = builder.Configuration.GetSection(FeatureOptions.SectionName).Get<FeatureOptions>() ?? new();
var rateLimit = builder.Configuration.GetSection(RateLimitOptions.SectionName).Get<RateLimitOptions>() ?? new();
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
    throw new InvalidOperationException("只读 Host 要求启用 RateLimit。");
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
builder.Services.AddHttpClient(SupabaseClientProvider.HttpClientName);
builder.Services.AddSingleton<SupabaseClientProvider>();
builder.Services.AddSingleton<IPostgrestTableGateway, SupabaseTableGateway>();
builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
builder.Services.AddSingleton<ToolGuard>();
builder.Services.AddSingleton<ISchemaIntrospector, SchemaIntrospector>();
builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
builder.Services.AddReadOnlyMcp(features);

var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok(new
{
    status = "ok",
    authMode = auth.Mode.ToString(),
    supabaseTokenValidation = auth.Mode == AuthMode.Supabase ? auth.Supabase.TokenValidation.ToString() : null,
    features = new
    {
        crudRead = features.Crud.Read,
        crudWrite = false,
        runSql = false,
        exportCsv = features.Crud.Read && features.ExportCsv,
        adminTools = false
    }
}));
app.MapReadOnlyMcp();
app.Run();
