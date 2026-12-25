using GenericMcp.Core.Auth;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BusinessMcp;

internal sealed class SingleReadClient(HttpClient http, Workload workload)
{
    public async Task<string> GetAsync(AuthenticatedPrincipal principal, Guid id, CancellationToken ct)
    {
        var grant = principal.Claims.FindFirst(workload.Service + "_grant")?.Value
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
                [$"X-{workload.Service}-Grant"] = grant,
                [$"X-{workload.Service}-Subject"] = principal.UserId
            }
        }, http, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: deadline.Token);
        var result = await client.CallToolAsync(workload.Target, new Dictionary<string, object?> { ["id"] = id },
            cancellationToken: deadline.Token);
        if (result.IsError == true || result.Content is not [TextContentBlock { Text: var text }])
            throw new InvalidDataException("Generic lookup failed.");
        return text;
    }
}
