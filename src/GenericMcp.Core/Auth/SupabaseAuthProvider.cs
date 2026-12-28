using Microsoft.Extensions.Options;

namespace GenericMcp.Core.Auth;

/// <summary>
/// 模式 A：Supabase Auth。JWT 由 Supabase Auth service 签发，验签后原样透传给 PostgREST，
/// RLS 自动生效，通用层无需任何 per-tool 授权代码。
/// </summary>
public sealed class SupabaseAuthProvider : IAuthProvider
{
    private readonly JwksTokenValidator _validator;
    private readonly SupabaseAuthOptions _options;

    public SupabaseAuthProvider(IOptions<AuthOptions> options)
    {
        _options = options.Value.Supabase;
        _validator = new JwksTokenValidator(_options.JwksUrl, _options.Issuer, _options.Audience);
    }

    public AuthMode Mode => AuthMode.Supabase;

    public async Task<AuthenticatedPrincipal> ValidateAsync(string bearerToken, CancellationToken ct = default)
    {
        var result = await _validator.ValidateAsync(bearerToken, ct);
        if (!result.IsValid)
        {
            throw new UnauthorizedAccessException("Supabase 令牌校验失败。", result.Exception);
        }

        return PrincipalFactory.Create(
            result,
            bearerToken,
            _options.UserIdClaim,
            _options.TenantIdClaim,
            scopeClaim: "scope");
    }
}
