namespace GenericMcp.Core;

/// <summary>
/// Supabase 数据面配置，绑定顶层 <c>Supabase</c> 配置节。
/// <para>
/// 两种鉴权模式下都必需：数据面始终经 PostgREST 访问并依赖 RLS，
/// 区别只在于令牌由 Supabase Auth 还是 Keycloak 签发。
/// </para>
/// </summary>
public sealed class SupabaseOptions
{
    public const string SectionName = "Supabase";

    /// <summary>项目 URL，例如 <c>https://&lt;ref&gt;.supabase.co</c>。</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>anon key。严禁使用 <c>service_role</c>，否则会绕过 RLS。</summary>
    public string AnonKey { get; set; } = string.Empty;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Url))
        {
            throw new InvalidOperationException("缺少必需配置项 Supabase:Url。");
        }

        if (string.IsNullOrWhiteSpace(AnonKey))
        {
            throw new InvalidOperationException("缺少必需配置项 Supabase:AnonKey。");
        }

        if (AnonKey.Contains("service_role", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Supabase:AnonKey 不允许使用 service_role：会绕过 RLS，导致多租户隔离失效。");
        }
    }
}
