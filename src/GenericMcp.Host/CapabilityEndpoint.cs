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
        if (port == null && pin == null) return;
        if (port is null or < 1 or > 65535 or 8082 || pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigit)
            || app.Services.GetRequiredService<ToolCatalog>().Profile == null)
            throw new InvalidOperationException("Capabilities require a dedicated port, delegation certificate and read catalog.");

        app.MapWhen(ctx => ctx.Connection.LocalPort == port, branch =>
        {
            branch.Use(async (ctx, next) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                if (!ctx.Request.IsHttps || !HttpMethods.IsPost(ctx.Request.Method) ||
                    ctx.Request.Path.Value != "/internal/capabilities")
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
            branch.Run(QueryAsync);
        });
    }

    private static async Task QueryAsync(HttpContext ctx)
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
        var access = ctx.RequestServices.GetRequiredService<CatalogAuthorization>();
        var guard = ctx.RequestServices.GetRequiredService<ToolGuard>();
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
