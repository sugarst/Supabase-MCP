using System.Text.Json;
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
        ReadCatalog? profile = null, IEnumerable<Type>? generatedTypes = null, IWriteAdapter? adapter = null)
    {
        var catalog = new ToolCatalog(features, profile, generatedTypes ?? typeof(ToolCatalog).Assembly.GetTypes(), adapter);
        services.AddSingleton(catalog);
        if (catalog.Adapter != null) services.AddSingleton(catalog.Adapter);
        RegisterMcp(services, features, catalog.Tools);
    }

    internal static void AddRuntimeCatalog(this IServiceCollection services, FeatureOptions features)
    {
        RegisterMcp(services, features, new ToolCatalog(features, null, []).Tools);
    }

    private static void RegisterMcp(IServiceCollection services, FeatureOptions features, IReadOnlyList<McpServerTool> tools)
    {
        // Capability lookups must not consume an end user's MCP permits.
        services.AddKeyedSingleton<ToolRateLimiter>("capabilities");
        services.AddKeyedSingleton<ToolGuard>("capabilities", (sp, _) => new ToolGuard(
            sp.GetRequiredService<IAuditSink>(),
            sp.GetRequiredKeyedService<ToolRateLimiter>("capabilities")));
        services.AddScoped<CatalogAuthorization>();
        services.AddScoped<ITablePermissions>(sp => sp.GetRequiredService<CatalogAuthorization>());
        services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools(tools)
            .WithRequestFilters(filters => filters
            .AddCallToolFilter(next => async (context, ct) =>
            {
                var services = context.Services!;
                var principal = await services.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
                var guard = services.GetRequiredService<ToolGuard>();
                var access = services.GetRequiredService<CatalogAuthorization>();
                var catalog = services.GetRequiredService<ToolCatalog>();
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
                if (allowed)
                {
                    if (catalog.Runtime is not { } snapshot) return await next(context, ct);
                    try
                    {
                        if (tool!.Table == null)
                        {
                            var result = await next(context, ct);
                            await access.CheckCurrentAsync(ct);
                            return result;
                        }
                        var reader = services.GetRequiredService<SnapshotReader>();
                        var read = snapshot.Reads[tool.Name];
                        var body = await guard.RunAsync(tool.Name, principal, true, async token =>
                        {
                            var text = await reader.ExecuteAsync(snapshot, read, context.Params.Arguments ??
                                new Dictionary<string, JsonElement>(), principal, access.Source, token);
                            await access.CheckCurrentAsync(token);
                            return text;
                        }, ct);
                        // Audit delivery may have awaited I/O across an activation or revocation.
                        await access.CheckCurrentAsync(ct);
                        return new CallToolResult { Content = [new TextContentBlock { Text = body }] };
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        return new CallToolResult { IsError = true,
                            Content = [new TextContentBlock { Text = "读取失败或授权已失效。" }] };
                    }
                }

                const string message = "当前身份无权调用该工具。";
                try
                {
                    return await guard.RunAsync<CallToolResult>("tools/denied", principal,
                        features.Extended || tool != null,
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
                var page = await guard.RunAsync("tools/list", principal, rateLimited: true, async innerCt =>
                {
                    var result = await next(context, innerCt);
                    var access = services.GetRequiredService<CatalogAuthorization>();
                    var visible = await access.VisibleAsync(principal, innerCt);
                    var catalog = services.GetRequiredService<ToolCatalog>();
                    if (catalog.Runtime is { } snapshot)
                        foreach (var read in snapshot.Reads.Values.OrderBy(r => r.Description.Name, StringComparer.Ordinal))
                            if (visible.Contains(read.Description.Name)) result.Tools.Add(read.Description);
                    result.Tools = result.Tools.Where(t => visible.Contains(t.Name)).ToList();
                    if (catalog.Runtime != null) await access.CheckCurrentAsync(innerCt);
                    return result;
                }, ct);
                if (services.GetRequiredService<ToolCatalog>().Runtime != null)
                    await services.GetRequiredService<CatalogAuthorization>().CheckCurrentAsync(ct);
                return page;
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
