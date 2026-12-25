using System.Security.Claims;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using Microsoft.AspNetCore.Http;

namespace GenericMcp.Host;

/// <summary>
/// 从当前 HTTP 请求的 <c>Authorization: Bearer</c> 头提取令牌并校验，
/// 产出与身份源无关的统一身份主体。
/// </summary>
public sealed class HttpCurrentPrincipalAccessor(
    IHttpContextAccessor httpContextAccessor,
    IAuthProvider authProvider) : ICurrentPrincipalAccessor
{
    private const string BearerPrefix = "Bearer ";
    private AuthenticatedPrincipal? _principal;

    public async Task<AuthenticatedPrincipal?> TryGetAsync(CancellationToken ct = default)
    {
        if (_principal is not null)
        {
            return _principal;
        }

        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return null;
        }

        var header = httpContext.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header) ||
            !header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = header[BearerPrefix.Length..].Trim();
        if (token.Length == 0)
        {
            return null;
        }

        var validated = await authProvider.ValidateAsync(token, ct);
        if (httpContext.Request.Headers.ContainsKey("X-Mcp-Read-Only"))
        {
            // Restrict this request only. The provider may reuse the original principal.
            var claims = new ClaimsPrincipal(validated.Claims.Identities.Select(identity => identity.Clone()));
            claims.AddIdentity(new ClaimsIdentity([new Claim("read_only", "true")]));
            validated = validated with { Claims = claims };
        }
        _principal = validated;
        return _principal;
    }

    public async Task<AuthenticatedPrincipal> GetRequiredAsync(CancellationToken ct = default)
    {
        return await TryGetAsync(ct)
               ?? throw new UnauthorizedAccessException("缺少有效的 Authorization: Bearer 令牌。");
    }
}
