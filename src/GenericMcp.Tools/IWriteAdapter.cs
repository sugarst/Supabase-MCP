using System.Reflection;
using GenericMcp.Core;
using GenericMcp.Core.Auth;

namespace GenericMcp.Tools;

/// <summary>Only compiled adapters may choose RPCs. A tool binding includes its authorization operation.</summary>
public interface IWriteAdapter
{
    string Id { get; }
    string Table { get; }
    IReadOnlyDictionary<string, string> Operations { get; }
    MethodInfo ReceiptTool { get; }
    bool RequiresRevision(string tool);
    bool ValidRevision(string value);
    Task<string> ReadRevisionAsync(IPostgrestGateway rpc, WriteRequest request, CancellationToken ct);
    Task<string> ApplyAsync(IPostgrestGateway rpc, WriteRequest request, string nonce, string revision, CancellationToken ct);
    Task<string> ReadReceiptAsync(IPostgrestGateway rpc, AuthenticatedPrincipal user, string operationId, CancellationToken ct);
}

public sealed record WriteRequest(string Tool, IReadOnlyDictionary<string, object?> Arguments,
    AuthenticatedPrincipal Principal);
