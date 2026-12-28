using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

internal static class Fields
{
    internal static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var v) ? v : default;
    internal static string? Text(this JsonElement value, string name) =>
        value.Field(name).ValueKind == JsonValueKind.String ? value.Field(name).GetString() : null;
    internal static string Need(this JsonElement value, string name) =>
        value.Text(name) is { Length: > 0 } s ? s : throw new Rejected();
    internal static string[] Audiences(this JsonElement value) =>
        value.Field("aud").ValueKind == JsonValueKind.Array
            ? value.Field("aud").EnumerateArray().Select(a => a.GetString() ?? "").ToArray() : [value.Need("aud")];
}

internal sealed class Identity(Settings cfg, IHttpClientFactory clients, TimeProvider clock, IIdentityGuard guard,
    WorkloadTokens? workloads = null)
{
    internal long Now => clock.GetUtcNow().ToUnixTimeSeconds();

    private async Task<JsonElement> Request(string url, HttpContent? content, CancellationToken ct,
        bool auth = false, string? token = null)
    {
        using var req = new HttpRequestMessage(content == null ? HttpMethod.Get : HttpMethod.Post, url) { Content = content };
        if (auth) req.Headers.Add("apikey", cfg.Required("PUBLISHABLE_KEY"));
        if (token != null) req.Headers.Authorization = new("Bearer", token);
        using var timing = new Instrumentation.Timing(auth
            ? token == null ? "auth.login_or_refresh" : "auth.user"
            : url.EndsWith("/introspect", StringComparison.Ordinal) ? "oauth.introspect" : "oauth.exchange");
        using var client = clients.CreateClient("identity");
        using var res = await client.SendAsync(req, ct);
        Require(res.IsSuccessStatusCode, (int)res.StatusCode is 400 or 401 or 403 ? 403 : 503);
        return await res.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private Task<JsonElement> OAuth(string path, Dictionary<string,string> parameters, CancellationToken ct)
    {
        parameters.Add("client_id", cfg.Exchange);
        parameters.Add("client_secret", cfg.Required("EXCHANGE_SECRET"));
        return Request(cfg.KeycloakEndpoint + "/protocol/openid-connect/" + path, new FormUrlEncodedContent(parameters), ct);
    }

    internal async Task<Credentials> AgentToken(Dictionary<string, string> fields, string principal, CancellationToken ct)
    {
        Require(cfg.Personal);
        fields.Add("client_id", cfg.Agent!);
        fields.Add("client_secret", cfg.Required("DELEGATED_SECRET"));
        var result = await Request(cfg.KeycloakEndpoint + "/protocol/openid-connect/token",
            new FormUrlEncodedContent(fields), ct);
        var access = result.Need("access_token");
        var login = await InspectDelegated(access, principal, ct);
        Require(login.Has("offline_access"));
        return new(access, result.Need("refresh_token"), login.Exp);
    }

    internal Task<Login> InspectPortal(string token, CancellationToken ct)
    {
        Require(cfg.Portal);
        return AuthenticateUser(token, AuthenticationSource.Portal, ct);
    }

    internal async Task<(string Access, Login Login)> PortalCode(string code, string verifier, string nonce, CancellationToken ct)
    {
        Require(cfg.Portal);
        var endpoint = cfg.KeycloakEndpoint + "/protocol/openid-connect/";
        var result = await Request(endpoint + "token", new FormUrlEncodedContent(new Dictionary<string,string>
        {
            ["client_id"] = cfg.PortalClient, ["client_secret"] = cfg.Required("PORTAL_SECRET"),
            ["grant_type"] = "authorization_code", ["redirect_uri"] = cfg.Origin + "/console/login/callback",
            ["code"] = code, ["code_verifier"] = verifier
        }), ct);
        var access = result.Need("access_token");
        var login = await InspectPortal(access, ct);
        var keys = new JsonWebKeySet((await Request(endpoint + "certs", null, ct)).GetRawText());
        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(result.Need("id_token"),
            new TokenValidationParameters {
                ValidIssuer = cfg.Issuer, ValidAudience = cfg.PortalClient,
                ValidateIssuerSigningKey = true, IssuerSigningKeys = keys.GetSigningKeys(),
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256], ClockSkew = TimeSpan.Zero
            });
        Require(validation.IsValid && validation.SecurityToken is JsonWebToken id &&
            id.Subject == login.Subject && id.Audiences.SequenceEqual([cfg.PortalClient]) &&
            id.TryGetPayloadValue<string>("nonce", out var challenge) && challenge == nonce &&
            id.TryGetPayloadValue<string>("azp", out var party) && party == cfg.PortalClient);
        return (access, login);
    }

    internal Task<Login> Inspect(string token, CancellationToken ct, bool management = false) =>
        AuthenticateUser(token, AuthenticationSource.OAuth, ct, management);

    internal async Task<Login> InspectDelegated(string token, string owner, CancellationToken ct)
    {
        Require(cfg.Guarded && cfg.Agent != null);
        var login = await AuthenticateUser(token, AuthenticationSource.Delegated, ct);
        Require(login.Principal == owner);
        return login;
    }

    private async Task<Login> AuthenticateUser(string token, AuthenticationSource source, CancellationToken ct, bool management = false)
    {
        Require(!token.StartsWith("mcp_pat_", StringComparison.OrdinalIgnoreCase), 401);
        if (cfg.Native)
        {
            Require(token.Length is > 0 and < 16384 && !token.Any(char.IsWhiteSpace), 401);
            return await ((SupabaseGuard)guard).Authenticate(token, source, ct);
        }
        var client = source switch
        {
            AuthenticationSource.OAuth => cfg.Web,
            AuthenticationSource.Portal => cfg.PortalClient,
            AuthenticationSource.Delegated => cfg.Agent!,
            _ => throw new Rejected()
        };
        Require(token.Length is > 0 and < 16384 && !token.Any(char.IsWhiteSpace), 401);
        var c = await OAuth("token/introspect", new() { ["token"] = token }, ct);
        var discover = cfg.Discovery && source == AuthenticationSource.OAuth;
        var invalid = discover ? 401 : 403;
        var presenter = c.Text("azp") ?? c.Text("client_id");
        if (discover && presenter != null && cfg.AdditionalClients.Contains(presenter))
        {
            Require(!management);
            client = presenter;
        }
        Require(c.Field("active").ValueKind == JsonValueKind.True && c.Text("iss") == cfg.Issuer &&
            presenter == client, invalid);
        Require(!cfg.Discovery || c.Field("aud").ValueKind == JsonValueKind.Array, invalid);
        var aud = c.Audiences();
        Require(aud.Contains(cfg.Resource) && aud.Contains(cfg.Exchange) && !cfg.Rules.Any(r => aud.Contains(r.Audience)) &&
            !aud.Contains(cfg.Required("GATEWAY_TOKEN_AUDIENCE")), invalid);
        var sub = c.Need("sub");
        var principal = Vault.Key(cfg.Issuer, sub, cfg.DataIssuer);
        var authTime = c.Field("mcp_auth_time");
        long timestamp = 0;
        Require(authTime.ValueKind == JsonValueKind.Number && authTime.TryGetInt64(out timestamp) &&
                    timestamp > 0 && timestamp <= Now + 5);
        var user = new Login(principal, Vault.Key(principal, c.Need("sid"), client, cfg.Resource,
            cfg.Renew ? "" : Vault.Hash(token)), sub, c.Field("exp").GetInt64(), c.Text("scope") ?? "",
            c.Text("pilot") == "enabled", c.Text("writer") == "enabled" && source == AuthenticationSource.OAuth, timestamp, source);
        Require(user.Exp > Now, invalid);
        if (!user.Has("generic.read")) throw new Rejected(403, discover ? cfg.Candidate!.EntryScope : null);
        await guard.Check(user, ct);
        return user;
    }

    internal async Task<(string Account, string Actor, string Subject)> Account(string access, CancellationToken ct)
    {
        return ResolveAccount(cfg.DataIssuer, await Request(cfg.Auth + "/user", null, ct, true, access));
    }

    internal static (string Account, string Actor, string Subject) ResolveAccount(string issuer, JsonElement c)
    {
        Require(c.Text("role") == "authenticated");
        var account = Vault.Key(issuer, c.Need("id"));
        var tenant = c.Field("app_metadata").Field("tenant_id");
        return (account, Vault.Key(account, tenant.ValueKind == JsonValueKind.Undefined ? "null" : tenant.GetRawText()), c.Need("id"));
    }

    internal async Task<(string Mask, string Tenant)> Display(string access, CancellationToken ct)
    {
        var account = await Request(cfg.Auth + "/user", null, ct, true, access);
        var email = account.Text("email");
        return (email is { Length: > 0 } ? email[..1] + "***" : "已验证",
            account.Field("app_metadata").Text("tenant_id") ?? "未设置");
    }

    internal async Task<Credentials> Authenticate(object fields, bool refresh, CancellationToken ct)
    {
        var c = await Request(cfg.Auth + "/token?grant_type=" + (refresh ? "refresh_token" : "password"),
            JsonContent.Create(fields), ct, true);
        var exp = c.Field("expires_at").GetInt64();
        Require(exp > Now);
        return new(c.Need("access_token"), cfg.Renew ? c.Need("refresh_token") : null, exp);
    }

    internal async Task<(string Token, string Reference, long Exp)> Exchange(Login user, string token, Rule rule, CancellationToken ct)
    {
        if (cfg.Native) return workloads!.Issue(user, rule, Now);
        var grant = await OAuth("token", new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
            ["subject_token"] = token,
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["audience"] = rule.Audience, ["scope"] = rule.Scope
        }, ct);
        var jwt = grant.Need("access_token");
        // Only the configured HTTPS exchange endpoint supplies this token. The recipient verifies its signature.
        var c = JsonSerializer.Deserialize<JsonElement>(WebEncoders.Base64UrlDecode(jwt.Split('.')[1]));
        var exp = c.Field("exp").GetInt64();
        Require(c.Need("iss") == cfg.Issuer && c.Need("sub") == user.Subject && c.Need("azp") == cfg.Exchange &&
            c.Audiences() is [var aud] && aud == rule.Audience && c.Need("scope").Split(' ').Contains(rule.Scope) &&
            exp > Now && exp <= Math.Min(Now + 60, user.Exp));
        return (jwt, Vault.Hash(c.Need("jti")), exp);
    }
}
