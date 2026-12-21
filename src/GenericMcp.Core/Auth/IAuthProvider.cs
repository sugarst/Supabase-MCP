namespace GenericMcp.Core.Auth;

/// <summary>
/// 统一鉴权抽象。上层工具只依赖本接口，身份源由 <c>Auth:Mode</c> 配置决定，
/// 启动时条件注册唯一实现。
/// </summary>
public interface IAuthProvider
{
    /// <summary>当前激活的身份源模式。</summary>
    AuthMode Mode { get; }

    /// <summary>校验 Bearer 令牌并产出统一身份主体。</summary>
    /// <exception cref="UnauthorizedAccessException">令牌无效、过期或缺少必要 claim。</exception>
    Task<AuthenticatedPrincipal> ValidateAsync(string bearerToken, CancellationToken ct = default);
}
