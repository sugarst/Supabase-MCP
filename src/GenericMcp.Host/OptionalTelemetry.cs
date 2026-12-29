using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace GenericMcp;

// Compiled into the existing hosts and the Hosting package. No runtime reference to a platform host.
internal static class OptionalTelemetry
{
    internal static void AddMcpTelemetry(this IServiceCollection services, IConfiguration config,
        string service, string source = "GenericMcp.Core")
    {
        if (!config.GetValue<bool>("Telemetry:Enabled")) return;
        if (!Uri.TryCreate(config["OTEL_EXPORTER_OTLP_ENDPOINT"], UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo + endpoint.Query + endpoint.Fragment != "")
            throw new InvalidOperationException("Expected an HTTP(S) OTLP endpoint without credentials, query or fragment.");

        // Only bounded application instruments. Never enable auto-capture of requests, SQL or tokens.
        services.AddOpenTelemetry().ConfigureResource(r => r.AddService(service, serviceNamespace: "mcp"))
            .WithTracing(t => t.AddSource(source).AddOtlpExporter(o => o.Endpoint = endpoint))
            .WithMetrics(m => m.AddMeter(source).AddOtlpExporter(o => o.Endpoint = endpoint));
    }
}
