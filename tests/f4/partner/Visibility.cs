using BusinessMcp;
using GenericMcp.Business.Contracts;

internal sealed record VisibleRow(Guid Id) : IReadFact;

internal sealed class Visibility(ISingleRead read, Func<VisibleRow, string> evaluate) : IBusinessTool<Guid, ReadAnswer>
{
    public async Task<ReadAnswer> ExecuteAsync(Guid id, IBusinessContext context, CancellationToken ct)
    {
        var row = await read.ReadAsync<VisibleRow>(id, ct);
        return new(row == null ? "not_visible" : evaluate(row));
    }
}
