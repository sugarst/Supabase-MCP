using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;

namespace GenericMcp.Core.Confirmation;

/// <summary>确认令牌配置，绑定 <c>Confirmation</c> 配置节。</summary>
public sealed class ConfirmationOptions
{
    public const string SectionName = "Confirmation";

    /// <summary>HMAC-SHA256 签名密钥（至少 32 字符）。生产环境用环境变量 <c>Confirmation__Secret</c> 覆盖。</summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>确认令牌有效期（秒）。默认 180 秒，允许范围 30–900。</summary>
    public int TtlSeconds { get; set; } = 180;

    /// <summary>启动强校验：密钥缺失/过短或 TTL 越界直接 fail-fast。</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Secret) || Secret.Length < 32)
        {
            throw new InvalidOperationException(
                "Confirmation:Secret 未配置或长度不足 32 个字符（生产环境请用环境变量 Confirmation__Secret 覆盖）。");
        }

        if (TtlSeconds is < 30 or > 900)
        {
            throw new InvalidOperationException("Confirmation:TtlSeconds 必须在 30–900 秒之间。");
        }
    }
}

/// <summary>确认令牌校验结果。</summary>
/// <param name="IsValid">是否通过全部校验（签名、有效期、绑定关系、一次性消费）。</param>
/// <param name="Reason">校验失败原因（成功时为 null）。</param>
/// <param name="ConfirmationId">成功时的确认流水号（nonce），写入审计记录。</param>
public sealed record ConfirmationValidation(bool IsValid, string? Reason, string? ConfirmationId)
{
    public static ConfirmationValidation Valid(string confirmationId) => new(true, null, confirmationId);

    public static ConfirmationValidation Invalid(string reason) => new(false, reason, null);
}

/// <summary>
/// MRTR 写操作确认令牌服务：签发与校验绑定"用户 + 工具 + 参数 + 租户"的一次性令牌。
/// </summary>
public interface IConfirmationService
{
    /// <summary>签发一次性确认令牌。</summary>
    string CreateToken(string userId, string toolName, string parameters, string? tenantId);

    /// <summary>
    /// 校验确认令牌并消费其 nonce（一次性）。
    /// <para>任一绑定不一致、过期、签名错误或重放都会失败。</para>
    /// </summary>
    ConfirmationValidation ValidateAndConsume(
        string? token,
        string userId,
        string toolName,
        string parameters,
        string? tenantId);
}

/// <summary>
/// 无状态签名令牌实现（HMAC-SHA256）：令牌自包含 user/tool/参数哈希/租户/过期时间/nonce。
/// <para>
/// 无需外部存储即可跨实例校验；一次性消费通过进程内 nonce 表实现（短 TTL 窗口内防重放）。
/// 多实例严格一次性消费可后续替换为共享存储实现（见 <see cref="IConfirmationService"/>）。
/// </para>
/// </summary>
public sealed class ConfirmationService : IConfirmationService
{
    private sealed record Payload(string Uid, string Tool, string Ph, string? Tid, long Exp, string Nonce);

    private readonly byte[] _secret;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, long> _consumed = new(StringComparer.Ordinal);
    private int _cleanupThreshold = 1024;

    public ConfirmationService(ConfirmationOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.Secret) || options.Secret.Length < 32)
        {
            throw new InvalidOperationException("Confirmation:Secret 未配置或长度不足 32 个字符。");
        }

        if (options.TtlSeconds is < 1 or > 3600)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Confirmation:TtlSeconds 必须在 1–3600 秒之间。");
        }

        _secret = Encoding.UTF8.GetBytes(options.Secret);
        _ttl = TimeSpan.FromSeconds(options.TtlSeconds);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string CreateToken(string userId, string toolName, string parameters, string? tenantId)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(toolName);
        ArgumentNullException.ThrowIfNull(parameters);

        var payload = new Payload(
            userId,
            toolName,
            Hash(parameters),
            tenantId,
            _timeProvider.GetUtcNow().Add(_ttl).ToUnixTimeSeconds(),
            ToBase64Url(RandomNumberGenerator.GetBytes(16)));

        var payloadSegment = ToBase64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signature = Sign(payloadSegment);
        return payloadSegment + "." + ToBase64Url(signature);
    }

    public ConfirmationValidation ValidateAndConsume(
        string? token,
        string userId,
        string toolName,
        string parameters,
        string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return ConfirmationValidation.Invalid("缺少确认令牌");
        }

        var dot = token.IndexOf('.');
        if (dot <= 0 || dot != token.LastIndexOf('.') || dot == token.Length - 1)
        {
            return ConfirmationValidation.Invalid("确认令牌格式非法");
        }

        var payloadSegment = token[..dot];
        var signatureSegment = token[(dot + 1)..];

        byte[] signature;
        byte[] payloadBytes;
        try
        {
            signature = FromBase64Url(signatureSegment);
            payloadBytes = FromBase64Url(payloadSegment);
        }
        catch (FormatException)
        {
            return ConfirmationValidation.Invalid("确认令牌编码非法");
        }

        var expectedSignature = Sign(payloadSegment);
        // Require the exact unpadded Base64Url form emitted by CreateToken.
        if (signature.Length != expectedSignature.Length
            || !string.Equals(signatureSegment, ToBase64Url(signature), StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(signature, expectedSignature))
        {
            return ConfirmationValidation.Invalid("确认令牌签名无效");
        }

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(payloadBytes);
        }
        catch (JsonException)
        {
            return ConfirmationValidation.Invalid("确认令牌内容非法");
        }

        if (payload is null)
        {
            return ConfirmationValidation.Invalid("确认令牌内容非法");
        }

        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (now > payload.Exp)
        {
            return ConfirmationValidation.Invalid("确认令牌已过期");
        }

        if (!string.Equals(payload.Uid, userId, StringComparison.Ordinal))
        {
            return ConfirmationValidation.Invalid("确认令牌与当前用户不匹配");
        }

        if (!string.Equals(payload.Tool, toolName, StringComparison.Ordinal))
        {
            return ConfirmationValidation.Invalid("确认令牌与当前工具不匹配");
        }

        if (!string.Equals(payload.Tid, tenantId, StringComparison.Ordinal))
        {
            return ConfirmationValidation.Invalid("确认令牌与当前租户不匹配");
        }

        if (!string.Equals(payload.Ph, Hash(parameters), StringComparison.Ordinal))
        {
            return ConfirmationValidation.Invalid("确认令牌与当前操作参数不匹配");
        }

        if (!_consumed.TryAdd(payload.Nonce, payload.Exp))
        {
            return ConfirmationValidation.Invalid("确认令牌已被使用（疑似重放）");
        }

        CleanupExpired(now);
        return ConfirmationValidation.Valid(payload.Nonce);
    }

    private byte[] Sign(string payloadSegment) =>
        HMACSHA256.HashData(_secret, Encoding.ASCII.GetBytes(payloadSegment));

    private void CleanupExpired(long now)
    {
        if (_consumed.Count <= _cleanupThreshold)
        {
            return;
        }

        foreach (var entry in _consumed)
        {
            if (entry.Value < now)
            {
                _consumed.TryRemove(entry.Key, out _);
            }
        }

        _cleanupThreshold = Math.Max(_cleanupThreshold * 2, _consumed.Count * 2);
    }

    private static string Hash(string parameters) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parameters)));

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized = (normalized.Length % 4) switch
        {
            0 => normalized,
            2 => normalized + "==",
            3 => normalized + "=",
            _ => throw new FormatException("非法的 Base64Url 长度。"),
        };

        return Convert.FromBase64String(normalized);
    }
}
