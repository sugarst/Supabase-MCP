using System.Reflection;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Tools;
using ModelContextProtocol.Server;

namespace GenericMcp.Host;

internal static class ReadOnlyMcp
{
    internal static void AddReadOnlyMcp(this IServiceCollection services, FeatureOptions features)
    {
        var tableTools = new List<McpServerTool>();
        var tablesByTool = new Dictionary<string, string>(StringComparer.Ordinal);
        if (features.Crud.Read)
        {
            var methods = typeof(DiscoveryTools).Assembly.GetTypes()
                .Where(type => type.IsDefined(typeof(McpServerToolTypeAttribute)))
                .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));

            foreach (var method in methods)
            {
                var exposure = method.GetCustomAttribute<GeneratedTableReadAttribute>();
                if (exposure is null || (exposure.IsExport && !features.ExportCsv))
                {
                    continue;
                }

                var tool = McpServerTool.Create(method, context =>
                    ActivatorUtilities.CreateInstance(context.Services!, method.DeclaringType!));
                tableTools.Add(tool);
                tablesByTool.Add(tool.ProtocolTool.Name, exposure.TableName);
            }
        }

        services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<DiscoveryTools>()
            .WithTools(tableTools)
            .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, ct) =>
            {
                var requestServices = context.Services!;
                var principal = await requestServices.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
                var guard = requestServices.GetRequiredService<ToolGuard>();
                return await guard.RunAsync("tools/list", principal, null, rateLimited: true, async innerCt =>
                {
                    var result = await next(context, innerCt);
                    if (tablesByTool.Count == 0)
                    {
                        return result;
                    }

                    var introspector = requestServices.GetRequiredService<ISchemaIntrospector>();
                    var exposed = (await introspector.ListExposedTableNamesAsync(innerCt)).ToHashSet(StringComparer.Ordinal);
                    result.Tools = result.Tools.Where(tool =>
                        !tablesByTool.TryGetValue(tool.Name, out var tableName) || exposed.Contains(tableName)).ToList();
                    return result;
                }, ct);
            }));
    }

    internal static void MapReadOnlyMcp(this WebApplication app)
    {
        app.UseWhen(context => context.Request.Path.StartsWithSegments("/mcp"), branch =>
        {
            branch.Use(async (context, next) =>
            {
                try
                {
                    var accessor = context.RequestServices.GetRequiredService<ICurrentPrincipalAccessor>();
                    var principal = await accessor.GetRequiredAsync(context.RequestAborted);
                    var roles = principal.Claims.FindAll("role").ToArray();
                    if (roles is not [{ Value: "authenticated" }])
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException ||
                    (ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested))
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }

                await next(context);
            });
        });

        app.MapMcp("/mcp");
    }
}
