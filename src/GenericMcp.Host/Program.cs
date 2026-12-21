using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Confirmation;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Host;
using GenericMcp.Tools;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// 1. 配置绑定
// ---------------------------------------------------------------------------
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<SupabaseOptions>(builder.Configuration.GetSection(SupabaseOptions.SectionName));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<FeatureOptions>(builder.Configuration.GetSection(FeatureOptions.SectionName));
builder.Services.Configure<RateLimitOptions>(builder.Configuration.GetSection(RateLimitOptions.SectionName));
builder.Services.Configure<ConfirmationOptions>(builder.Configuration.GetSection(ConfirmationOptions.SectionName));

// ---------------------------------------------------------------------------
// 2. 启动强校验（fail-fast，不做降级）
//    Auth:Mode 为单值枚举，天然保证两种身份源互斥。
// ---------------------------------------------------------------------------
var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
authOptions.Validate();

builder.Configuration.GetSection(SupabaseOptions.SectionName).Get<SupabaseOptions>()?.Validate();
builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>()?.Validate();

var confirmationOptions = builder.Configuration
    .GetSection(ConfirmationOptions.SectionName)
    .Get<ConfirmationOptions>() ?? new ConfirmationOptions();
confirmationOptions.Validate();

// ---------------------------------------------------------------------------
// 3. 鉴权：按 Auth:Mode 条件注册唯一实现，另一身份源不注册
// ---------------------------------------------------------------------------
switch (authOptions.Mode)
{
    case AuthMode.Supabase:
        builder.Services.AddSingleton<IAuthProvider, SupabaseAuthProvider>();
        break;

    case AuthMode.Keycloak:
        builder.Services.AddSingleton<IAuthProvider, KeycloakAuthProvider>();
        break;

    default:
        throw new InvalidOperationException($"未支持的 Auth:Mode：{authOptions.Mode}。");
}

// ---------------------------------------------------------------------------
// 4. 能力层
//    用户态数据访问统一经 Supabase 官方包（Postgrest / Storage / Functions），
//    以用户 JWT 构造 RLS-scoped 客户端；Schema 内省走只读角色。
// ---------------------------------------------------------------------------
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient("mcp-admin");
builder.Services.AddHttpClient(SupabaseClientProvider.HttpClientName);

builder.Services.AddSingleton<SupabaseClientProvider>();
builder.Services.AddSingleton<IPostgrestGateway, SupabasePostgrestGateway>();
builder.Services.AddSingleton<IPostgrestTableGateway, SupabaseTableGateway>();
builder.Services.AddSingleton<IStorageGateway, SupabaseStorageGateway>();
builder.Services.AddSingleton<IFunctionsGateway, SupabaseFunctionsGateway>();
builder.Services.AddSingleton<IUserDirectory, UserDirectory>();

// 审计与限流：所有工具调用统一经 ToolGuard
builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
builder.Services.AddSingleton<ToolGuard>();

// MRTR 写操作确认：HMAC 签名令牌 + 一次性消费；按表写工具统一经 WriteToolExecutor
builder.Services.AddSingleton<IConfirmationService>(_ => new ConfirmationService(confirmationOptions));
builder.Services.AddSingleton<WriteToolExecutor>();

builder.Services.AddSingleton<ISchemaIntrospector, SchemaIntrospector>();
builder.Services.AddSingleton<ISqlExecutor, PostgrestRpcSqlExecutor>();
builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();

// ---------------------------------------------------------------------------
// 5. MCP Server：无状态 HTTP 传输，工具来自 GenericMcp.Tools 程序集
//    （含 Generated/ 下外挂生成器产出的按表 CRUD 工具）
// ---------------------------------------------------------------------------
builder.Services
    .AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    .WithToolsFromAssembly(typeof(DiscoveryTools).Assembly);

var app = builder.Build();

app.MapGet("/healthz", () =>
{
    var features = app.Services.GetRequiredService<IOptions<FeatureOptions>>().Value;
    return Results.Ok(new
    {
        status = "ok",
        authMode = authOptions.Mode.ToString(),
        features = new
        {
            crudRead = features.Crud.Read,
            crudWrite = features.Crud.Write,
            runSql = features.RunSql,
            exportCsv = features.ExportCsv,
            adminTools = features.AdminTools
        }
    });
});

app.MapMcp("/mcp");

app.Run();
