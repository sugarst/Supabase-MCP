using BusinessMcp;
using GenericMcp.Business.Contracts;
using System.Text.Json;

internal sealed class Visibility(ISingleRead read, Func<JsonElement, string> evaluate) : IBusinessTool<Guid, ReadAnswer>
{
    public async Task<ReadAnswer> ExecuteAsync(Guid id, IBusinessContext context, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await read.ReadAsync(id, ct), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var row = doc.RootElement;
        var found = row.ValueKind != JsonValueKind.Null;
        if (found && row.GetProperty("id").GetGuid() != id) throw new InvalidDataException();
        return new(found ? evaluate(row) : "not_visible");
    }
}
