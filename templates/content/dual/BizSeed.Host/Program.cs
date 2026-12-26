using BusinessMcp;
using ModelContextProtocol.Server;
using System.ComponentModel;
using First = BizSeed_firstToolSeed.Domain.Policy;
using Second = BizSeed_secondToolSeed.Domain.Policy;

WorkloadHost.Run<BusinessTools>(WebApplication.CreateBuilder(args), BusinessTools.Suite);

[McpServerToolType]
internal sealed class BusinessTools(ReadDispatch _dispatch)
{
    internal const string Service = "serviceSeed";
    internal const string Scope = "serviceSeed.check";
    internal static readonly ReadSuite Suite = new(Service, Scope,
        new ReadBinding("firstToolSeed", "firstKeySeed", "firstTargetSeed",
            read => new ReadHandler(read, First.MeetsThreshold), ReadHandler.Valid),
        new ReadBinding("secondToolSeed", "secondKeySeed", "secondTargetSeed",
            read => new ReadHandler(read, Second.MeetsThreshold), ReadHandler.Valid));

    [McpServerTool(Name = "firstToolSeed", ReadOnly = true), Description("Evaluate firstToolSeed for a visible record.")]
    public Task<string> EvaluateFirst(Guid @firstKeySeed, CancellationToken _ct = default) =>
        _dispatch.InvokeAsync(@firstKeySeed, _ct);

    [McpServerTool(Name = "secondToolSeed", ReadOnly = true), Description("Evaluate secondToolSeed for a visible record.")]
    public Task<string> EvaluateSecond(Guid @secondKeySeed, CancellationToken _ct = default) =>
        _dispatch.InvokeAsync(@secondKeySeed, _ct);
}
