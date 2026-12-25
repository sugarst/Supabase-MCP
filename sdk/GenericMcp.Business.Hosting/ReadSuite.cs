using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenericMcp.Business.Contracts;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BusinessMcp;

// Approved host code owns bindings. Rule projects see only IBusinessTool and ISingleRead.
public sealed record ReadAnswer(string Result);
public sealed record ReadBinding(string Tool, string From, string Target,
    Func<ISingleRead, IBusinessTool<Guid, ReadAnswer>> Create, Func<ReadAnswer, bool> Valid);

public sealed class ReadSuite
{
    internal const string Client = "business-read";
    internal Workload Identity { get; }
    private readonly FrozenDictionary<string, ReadBinding> bindings;

    public ReadSuite(string service, string scope, params ReadBinding[] tools)
    {
        if (!Regex.IsMatch(service, @"\A[a-z][a-z0-9]{0,23}\z") ||
            !Regex.IsMatch(scope, @"\A" + service + @"\.[a-z]+\z") || tools.Length < 2)
            throw new ArgumentException("Expected a service, its own scope and multiple read tools.");
        Identity = new(service, scope, "", "");
        foreach (var t in tools)
            if (!Regex.IsMatch(t.Tool, @"\A[a-z][a-z0-9_]{0,63}\z") || t.Tool.Contains("__") ||
                !Regex.IsMatch(t.From, @"\A[a-zA-Z][a-zA-Z0-9_]{0,63}\z") ||
                !Regex.IsMatch(t.Target, @"\Aget_[a-z][a-z0-9_]{0,59}\z") || t.Create == null || t.Valid == null)
                throw new ArgumentException("Invalid read binding.");
        if (tools.Select(t => t.Tool).Distinct(StringComparer.Ordinal).Count() != tools.Length)
            throw new ArgumentException("Duplicate tool.");
        bindings = tools.ToFrozenDictionary(t => t.Tool, StringComparer.Ordinal);
    }

    private Workload Policy(ReadBinding t) => Identity with { Tool = t.Tool, Target = t.Target };

    private sealed class Audit(FrozenDictionary<string, WorkloadAuditSink> sinks) : IAuditSink
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct = default) =>
            sinks[record.ToolName].WriteAsync(record, ct);
    }

    public void ConfigureAudit(IServiceCollection services, IConfiguration config, string workloadKey)
    {
        var section = config.GetSection("Audit:Tools");
        if (!section.GetChildren().Select(s => s.Key).ToHashSet(StringComparer.Ordinal).SetEquals(bindings.Keys))
            throw new InvalidOperationException("Audit tools must match registered tools.");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { workloadKey };
        var secrets = bindings.Keys.ToFrozenDictionary(name => name, name =>
        {
            var key = section[name + ":Key"];
            if (key is not { Length: 64 } || !key.All(char.IsAsciiHexDigit) || !keys.Add(key))
                throw new InvalidOperationException("Independent audit keys required.");
            return key;
        });
        services.AddSingleton<IAuditSink>(sp => new Audit(bindings.Values.ToFrozenDictionary(t => t.Tool, t =>
            new WorkloadAuditSink(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<LoggingAuditSink>(),
                Policy(t), secrets[t.Tool]))));
    }

    public void Register<T>(IServiceCollection services) where T : class
    {
        var declared = typeof(T).GetMethods().Where(m => m.IsDefined(typeof(McpServerToolAttribute)))
            .ToDictionary(m => m.GetCustomAttribute<McpServerToolAttribute>()!.Name!);
        if (declared.Count != bindings.Count || bindings.Values.Any(t =>
            !declared.TryGetValue(t.Tool, out var m) || !m.GetCustomAttribute<McpServerToolAttribute>()!.ReadOnly ||
            m.GetParameters() is not [var id, var ct] || id.Name != t.From || id.ParameterType != typeof(Guid) ||
            ct.ParameterType != typeof(CancellationToken)))
            throw new InvalidOperationException("Tool declarations differ from approved bindings.");
        services.AddTransient<ReadDispatch>();
        services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<T>()
            .WithRequestFilters(f => f.AddCallToolFilter(next => async (context, ct) =>
            {
                if (!bindings.TryGetValue(context.Params.Name, out var binding) ||
                    context.Params.Arguments is not { Count: 1 } args ||
                    !args.TryGetValue(binding.From, out var value) || value.ValueKind != JsonValueKind.String ||
                    !value.TryGetGuid(out var id) || id == Guid.Empty)
                    throw new McpProtocolException("Invalid tool parameters.", McpErrorCode.InvalidParams);
                var http = context.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext!;
                http.Items.Add(typeof(ReadDispatch), new Invocation(Policy(binding), binding, id));
                try { return await next(context, ct); }
                finally { http.Items.Remove(typeof(ReadDispatch)); }
            }));
    }

    internal sealed record Invocation(Workload Policy, ReadBinding Binding, Guid Id);
}

public sealed class ReadDispatch(IHttpContextAccessor accessor, IHttpClientFactory clients, ToolGuard guard)
{
    public async Task<string> InvokeAsync(Guid id, CancellationToken ct)
    {
        var items = accessor.HttpContext?.Items;
        if (items == null || !items.Remove(typeof(ReadDispatch), out var current) ||
            current is not ReadSuite.Invocation call || call.Id != id)
            throw new UnauthorizedAccessException();
        using var http = clients.CreateClient(ReadSuite.Client);
        var execution = new BusinessExecution(accessor, new SingleReadClient(http, call.Policy), guard, call.Policy);
        return await execution.RunAsync(id, id, call.Binding.Create, call.Binding.Valid, ct);
    }
}

public static partial class WorkloadHost
{
    public static void Run<T>(WebApplicationBuilder builder, ReadSuite suite) where T : class
        => Start(builder, suite.Identity, suite.Register<T>, null, suite);
}
