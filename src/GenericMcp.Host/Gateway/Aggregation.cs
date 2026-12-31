using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GenericMcp.Gateway;

// This role runs only in the gateway Deployment. No database access, issuer keys or user tokens.
internal sealed record BackendTool(string Service, string Local, string[] Scopes);

internal sealed class Aggregation
{
    private readonly CatalogFiles<Dictionary<string, BackendTool>> files;
    private readonly TokenValidationParameters validation;
    private readonly string routeHash;
    private readonly JsonWebTokenHandler tokens = new();

    internal Aggregation(string directory, byte[] route)
    {
        routeHash = Convert.ToHexStringLower(SHA256.HashData(route));
        using var config = JsonDocument.Parse(route, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = config.RootElement;
        var keys = new JsonWebKeySet(root.GetProperty("jwks").GetRawText()).GetSigningKeys();
        if (root.GetProperty("issuer").GetString() != "https://delegation.internal" ||
            root.GetProperty("audience").GetString() != "https://gateway.internal/mcp" ||
            keys.Count == 0 || keys.Any(k => k.KeySize < 3072 || string.IsNullOrEmpty(k.KeyId)))
            throw new InvalidDataException("Invalid gateway trust configuration.");
        validation = new TokenValidationParameters
        {
            ValidIssuer = "https://delegation.internal", ValidAudience = "https://gateway.internal/mcp",
            ValidAlgorithms = ["RS256"], ValidTypes = ["at+jwt"], IssuerSigningKeys = keys,
            ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.Zero, TryAllIssuerSigningKeys = false,
            IgnoreTrailingSlashWhenValidatingAudience = false
        };
        files = new(directory, Compile);
    }

    internal static Dictionary<string, BackendTool> Compile(string policy, string projection)
    {
        using var doc = JsonDocument.Parse(policy);
        var root = doc.RootElement;
        var index = new Dictionary<string, BackendTool>(StringComparer.Ordinal);
        void Add(string service, string tool, string[] scopes)
        {
            if (!Regex.IsMatch(service, @"\A[a-z][a-z0-9]{0,23}\z") ||
                service is "gateway" or "delegation" or "entry" or "auth" or "docs" or "api" or "db" or "kc" ||
                !tool.StartsWith(service + "__", StringComparison.Ordinal) ||
                !Regex.IsMatch(tool[(service.Length+2)..], @"\A[a-z][a-z0-9_]{0,63}\z") ||
                !scopes.Contains("generic.read"))
                throw new InvalidDataException("Invalid gateway route.");
            index.Add(tool, new(service, tool[(service.Length+2)..], scopes));
        }
        foreach (var item in root.GetProperty("direct").EnumerateArray())
            Add("generic", item.GetProperty("tool").GetString()!,
                item.GetProperty("scopes").Deserialize<string[]>()!);
        foreach (var rule in root.GetProperty("rules").EnumerateArray())
        {
            var service = rule.GetProperty("service").GetString()!;
            var scope = rule.GetProperty("scope").GetString()!;
            if (service == "generic" || !scope.StartsWith(service + ".", StringComparison.Ordinal) ||
                rule.GetProperty("audience").GetString() != service + "-mcp" ||
                !index.ContainsKey("generic__" + rule.GetProperty("target").GetString()))
                throw new InvalidDataException("Unbound business route.");
            Add(service, rule.GetProperty("tool").GetString()!, ["generic.read", scope]);
        }
        return index;
    }

    private async Task Authorize(HttpContext http)
    {
        var header = http.Request.Headers.Authorization;
        if (header.Count != 1 || !header.ToString().StartsWith("Bearer ", StringComparison.Ordinal))
            throw new UnauthorizedAccessException();
        var result = await tokens.ValidateTokenAsync(header.ToString()[7..], validation);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt ||
            string.IsNullOrEmpty(jwt.Subject) || jwt.ValidTo <= jwt.IssuedAt ||
            jwt.ValidTo - jwt.IssuedAt > TimeSpan.FromSeconds(45))
            throw new UnauthorizedAccessException();
        var scopes = jwt.GetPayloadValue<string>("scope").Split(' ').ToHashSet(StringComparer.Ordinal);
        if (!scopes.Contains("generic.read")) throw new UnauthorizedAccessException();
        var revision = jwt.GetPayloadValue<int>("catalog_revision");
        if (revision <= 0 || jwt.GetPayloadValue<long>("catalog_epoch") <= 0)
            throw new UnauthorizedAccessException();
        var policy = jwt.GetPayloadValue<string>("catalog_policy");
        var projection = jwt.GetPayloadValue<string>("catalog_projection");
        files.RequireRevision(revision, policy, projection);
        var version = await files.ResolveAsync((v, _) => Task.FromResult(
            v.Policy == policy && v.Projection == projection && v.Revision == revision), http.RequestAborted);
        var allowed = new Dictionary<string,BackendTool>(StringComparer.Ordinal);
        if (http.Request.Method == "POST")
        {
            foreach (var name in jwt.GetPayloadValue<string[]>("generic_tools").Select(n => "generic__" + n)
                .Concat(jwt.GetPayloadValue<string[]>("business_tools")))
            {
                if (!version.Value.TryGetValue(name, out var route) || !route.Scopes.All(scopes.Contains) ||
                    route.Service != "generic" && jwt.GetPayloadValue<string>("pilot") != "enabled")
                    throw new UnauthorizedAccessException();
                allowed.Add(name, route);
            }
        }
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, jwt.Subject),
            new Claim("sub", jwt.Subject)], "Gateway"));
        http.Items[typeof(Dispatch)] = new Dispatch(http, allowed);
    }

    internal void Map(WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            if (ctx.Connection.LocalPort == 8097)
            {
                ctx.Response.StatusCode = ctx.Request.Path == "/live" && HttpMethods.IsGet(ctx.Request.Method) ? 204 : 404;
                return;
            }
            if (ctx.Request.Path == "/ready")
            {
                try
                {
                    files.ReportStaged(ctx.Response.Headers);
                    ctx.Response.Headers["X-Gateway-Route"] = routeHash;
                    ctx.Response.StatusCode = 204;
                }
                catch (InvalidDataException) { ctx.Response.StatusCode = 503; }
                return;
            }
            if (ctx.Request.Path.Value != "/mcp") { ctx.Response.StatusCode = 404; return; }
            if (!HttpMethods.IsPost(ctx.Request.Method)) { ctx.Response.StatusCode = 405; return; }
            if (ctx.Request.Headers.ContainsKey("mcp-session-id") || ctx.Request.Headers.ContainsKey("last-event-id"))
            { ctx.Response.StatusCode = 400; return; }
            try { await Authorize(ctx); }
            catch (InvalidOperationException) { ctx.Response.StatusCode = 503; return; }
            catch (Exception) when (!ctx.RequestAborted.IsCancellationRequested)
            { ctx.Response.StatusCode = 401; return; }
            await next(ctx);
        });
        app.MapMcp("/mcp");
    }

    internal static void Register(IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        static Dispatch Current(IServiceProvider? sp) =>
            (Dispatch)sp!.GetRequiredService<IHttpContextAccessor>().HttpContext!.Items[typeof(Dispatch)]!;
        services.AddMcpServer().WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .WithListToolsHandler((request, ct) => Current(request.Services).List(request.Params, ct))
            .WithCallToolHandler((request, ct) => Current(request.Services).Call(request.Params!, ct));
    }

    internal static async Task RunAsync(string[] args)
    {
        var gateway = new Aggregation("/catalog", File.ReadAllBytes("/config/route.yaml"));
        using var cert = X509Certificate2.CreateFromPemFile("/tls/tls.crt", "/tls/tls.key");
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
        builder.Services.AddMcpTelemetry(builder.Configuration, "gateway", Dispatch.Source);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestHeadersTotalSize = 64 * 1024;
            server.Limits.MaxRequestBodySize = 65536;
            server.ListenLocalhost(1975);
            server.ListenAnyIP(8097); // Pod-only liveness. Never map MCP on this listener.
        });
        builder.Services.AddHttpClient("mcp-backend").ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { ClientCertificates = { cert }, AllowAutoRedirect = false, UseCookies = false,
                UseProxy = false }).RemoveAllLoggers();
        Register(builder.Services);
        var app = builder.Build();
        gateway.Map(app);
        await app.RunAsync();
    }
}

