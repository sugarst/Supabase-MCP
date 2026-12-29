using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Csv;
using static GenericMcp.Tests.ReadSnapshot;

namespace GenericMcp.Tests;

// No network transport is registered. The fixture supplies an in-memory PostgREST handler.
internal sealed class SnapshotReadTrial(HttpClient http, ISchemaIntrospector schema)
{
    internal sealed record Grant(string Source, Guid Id);

    private static string Scalar(ColumnInfo column, JsonElement value) => column.DataType switch
    {
        "uuid" when value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) =>
            id.ToString("D"),
        "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) =>
            n.ToString(CultureInfo.InvariantCulture),
        "text" when value.ValueKind == JsonValueKind.String => value.GetString()!,
        _ => throw new InvalidDataException("Unexpected field type.")
    };

    internal async Task<string> ExecuteAsync(ReadSnapshot snapshot, Read read,
        IDictionary<string, JsonElement> args, AuthenticatedPrincipal user, Grant? grant, CancellationToken ct)
    {
        Check(snapshot.Reads.TryGetValue(read.Description.Name, out var current) && ReferenceEquals(read, current));
        Check(read.Allows(user));
        Check(grant == null || (read.Operation == "row.get" && read.Source == grant.Source));
        var columns = grant == null ? read.Columns : read.Nested;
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
            Check(key != Guid.Empty && (grant == null || grant.Id == key));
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
            "rest/v1/" + read.Table + "?" + string.Join('&', query));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user.RawToken);
        if (count) request.Headers.Add("Prefer", "count=exact");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (!count) await response.Content.LoadIntoBufferAsync(1024 * 1024, ct);
        live = await schema.DescribeTableAsync(read.Table, ct);
        Check(live != null && snapshot.Matches(live));
        if (count)
        {
            var total = response.Content.Headers.ContentRange?.Length;
            Check(total is >= 0 and <= int.MaxValue);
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
