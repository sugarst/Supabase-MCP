using GenericMcp.Business.Contracts;
using InventoryMcp.Domain;
using System.Text.Json;

internal sealed record StockRequest(Guid ItemId, int Quantity);
internal sealed record StockResult(string Result);

internal sealed class CheckStock(ISingleRead reader) : IBusinessTool<StockRequest, StockResult>
{
    public async Task<StockResult> ExecuteAsync(StockRequest request, IBusinessContext context, CancellationToken ct)
    {
        if (request.ItemId == Guid.Empty || request.Quantity < 1) throw new ArgumentException("Invalid stock request.");
        return new(Compare(request.ItemId, request.Quantity, await reader.ReadAsync(request.ItemId, ct)));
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
        return StockPolicy.Sufficient(available, quantity) ? "sufficient" : "insufficient";
    }
}
