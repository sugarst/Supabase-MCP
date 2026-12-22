namespace GenericMcp.Core.Auth;

/// <summary>
/// 鉴权配置根节点，绑定 <c>Auth</c> 配置节。
/// <para>
/// <c>Mode</c> 为单值枚举，天然保证两种身份源互斥；
/// <see cref="Validate"/> 在启动时做强校验，不满足即 fail-fast，不做降级。
/// </para>
/// </summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>当前激活的身份源模式。</summary>
    public AuthMode Mode { get; set; } = AuthMode.Supabase;

    /// <summary>Supabase Auth 模式配置。</summary>
    public SupabaseAuthOptions Supabase { get; set; } = new();

    /// <summary>Keycloak OIDC 模式配置。</summary>
    public KeycloakAuthOptions Keycloak { get; set; } = new();

    /// <summary>
    /// 启动校验：Mode 必须为合法枚举值，且对应配置节关键项必须非空。
    /// </summary>
    /// <exception cref="InvalidOperationException">配置非法。</exception>
    public void Validate()
    {
        if (!Enum.IsDefined(typeof(AuthMode), Mode))
        {
            throw new InvalidOperationException(
                $"Auth:Mode 值非法（当前 {(int)Mode}）。允许值：{string.Join(" / ", Enum.GetNames<AuthMode>())}。");
        }

        switch (Mode)
        {
            case AuthMode.Supabase:
                Supabase.Validate();
                break;
            case AuthMode.Keycloak:
                Keycloak.Validate();
                break;
            default:
                throw new InvalidOperationException($"未支持的 Auth:Mode：{Mode}。");
        }
    }

    internal static void ValidateHttpsUrl(string value, string key)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(url.Host) ||
            !Uri.IsWellFormedUriString(value, UriKind.Absolute))
        {
            throw new InvalidOperationException($"{key} 必须是有效的 HTTPS 地址。");
        }
    }
}

/// <summary>
/// Supabase Auth 模式验签配置。
/// <para>
/// 仅负责令牌验签；数据面访问所需的 Url / AnonKey 属于 <c>Supabase</c> 配置节
/// （两种模式都需要，因为数据面始终走 PostgREST + RLS）。
/// </para>
/// </summary>
public sealed class SupabaseAuthOptions
{
    /// <summary>令牌验证方式，默认使用 JWKS。</summary>
    public SupabaseTokenValidation TokenValidation { get; set; } = SupabaseTokenValidation.Jwks;

    /// <summary>JWKS 端点，用于验签。</summary>
    public string JwksUrl { get; set; } = string.Empty;

    /// <summary>期望的签发方。</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>期望的受众，Supabase 默认为 <c>authenticated</c>。</summary>
    public string Audience { get; set; } = "authenticated";

    /// <summary>用户 ID claim 名。</summary>
    public string UserIdClaim { get; set; } = "sub";

    /// <summary>租户 ID claim 名。</summary>
    public string TenantIdClaim { get; set; } = "tenant_id";

    /// <summary>
    /// 管理员功能组专用凭据（Gotrue Admin API 要求）。
    /// <para>
    /// 仅在 <c>Features:AdminTools=true</c> 时必需，且应只在运维态提供；
    /// 该凭据可绕过 RLS，严禁用于任何面向用户的数据访问路径。
    /// </para>
    /// </summary>
    public string? AdminServiceRoleKey { get; set; }

    public void Validate()
    {
        switch (TokenValidation)
        {
            case SupabaseTokenValidation.Jwks:
                AuthOptions.ValidateHttpsUrl(JwksUrl, "Auth:Supabase:JwksUrl");
                break;
            case SupabaseTokenValidation.AuthServer:
                break;
            default:
                throw new InvalidOperationException("Auth:Supabase:TokenValidation 必须是 Jwks 或 AuthServer。");
        }

        AuthOptions.ValidateHttpsUrl(Issuer, "Auth:Supabase:Issuer");
        Require(Audience, "Auth:Supabase:Audience");
        Require(UserIdClaim, "Auth:Supabase:UserIdClaim");
    }

    private static void Require(string value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"缺少必需配置项 {key}（Auth:Mode=Supabase 时必须提供）。");
        }
    }
}

public enum SupabaseTokenValidation
{
    Jwks,
    AuthServer
}

/// <summary>Keycloak OIDC 模式配置。</summary>
public sealed class KeycloakAuthOptions
{
    /// <summary>签发方地址，形如 <c>{BaseUrl}/realms/{RealmCode}</c>（<c>/realms/</c> 段不可缺）。</summary>
    public string Authority { get; set; } = string.Empty;

    /// <summary>期望的受众。</summary>
    public string Audience { get; set; } = string.Empty;

    /// <summary>JWKS 端点，通常为 <c>{Authority}/protocol/openid-connect/certs</c>。</summary>
    public string JwksUrl { get; set; } = string.Empty;

    /// <summary>管理类工具（Admin API）配置，仅管理员功能组启用时需要。</summary>
    public KeycloakAdminOptions Admin { get; set; } = new();

    /// <summary>claim 映射，把 Keycloak claims 归一为统一身份主体。</summary>
    public ClaimMappingOptions ClaimMapping { get; set; } = new();

    public void Validate()
    {
        AuthOptions.ValidateHttpsUrl(Authority, "Auth:Keycloak:Authority");
        Require(Audience, "Auth:Keycloak:Audience");
        AuthOptions.ValidateHttpsUrl(JwksUrl, "Auth:Keycloak:JwksUrl");
        Require(ClaimMapping.UserId, "Auth:Keycloak:ClaimMapping:UserId");

        if (!Authority.Contains("/realms/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Auth:Keycloak:Authority 必须包含 /realms/ 段，形如 {BaseUrl}/realms/{RealmCode}。");
        }
    }

    private static void Require(string value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"缺少必需配置项 {key}（Auth:Mode=Keycloak 时必须提供）。");
        }
    }
}

/// <summary>Keycloak Admin API 配置（管理类工具使用）。</summary>
public sealed class KeycloakAdminOptions
{
    public string ServerUrl { get; set; } = string.Empty;
    public string Realm { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
}

/// <summary>claim 映射配置。</summary>
public sealed class ClaimMappingOptions
{
    /// <summary>用户 ID claim 名，Keycloak 默认为 <c>sub</c>。</summary>
    public string UserId { get; set; } = "sub";

    /// <summary>租户 ID claim 名。</summary>
    public string TenantId { get; set; } = "tenant_id";

    /// <summary>scope claim 名。</summary>
    public string Scope { get; set; } = "scope";
}
