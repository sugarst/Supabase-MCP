using System.Security.Cryptography.X509Certificates;
using GenericMcp;
using GenericMcp.Delegation;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
string[] bound = ["AUTH_MODE", "AUTH_URL", "SUPABASE_ISSUER", "ISSUER", "KEYCLOAK_BACKCHANNEL",
    "EXCHANGE_CLIENT", "WORKLOAD_TOKEN_ISSUER", "RESOURCE", "MCP_DATABASE_HOST", "MCP_DATABASE_PORT", "MCP_DATABASE_NAME"];
var approved = bound.Where(key => config[key] != null).ToDictionary(key => key, key => config[key]);
if (config["SecretsDirectory"] is { } path) config.AddKeyPerFile(path, optional: false, reloadOnChange: false);
if (approved.Any(pair => config[pair.Key] != pair.Value))
    throw new InvalidOperationException("A secret conflicts with the approved identity or database configuration.");
var catalogs = LivePolicy.Create(config);
var cfg = new Settings(config, catalogs.Prepare());
var certDir = cfg.Required("CERTIFICATE_DIRECTORY");
var cert = X509Certificate2.CreateFromPemFile(Path.Combine(certDir, "tls.crt"), Path.Combine(certDir, "tls.key"));
var db = PostgresConnection.Configure(cfg.Required("IDENTITY_DB"));
PostgresConnection.VerifyTarget(db, config["MCP_DATABASE_HOST"], config["MCP_DATABASE_PORT"], config["MCP_DATABASE_NAME"]);
db.MaxPoolSize = 8;
db.Timeout = 3;
db.CommandTimeout = 4;
db.IncludeErrorDetail = db.PersistSecurityInfo = false;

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
builder.Services.AddSingleton<State, PostgresState>();
if (cfg.Native)
{
    builder.Services.AddSingleton<IIdentityGuard, SupabaseGuard>();
    if (cfg.Rules.Length > 0) builder.Services.AddSingleton<WorkloadTokens>();
}
else
{
    builder.Services.AddSingleton<IdentityGuard>();
    builder.Services.AddSingleton<IIdentityGuard>(sp => sp.GetRequiredService<IdentityGuard>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<IdentityGuard>());
}
builder.Services.AddSingleton<Identity>();
builder.Services.AddSingleton<GatewayTokens>();
if (cfg.Portal)
{
    builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
    builder.Services.AddSingleton<DeveloperPortal>();
}
builder.Services.AddSingleton<PersonalAuthorizations>();
if (cfg.Personal)
{
    builder.Services.AddSingleton<PersonalKeys>();
    builder.Services.AddSingleton<PersonalRuntime>();
    builder.Services.AddSingleton<PersonalManagement>();
}
builder.Services.AddSingleton<ReleaseAuthorization>();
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
if (config.GetValue<bool>("Telemetry:Enabled"))
    builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService("delegation"))
        .WithTracing(t => t.AddSource(source).AddOtlpExporter())
        .WithMetrics(m => m.AddMeter(source).AddOtlpExporter());

var app = builder.Build();
if (cfg.Native && cfg.Rules.Length > 0) _ = app.Services.GetRequiredService<WorkloadTokens>();
app.UseLivePolicy(cfg, catalogs);
app.Run(DelegationEndpoint.Create(app));
app.Run();
