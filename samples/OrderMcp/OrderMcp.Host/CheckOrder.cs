using GenericMcp.Business.Contracts;

namespace OrderMcp.Host;

internal sealed record OrderRequest(Guid OrderId, string? Amount, string? Status);

internal sealed class CheckOrder(ISingleRead reader) : IBusinessTool<OrderRequest, CheckResult>
{
    public async Task<CheckResult> ExecuteAsync(OrderRequest request, IBusinessContext context, CancellationToken ct)
    {
        var check = OrderCheck.Parse(request.OrderId, request.Amount, request.Status);
        return check.Compare(await reader.ReadAsync(check.Id, ct));
    }
}
