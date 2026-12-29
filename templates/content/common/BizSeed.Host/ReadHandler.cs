using System.Text.Json.Serialization;
using BusinessMcp;
using GenericMcp.Business.Contracts;

internal interface IValueFact : IReadFact
{
    int Value { get; }
}

internal sealed record FirstFact(Guid Id, [property: JsonPropertyName("firstFieldSeed")] int Value) : IValueFact;

internal sealed class ReadHandler<T>(ISingleRead reader, Func<int, bool> evaluate)
    : IBusinessTool<Guid, ReadAnswer> where T : class, IValueFact
{
    internal static bool Valid(ReadAnswer answer) =>
        answer.Result is "positiveSeed" or "negativeSeed" or "not_visible";

    public async Task<ReadAnswer> ExecuteAsync(Guid id, IBusinessContext context, CancellationToken ct)
    {
        if (id == Guid.Empty) throw new ArgumentException("Missing UUID.");
        var row = await reader.ReadAsync<T>(id, ct);
        if (row == null) return new("not_visible");
        if (row.Value < 0) throw new InvalidDataException("Invalid fact.");
        return new(evaluate(row.Value) ? "positiveSeed" : "negativeSeed");
    }
}
