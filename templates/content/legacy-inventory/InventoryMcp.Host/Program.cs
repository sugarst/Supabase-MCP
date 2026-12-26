using BusinessMcp;
using GenericMcp.Business.Contracts;
using InventoryMcp.Domain;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

WorkloadHost.Run(WebApplication.CreateBuilder(args), StockCatalog.Policy, StockCatalog.Register);

[McpServerToolType]
internal sealed class StockTools(BusinessExecution execution)
{
    [McpServerTool(Name = "check_stock", ReadOnly = true)]
    [Description("核对当前用户可见的库存是否满足所需数量。不存在与不可见均返回 not_visible。")]
    public Task<string> CheckStock(Guid itemId, [Range(1, int.MaxValue)] int quantity, CancellationToken ct = default)
        => execution.RunAsync<StockRequest, StockResult>(itemId, new(itemId, quantity),
            read => new CheckStock(read), r => r.Result is "sufficient" or "insufficient" or "not_visible", ct);
}

internal static class StockCatalog
{
    internal static readonly Workload Policy = new("inventory", "inventory.check", "check_stock", "get_stock_items");

    internal static void Register(IServiceCollection services) =>
        services.AddReadTool<StockTools>(Policy, args => args is { Count: 2 } &&
            args.TryGetValue("itemId", out var id) && id.ValueKind == JsonValueKind.String &&
            args.TryGetValue("quantity", out var qty) && qty.ValueKind == JsonValueKind.Number && qty.TryGetInt32(out _));
}
