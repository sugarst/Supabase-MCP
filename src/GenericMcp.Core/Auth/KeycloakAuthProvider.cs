using Microsoft.Extensions.Options;

namespace GenericMcp.Core.Auth;

/// <summary>
/// 模式 B：Keycloak OIDC。JWT 由 Keycloak 签发，通过 <c>ClaimMapping</c> 归一为统一身份主体。
/// <para>
/// RLS 生效前置条件：Supabase 侧必须信任 Keycloak JWKS，并由 protocol mapper 注入
/// <c>role=authenticated</c>、<c>sub</c>、<c>tenant_id</c> 等 claims，否则 PostgREST 无法验证该令牌。
/// </para>
/// </summary>
public sealed class KeycloakAuthProvider : IAuthProvider
{
    private readonly JwksTokenValidator _validator;
    private readonly ClaimMappingOptions _mapping;

    public KeycloakAuthProvider(IOptions<AuthOptions> options)
    {
        var keycloak = options.Value.Keycloak;
        _mapping = keycloak.ClaimMapping;
        _validator = new JwksTokenValidator(keycloak.JwksUrl, keycloak.Authority, keycloak.Audience);
    }

    public AuthMode Mode => AuthMode.Keycloak;

    public async Task<AuthenticatedPrincipal> ValidateAsync(string bearerToken, CancellationToken ct = default)
    {
        var result = await _validator.ValidateAsync(bearerToken, ct);
        if (!result.IsValid)
        {
            throw new UnauthorizedAccessException("Keycloak 令牌校验失败。", result.Exception);
        }

        return PrincipalFactory.Create(
            result,
            bearerToken,
            _mapping.UserId,
            _mapping.TenantId,
            _mapping.Scope);
    }
}
