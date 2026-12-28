using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

// Only a digest reaches PostgreSQL. Bind each envelope to the environment, purpose and browser.
internal sealed class DeveloperPortal(Settings cfg, State state, Identity identity, Vault vault,
    Delegation service, PersonalManagement management)
{
    private static readonly System.Diagnostics.Metrics.Counter<long> Failures =
        Instrumentation.Metrics.CreateCounter<long>("mcp.portal.callback.failures");
    private const string Cookie = "__Host-mcp-console";
    private const string Pending = "__Host-mcp-login";
    private const string LoginPath = "/console/login/callback";
    private const string AgentPath = "/console/agent/callback";
    private sealed record Challenge(string Nonce, string Verifier);
    private sealed record Browser(string Access, string Csrf)
    {
        public override string ToString() => "[portal session]";
    }
    private sealed record Row(string Sealed, bool Ready);
    private sealed record Code(string State, string Value);
    private sealed record Proof(string Email, string Password, bool Reverify = false);

    internal static bool Route(PathString path) => path.Value is "/console" or "/console/" or "/console/login"
        or LoginPath or AgentPath or "/console/permissions.mjs" or "/console/app.js" or "/console/app.css"
        || path.StartsWithSegments("/console/ui", StringComparison.Ordinal);

    internal static void Headers(HttpResponse response)
    {
        var h = response.Headers;
        h.CacheControl = "no-store";
        h.Pragma = "no-cache";
        h["Referrer-Policy"] = "no-referrer";
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; " +
            "base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
    }

    private static string Random() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    private static CookieOptions Options(long seconds) => new()
    {
        Secure = true, HttpOnly = true, Path = "/", SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromSeconds(seconds)
    };

    internal static void CheckOrigin(HttpRequest request, string origin, string csrf)
    {
        Require(request.Headers.Origin.Count == 1 && request.Headers.Origin.ToString() == origin &&
            request.Headers["X-Mcp-Csrf"].Count == 1 && csrf.Length == 43 &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(csrf),
                Encoding.UTF8.GetBytes(request.Headers["X-Mcp-Csrf"].ToString())));
    }

    private static string ReadCookie(HttpRequest req, string name)
    {
        Require(req.Cookies.TryGetValue(name, out var value) && value.Length == 43, 401);
        return value!;
    }

    private string Context(string purpose, string digest) =>
        Vault.Key("console/v1", cfg.PatEnvironment, cfg.Origin, cfg.Issuer, cfg.PortalClient, purpose, digest);

    private static void Redirect(HttpResponse response, string location = "/console/")
    {
        response.StatusCode = 303;
        response.Headers.Location = location;
    }

    private async Task Begin(HttpResponse response, CancellationToken ct)
    {
        var cookie = Random();
        var stateValue = Random();
        var digest = Vault.Key(cookie, stateValue);
        var challenge = new Challenge(Random(), Random());
        await state.Check("portal_begin", new { digest, @sealed = vault.Seal(Context("login", digest), challenge) }, ct);
        response.Cookies.Append(Pending, cookie, Options(180));
        Redirect(response, QueryHelpers.AddQueryString(cfg.Issuer + "/protocol/openid-connect/auth",
            new Dictionary<string, string?> {
                ["client_id"] = cfg.PortalClient, ["response_type"] = "code", ["prompt"] = "login",
                ["redirect_uri"] = cfg.Origin + LoginPath, ["state"] = stateValue, ["nonce"] = challenge.Nonce,
                ["scope"] = string.Join(' ', new[] { "openid", "generic.read" }.Concat(cfg.Rules.Select(r => r.Scope)).Distinct()),
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(challenge.Verifier)))
            }));
    }

    private Code Callback(HttpRequest req)
    {
        var query = req.Query;
        Require(query.All(q => q.Value.Count == 1 && q.Key is "iss" or "state" or "code" or "session_state") &&
            query["iss"].ToString() == cfg.Issuer && query["state"].ToString().Length == 43 &&
            query["code"].ToString().Length is > 0 and < 4096, 400);
        return new(query["state"].ToString(), query["code"].ToString());
    }

    private async Task Finish(HttpRequest req, HttpResponse res, CancellationToken ct)
    {
        var code = Callback(req);
        var pending = Vault.Key(ReadCookie(req, Pending), code.State);
        var saved = await state.Execute<string>("portal_take", new { digest = pending }, ct) ?? throw new Rejected();
        var challenge = vault.Open<Challenge>(Context("login", pending), saved);
        var (access, login) = await identity.PortalCode(code.Value, challenge.Verifier, challenge.Nonce, ct);
        await Open(req, res, login, access, ct);
        Redirect(res);
    }

    private async Task Open(HttpRequest req, HttpResponse res, Login login, string access, CancellationToken ct)
    {
        Require(login.AuthTime >= identity.Now - 300 && login.Pilot);
        var value = Random();
        var digest = Vault.Hash(value);
        var browser = new Browser(access, Random());
        await state.Check("portal_open", new { digest, until = login.Exp,
            @sealed = vault.Seal(Context("browser", digest), browser) }, ct);
        if (req.Cookies.TryGetValue(Cookie, out var old))
            await state.Check("portal_close", new { digest = Vault.Hash(old) }, ct);
        res.Cookies.Delete(Pending, Options(0));
        res.Cookies.Append(Cookie, value, Options(Math.Min(login.Exp - identity.Now, 600)));
    }

    private static async Task<JsonElement> Input(HttpRequest req, CancellationToken ct)
    {
        Require(req.HasJsonContentType(), 415);
        try
        {
            var json = await JsonSerializer.DeserializeAsync<JsonElement>(req.Body, ReleasePolicy.Json, ct);
            Require(json.ValueKind == JsonValueKind.Object, 400);
            return json;
        }
        catch (JsonException) { throw new Rejected(400); }
    }

    internal async Task Handle(HttpContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        Headers(res);
        var path = req.Path.Value!;
        Require(req.IsHttps && "https://" + req.Host.Value == cfg.Origin &&
            !req.Headers.ContainsKey("Authorization") && !req.Headers.ContainsKey("mcp-session-id") &&
            !req.Headers.ContainsKey("Content-Encoding") && !req.Headers.Keys.Any(k =>
                k.StartsWith("x-", StringComparison.OrdinalIgnoreCase) &&
                !k.Equals("X-Mcp-Csrf", StringComparison.OrdinalIgnoreCase)), 400);
        if (cfg.Native)
        {
            Require(path is not (LoginPath or AgentPath or "/console/ui/bind"), 404);
            if (path == "/console/login")
            {
                Require(!req.QueryString.HasValue, 400);
                if (req.Method == "GET") { Redirect(res); return; }
                Require(req.Method == "POST", 405);
                // A pending cookie and a same-origin custom header are required before password login.
                CheckOrigin(req, cfg.Origin, ReadCookie(req, Pending));
                var input = await Input(req, ct);
                var data = await identity.Authenticate(new { email = input.Need("email"), password = input.Need("password") }, false, ct);
                var login = await identity.InspectPortal(data.Access, ct);
                await Open(req, res, login, data.Access, ct);
                res.StatusCode = 204;
                return;
            }
        }
        Require(!req.QueryString.HasValue || path is LoginPath or AgentPath, 400);
        Require(req.Method == "GET" || path.StartsWith("/console/ui/", StringComparison.Ordinal)
            && req.Method is "POST" or "DELETE", 405);
        if (path == "/console") { Redirect(res); return; }
        if (path is "/console/" or "/console/permissions.mjs" or "/console/app.js" or "/console/app.css")
        {
            var file = path == "/console/" ? "index.html" : path[9..];
            res.ContentType = file switch { "app.js" or "permissions.mjs" => "text/javascript", "app.css" => "text/css",
                _ => "text/html; charset=utf-8" };
            await using var stream = typeof(DeveloperPortal).Assembly.GetManifestResourceStream("Portal." + file)!;
            if (cfg.Native && file == "index.html")
            {
                var nonce = Random();
                res.Cookies.Append(Pending, nonce, Options(600));
                using var reader = new StreamReader(stream);
                var page = (await reader.ReadToEndAsync(ct)).Replace("data-login=\"\"", $"data-login=\"{nonce}\"")
                    .Replace("使用企业账号登录，验证数据身份", "使用 Supabase 账号登录")
                    .Replace("前往 Keycloak 授权", "授权独立会话");
                await res.WriteAsync(page, ct);
                return;
            }
            await stream.CopyToAsync(res.Body, ct);
            return;
        }
        if (path == "/console/login") { await Begin(res, ct); return; }
        try
        {
            if (path == LoginPath) { await Finish(req, res, ct); return; }
            await Manage(ctx, path, ct);
        }
        catch (Exception) when (path is LoginPath or AgentPath && !res.HasStarted)
        {
            // Never reflect the provider response, query, code or state to the front end.
            Failures.Add(1, new KeyValuePair<string,object?>("flow", path == LoginPath ? "login" : "agent"));
            Redirect(res, "/console/#authorization-failed");
        }
    }

    private async Task Manage(HttpContext ctx, string path, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var digest = Vault.Hash(ReadCookie(req, Cookie));
        var session = await state.Execute<Row>("portal_read", new { digest }, ct) ?? throw new Rejected(401);
        var browser = vault.Open<Browser>(Context("browser", digest), session.Sealed);
        if (req.Method != "GET") CheckOrigin(req, cfg.Origin, browser.Csrf);
        var user = await identity.InspectPortal(browser.Access, ct);
        Require(user.Pilot);
        // Keep multiple browser logins distinct even if Keycloak reuses the same SSO session.
        var owner = user with { LoginKey = Vault.Key("portal", digest, user.LoginKey) };
        if (cfg.Native && path != "/console/ui/logout") await service.EnsureNativeSession(owner, ct);
        var login = owner.LoginKey;
        var recent = owner.AuthTime >= identity.Now - 300;
        if (path == AgentPath)
        {
            var code = Callback(req);
            await state.Check("portal_callback", new { owner.Principal, login, digest, state = Vault.Hash(code.State),
                callback = vault.Seal(Context("agent", digest), code) }, ct);
            Redirect(res);
            return;
        }
        if (path == "/console/ui/logout")
        {
            Require(req.Method == "DELETE", 405);
            await state.Check("portal_close", new { digest }, ct);
            res.Cookies.Delete(Cookie, Options(0));
            await service.Logout(owner, ct);
            res.StatusCode = 204;
            return;
        }
        if (path == "/console/ui/me")
        {
            Require(req.Method == "GET", 405);
            var info = await state.Execute<JsonElement?>("portal_info",
                new { owner.Principal, login, cfg.PatEnvironment, cfg.Resource }, ct) ?? throw new Rejected();
            string? mask = null, tenant = null;
            if (info.Field("verified").ValueKind == JsonValueKind.True)
            {
                var (_, data, _) = await service.Current(owner, null, ct);
                (mask, tenant) = await identity.Display(data.Access, ct);
            }
            await res.WriteAsJsonAsync(new { browser.Csrf, environment = cfg.PatEnvironment,
                identity = user.Subject[..Math.Min(8, user.Subject.Length)], account = mask, tenant, info,
                recent, cfg.IssuePat, cfg.AcceptPat, session.Ready, endpoint = cfg.Origin + "/mcp" }, ct);
            return;
        }
        var body = req.Method == "POST" ? await Input(req, ct) : default;
        if (!cfg.Native && path is ("/console/ui/bind" or "/console/ui/authorization/complete"))
        {
            Require(req.Method == "POST" && recent && cfg.IssuePat);
            Proof proof;
            try { proof = body.Deserialize<Proof>(ReleasePolicy.Json) ?? throw new Rejected(400); }
            catch (JsonException) { throw new Rejected(400); }
            if (path == "/console/ui/bind")
            {
                await service.Link(owner, body, ct);
                res.StatusCode = 204;
                return;
            }
            var encrypted = await state.Execute<string>("portal_take_code", new { digest }, ct) ?? throw new Rejected();
            var code = vault.Open<Code>(Context("agent", digest), encrypted);
            body = JsonSerializer.SerializeToElement(new { code.State, code = code.Value, proof.Email, proof.Password },
                ReleasePolicy.Json);
        }
        await management.Handle(ctx, owner, body, ct);
    }
}
