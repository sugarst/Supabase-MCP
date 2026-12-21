namespace GenericMcp.Core.Auth;

/// <summary>
/// 当前请求的身份访问器。工具层通过它取得已校验的身份主体，
/// 不直接接触 HTTP 上下文或具体身份源。
/// </summary>
public interface ICurrentPrincipalAccessor
{
    /// <summary>
    /// 取得当前请求的身份主体。
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">缺少或无效的 Authorization 头。</exception>
    Task<AuthenticatedPrincipal> GetRequiredAsync(CancellationToken ct = default);

    /// <summary>尝试取得当前身份；未认证时返回 null。</summary>
    Task<AuthenticatedPrincipal?> TryGetAsync(CancellationToken ct = default);
}
