using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Core.Auth;

/// <summary>
/// 基于 JWKS 的 Bearer 令牌校验器，Supabase / Keycloak 两种模式共用。
/// </summary>
public sealed class JwksTokenValidator
{
    private static readonly HttpClient DefaultHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 128 * 1024
    };
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private readonly HttpClient _httpClient;
    private readonly string _jwksUrl;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private KeyCache? _cache;
    private DateTimeOffset _nextRefresh;
    private readonly JsonWebTokenHandler _handler = new();
    private readonly TokenValidationParameters _baseParameters;

    /// <param name="jwksUrl">JWKS 端点地址。</param>
    /// <param name="issuer">期望签发方。</param>
    /// <param name="audience">期望受众。</param>
    public JwksTokenValidator(string jwksUrl, string issuer, string audience)
        : this(jwksUrl, issuer, audience, DefaultHttpClient, TimeProvider.System)
    {
    }

    internal JwksTokenValidator(
        string jwksUrl, string issuer, string audience, HttpClient httpClient, TimeProvider clock)
    {
        if (!Uri.TryCreate(jwksUrl, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps ||
            !Uri.IsWellFormedUriString(jwksUrl, UriKind.Absolute) || endpoint.UserInfo + endpoint.Fragment != "")
            throw new InvalidOperationException("JWKS 必须是有效的 HTTPS 地址。");
        _jwksUrl = jwksUrl;
        _httpClient = httpClient;
        _clock = clock;
        _baseParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ValidAlgorithms =
            [
                SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
                SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
                SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512
            ],
            TryAllIssuerSigningKeys = false,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    }

    /// <summary>校验令牌。令牌错误通过验证结果返回，公钥服务错误以 HTTP 异常报告。</summary>
    public async Task<TokenValidationResult> ValidateAsync(string token, CancellationToken ct = default)
    {
        if (!_handler.CanReadToken(token))
        {
            return new TokenValidationResult { Exception = new SecurityTokenMalformedException() };
        }

        JsonWebToken jwt;
        try
        {
            jwt = _handler.ReadJsonWebToken(token);
        }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException)
        {
            return new TokenValidationResult { Exception = ex };
        }

        if (string.IsNullOrWhiteSpace(jwt.Kid) || !_baseParameters.ValidAlgorithms.Contains(jwt.Alg))
        {
            return new TokenValidationResult { Exception = new SecurityTokenInvalidAlgorithmException() };
        }

        var cache = await GetKeysAsync(jwt.Kid, ct);
        var parameters = _baseParameters.Clone();
        parameters.IssuerSigningKeys = cache.Keys;

        return await _handler.ValidateTokenAsync(token, parameters);
    }

    internal async Task WarmUpAsync(CancellationToken ct,
        Func<string, CancellationToken, Task<string>>? coldFetch = null) => _ = await GetKeysAsync(null, ct, coldFetch);

    private async Task<KeyCache> GetKeysAsync(string? kid, CancellationToken ct,
        Func<string, CancellationToken, Task<string>>? coldFetch = null)
    {
        var now = _clock.GetUtcNow();
        var cache = Volatile.Read(ref _cache);
        if (cache is not null && cache.Expires > now && cache.HasKey(kid))
        {
            return cache;
        }

        await _refreshLock.WaitAsync(ct);
        try
        {
            now = _clock.GetUtcNow();
            cache = _cache;
            if (cache is not null && cache.Expires > now && (cache.HasKey(kid) || now < _nextRefresh))
            {
                return cache;
            }

            // Only the background initializer owns retries before the first valid key set.
            // Ordinary validation (including unknown kids) always observes the refresh limit.
            var fetch = cache is null ? coldFetch : null;
            if (now < _nextRefresh && fetch is null)
            {
                throw new HttpRequestException("JWKS 暂不可用。");
            }

            _nextRefresh = now.Add(RefreshInterval);
            var json = await (fetch is null ? _httpClient.GetStringAsync(_jwksUrl, ct) : fetch(_jwksUrl, ct));
            SecurityKey[] keys;
            try
            {
                keys = new JsonWebKeySet(json).GetSigningKeys()
                    .Where(key => key is AsymmetricSecurityKey
                        || key is JsonWebKey { Kty: "RSA" or "EC" })
                    .ToArray();
            }
            catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException)
            {
                throw new HttpRequestException("JWKS 响应格式错误。", ex);
            }
            if (keys.Length == 0)
            {
                throw new HttpRequestException("JWKS 没有可用的非对称签名公钥。");
            }

            cache = new KeyCache(keys, now.Add(CacheLifetime));
            Volatile.Write(ref _cache, cache);
            return cache;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private sealed record KeyCache(IReadOnlyList<SecurityKey> Keys, DateTimeOffset Expires)
    {
        public bool HasKey(string? kid) => kid == null || Keys.Any(key => key.KeyId == kid);
    }
}
