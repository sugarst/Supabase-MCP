using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

// Compiled only into Tests and LocalHost. No network fallback or production credentials.
internal sealed class FixtureWire(Func<string, Guid, string> resolve) : HttpMessageHandler, IHttpClientFactory
{
    public Action<JsonElement>? Observe { get; init; }

    public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://fixture.invalid/mcp") };

    internal WebApplication Build(WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.AddSingleton(Options.Create(new RateLimitOptions()));
        services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        services.AddSingleton<IAuditSink, LoggingAuditSink>();
        services.AddSingleton<ToolGuard>();
        RegisterFixture.Configure(services, this);
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.Items[typeof(AuthenticatedPrincipal)] = new AuthenticatedPrincipal("actor", null, new HashSet<string>(),
                "fixture", new ClaimsPrincipal(new ClaimsIdentity([new Claim("serviceSeed_grant", "fixture")])));
            await next(ctx);
        });
        app.MapMcp("/mcp");
        return app;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Headers.Authorization != null ||
            request.Headers.GetValues("X-serviceSeed-Grant").Single() != "fixture" ||
            request.Headers.GetValues("X-serviceSeed-Subject").Single() != "actor")
            throw new InvalidOperationException("Unexpected identity.");
        var rpc = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
        if (!rpc.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
        var info = new { name = "fixture", version = "1" };
        var capabilities = new { tools = new { } };
        object result;
        switch (rpc.GetProperty("method").GetString())
        {
            case "server/discover":
                result = new { supportedVersions = new[] { "2026-07-28" }, capabilities,
                    serverInfo = info, ttlMs = 0, cacheScope = "private" };
                break;
            case "initialize":
                result = new { protocolVersion = rpc.GetProperty("params").GetProperty("protocolVersion"),
                    capabilities, serverInfo = info };
                break;
            case "tools/call":
                var call = rpc.GetProperty("params");
                Observe?.Invoke(call);
                var text = resolve(call.GetProperty("name").GetString()!, call.GetProperty("arguments").GetProperty("id").GetGuid());
                result = new { content = new[] { new { type = "text", text } } };
                break;
            default:
                throw new InvalidOperationException("Unexpected RPC.");
        }
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, result }) };
    }
}