internal sealed class Dispatch(HttpContext http, IReadOnlyDictionary<string, BackendTool> allowed)
{
    internal const string Source = "GenericMcp.Gateway";
    private static readonly System.Diagnostics.ActivitySource Traces = new(Source);
    private static readonly System.Diagnostics.Metrics.Meter Metrics = new(Source);
    private static readonly System.Diagnostics.Metrics.Counter<long> Failures =
        Metrics.CreateCounter<long>("mcp.gateway.backend.failures");

    private async Task<T> Send<T>(string service, Func<McpClient,CancellationToken,Task<T>> execute, CancellationToken ct)
    {
        using var span = Traces.StartActivity("mcp.gateway.backend", System.Diagnostics.ActivityKind.Client);
        span?.SetTag("mcp.backend", service);
        try { return await Forward(service, execute, ct); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            span?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            Failures.Add(1, new KeyValuePair<string,object?>("mcp.backend", service));
            throw;
        }
    }

    private async Task<T> Forward<T>(string service, Func<McpClient,CancellationToken,Task<T>> execute, CancellationToken ct)
    {
        var generic = service == "generic";
        var name = generic ? "X-Generic-Grant" : $"X-{service}-Token";
        var value = http.Request.Headers[name];
        if (value.Count != 1 || string.IsNullOrWhiteSpace(value[0])) throw new UnauthorizedAccessException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var upstream = http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("mcp-backend");
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(generic ? "https://delegation:8080/generic" : $"https://{service}:8443/mcp"),
            EnableStandaloneGetStream = false, MaxReconnectionAttempts = 0, TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string,string> { [generic ? name : "Authorization"] = value[0]! }
        }, upstream, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: deadline.Token);
        return await execute(client, deadline.Token);
    }

    internal async ValueTask<ListToolsResult> List(ListToolsRequestParams? args, CancellationToken ct)
    {
        if (args?.Cursor != null) throw new InvalidDataException("Unexpected aggregate cursor.");
        var groups = allowed.Values.Select(r => r.Service).Distinct(StringComparer.Ordinal);
        var pages = await Task.WhenAll(groups.Select(async service =>
        {
            try
            {
                // Discovery fans out in parallel. A slow optional backend must not consume
                // the full call budget of every healthy service.
                using var discovery = CancellationTokenSource.CreateLinkedTokenSource(ct, http.RequestAborted);
                if (service != "generic") discovery.CancelAfter(TimeSpan.FromSeconds(2));
                return await Send(service, async (client, token) =>
                {
                    var tools = new Dictionary<string,Tool>(StringComparer.Ordinal);
                    string? cursor = null;
                    var seen = new HashSet<string>();
                    do
                    {
                        var page = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, token);
                        foreach (var tool in page.Tools)
                        {
                            var key = service + "__" + tool.Name;
                            if (allowed.TryGetValue(key, out var route) && route.Service == service)
                            {
                                tool.Name = key;
                                tools.Add(key, tool);
                            }
                        }
                        cursor = page.NextCursor;
                    } while (cursor != null && seen.Count < 16 && seen.Add(cursor));
                    if (cursor != null) throw new InvalidDataException("Invalid backend pagination.");
                    return tools.Values.ToArray();
                }, discovery.Token);
            }
            catch (Exception) when (service != "generic" && !ct.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested)
            {
                // An unavailable business cannot hide or redirect another service.
                return Array.Empty<Tool>();
            }
        }));
        return new ListToolsResult { Tools = pages.SelectMany(p => p).OrderBy(t => t.Name, StringComparer.Ordinal).ToList() };
    }

    internal async ValueTask<CallToolResult> Call(CallToolRequestParams args, CancellationToken ct)
    {
        if (!allowed.TryGetValue(args.Name, out var route)) throw new UnauthorizedAccessException();
        args.Name = route.Local;
        return await Send(route.Service, async (client, token) => await client.CallToolAsync(args, token), ct);
    }
}
