using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Core.Auth;

/// <summary>Uses Supabase Auth to validate legacy HS256 user access tokens.</summary>
public sealed class SupabaseServerAuthProvider(
    HttpClient httpClient,
    IOptions<AuthOptions> authOptions,
    IOptions<SupabaseOptions> supabaseOptions) : IAuthProvider
{
    private readonly SupabaseAuthOptions _auth = authOptions.Value.Supabase;
    private readonly SupabaseOptions _supabase = supabaseOptions.Value;
    private readonly JsonWebTokenHandler _handler = new();

    public AuthMode Mode => AuthMode.Supabase;

    public async Task<AuthenticatedPrincipal> ValidateAsync(string bearerToken, CancellationToken ct = default)
    {
        // These local checks can reject a token but only Supabase Auth can establish its authenticity.
        var jwt = ReadToken(bearerToken);
        var now = DateTime.UtcNow;
        if (!jwt.IsSigned || jwt.Alg != SecurityAlgorithms.HmacSha256 ||
            !string.Equals(jwt.Issuer, _auth.Issuer, StringComparison.Ordinal) ||
            !jwt.Audiences.Contains(_auth.Audience, StringComparer.Ordinal) ||
            jwt.ValidTo <= now || jwt.ValidFrom > now ||
            !jwt.TryGetPayloadValue<string>("role", out var role) || role != "authenticated" ||
            !Guid.TryParse(jwt.Subject, out var subject) || subject == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Supabase 用户令牌或其必要 claims 无效。");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_supabase.Url.TrimEnd('/')}/auth/v1/user");
        request.Headers.Add("apikey", _supabase.AnonKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var response = await httpClient.SendAsync(request, ct);

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new UnauthorizedAccessException("Supabase Auth 拒绝了用户令牌。");
        }

        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException("Supabase Auth 验证端点暂不可用。", null, response.StatusCode);
        }

        var serverUserId = await ReadUserIdAsync(response.Content, ct);
        if (subject != serverUserId ||
            !jwt.TryGetPayloadValue<string>(_auth.UserIdClaim, out var mappedId) ||
            !Guid.TryParse(mappedId, out var mappedUserId) || mappedUserId != serverUserId)
        {
            throw new UnauthorizedAccessException("Supabase Auth 返回的用户与令牌身份不一致。");
        }

        return PrincipalFactory.Create(jwt.Claims, bearerToken, _auth.UserIdClaim, _auth.TenantIdClaim, "scope");
    }

    private JsonWebToken ReadToken(string token)
    {
        if (!_handler.CanReadToken(token))
        {
            throw new UnauthorizedAccessException("Supabase 用户令牌格式无效。");
        }

        try
        {
            return _handler.ReadJsonWebToken(token);
        }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException)
        {
            throw new UnauthorizedAccessException("Supabase 用户令牌格式无效。", ex);
        }
    }

    private static async Task<Guid> ReadUserIdAsync(HttpContent content, CancellationToken ct)
    {
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            using var body = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (body.RootElement.ValueKind == JsonValueKind.Object &&
                body.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                id.TryGetGuid(out var userId) && userId != Guid.Empty)
            {
                return userId;
            }
        }
        catch (JsonException)
        {
            throw new HttpRequestException("Supabase Auth 返回了无效的用户响应。");
        }

        throw new HttpRequestException("Supabase Auth 的响应缺少有效用户标识。");
    }
}
