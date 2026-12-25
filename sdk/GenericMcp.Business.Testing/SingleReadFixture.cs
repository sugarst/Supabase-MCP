using GenericMcp.Business.Contracts;

namespace GenericMcp.Business.Testing;

public sealed record TestContext(string TraceId) : IBusinessContext;

public sealed class SingleReadFixture(Guid expectedId, string response) : ISingleRead
{
    private int calls;
    public int Calls => calls;

    public Task<string> ReadAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedId == Guid.Empty || id != expectedId || Interlocked.Increment(ref calls) != 1)
            throw new InvalidOperationException("AI005: unexpected lookup.");
        return Task.FromResult(response);
    }
}
