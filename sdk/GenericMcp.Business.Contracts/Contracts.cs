namespace GenericMcp.Business.Contracts;

public interface IBusinessContext
{
    string TraceId { get; }
}

public interface IBusinessTool<in TRequest, TResult>
{
    Task<TResult> ExecuteAsync(TRequest request, IBusinessContext context, CancellationToken cancellationToken);
}

public interface ISingleRead
{
    Task<string> ReadAsync(Guid id, CancellationToken cancellationToken);
}
