using GenericMcp.Business.Contracts;
using InventoryMcp.Domain;

internal sealed record StockRequest(Guid ItemId, int Quantity);
internal sealed record StockFact(Guid Id, int Available) : IReadFact;
internal sealed record StockResult(string Result);

internal sealed class CheckStock(ISingleRead reader) : IBusinessTool<StockRequest, StockResult>
{
    public async Task<StockResult> ExecuteAsync(StockRequest request, IBusinessContext context, CancellationToken ct)
    {
        if (request.ItemId == Guid.Empty || request.Quantity < 1) throw new ArgumentException("Invalid stock request.");
        return new(Compare(request.ItemId, request.Quantity, await reader.ReadAsync<StockFact>(request.ItemId, ct)));
    }

    internal static string Compare(Guid itemId, int quantity, StockFact? row)
    {
        if (row == null) return "not_visible";
        if (row.Id != itemId || row.Available < 0)
            throw new InvalidDataException("Unexpected stock response.");
        return StockPolicy.Sufficient(row.Available, quantity) ? "sufficient" : "insufficient";
    }
}
