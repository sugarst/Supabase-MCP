namespace GenericMcp.Core.Auth;

/// <summary>
/// 身份源模式。同一部署只能激活其中一种，由 <c>Auth:Mode</c> 单值枚举保证互斥。
/// </summary>
public enum AuthMode
{
    /// <summary>Supabase Auth（Gotrue）签发，JWT 透传 PostgREST，RLS 原生生效。</summary>
    Supabase = 0,

    /// <summary>Keycloak OIDC 签发，需 Supabase 侧配置外部 JWT 信任后 RLS 才生效。</summary>
    Keycloak = 1
}
