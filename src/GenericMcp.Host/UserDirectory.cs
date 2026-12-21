using System.Net.Http.Headers;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using Microsoft.Extensions.Options;
using Supabase.Gotrue;

namespace GenericMcp.Host;

/// <summary>
/// <see cref="IUserDirectory"/> 实现，按 <c>Auth:Mode</c> 分派：
/// Supabase 模式走 Gotrue Admin API，Keycloak 模式走 Keycloak Admin REST API。
/// <para>属管理员功能组（<c>Features:AdminTools</c>），默认关闭。</para>
/// </summary>
internal sealed class UserDirectory(
    IOptions<AuthOptions> authOptions,
    IOptions<SupabaseOptions> supabaseOptions,
    IHttpClientFactory httpClientFactory) : IUserDirectory
{
    private const string HttpClientName = "mcp-admin";

    private readonly AuthOptions _auth = authOptions.Value;
    private readonly SupabaseOptions _supabase = supabaseOptions.Value;

    public Task<IReadOnlyList<DirectoryUser>> ListUsersAsync(int max = 50, CancellationToken ct = default)
    {
        return _auth.Mode switch
        {
            AuthMode.Supabase => ListSupabaseUsersAsync(max, ct),
            AuthMode.Keycloak => ListKeycloakUsersAsync(max, ct),
            _ => throw new NotSupportedException($"未支持的 Auth:Mode：{_auth.Mode}。")
        };
    }

    private async Task<IReadOnlyList<DirectoryUser>> ListSupabaseUsersAsync(int max, CancellationToken ct)
    {
        var adminKey = _auth.Supabase.AdminServiceRoleKey;
        if (string.IsNullOrWhiteSpace(adminKey))
        {
            throw new InvalidOperationException(
                "auth_list_users 需要 Auth:Supabase:AdminServiceRoleKey；" +
                "该凭据仅用于管理员功能组，严禁用于面向用户的数据访问。");
        }

        // 走官方 Supabase.Gotrue 的 AdminClient（自动设置 apikey/Bearer 并反序列化 UserList<User>）。
        var admin = new AdminClient(adminKey, new ClientOptions
        {
            Url = $"{_supabase.Url.TrimEnd('/')}/auth/v1",
            HttpClient = httpClientFactory.CreateClient(HttpClientName)
        });

        var result = await admin.ListUsersAsync(perPage: max, cancellationToken: ct);
        var users = result?.Users ?? new List<User>();

        return users
            .Select(user => new DirectoryUser(
                user.Id ?? string.Empty,
                user.Email,
                user.EmailConfirmedAt is not null,
                "supabase"))
            .ToList();
    }

    private async Task<IReadOnlyList<DirectoryUser>> ListKeycloakUsersAsync(int max, CancellationToken ct)
    {
        var admin = _auth.Keycloak.Admin;
        if (string.IsNullOrWhiteSpace(admin.ServerUrl) ||
            string.IsNullOrWhiteSpace(admin.Realm) ||
            string.IsNullOrWhiteSpace(admin.ClientId) ||
            string.IsNullOrWhiteSpace(admin.ClientSecret))
        {
            throw new InvalidOperationException(
                "auth_list_users 需要完整配置 Auth:Keycloak:Admin（ServerUrl / Realm / ClientId / ClientSecret）。");
        }

        var client = httpClientFactory.CreateClient(HttpClientName);
        var serverUrl = admin.ServerUrl.TrimEnd('/');

        // 1) 取服务账号令牌
        using var tokenRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"{serverUrl}/realms/{admin.Realm}/protocol/openid-connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = admin.ClientId,
                ["client_secret"] = admin.ClientSecret
            })
        };

        using var tokenResponse = await client.SendAsync(tokenRequest, ct);
        tokenResponse.EnsureSuccessStatusCode();

        await using var tokenStream = await tokenResponse.Content.ReadAsStreamAsync(ct);
        using var tokenDoc = await JsonDocument.ParseAsync(tokenStream, cancellationToken: ct);
        var accessToken = GetString(tokenDoc.RootElement, "access_token")
                          ?? throw new InvalidOperationException("Keycloak 未返回 access_token。");

        // 2) 调 Admin REST API
        using var usersRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"{serverUrl}/admin/realms/{admin.Realm}/users?max={max}");
        usersRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var usersResponse = await client.SendAsync(usersRequest, ct);
        usersResponse.EnsureSuccessStatusCode();

        await using var usersStream = await usersResponse.Content.ReadAsStreamAsync(ct);
        using var usersDoc = await JsonDocument.ParseAsync(usersStream, cancellationToken: ct);

        var users = new List<DirectoryUser>();
        if (usersDoc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var user in usersDoc.RootElement.EnumerateArray())
            {
                users.Add(new DirectoryUser(
                    GetString(user, "id") ?? string.Empty,
                    GetString(user, "email"),
                    GetBool(user, "enabled"),
                    "keycloak"));
            }
        }

        return users;
    }

    private static string? GetString(JsonElement element, string property)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool GetBool(JsonElement element, string property)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.True;
    }
}
