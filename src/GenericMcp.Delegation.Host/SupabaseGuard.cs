using System.Text.Json;
using GenericMcp.Core.Auth;
using Microsoft.AspNetCore.WebUtilities;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

// Signing keys can be cached. Session membership and permissions must be checked live.
internal sealed class SupabaseGuard : IIdentityGuard, IDisposable
{
    private readonly Settings cfg;
    private readonly State state;
    private readonly TimeProvider clock;
    private readonly HttpClient client;
    private readonly JwksTokenValidator validator;

    public SupabaseGuard(Settings cfg, State state, IHttpClientFactory clients, TimeProvider clock)
    {
        this.cfg = cfg;
        this.state = state;
        this.clock = clock;
        client = clients.CreateClient("identity");
        client.MaxResponseContentBufferSize = 128 * 1024;
        client.DefaultRequestHeaders.Add("apikey", cfg.Required("PUBLISHABLE_KEY"));
        validator = new(cfg.Auth + "/.well-known/jwks.json", cfg.Issuer, "authenticated", client, clock);
    }

    public void Dispose() => client.Dispose();

    public Task InitializeAsync(Action<string> stage, CancellationToken ct) => Ready(stage, true, ct);
    public Task CheckReady(Action<string> stage, CancellationToken ct) => Ready(stage, false, ct);

    private async Task<string> FetchKeys(string url, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) throw new IdentityResponseError(response, clock);
        return await response.Content.ReadAsStringAsync(ct);
    }

    private async Task Ready(Action<string> stage, bool cold, CancellationToken ct)
    {
        stage("jwks");
        await validator.WarmUpAsync(ct, cold ? FetchKeys : null);
        stage("native_ready");
        await state.Check("native_ready", new { }, ct, 503);
    }

    public async Task Check(Login login, CancellationToken ct)
    {
        var revision = await state.Execute<long?>("observe", new {
            login.Principal, login.AuthTime, eventMs = 0
        }, ct);
        Require(revision.HasValue);
    }

    internal async Task<Login> Authenticate(string token, AuthenticationSource source, CancellationToken ct)
    {
        var verified = await validator.ValidateAsync(token, ct);
        Require(verified.IsValid, 401);
        JsonElement claims;
        try
        {
            claims = JsonSerializer.Deserialize<JsonElement>(WebEncoders.Base64UrlDecode(token.Split('.')[1]),
                new JsonSerializerOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException) { throw new Rejected(401); }

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var subject = claims.Text("sub");
        long exp = 0;
        Require(claims.Text("iss") == cfg.Issuer && claims.Text("aud") == "authenticated" &&
            claims.Text("role") == "authenticated" && claims.Field("is_anonymous").ValueKind == JsonValueKind.False &&
            claims.Field("client_id").ValueKind == JsonValueKind.Undefined &&
            Guid.TryParseExact(subject, "D", out var id) && id != Guid.Empty && id.ToString() == subject &&
            claims.Field("exp").ValueKind == JsonValueKind.Number && claims.Field("exp").TryGetInt64(out exp) &&
            exp > now, 401);
        Require(Guid.TryParseExact(claims.Text("session_id"), "D", out var session) && session != Guid.Empty, 401);
        var principal = Vault.Key("supabase", cfg.Issuer, subject!);
        var authTime = await state.Execute<long?>("native_session", new { subject, session }, ct);
        Require(authTime > 0 && authTime <= now + 5, 401);

        using var req = new HttpRequestMessage(HttpMethod.Get, cfg.Auth + "/user");
        req.Headers.Authorization = new("Bearer", token);
        using var res = await client.SendAsync(req, ct);
        Require(res.IsSuccessStatusCode, (int)res.StatusCode is 400 or 401 or 403 ? 401 : 503);
        var account = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        Require(account.Text("id") == subject && account.Text("role") == "authenticated", 401);
        // Never derive permissions from user_metadata. A stale tenant or role requires a new JWT.
        var app = account.Field("app_metadata");
        Require(app.ValueKind == JsonValueKind.Object && claims.Field("app_metadata").ValueKind == JsonValueKind.Object &&
            JsonElement.DeepEquals(app, claims.Field("app_metadata")));
        var scopes = (app.Text("mcp_scopes") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Require(scopes.Contains(cfg.Candidate!.EntryScope));
        var effective = scopes.Intersect(OAuthDiscovery.Supported(cfg.Candidate)).ToList();
        if (scopes.Contains("offline_access")) effective.Add("offline_access");
        var actor = Identity.ResolveAccount(cfg.DataIssuer, account);
        var user = new Login(principal, Vault.Key(principal, session.ToString(), cfg.Resource), subject!, exp,
            string.Join(' ', effective), app.Field("mcp_pilot").ValueKind == JsonValueKind.True,
            false, authTime!.Value, source) { NativeData = new(actor.Account, actor.Actor, new(token, null, exp)) };
        await Check(user, ct);
        return user;
    }
}
