using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

// Only finite initialize and tools/list responses are inspected. Never buffer or replay tools/call streams.
internal static class CatalogResponse
{
    private const int Limit = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task<(byte[] Body, string Version)> Initialize(HttpContent content,
        JsonElement request, CancellationToken ct)
    {
        var id = request.Field("id");
        string? version = null;
        string Message(string json)
        {
            var rpc = JsonSerializer.Deserialize<JsonElement>(json, ReleasePolicy.Json);
            var result = rpc.Field("result");
            Require(rpc.Text("jsonrpc") == "2.0" && JsonElement.DeepEquals(id, rpc.Field("id")) &&
                !rpc.TryGetProperty("error", out _) && !rpc.TryGetProperty("method", out _) &&
                result.Field("capabilities").ValueKind == JsonValueKind.Object &&
                result.Field("serverInfo").Text("name") is { Length: > 0 } &&
                result.Field("serverInfo").Text("version") is { Length: > 0 }, 502);
            version = result.Text("protocolVersion");
            Require(version is "2025-06-18" or "2025-11-25" &&
                version == request.Field("params").Text("protocolVersion"), 502);
            return json;
        }
        try
        {
            var body = await Read(content, Message, () => version != null, ct);
            return (body, version!);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        { throw new Rejected(502); }
    }

    internal static Task<byte[]> Filter(HttpContent content, JsonElement request, Decision decision, CancellationToken ct)
    {
        var id = request.Field("id");
        Require(id.ValueKind is JsonValueKind.String or JsonValueKind.Number, 400);
        bool complete = false;
        string Message(string json)
        {
            var rpc = JsonSerializer.Deserialize<JsonElement>(json, ReleasePolicy.Json);
            Require(!complete && rpc.Text("jsonrpc") == "2.0", 502);
            if (rpc.Text("method")?.StartsWith("notifications/", StringComparison.Ordinal) == true)
            {
                Require(!rpc.TryGetProperty("id", out _) && !rpc.TryGetProperty("result", out _) &&
                    !rpc.TryGetProperty("error", out _), 502);
                return json;
            }
            var result = rpc.Field("result");
            Require(JsonElement.DeepEquals(id, rpc.Field("id")) &&
                rpc.EnumerateObject().All(p => p.Name is "jsonrpc" or "id" or "result") &&
                result.Field("tools").ValueKind == JsonValueKind.Array &&
                result.EnumerateObject().All(p => p.Name is "tools" or "nextCursor" or "_meta" or "ttlMs" or "cacheScope") &&
                result.Field("nextCursor").ValueKind is JsonValueKind.String or JsonValueKind.Undefined or JsonValueKind.Null, 502);
            var root = JsonNode.Parse(json)!;
            // Envoy can attach cache hints to the aggregate. A filtered page is bound to
            // the current principal and epoch and must never inherit that cache lifetime.
            var page = root["result"]!.AsObject();
            page.Remove("ttlMs");
            page.Remove("cacheScope");
            var tools = page["tools"]!.AsArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = tools.Count - 1; i >= 0; i--)
            {
                var item = tools[i]?.AsObject();
                var name = item?["name"]?.GetValue<string>();
                Require(!string.IsNullOrEmpty(name) && seen.Add(name) &&
                    !item!.Any(p => p.Key != "name" && p.Key.Equals("name", StringComparison.OrdinalIgnoreCase)), 502);
                if (!decision.Tools.Contains(name!)) tools.RemoveAt(i);
            }
            complete = true;
            return root.ToJsonString();
        }

        return Read(content, Message, () => complete, ct);
    }

    private static async Task<byte[]> Read(HttpContent content, Func<string,string> message,
        Func<bool> done, CancellationToken ct)
    {
        var type = content.Headers.ContentType?.MediaType;
        Require(type is "application/json" or "text/event-stream" && content.Headers.ContentLength is not > Limit, 502);
        if (type == "application/json")
        {
            await content.LoadIntoBufferAsync(Limit, ct);
            var body = message(Utf8.GetString(await content.ReadAsByteArrayAsync(ct)));
            Require(done(), 502);
            return Utf8.GetBytes(body);
        }

        // A server may keep the SSE connection open after the matching response.
        // Hold the page until it has been validated, then finish at that event boundary.
        using var reader = new StreamReader(await content.ReadAsStreamAsync(ct), Utf8, false);
        var output = new StringBuilder();
        var data = new List<string>();
        var line = new StringBuilder();
        var block = new char[4096];
        int total = 0;
        bool afterCr = false;
        while (!done())
        {
            var count = await reader.ReadAsync(block, ct);
            Require(count > 0 && (total += count) <= Limit, 502);
            for (int i = 0; i < count && !done(); i++)
            {
                var ch = block[i];
                if (afterCr && ch == '\n') { afterCr = false; continue; }
                afterCr = ch == '\r';
                if (ch is not ('\n' or '\r')) { line.Append(ch); continue; }
                var value = line.ToString();
                line.Clear();
                if (value.Length == 0)
                {
                    if (data.Count > 0)
                    {
                        output.Append("data: ").Append(message(string.Join('\n', data))).Append('\n');
                        data.Clear();
                    }
                    output.Append('\n');
                }
                else if (value.StartsWith("data:", StringComparison.Ordinal)) data.Add(value[5..].TrimStart(' '));
                else
                {
                    Require(value.StartsWith(':') || value.StartsWith("event:", StringComparison.Ordinal) ||
                        value.StartsWith("id:", StringComparison.Ordinal) || value.StartsWith("retry:", StringComparison.Ordinal), 502);
                    output.Append(value).Append('\n');
                }
            }
        }
        return Utf8.GetBytes(output.ToString());
    }
}
