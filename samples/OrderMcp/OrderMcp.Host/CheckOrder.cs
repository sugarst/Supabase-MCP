using GenericMcp.Business.Contracts;

namespace OrderMcp.Host;

internal sealed record OrderRequest(Guid OrderId, string? Amount, string? Status);
internal sealed record OrderFact(Guid Id, decimal Amount, string Status) : IReadFact;

internal sealed class CheckOrder(ISingleRead reader) : IBusinessTool<OrderRequest, CheckResult>
{
    public async Task<CheckResult> ExecuteAsync(OrderRequest request, IBusinessContext context, CancellationToken ct)
    {
        var check = OrderCheck.Parse(request.OrderId, request.Amount, request.Status);
        return check.Compare(await reader.ReadAsync<OrderFact>(check.Id, ct));
    }
}
