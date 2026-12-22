using System.Collections;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Core.Auth;

/// <summary>
/// 把校验通过的令牌结果归一为 <see cref="AuthenticatedPrincipal"/>，
/// 屏蔽两种身份源的 claim 命名差异。
/// </summary>
internal static class PrincipalFactory
{
    public static AuthenticatedPrincipal Create(
        TokenValidationResult result,
        string rawToken,
        string userIdClaim,
        string tenantIdClaim,
        string scopeClaim)
    {
        if (result.Claims is null || result.Claims.Count == 0)
        {
            throw new UnauthorizedAccessException("令牌不包含 claims。");
        }

        var claims = new List<Claim>(result.Claims.Count);
        foreach (var (type, value) in result.Claims)
        {
            claims.AddRange(ToClaims(type, value));
        }

        return Create(claims, rawToken, userIdClaim, tenantIdClaim, scopeClaim);
    }

    internal static AuthenticatedPrincipal Create(
        IEnumerable<Claim> claims,
        string rawToken,
        string userIdClaim,
        string tenantIdClaim,
        string scopeClaim)
    {
        var identity = new ClaimsIdentity(claims, authenticationType: "jwt");

        var userId = identity.FindFirst(userIdClaim)?.Value;
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new UnauthorizedAccessException($"令牌缺少必需的用户标识 claim：{userIdClaim}。");
        }

        var tenantId = identity.FindFirst(tenantIdClaim)?.Value;
        var scopes = ExtractScopes(identity, scopeClaim);

        return new AuthenticatedPrincipal(
            userId,
            string.IsNullOrWhiteSpace(tenantId) ? null : tenantId,
            scopes,
            rawToken,
            new ClaimsPrincipal(identity));
    }

    /// <summary>
    /// <see cref="TokenValidationResult.Claims"/> 的值为 <c>object</c>，
    /// 多值 claim 以数组形式出现，需展开为多个同类型 <see cref="Claim"/>。
    /// </summary>
    private static IEnumerable<Claim> ToClaims(string type, object? value)
    {
        switch (value)
        {
            case null:
                yield return new Claim(type, string.Empty);
                break;

            case string single:
                yield return new Claim(type, single);
                break;

            case IEnumerable many:
                foreach (var item in many)
                {
                    yield return new Claim(type, item?.ToString() ?? string.Empty);
                }

                break;

            default:
                yield return new Claim(type, value.ToString() ?? string.Empty);
                break;
        }
    }

    private static IReadOnlySet<string> ExtractScopes(ClaimsIdentity identity, string scopeClaim)
    {
        var scopes = new HashSet<string>(StringComparer.Ordinal);

        // 兼容 scope（空格分隔）与 scp（Azure AD 风格）
        foreach (var claimName in new[] { scopeClaim, "scp" })
        {
            foreach (var claim in identity.FindAll(claimName))
            {
                foreach (var part in claim.Value.Split(
                             ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    scopes.Add(part);
                }
            }
        }

        return scopes;
    }
}
