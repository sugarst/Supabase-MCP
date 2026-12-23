using GenericMcp.Core.Auth;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace OrderMcp.Host;

// The internal adapter maps an opaque, audience-bound grant to a single user's get_orders.
// Never forward the Order bearer, accept a URL argument or share MCP sessions across users.
internal sealed class GenericOrdersClient(HttpClient http)
{
    public async Task<string> GetAsync(AuthenticatedPrincipal principal, Guid id, CancellationToken ct)
    {
        var grant = principal.Claims.FindFirst("order_grant")?.Value
            ?? throw new UnauthorizedAccessException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = http.BaseAddress!,
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            MaxReconnectionAttempts = 0,
            AdditionalHeaders = new Dictionary<string, string>
            {
                ["X-Order-Grant"] = grant,
                ["X-Order-Subject"] = principal.UserId
            }
        }, http, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: deadline.Token);
        var result = await client.CallToolAsync("get_orders", new Dictionary<string, object?> { ["id"] = id },
            cancellationToken: deadline.Token);
        if (result.IsError == true || result.Content is not [TextContentBlock { Text: var text }])
            throw new InvalidDataException("Generic order lookup failed.");
        return text;
    }
}
