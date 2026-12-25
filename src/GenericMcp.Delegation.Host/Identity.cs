using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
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

internal sealed class Identity(Settings cfg, IHttpClientFactory clients, TimeProvider clock, IdentityGuard? guard = null)
{
    internal long Now => clock.GetUtcNow().ToUnixTimeSeconds();

    private async Task<JsonElement> Request(string url, HttpContent? content, CancellationToken ct,
        bool auth = false, string? token = null)
    {
        using var req = new HttpRequestMessage(content == null ? HttpMethod.Get : HttpMethod.Post, url) { Content = content };
        if (auth) req.Headers.Add("apikey", cfg.Required("ANON_KEY"));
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
        return Request(cfg.Issuer + "/protocol/openid-connect/" + path, new FormUrlEncodedContent(parameters), ct);
    }

    internal async Task<Credentials> AgentToken(Dictionary<string, string> fields, string principal, CancellationToken ct)
    {
        Require(cfg.Personal);
        fields.Add("client_id", cfg.Agent!);
        fields.Add("client_secret", cfg.Required("DELEGATED_SECRET"));
        var result = await Request(cfg.Issuer + "/protocol/openid-connect/token",
            new FormUrlEncodedContent(fields), ct);
        var access = result.Need("access_token");
        var login = await InspectDelegated(access, principal, ct);
        Require(login.Has("offline_access"));
        return new(access, result.Need("refresh_token"), login.Exp);
    }

    internal Task<Login> Inspect(string token, CancellationToken ct) =>
        AuthenticateUser(token, AuthenticationSource.OAuth, ct);

    internal async Task<Login> InspectDelegated(string token, string owner, CancellationToken ct)
    {
        Require(cfg.Guarded && cfg.Agent != null);
        var login = await AuthenticateUser(token, AuthenticationSource.Delegated, ct);
        Require(login.Principal == owner);
        return login;
    }

    private async Task<Login> AuthenticateUser(string token, AuthenticationSource source, CancellationToken ct)
    {
        Require(!token.StartsWith("mcp_pat_", StringComparison.OrdinalIgnoreCase), 401);
        var client = source == AuthenticationSource.OAuth ? cfg.Web : cfg.Agent!;
        Require(token.Length is > 0 and < 16384 && !token.Any(char.IsWhiteSpace), 401);
        var c = await OAuth("token/introspect", new() { ["token"] = token }, ct);
        Require(c.Field("active").ValueKind == JsonValueKind.True && c.Need("iss") == cfg.Issuer &&
            (c.Text("azp") ?? c.Text("client_id")) == client);
        var aud = c.Audiences();
        Require(aud.Contains(cfg.Resource) && aud.Contains(cfg.Exchange) && !cfg.Rules.Any(r => aud.Contains(r.Audience)));
        var sub = c.Need("sub");
        var principal = Vault.Key(cfg.Issuer, sub, cfg.Auth);
        var authTime = c.Field("mcp_auth_time");
        if (authTime.ValueKind == JsonValueKind.Undefined) authTime = c.Field("auth_time");
        long timestamp = 0;
        if (cfg.Guarded)
            Require(authTime.ValueKind == JsonValueKind.Number && authTime.TryGetInt64(out timestamp) &&
                    timestamp > 0 && timestamp <= Now + 5);
        var user = new Login(principal, Vault.Key(principal, c.Need("sid"), client, cfg.Resource,
            cfg.Renew ? "" : Vault.Hash(token)), sub, c.Field("exp").GetInt64(), c.Need("scope"),
            c.Text("pilot") == "enabled", c.Text("writer") == "enabled" && source == AuthenticationSource.OAuth, timestamp, source);
        Require(user.Has("generic.read") && user.Exp > Now);
        if (cfg.Guarded)
            await (guard ?? throw new Rejected(503)).Check(user, ct);
        return user;
    }

    internal async Task<(string Account, string Actor, string Subject)> Account(string access, CancellationToken ct)
    {
        var c = await Request(cfg.Auth + "/user", null, ct, true, access);
        Require(c.Text("role") == "authenticated");
        var account = Vault.Key(cfg.Auth, c.Need("id"));
        var tenant = c.Field("app_metadata").Field("tenant_id");
        return (account, Vault.Key(account, tenant.ValueKind == JsonValueKind.Undefined ? "null" : tenant.GetRawText()), c.Need("id"));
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
