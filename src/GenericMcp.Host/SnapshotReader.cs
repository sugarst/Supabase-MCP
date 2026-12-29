using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Csv;
using static GenericMcp.Host.ReadSnapshot;

namespace GenericMcp.Host;

// Named client is configured without redirects or cookies. Only the delegated user JWT
// can read rows. The metadata connection is never used as a data-plane fallback.
internal sealed class SnapshotReader(HttpClient http, ISchemaIntrospector schema,
    Microsoft.Extensions.Options.IOptions<SupabaseOptions>? options = null)
{
    private static string Scalar(ColumnInfo column, JsonElement value) => column.DataType switch
    {
        "uuid" when value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) =>
            id.ToString("D"),
        "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) =>
            n.ToString(CultureInfo.InvariantCulture),
        "smallint" when value.TryGetInt16(out var small) => small.ToString(CultureInfo.InvariantCulture),
        "bigint" when value.TryGetInt64(out var big) => big.ToString(CultureInfo.InvariantCulture),
        "numeric" when value.TryGetDecimal(out var amount) => amount.ToString(CultureInfo.InvariantCulture),
        "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean() ? "true" : "false",
        "date" when DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) => value.GetString()!,
        "timestamp with time zone" or "timestamp without time zone" when value.TryGetDateTimeOffset(out _) => value.GetString()!,
        "text" or "character varying" when value.ValueKind == JsonValueKind.String => value.GetString()!,
        _ => throw new InvalidDataException("Unexpected field type.")
    };

    internal async Task<string> ExecuteAsync(ReadSnapshot snapshot, Read read,
        IDictionary<string, JsonElement> args, AuthenticatedPrincipal user, string? source, CancellationToken ct)
    {
        Check(snapshot.Reads.TryGetValue(read.Description.Name, out var current) && ReferenceEquals(read, current));
        var columns = source == null ? read.Columns : read.Nested.GetValueOrDefault(source);
        if (columns == null) throw new UnauthorizedAccessException();
        var properties = read.Description.InputSchema.GetProperty("properties");
        Check(args.Keys.All(k => properties.TryGetProperty(k, out _)));
        var live = await schema.DescribeTableAsync(read.Table, ct);
        Check(live != null && snapshot.Matches(live));

        var count = read.Operation == "row.count";
        var query = new List<string> { "select=" + (count ? "id" : string.Join(',', columns.Select(c => c.Name))) };
        var limit = read.Operation == "row.list" ? 20 : 1000;
        Guid? key = null;
        if (read.Operation == "row.get")
        {
            Check(args.TryGetValue("id", out var id));
            key = id.GetGuid();
            Check(key != Guid.Empty);
            query.Add($"id=eq.{key:D}");
            limit = 1;
        }
        if (args.TryGetValue("limit", out var size)) limit = size.GetInt32();
        Check(limit is >= 1 and <= 1000);
        if (!count) query.Add("limit=" + limit.ToString(CultureInfo.InvariantCulture));
        if (args.TryGetValue("offset", out var offset))
        {
            Check(offset.GetInt32() >= 0);
            query.Add("offset=" + offset.GetInt32().ToString(CultureInfo.InvariantCulture));
        }
        foreach (var column in read.Filters)
        {
            if (!args.TryGetValue(column.Name, out var value)) continue;
            var literal = Scalar(column, value);
            Check(literal.Length <= 512);
            query.Add(column.Name + "=eq." + Uri.EscapeDataString(literal));
        }

        using var request = new HttpRequestMessage(count ? HttpMethod.Head : HttpMethod.Get,
            (options?.Value.UsePostgrestSidecar == true ? "" : "rest/v1/") + read.Table + "?" + string.Join('&', query));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user.RawToken);
        if (count) request.Headers.Add("Prefer", "count=exact");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(http.Timeout);
        ct = deadline.Token;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (!count) await response.Content.LoadIntoBufferAsync(1024 * 1024, ct);
        live = await schema.DescribeTableAsync(read.Table, ct);
        Check(live != null && snapshot.Matches(live));
        if (count)
        {
            // PostgREST uses "*/n" or "start-end/n" without an HTTP range unit.
            var range = response.Content.Headers.GetValues("Content-Range").Single();
            if (!System.Text.RegularExpressions.Regex.IsMatch(range, @"\A(?:\*|[0-9]+-[0-9]+)/[0-9]+\z") ||
                !int.TryParse(range[(range.LastIndexOf('/') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var total))
                throw new InvalidDataException("Invalid count response.");
            return JsonSerializer.Serialize(new { count = total });
        }
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct),
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 3 });
        var rows = document.RootElement;
        Check(rows.GetArrayLength() <= limit);
        var csv = new List<IReadOnlyList<string?>>();
        foreach (var row in rows.EnumerateArray())
        {
            Check(row.EnumerateObject().Count() == columns.Length);
            var values = new List<string?>();
            foreach (var column in columns)
            {
                Check(row.TryGetProperty(column.Name, out var value));
                var literal = value.ValueKind == JsonValueKind.Null && column.IsNullable
                    ? null : Scalar(column, value);
                if (column.Name == "id" && key != null) Check(value.GetGuid() == key);
                values.Add(literal);
            }
            if (read.Operation == "row.export") csv.Add(values);
        }
        return read.Operation switch
        {
            "row.get" => rows.GetArrayLength() == 0 ? "null" : rows[0].GetRawText(),
            "row.list" => rows.GetRawText(),
            "row.export" => CsvWriter.Write(columns.Select(c => c.Name).ToArray(), csv),
            _ => throw new InvalidDataException()
        };
    }
}
