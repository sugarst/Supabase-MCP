using GenericMcp.Core;
using GenericMcp.Core.Auth;
using Keycloak.Admin.Sdk;
using Microsoft.Extensions.Options;
using Supabase.Gotrue;

namespace GenericMcp.Host;

/// <summary>
/// <see cref="IUserDirectory"/> 实现，按 <c>Auth:Mode</c> 分派：
/// Supabase 模式走 <c>Supabase.Gotrue.AdminClient</c>，
/// Keycloak 模式走 <c>Keycloak.Admin.Sdk.KeycloakAdminClient</c>（client credentials）。
/// <para>属管理员功能组（<c>Features:AdminTools</c>），默认关闭。</para>
/// </summary>
internal sealed class UserDirectory(
    IOptions<AuthOptions> authOptions,
    IOptions<SupabaseOptions> supabaseOptions,
    IHttpClientFactory httpClientFactory) : IUserDirectory
{
    internal const string HttpClientName = "mcp-admin";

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

        // 走官方 Keycloak.Admin.Sdk：ClientCredentialsTokenProvider 自动取服务账号令牌并缓存/刷新，
        // KeycloakAdminClient 负责拼 Admin REST 路径与 Bearer 头（GET /admin/realms/{realm}/users?max=N）。
        var httpClient = httpClientFactory.CreateClient(HttpClientName);
        var serverUri = new Uri($"{admin.ServerUrl.TrimEnd('/')}/", UriKind.Absolute);
        using var tokenProvider = new ClientCredentialsTokenProvider(
            httpClient,
            serverUri,
            admin.Realm,
            admin.ClientId,
            _ => ValueTask.FromResult(admin.ClientSecret));
        var keycloak = new KeycloakAdminClient(httpClient, serverUri, tokenProvider);

        var response = await keycloak.Users.GetUsersAsync(admin.Realm, max: max, cancellationToken: ct);
        var users = response.Body ?? new List<UserRepresentation>();

        return users
            .Select(user => new DirectoryUser(
                user.Id ?? string.Empty,
                user.Email,
                user.Enabled ?? false,
                "keycloak"))
            .ToList();
    }
}
