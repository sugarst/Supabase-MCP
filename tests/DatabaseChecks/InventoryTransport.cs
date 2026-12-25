using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

// Local substitute for the PostgREST transport only. Exercise the official SDK's query
// parameters against an authenticated PostgreSQL role with real column grants and RLS.
internal sealed class InventoryTransport(NpgsqlConnection db) : HttpMessageHandler, IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var query = QueryHelpers.ParseQuery(uri.Query);
        if (uri.AbsolutePath != "/rest/v1/stock_items" || request.Headers.Authorization?.ToString() != "Bearer fixture" ||
            (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head) ||
            query["select"] != "id,sku,available" ||
            query.Keys.Any(key => key is not ("select" or "offset" or "limit" or "id" or "apikey")))
            throw new InvalidOperationException("Unexpected SDK request.");
        var filter = query.GetValueOrDefault("id").ToString();
        if (filter.Length > 0 && !filter.StartsWith("eq.",StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected UUID filter.");
        var limit = query.TryGetValue("limit",out var l) ? int.Parse(l.ToString()) : 1000;
        var offset = query.TryGetValue("offset",out var o) ? int.Parse(o.ToString()) : 0;
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var scope = new NpgsqlCommand("""
            set local role authenticated;
            set local request.jwt.claims='{"sub":"11111111-1111-1111-1111-111111111111","tenant_id":"a"}'
            """,db,tx);
        await scope.ExecuteNonQueryAsync(ct);
        await using var select = new NpgsqlCommand("""
            select id,sku,available,count(*) over() from public.stock_items
            where (@id::uuid is null or id=@id) order by sku limit @limit offset @offset
            """, db,tx);
        select.Parameters.AddWithValue("id",NpgsqlTypes.NpgsqlDbType.Uuid,filter.Length==0 ? DBNull.Value : Guid.Parse(filter[3..]));
        select.Parameters.AddWithValue("limit",limit);
        select.Parameters.AddWithValue("offset",offset);
        var rows = new List<object>();
        long total = 0;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new { id = reader.GetGuid(0), sku = reader.GetString(1), available = reader.GetInt32(2) });
                total = reader.GetInt64(3);
            }
        }
        await tx.RollbackAsync(ct);
        var content = new StringContent(JsonSerializer.Serialize(rows),System.Text.Encoding.UTF8,"application/json");
        content.Headers.ContentRange = rows.Count==0 ? new ContentRangeHeaderValue(0)
            : new ContentRangeHeaderValue(offset,offset+rows.Count-1,total);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}
