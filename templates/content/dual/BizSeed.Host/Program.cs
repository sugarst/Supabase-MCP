using BusinessMcp;
using ModelContextProtocol.Server;
using System.ComponentModel;
using First = BizSeed_firstToolSeed.Domain.Policy;
using Second = BizSeed_secondToolSeed.Domain.Policy;

if (new[] { "firstTargetSeed", "secondTargetSeed" }.Contains("get_demo_records") ||
    BusinessTools.Projection("firstToolSeed").ContainsKey("score") ||
    BusinessTools.Projection("secondToolSeed").ContainsKey("score"))
    throw new InvalidOperationException("BLOCKED: synthetic binding is confined to LocalMock.");
WorkloadHost.Run<BusinessTools>(WebApplication.CreateBuilder(args), BusinessTools.Suite);

internal sealed record SecondFact(Guid Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("secondFieldSeed")] int Value) : IValueFact;

[McpServerToolType]
internal sealed class BusinessTools(ReadDispatch _dispatch)
{
    internal const string Service = "serviceSeed";
    internal const string Scope = "serviceSeed.check";
    internal static IReadOnlyDictionary<string,string> Projection(string tool) => tool switch
    {
        "firstToolSeed" => ReadFacts.Columns<FirstFact>(),
        "secondToolSeed" => ReadFacts.Columns<SecondFact>(),
        _ => throw new InvalidDataException()
    };
    internal static readonly ReadSuite Suite = new(Service, Scope,
        new ReadBinding("firstToolSeed", "firstKeySeed", "firstTargetSeed",
            read => new ReadHandler<FirstFact>(read, First.MeetsThreshold), ReadHandler<FirstFact>.Valid),
        new ReadBinding("secondToolSeed", "secondKeySeed", "secondTargetSeed",
            read => new ReadHandler<SecondFact>(read, Second.MeetsThreshold), ReadHandler<SecondFact>.Valid));

    [McpServerTool(Name = "firstToolSeed", ReadOnly = true), Description("Evaluate firstToolSeed for a visible record.")]
    public Task<string> EvaluateFirst(Guid @firstKeySeed, CancellationToken _ct = default) =>
        _dispatch.InvokeAsync(@firstKeySeed, _ct);

    [McpServerTool(Name = "secondToolSeed", ReadOnly = true), Description("Evaluate secondToolSeed for a visible record.")]
    public Task<string> EvaluateSecond(Guid @secondKeySeed, CancellationToken _ct = default) =>
        _dispatch.InvokeAsync(@secondKeySeed, _ct);
}
