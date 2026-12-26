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

    private sealed class BoundRead(Guid expected, SingleReadClient client, AuthenticatedPrincipal user) : ISingleRead
    {
        private int consumed;
        public Task<string> ReadAsync(Guid id, CancellationToken cancellationToken)
        {
            if (id == Guid.Empty || id != expected || Interlocked.Exchange(ref consumed, 1) != 0)
                throw new UnauthorizedAccessException();
            return client.GetAsync(user, id, cancellationToken);
        }
    }

    public Task<string> RunAsync<TRequest, TResult>(Guid id, TRequest request,
        Func<ISingleRead, IBusinessTool<TRequest, TResult>> create,
        Func<TResult, bool> valid, CancellationToken ct)
    {
        if (http.HttpContext?.Items[typeof(AuthenticatedPrincipal)] is not AuthenticatedPrincipal user)
            throw new UnauthorizedAccessException();
        return guard.RunAsync(policy.Tool, user, null, true, async token =>
        {
            if (id == Guid.Empty) throw new ArgumentException("Missing resource identifier.");
            var context = new Context(Activity.Current?.TraceId.ToString() ?? throw new InvalidOperationException("Missing trace."));
            var result = await create(new BoundRead(id, client, user)).ExecuteAsync(request, context, token);
            if (!valid(result)) throw new InvalidDataException("Invalid tool result.");
            var body = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web)!.AsObject();
            body.Add("traceId", context.TraceId);
            return body.ToJsonString();
        }, ct);
    }
}
