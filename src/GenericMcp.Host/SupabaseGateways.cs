using GenericMcp.Core;
using Microsoft.Extensions.Options;
using SupabaseClient = Supabase.Client;
using SupabaseClientOptions = Supabase.SupabaseOptions;

namespace GenericMcp.Host;

internal static class PostgrestReadiness
{
    internal const string ClientName = "postgrest-ready";

    // Only the sidecar layout owns this listener. Keep the catalog check and its
    // version headers on the normal path, and never forward user credentials.
    internal static void UsePostgrestReadiness(this IApplicationBuilder app, bool sidecar)
    {
        if (!sidecar) return;
        var factory = app.ApplicationServices.GetRequiredService<IHttpClientFactory>();
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            if (context.Request.Path == "/healthz" && !await ReadyAsync(factory, context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            await next(context);
        });
    }

    private static async Task<bool> ReadyAsync(IHttpClientFactory factory, CancellationToken ct)
    {
        using var client = factory.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Head, "http://127.0.0.1:3001/ready");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return response.StatusCode == System.Net.HttpStatusCode.OK;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }
}

/// <summary>
/// 按用户 JWT 创建 RLS-scoped 的 Supabase 客户端。
/// <para>
/// 使用 Publishable Key 和 用户 Bearer 令牌，PostgREST 据此套用 RLS；
/// 严禁使用 <c>service_role</c> 构造数据面客户端。
/// </para>
/// </summary>
internal sealed class SupabaseClientProvider(
    IOptions<SupabaseOptions> options,
    IHttpClientFactory httpClientFactory)
{
    internal const string HttpClientName = "mcp-supabase";

    private readonly SupabaseOptions _options = options.Value;

    public async Task<SupabaseClient> CreateForUserAsync(string userJwt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userJwt);

        var sdk = new SupabaseClientOptions
        {
            // 复用 IHttpClientFactory 池化的 HttpClient（SDK 按请求设置 apikey/Authorization，不会改原客户端）
            HttpClient = httpClientFactory.CreateClient(HttpClientName),
            Headers = new Dictionary<string, string>
            {
                ["Authorization"] = $"Bearer {userJwt}"
            },
            AutoRefreshToken = false,
            AutoConnectRealtime = false
        };
        if (_options.UsePostgrestSidecar)
        {
            sdk.RestUrlFormat = "http://127.0.0.1:3000";
        }

        var client = new SupabaseClient(_options.Url, _options.PublishableKey, sdk);
        await client.InitializeAsync();
        return client;
    }
}

/// <summary>
/// <see cref="IPostgrestGateway"/> 的官方包实现：经 PostgREST 调用数据库函数。
/// </summary>
internal sealed class SupabasePostgrestGateway(SupabaseClientProvider provider) : IPostgrestGateway
{
    public async Task<string> RpcAsync(
        string functionName,
        IReadOnlyDictionary<string, object> parameters,
        string userJwt,
        CancellationToken ct = default)
    {
        var client = await provider.CreateForUserAsync(userJwt);

        var payload = parameters.ToDictionary(kv => kv.Key, kv => kv.Value);
        var response = await client.Rpc(functionName, payload).WaitAsync(ct);

        return response.Content ?? "[]";
    }
}

/// <summary>
/// <see cref="IStorageGateway"/> 的官方包实现（<c>Supabase.Storage</c>）。
/// </summary>
internal sealed class SupabaseStorageGateway(SupabaseClientProvider provider) : IStorageGateway
{
    public async Task<IReadOnlyList<string>> ListBucketsAsync(
        string userJwt,
        CancellationToken ct = default)
    {
        var client = await provider.CreateForUserAsync(userJwt);
        var buckets = await client.Storage.ListBucketsAsync(ct);

        return buckets?
                   .Where(b => b.Name is not null)
                   .Select(b => b.Name!)
                   .ToList()
               ?? new List<string>();
    }

    public async Task<IReadOnlyList<StorageObject>> ListFilesAsync(
        string bucket,
        string? path,
        string userJwt,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);

        var client = await provider.CreateForUserAsync(userJwt);
        var files = await client.Storage.From(bucket).ListAsync(path ?? string.Empty, new(), ct);

        // FileObject 不直接暴露 Size / MimeType（二者位于 Metadata），
        // 此处仅映射确定存在的字段，避免引入不确定的元数据结构。
        return files?
                   .Select(f => new StorageObject(
                       f.Name ?? string.Empty,
                       f.Id,
                       Size: null,
                       MimeType: null,
                       f.CreatedAt?.ToString("O")))
                   .ToList()
               ?? new List<StorageObject>();
    }
}

/// <summary>
/// <see cref="IFunctionsGateway"/> 的官方包实现（<c>Supabase.Functions</c>）。
/// </summary>
internal sealed class SupabaseFunctionsGateway(SupabaseClientProvider provider) : IFunctionsGateway
{
    public async Task<string> InvokeAsync(
        string functionName,
        string? jsonBody,
        string userJwt,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionName);

        var client = await provider.CreateForUserAsync(userJwt);

        var body = jsonBody is null ? new Dictionary<string, object>() :
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(jsonBody)
            ?? throw new ArgumentException("函数请求体必须是 JSON 对象。", nameof(jsonBody));
        var response = await client.Functions.Invoke(functionName, token: userJwt, options: new() { Body = body }, cancellationToken: ct);
        return response;
    }
}
