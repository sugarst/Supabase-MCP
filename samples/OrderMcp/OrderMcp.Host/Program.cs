using BusinessMcp;
using GenericMcp.Business.Contracts;
using System.ComponentModel;
using ModelContextProtocol.Server;
using OrderMcp.Host;

WorkloadHost.Run(WebApplication.CreateBuilder(args), OrderCatalog.Policy, OrderCatalog.Register, "Audit:OrderIngressKey");

[McpServerToolType]
internal sealed class OrderTools(BusinessExecution execution)
{
    [McpServerTool(Name = "check_order", ReadOnly = true)]
    [Description("核对本人一笔订单的金额和状态。至少给出一个预期值，金额为十进制字符串。")]
    public Task<string> CheckOrder(Guid orderId, string? expectedAmount = null, string? expectedStatus = null,
        CancellationToken ct = default)
        => execution.RunAsync<OrderRequest, CheckResult>(orderId, new(orderId, expectedAmount, expectedStatus),
            read => new CheckOrder(read), r => r.Result is "match" or "mismatch" or "not_found_or_not_visible" or "needs_review", ct);
}

internal static class OrderCatalog
{
    internal static readonly Workload Policy = new("order", "order.check", "check_order", "get_orders");

    internal static void Register(IServiceCollection services) =>
        services.AddReadTool<OrderTools>(Policy,
            args => args?.Keys.All(k => k is "orderId" or "expectedAmount" or "expectedStatus") == true);
}
