using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Tools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GenericMcp.Host;

internal static class McpEndpoints
{
    internal static void AddToolCatalog(this IServiceCollection services, FeatureOptions features,
        ReadCatalog? profile = null, IEnumerable<Type>? generatedTypes = null, ReadCatalog? comparison = null)
    {
        var types = generatedTypes?.ToArray() ??
            [.. typeof(DiscoveryTools).Assembly.GetTypes(), .. typeof(BuildProfile).Assembly.GetTypes()];
        var catalog = new ToolCatalog(features, profile, types);
        if (comparison != null)
        {
            if (profile != null) throw new InvalidOperationException("Only one active catalog is supported.");
            services.AddKeyedSingleton("comparison", new ToolCatalog(features, comparison, types));
        }
        services.AddSingleton(catalog);
        if (catalog.Adapter != null) services.AddSingleton(catalog.Adapter);
        // Capability lookups must not consume an end user's MCP permits during comparison.
        services.AddKeyedSingleton<ToolRateLimiter>("capabilities");
        services.AddKeyedSingleton<ToolGuard>("capabilities", (sp, _) => new ToolGuard(
            sp.GetRequiredService<IAuditSink>(),
            sp.GetRequiredKeyedService<ToolRateLimiter>("capabilities")));
        services.AddScoped<CatalogAuthorization>();
        services.AddScoped<ITablePermissions>(sp => sp.GetRequiredService<CatalogAuthorization>());
        services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools(catalog.Tools)
            .WithRequestFilters(filters => filters
            .AddCallToolFilter(next => async (context, ct) =>
            {
                var services = context.Services!;
                var principal = await services.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
                var guard = services.GetRequiredService<ToolGuard>();
                var access = services.GetRequiredService<CatalogAuthorization>();
                var tool = catalog.Find(context.Params.Name);
                bool allowed;
                try
                {
                    allowed = tool != null && context.Params.Arguments?.Keys.Any(k => !tool.Parameters.Contains(k)) != true &&
                        await access.CanCallAsync(tool, principal, ct);
                }
                catch
                {
                    await guard.ReportAccessFailureAsync(true, principal);
                    throw;
                }
                if (allowed) return await next(context, ct);

                const string message = "当前身份无权调用该工具。";
                try
                {
                    return await guard.RunAsync<CallToolResult>("tools/denied", principal,
                        tool?.Name ?? "unknown", features.Extended || tool != null,
                        _ => Task.FromException<CallToolResult>(new UnauthorizedAccessException(message)), ct);
                }
                catch (UnauthorizedAccessException)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = message }] };
                }
            })
            .AddListToolsFilter(next => async (context, ct) =>
            {
                var services = context.Services!;
                var principal = await services.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
                var guard = services.GetRequiredService<ToolGuard>();
                return await guard.RunAsync("tools/list", principal, null, rateLimited: true, async innerCt =>
                {
                    var result = await next(context, innerCt);
                    var access = services.GetRequiredService<CatalogAuthorization>();
                    var visible = await access.VisibleAsync(principal, innerCt);
                    result.Tools = result.Tools.Where(t => visible.Contains(t.Name)).ToList();
                    return result;
                }, ct);
            }));
    }

    internal static void MapAuthenticatedMcp(this WebApplication app, string path = "/mcp")
    {
        app.UseWhen(context => context.Request.Path.StartsWithSegments(path), RequireUser);
        app.MapMcp(path);
    }

    internal static void RequireUser(IApplicationBuilder branch)
    {
        branch.Use(async (context, next) =>
        {
            Task Reject(bool unavailable = false) =>
                context.RequestServices.GetService<ToolGuard>()?.ReportAccessFailureAsync(unavailable)
                ?? Task.CompletedTask;
            try
            {
                var accessor = context.RequestServices.GetRequiredService<ICurrentPrincipalAccessor>();
                var principal = await accessor.GetRequiredAsync(context.RequestAborted);
                var roles = principal.Claims.FindAll("role").ToArray();
                if (roles is not [{ Value: "authenticated" }])
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await Reject();
                    return;
                }
            }
            catch (UnauthorizedAccessException)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                await Reject();
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException ||
                (ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await Reject(true);
                return;
            }

            await next(context);
        });
    }
}
