using System.Text.Json;
using BusinessMcp;
using GenericMcp.Business.Contracts;

// Example projection for synthetic data. Confirm fields and outcomes before registration.
internal sealed class ReadHandler(ISingleRead reader, Func<int, bool> meetsThreshold)
    : IBusinessTool<Guid, ReadAnswer>
{
    internal static bool Valid(ReadAnswer answer) =>
        answer.Result is "eligible" or "ineligible" or "not_visible";

    public async Task<ReadAnswer> ExecuteAsync(Guid id, IBusinessContext context, CancellationToken ct)
    {
        if (id == Guid.Empty) throw new ArgumentException("Missing UUID.");
        using var doc = JsonDocument.Parse(await reader.ReadAsync(id, ct),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var row = doc.RootElement;
        if (row.ValueKind == JsonValueKind.Null) return new("not_visible");
        if (row.ValueKind != JsonValueKind.Object ||
            !row.TryGetProperty("id", out var key) || key.ValueKind != JsonValueKind.String ||
            !key.TryGetGuid(out var actual) || actual != id ||
            !row.TryGetProperty("score", out var field) || field.ValueKind != JsonValueKind.Number ||
            !field.TryGetInt32(out var score) || score < 0)
            throw new InvalidDataException("Unexpected record.");
        return new(meetsThreshold(score) ? "eligible" : "ineligible");
    }
}
