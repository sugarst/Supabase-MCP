using System.Security.Claims;

namespace GenericMcp.Core.Auth;

/// <summary>
/// 与身份源无关的统一身份主体。工具层只依赖本类型，不感知 Supabase / Keycloak。
/// </summary>
/// <param name="UserId">用户唯一标识（Supabase <c>sub</c> / Keycloak <c>sub</c>）。</param>
/// <param name="TenantId">租户标识，缺失时为 null。</param>
/// <param name="Scopes">令牌携带的 scope 集合。</param>
/// <param name="RawToken">原始 Bearer 令牌，用于透传给 PostgREST 以触发 RLS。</param>
/// <param name="Claims">完整 claims，供工具做细粒度判断。</param>
public sealed record AuthenticatedPrincipal(
    string UserId,
    string? TenantId,
    IReadOnlySet<string> Scopes,
    string RawToken,
    ClaimsPrincipal Claims)
{
    /// <summary>是否为只读主体（custom claim <c>read_only=true</c>）。</summary>
    public bool IsReadOnly => Claims.FindAll("read_only").Any(c =>
        !string.Equals(c.Value, "false", StringComparison.OrdinalIgnoreCase));

    /// <summary>是否为 AI Agent 主体（custom claim <c>ai_agent=true</c>）。</summary>
    public bool IsAgent => Claims.FindFirst("ai_agent")?.Value == "true";

    /// <summary>判断是否具备指定 scope。</summary>
    public bool HasScope(string scope) => Scopes.Contains(scope);
}
