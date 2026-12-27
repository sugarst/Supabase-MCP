using BusinessMcp;
using GenericMcp.Business.Contracts;
using ModelContextProtocol.Server;
using System.ComponentModel;

WorkloadHost.Run<PartnerTools>(WebApplication.CreateBuilder(args), PartnerTools.Suite);

[McpServerToolType]
internal sealed class PartnerTools(ReadDispatch dispatch)
{
    internal static readonly ReadBinding Order = new("order_seen", "orderId", "get_orders",
        read => new Visibility(read, _ => Partner_order_seen.Domain.OrderPolicy.Select()), answer => answer.Result is "order_visible" or "not_visible");
    internal static readonly ReadBinding Stock = new("stock_seen", "itemId", "get_stock_items",
        read => new Visibility(read, _ => Partner_stock_seen.Domain.StockPolicy.Select()), answer => answer.Result is "stock_visible" or "not_visible");
    internal static readonly ReadSuite Suite = new("partner", "partner.check", Order, Stock);

    [McpServerTool(Name = "order_seen", ReadOnly = true), Description("Check order visibility.")]
    public Task<string> OrderSeen(Guid orderId, CancellationToken ct = default) => dispatch.InvokeAsync(orderId, ct);

    [McpServerTool(Name = "stock_seen", ReadOnly = true), Description("Check stock visibility.")]
    public Task<string> StockSeen(Guid itemId, CancellationToken ct = default) => dispatch.InvokeAsync(itemId, ct);
}
