using Microsoft.IdentityModel.JsonWebTokens;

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

    /// <summary>仅数据库请求使用同一 Pod 内的 PostgREST，Auth、Storage 和 Functions 仍访问项目 HTTPS 入口。</summary>
    public bool UsePostgrestSidecar { get; set; }

    public void Validate()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var url) ||
            url.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(url.Host) ||
            !Uri.IsWellFormedUriString(Url, UriKind.Absolute))
        {
            throw new InvalidOperationException("Supabase:Url 必须是有效的 HTTPS 项目地址。");
        }

        if (string.IsNullOrWhiteSpace(AnonKey))
        {
            throw new InvalidOperationException("缺少必需配置项 Supabase:AnonKey。");
        }

        const string publishablePrefix = "sb_publishable_";
        if (AnonKey.StartsWith(publishablePrefix, StringComparison.Ordinal) &&
            AnonKey.Length > publishablePrefix.Length &&
            AnonKey.AsSpan(publishablePrefix.Length).ContainsAnyExcept(
                "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-") == false)
        {
            return;
        }

        var handler = new JsonWebTokenHandler();
        if (handler.CanReadToken(AnonKey))
        {
            var token = handler.ReadJsonWebToken(AnonKey);
            if (token.IsSigned && token.TryGetPayloadValue<string>("role", out var role) && role == "anon")
            {
                return;
            }
        }

        throw new InvalidOperationException(
            "Supabase:AnonKey 仅接受 publishable key 或 role=anon 的旧版 JWT，拒绝 secret / service_role。");
    }
}
