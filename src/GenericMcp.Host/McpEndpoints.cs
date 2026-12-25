using System.Reflection;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Tools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GenericMcp.Host;

internal static class McpEndpoints
{
    internal static void AddToolCatalog(this IServiceCollection services, FeatureOptions features)
    {
        var tools = new List<McpServerTool>();
        var tables = new Dictionary<string, (string Name, bool Write)>(StringComparer.Ordinal);

        void Add(MethodInfo method, string? table = null, bool write = false)
        {
            var tool = McpServerTool.Create(method, context =>
                ActivatorUtilities.CreateInstance(context.Services!, method.DeclaringType!));
            tools.Add(tool);
            if (table is not null) tables.Add(tool.ProtocolTool.Name, (table, write));
        }

        var methods = typeof(DiscoveryTools).Assembly.GetTypes()
            .Where(type => type.IsDefined(typeof(McpServerToolTypeAttribute)))
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        foreach (var method in methods)
        {
            if (features.Crud.Read && method.GetCustomAttribute<GeneratedTableReadAttribute>() is { } read &&
                (!read.IsExport || features.ExportCsv))
                Add(method, read.TableName);
            if (features.Extended && features.Crud.Write && method.GetCustomAttribute<GeneratedTableWriteAttribute>() is { } write)
                Add(method, write.TableName, write: true);
        }

        if (features.Extended)
        {
            if (features.Crud.Write && features.AtomicOrderWrites)
                Add(typeof(OrderReceiptTools).GetMethod(nameof(OrderReceiptTools.GetOrderOperation))!, "orders", true);
            if (features.RunSql)
            {
                Add(typeof(SqlTools).GetMethod(nameof(SqlTools.RunSql))!);
                if (features.ExportCsv) Add(typeof(ExportTools).GetMethod(nameof(ExportTools.ExportTableCsv))!);
            }
            if (features.StorageBuckets.Length > 0)
            {
                Add(typeof(SupabaseTools).GetMethod(nameof(SupabaseTools.ListBuckets))!);
                Add(typeof(SupabaseTools).GetMethod(nameof(SupabaseTools.ListFiles))!);
            }
            if (features.ReadOnlyFunctions.Length > 0)
                Add(typeof(SupabaseTools).GetMethod(nameof(SupabaseTools.InvokeFunction))!);
            if (features.AdminTools)
                Add(typeof(SupabaseTools).GetMethod(nameof(SupabaseTools.AuthListUsers))!);
        }

        services.AddScoped<ITablePermissions>(sp => new CatalogPermissions(sp, features, tables));
        services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<DiscoveryTools>()
            .WithTools(tools)
            .WithRequestFilters(filters => filters
            .AddCallToolFilter(next => async (context, ct) =>
            {
                if (!features.Extended) return await next(context, ct);
                var requestServices = context.Services!;
                var principal = await requestServices.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
                var name = context.Params.Name;
                ToolRoles roles;
                try { roles = await ToolAuthorization.ResolveAsync(requestServices, principal, ct); }
                catch
                {
                    await requestServices.GetRequiredService<ToolGuard>().ReportAccessFailureAsync(true, principal);
                    throw;
                }
                if (ToolAuthorization.Allows(name, roles, features, principal, tables))
                    return await next(context, ct);

                const string message = "当前身份无权调用该工具。";
                var guard = requestServices.GetRequiredService<ToolGuard>();
                try
                {
                    return await guard.RunAsync<CallToolResult>("tools/denied", principal,
                        tools.Any(t => t.ProtocolTool.Name == name) ? name : "unknown", true,
                        _ => Task.FromException<CallToolResult>(new UnauthorizedAccessException(message)), ct);
                }
                catch (UnauthorizedAccessException)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = message }] };
                }
            })
            .AddListToolsFilter(next => async (context, ct) =>
            {
                var requestServices = context.Services!;
                var principal = await requestServices.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
                var guard = requestServices.GetRequiredService<ToolGuard>();
                return await guard.RunAsync("tools/list", principal, null, rateLimited: true, async innerCt =>
                {
                    var result = await next(context, innerCt);
                    var roles = features.Extended
                        ? await ToolAuthorization.ResolveAsync(requestServices, principal, innerCt)
                        : ToolRoles.Reader;
                    var access = tables.Count == 0 ? null :
                        await requestServices.GetRequiredService<ISchemaIntrospector>().ListTableAccessAsync(innerCt);
                    result.Tools = result.Tools.Where(tool =>
                    {
                        if (!ToolAuthorization.Allows(tool.Name, roles, features, principal, tables)) return false;
                        if (!tables.TryGetValue(tool.Name, out var table)) return true;
                        return access!.TryGetValue(table.Name, out var writable) &&
                               (!table.Write || writable);
                    }).ToList();
                    return result;
                }, ct);
            }));
    }

    internal static void MapAuthenticatedMcp(this WebApplication app, string path = "/mcp")
    {
        app.UseWhen(context => context.Request.Path.StartsWithSegments(path), branch =>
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
        });

        app.MapMcp(path);
    }
}
