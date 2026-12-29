using GenericMcp.Core.Auth;
using GenericMcp.Business.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BusinessMcp;

public sealed class SingleReadClient(HttpClient http, Workload workload)
{
    public async Task<T?> GetAsync<T>(AuthenticatedPrincipal principal, Guid id, CancellationToken ct)
        where T : class, IReadFact
    {
        ct.ThrowIfCancellationRequested();
        if (id == Guid.Empty) throw new ArgumentException("Missing row key.");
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
        deadline.Token.ThrowIfCancellationRequested();
        return ReadFacts.Decode<T>(id, text);
    }
}

public static class ReadFacts
{
    // Evidence is generated from the same CLR fact consumed by the handler.
    public static IReadOnlyDictionary<string,string> Columns<T>() where T : class, IReadFact =>
        typeof(T).GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.GetCustomAttributes(typeof(JsonPropertyNameAttribute), false)
                .OfType<JsonPropertyNameAttribute>().SingleOrDefault()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name),
                p => p.PropertyType == typeof(Guid) ? "uuid" : p.PropertyType == typeof(int) ? "integer" :
                    p.PropertyType == typeof(decimal) ? "numeric" : p.PropertyType == typeof(string) ? "text" :
                    throw new InvalidDataException("Unsupported fact type."), StringComparer.Ordinal);

    private static readonly JsonSerializerOptions Strict = new()
    {
        // Every projected column must be present, even with an optional constructor
        // parameter or a property initializer. Absence is not a business default.
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            if (typeof(IReadFact).IsAssignableFrom(info.Type))
                foreach (var property in info.Properties) property.IsRequired = true;
        }),
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static T? Decode<T>(Guid expected, string body) where T : class, IReadFact
    {
        if (expected == Guid.Empty || string.IsNullOrWhiteSpace(body) ||
            System.Text.Encoding.UTF8.GetByteCount(body) > 1_048_576)
            throw new InvalidDataException("Invalid row envelope.");
        try
        {
            var row = JsonSerializer.Deserialize<T>(body, Strict);
            if (row != null && row.Id != expected) throw new InvalidDataException("Unexpected row key.");
            return row;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Row differs from the approved projection.");
        }
    }
}
