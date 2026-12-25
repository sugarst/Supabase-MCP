using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using GenericMcp.Core;
using GenericMcp.Core.Auth;

namespace GenericMcp.Host;

internal static class CapabilityEndpoint
{
    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    internal static void UseCapabilities(this WebApplication app)
    {
        var port = app.Configuration.GetValue<int?>("Catalog:CapabilitiesPort");
        var pin = app.Configuration["Catalog:DelegationCertificateSha256"];
        var delegated = app.Configuration.GetValue<bool>("Catalog:DelegatedOnly");
        app.Use(async (ctx, next) =>
        {
            if ((ctx.Request.Headers.ContainsKey("X-Mcp-Context") && (!delegated || ctx.Connection.LocalPort != port)) ||
                (delegated && ctx.Connection.LocalPort != port && ctx.Request.Path.Value != "/healthz" &&
                 !(ctx.Connection.LocalPort == 8082 && ctx.Request.Path.StartsWithSegments("/internal"))))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            await next(ctx);
        });
        var comparison = app.Services.GetKeyedService<ToolCatalog>("comparison");
        if (port == null && pin == null && !delegated && comparison == null) return;
        if (delegated && comparison != null)
            throw new InvalidOperationException("Comparison catalog cannot serve delegated requests.");
        if (delegated && !string.IsNullOrEmpty(app.Configuration["Mcp:PathBase"]))
            throw new InvalidOperationException("Delegated MCP requires the fixed /mcp path.");
        if (port is null or < 1 or > 65535 or 8082 || pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigit)
            || (comparison ?? app.Services.GetRequiredService<ToolCatalog>()).Profile == null)
            throw new InvalidOperationException("Capabilities require a dedicated port, delegation certificate and read catalog.");

        app.UseWhen(ctx => ctx.Connection.LocalPort == port, branch =>
        {
            branch.Use(async (ctx, next) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                if (!ctx.Request.IsHttps || !HttpMethods.IsPost(ctx.Request.Method) ||
                    (ctx.Request.Path.Value != "/internal/capabilities" && (!delegated || ctx.Request.Path.Value != "/mcp")))
                {
                    ctx.Response.StatusCode = 404;
                    return;
                }
                var cert = await ctx.Connection.GetClientCertificateAsync(ctx.RequestAborted);
                if (cert == null || DateTime.UtcNow < cert.NotBefore.ToUniversalTime() ||
                    DateTime.UtcNow >= cert.NotAfter.ToUniversalTime() ||
                    !cert.GetCertHashString(HashAlgorithmName.SHA256).Equals(pin, StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 403;
                    await ctx.RequestServices.GetRequiredService<ToolGuard>().ReportAccessFailureAsync(false);
                    return;
                }
                await next(ctx);
            });
            McpEndpoints.RequireUser(branch);
            branch.Use(async (ctx, next) =>
            {
                if (ctx.Request.Path.Value == "/internal/capabilities")
                {
                    await QueryAsync(ctx, comparison);
                    return;
                }
                var principal = await ctx.RequestServices.GetRequiredService<ICurrentPrincipalAccessor>()
                    .GetRequiredAsync(ctx.RequestAborted);
                try
                {
                    if (!ctx.Request.Headers.ContainsKey("X-Mcp-Read-Only") ||
                        ctx.Request.ContentLength is not (> 0 and <= 65536))
                        throw new UnauthorizedAccessException();
                    var bytes = Convert.FromBase64String(ctx.Request.Headers["X-Mcp-Context"].ToString());
                    var context = JsonSerializer.Deserialize<BoundContext>(bytes, Input) ?? throw new JsonException();
                    ctx.Request.EnableBuffering();
                    var digest = await SHA256.HashDataAsync(ctx.Request.Body, ctx.RequestAborted);
                    ctx.Request.Body.Position = 0;
                    if (context.BodySha256 != Convert.ToHexStringLower(digest)) throw new UnauthorizedAccessException();
                    ctx.RequestServices.GetRequiredService<CatalogAuthorization>().Restrict(context.Restriction, principal);
                }
                catch (Exception e) when (e is FormatException or JsonException or UnauthorizedAccessException)
                {
                    ctx.Response.StatusCode = 403;
                    await ctx.RequestServices.GetRequiredService<ToolGuard>().ReportAccessFailureAsync(false, principal);
                    return;
                }
                await next(ctx);
            });
        });
    }

    private sealed record BoundContext(CapabilityRequest Restriction, string BodySha256);

    private static async Task QueryAsync(HttpContext ctx, ToolCatalog? comparison)
    {
        var ct = ctx.RequestAborted;
        if (ctx.Request.ContentLength is not (> 0 and <= 32768) || !ctx.Request.HasJsonContentType())
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        CapabilityRequest? input;
        try { input = await JsonSerializer.DeserializeAsync<CapabilityRequest>(ctx.Request.Body, Input, ct); }
        catch (JsonException) { input = null; }
        if (input == null)
        {
            ctx.Response.StatusCode = 400;
            return;
        }

        var principal = await ctx.RequestServices.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
        var access = comparison == null ? ctx.RequestServices.GetRequiredService<CatalogAuthorization>() :
            new CatalogAuthorization(comparison, ctx.RequestServices.GetRequiredService<ISchemaIntrospector>(), ctx.RequestServices);
        var guard = ctx.RequestServices.GetRequiredKeyedService<ToolGuard>("capabilities");
        Capabilities result;
        try
        {
            result = await guard.RunAsync("internal/capabilities", principal, null, true, innerCt =>
            {
                access.Restrict(input, principal);
                return access.CapabilitiesAsync(principal, innerCt);
            }, ct);
        }
        catch (UnauthorizedAccessException) { ctx.Response.StatusCode = 403; return; }
        catch (Exception) when (!ct.IsCancellationRequested) { ctx.Response.StatusCode = 503; return; }

        await ctx.Response.WriteAsJsonAsync(result, ct);
    }
}
