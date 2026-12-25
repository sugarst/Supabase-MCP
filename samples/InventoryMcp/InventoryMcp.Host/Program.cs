using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text.Json;
using BusinessMcp;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

WorkloadHost.Run(WebApplication.CreateBuilder(args), StockCatalog.Policy, StockCatalog.Register);

[McpServerToolType]
internal sealed class StockTools(IHttpContextAccessor http, SingleReadClient stock, ToolGuard guard)
{
    [McpServerTool(Name = "check_stock", ReadOnly = true)]
    [Description("核对当前用户可见的库存是否满足所需数量。不存在与不可见均返回 not_visible。")]
    public Task<string> CheckStock(Guid itemId, [Range(1, int.MaxValue)] int quantity, CancellationToken ct = default)
    {
        var principal = (AuthenticatedPrincipal)http.HttpContext!.Items[typeof(AuthenticatedPrincipal)]!;
        return guard.RunAsync("check_stock", principal, null, true, async token =>
        {
            if (itemId == Guid.Empty || quantity < 1) throw new ArgumentException("Invalid stock request.");
            var result = Compare(itemId, quantity, await stock.GetAsync(principal, itemId, token));
            return JsonSerializer.Serialize(new { result, traceId = Activity.Current!.TraceId.ToString() });
        }, ct);
    }

    internal static string Compare(Guid itemId, int quantity, string text)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var row = doc.RootElement;
        if (row.ValueKind == JsonValueKind.Null) return "not_visible";
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) ||
            id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var actual) || actual != itemId ||
            !row.TryGetProperty("available", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var available) || available < 0)
            throw new InvalidDataException("Unexpected stock response.");
        return available >= quantity ? "sufficient" : "insufficient";
    }
}

internal static class StockCatalog
{
    internal static readonly Workload Policy = new("inventory", "inventory.check", "check_stock", "get_stock_items");

    internal static void Register(IServiceCollection services)
    {
        services.AddMcpServer().WithHttpTransport(o => o.Stateless = true)
            .WithTools<StockTools>()
            .WithRequestFilters(f => f.AddCallToolFilter(next => (context, ct) =>
            {
                if (context.Params.Arguments is not { Count: 2 } args ||
                    !args.TryGetValue("itemId", out var id) || id.ValueKind != JsonValueKind.String ||
                    !args.TryGetValue("quantity", out var qty) || qty.ValueKind != JsonValueKind.Number || !qty.TryGetInt32(out _))
                    throw new McpProtocolException("Expected itemId and integer quantity.", McpErrorCode.InvalidParams);
                return next(context, ct);
            }));
    }
}
