using BusinessMcp;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;
using BizSeed.Domain;

if (BusinessTools.Binding.Target == "get_demo_records" || BusinessTools.Projection(BusinessTools.Binding.Tool).ContainsKey("score"))
    throw new InvalidOperationException("BLOCKED: synthetic binding is confined to LocalMock.");
WorkloadHost.Run(WebApplication.CreateBuilder(args), BusinessTools.Binding, BusinessTools.Register);

[McpServerToolType]
internal sealed class BusinessTools(BusinessExecution _execution)
{
    internal static readonly Workload Binding = new("serviceSeed", "serviceSeed.check", "firstToolSeed", "firstTargetSeed");
    internal static string Service => Binding.Service;
    internal static string Scope => Binding.Scope;
    internal static IReadOnlyDictionary<string,string> Projection(string tool) =>
        tool == Binding.Tool ? ReadFacts.Columns<FirstFact>() : throw new InvalidDataException();

    internal static void Register(IServiceCollection services) =>
        services.AddReadTool<BusinessTools>(Binding, args => args is { Count: 1 } &&
            args.TryGetValue("firstKeySeed", out var value) && value.ValueKind == JsonValueKind.String &&
            value.TryGetGuid(out var id) && id != Guid.Empty);

    [McpServerTool(Name = "firstToolSeed", ReadOnly = true), Description("Evaluate firstToolSeed for a visible record.")]
    public Task<string> Evaluate(Guid @firstKeySeed, CancellationToken _ct = default) =>
        _execution.RunAsync<Guid, ReadAnswer>(@firstKeySeed, @firstKeySeed,
            read => new ReadHandler<FirstFact>(read, Policy.MeetsThreshold), ReadHandler<FirstFact>.Valid, _ct);
}
