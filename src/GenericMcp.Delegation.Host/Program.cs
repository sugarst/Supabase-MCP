using System.Security.Cryptography.X509Certificates;
using GenericMcp.Delegation;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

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
builder.Services.AddSingleton<State, PostgresState>();
builder.Services.AddSingleton<IdentityGuard>();
builder.Services.AddSingleton<IIdentityGuard>(sp => sp.GetRequiredService<IdentityGuard>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<IdentityGuard>());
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
app.Run(DelegationEndpoint.Create(app));
app.Run();
