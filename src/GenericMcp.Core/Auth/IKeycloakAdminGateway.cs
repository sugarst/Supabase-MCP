namespace GenericMcp.Core.Auth;

/// <summary>
/// Keycloak Admin API 网关，供管理员功能组工具（如 <c>auth_list_users</c>）使用。
/// <para>
/// 模式 B 下由 <c>Keycloak.Admin.Sdk.Platform</c>（宿主开关面）+ <c>Keycloak.Admin.Sdk</c>
/// （Admin REST API）实现；模式 A 下不使用。
/// </para>
/// </summary>
public interface IKeycloakAdminGateway
{
    /// <summary>列出指定 realm 的用户。</summary>
    Task<IReadOnlyList<KeycloakUser>> ListUsersAsync(int max = 50, CancellationToken ct = default);
}

/// <summary>Keycloak 用户摘要。</summary>
public sealed record KeycloakUser(
    string Id,
    string? Username,
    string? Email,
    bool Enabled);
