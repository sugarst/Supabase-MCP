using BusinessMcp;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OrderMcp.Host;

WorkloadHost.Run(WebApplication.CreateBuilder(args), OrderCatalog.Policy, OrderCatalog.Register, "Audit:OrderIngressKey");

[McpServerToolType]
internal sealed class OrderTools(IHttpContextAccessor http, SingleReadClient orders, ToolGuard guard)
{
    [McpServerTool(Name = "check_order", ReadOnly = true)]
    [Description("核对本人一笔订单的金额和状态。至少给出一个预期值，金额为十进制字符串。")]
    public Task<string> CheckOrder(Guid orderId, string? expectedAmount = null, string? expectedStatus = null,
        CancellationToken ct = default)
    {
        var principal = (AuthenticatedPrincipal)http.HttpContext!.Items[typeof(AuthenticatedPrincipal)]!;
        return guard.RunAsync("check_order", principal, null, true, async token =>
        {
            var check = OrderCheck.Parse(orderId, expectedAmount, expectedStatus);
            var result = check.Compare(await orders.GetAsync(principal, check.Id, token));
            return JsonSerializer.Serialize(new { result = result.Result, differences = result.Differences,
                @checked = result.Checked, traceId = Activity.Current?.TraceId.ToString() });
        }, ct);
    }
}

internal static class OrderCatalog
{
    internal static readonly Workload Policy = new("order", "order.check", "check_order", "get_orders");

    internal static void Register(IServiceCollection services)
    {
        services.AddMcpServer().WithHttpTransport(o => o.Stateless = true)
            .WithTools<OrderTools>()
            .WithRequestFilters(f => f.AddCallToolFilter(next => (context, ct) =>
            {
                if (context.Params.Arguments?.Keys.Any(k => k is not ("orderId" or "expectedAmount" or "expectedStatus")) == true)
                    throw new McpProtocolException("Unexpected comparison field.", McpErrorCode.InvalidParams);
                return next(context, ct);
            }));
    }
}
