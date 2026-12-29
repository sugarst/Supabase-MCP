namespace GenericMcp.Business.Contracts;

public interface IBusinessContext
{
    string TraceId { get; }
}

public interface IBusinessTool<in TRequest, TResult>
{
    Task<TResult> ExecuteAsync(TRequest request, IBusinessContext context, CancellationToken cancellationToken);
}

// Trusted host bindings select a closed, minimal projection. Domain rules receive facts only.
public interface IReadFact
{
    Guid Id { get; }
}

public interface ISingleRead
{
    Task<T?> ReadAsync<T>(Guid id, CancellationToken cancellationToken) where T : class, IReadFact;
}
