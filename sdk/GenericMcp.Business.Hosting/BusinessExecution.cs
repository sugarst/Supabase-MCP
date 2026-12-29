using System.Diagnostics;
using System.Text.Json;
using GenericMcp.Business.Contracts;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BusinessMcp;

public static class BusinessRegistration
{
    public static void AddReadTool<T>(this IServiceCollection services, Workload policy,
        Func<IDictionary<string, JsonElement>?, bool> validate) where T : class
    {
        services.AddSingleton(policy);
        services.AddTransient<BusinessExecution>();
        services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<T>()
            .WithRequestFilters(f => f.AddCallToolFilter(next => (context, ct) =>
            {
                if (context.Params.Name != policy.Tool || !validate(context.Params.Arguments))
                    throw new McpProtocolException("Invalid tool parameters.", McpErrorCode.InvalidParams);
                return next(context, ct);
            }));
    }
}

// Only the host sees transport identity. A new bound capability is created for each invocation.
public sealed class BusinessExecution(IHttpContextAccessor http, SingleReadClient client, ToolGuard guard, Workload policy)
{
    private sealed record Context(string TraceId) : IBusinessContext;

    private sealed class BoundRead(Guid expected, SingleReadClient client, AuthenticatedPrincipal user,
        CancellationToken budget) : ISingleRead
    {
        private int consumed;
        internal bool Completed => Volatile.Read(ref consumed) == 2;
        public async Task<T?> ReadAsync<T>(Guid id, CancellationToken cancellationToken) where T : class, IReadFact
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget, cancellationToken);
            linked.Token.ThrowIfCancellationRequested();
            if (id == Guid.Empty || id != expected || Interlocked.CompareExchange(ref consumed, 1, 0) != 0)
                throw new UnauthorizedAccessException();
            var row = await client.GetAsync<T>(user, id, linked.Token);
            Volatile.Write(ref consumed, 2);
            return row;
        }
    }

    public Task<string> RunAsync<TRequest, TResult>(Guid id, TRequest request,
        Func<ISingleRead, IBusinessTool<TRequest, TResult>> create,
        Func<TResult, bool> valid, CancellationToken ct)
    {
        if (http.HttpContext?.Items[typeof(AuthenticatedPrincipal)] is not AuthenticatedPrincipal user)
            throw new UnauthorizedAccessException();
        return guard.RunAsync(policy.Tool, user, true, async token =>
        {
            if (id == Guid.Empty) throw new ArgumentException("Missing resource identifier.");
            var context = new Context(Activity.Current?.TraceId.ToString() ?? throw new InvalidOperationException("Missing trace."));
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(6));
            var read = new BoundRead(id, client, user, budget.Token);
            TResult result;
            try
            {
                result = await create(read).ExecuteAsync(request, context, budget.Token).WaitAsync(budget.Token);
                budget.Token.ThrowIfCancellationRequested();
                if (!read.Completed || !valid(result)) throw new InvalidDataException("Invalid tool result.");
            }
            finally { await budget.CancelAsync(); }
            var body = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!.AsObject();
            body.Add("traceId", context.TraceId);
            return body.ToJsonString();
        }, ct);
    }
}
