using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Core.Auth;

/// <summary>
/// 基于 JWKS 的 Bearer 令牌校验器，Supabase / Keycloak 两种模式共用。
/// <para>公钥由 <see cref="ConfigurationManager{T}"/> 缓存并自动轮换，避免每次请求拉取。</para>
/// </summary>
public sealed class JwksTokenValidator
{
    private readonly ConfigurationManager<OpenIdConnectConfiguration> _configManager;
    private readonly JsonWebTokenHandler _handler = new();
    private readonly TokenValidationParameters _baseParameters;

    /// <param name="jwksUrl">JWKS 端点地址。</param>
    /// <param name="issuer">期望签发方。</param>
    /// <param name="audience">期望受众。</param>
    public JwksTokenValidator(string jwksUrl, string issuer, string audience)
    {
        _configManager = new ConfigurationManager<OpenIdConnectConfiguration>(
            jwksUrl,
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever());

        _baseParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    }

    /// <summary>校验令牌，返回验证结果（不抛异常，由调用方决定失败语义）。</summary>
    public async Task<TokenValidationResult> ValidateAsync(string token, CancellationToken ct = default)
    {
        var config = await _configManager.GetConfigurationAsync(ct);

        var parameters = _baseParameters.Clone();
        parameters.IssuerSigningKeys = config.SigningKeys;

        return await _handler.ValidateTokenAsync(token, parameters);
    }
}
