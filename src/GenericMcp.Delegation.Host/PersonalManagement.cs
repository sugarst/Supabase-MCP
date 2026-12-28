using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

// Two authenticated entry points share the same transactions. Neither accepts owner or return URL.
internal sealed class PersonalManagement(Settings cfg, State state, Identity identity, Delegation service,
    ReleaseAuthorization authorization, Vault vault, PersonalAuthorizations storage, PersonalKeys keys)
{
    private sealed record Callback(string State, string Email, string Password, string? Code = null);
    internal sealed record Issue(string Name, string ReleaseDigest, TokenRight[] Tools, int TtlDays = 7)
    {
        internal void Validate(string? activeDigest)
        {
            Require(!string.IsNullOrWhiteSpace(activeDigest) && ReleaseDigest == activeDigest, 409);
            Require(Tools != null && Name != null && TtlDays is >= 1 and <= 30 && Name.Trim().Length is >= 1 and <= 64
                && !Name.Any(char.IsControl), 400);
        }
    }
    private sealed record Rotate(int Version);
    private sealed record Renewal(string Verifier, Guid? Previous);

    private static T Input<T>(HttpRequest req, JsonElement body)
    {
        Require(req.HasJsonContentType() && body.ValueKind == JsonValueKind.Object, 400);
        try { return body.Deserialize<T>(ReleasePolicy.Json) ?? throw new Rejected(400); }
        catch (JsonException) { throw new Rejected(400); }
    }

    internal async Task Handle(HttpContext ctx, Login owner, JsonElement body, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.CacheControl = "no-store";
        res.Headers.Pragma = "no-cache";
        var portal = cfg.Portal && owner.Source == AuthenticationSource.Portal;
        Require(!req.Headers.ContainsKey("mcp-session-id") && (portal ||
            owner.Source == AuthenticationSource.OAuth && !req.Headers.ContainsKey("Origin") &&
            !req.Headers.ContainsKey("Cookie")));
        var path = req.Path.Value![(portal ? "/console/ui/" : "/console/api/").Length..];
        var parts = path.Split('/');
        var pat = Guid.Empty;
        bool specific = parts.Length >= 2 && parts[0] == "tokens" && (Guid.TryParseExact(parts[1], "N", out pat) ||
            Guid.TryParseExact(parts[1], "D", out pat));
        var common = new {owner.Principal, login = owner.LoginKey, cfg.PatEnvironment, cfg.Resource, pat};
        if (req.Method == "DELETE" && (specific && parts.Length == 2 || path == "authorization"))
        {
            await state.Check(specific ? "pat_revoke" : "pat_revoke_all", common, ct);
            res.StatusCode = 204;
            return;
        }
        if (req.Method == "GET" && path == "tokens")
        {
            var list = await state.Execute<JsonElement?>("pat_list", common, ct) ?? throw new Rejected();
            await res.WriteAsJsonAsync(list, ct);
            return;
        }
        Require(cfg.IssuePat && owner.AuthTime >= identity.Now - 300);
        var (session, desktop, subject) = await service.Current(owner, null, ct);
        async Task<Decision> Current(Login login, string access) =>
            await authorization.Evaluate(login, subject, access, "personal", null, null, ct) ?? throw new Rejected();
        if (req.Method == "GET" && path == "capabilities")
        {
            var live = await Current(owner, desktop.Access);
            await res.WriteAsJsonAsync(new { releaseDigest = cfg.ActiveDigest,
                tools = TokenRight.Available(cfg.Candidate!, live),
                dependencies = cfg.Rules.Where(r => live.Tools.Contains(r.Tool))
                    .ToDictionary(r => r.Tool, r => "generic__" + r.Target) }, ct);
            return;
        }
        Require(req.Method == "POST", 405);
        if (path == "authorization/start")
        {
            Require(req.HasJsonContentType() && body.ValueKind == JsonValueKind.Object && !body.EnumerateObject().Any(), 400);
            var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
            var digest = Vault.Hash(nonce);
            var context = "pkce/" + session.Id + "/" + digest;
            // Pin the original grant before leaving for the provider. A concurrent revoke
            // must not turn an in-flight renewal into a new consent on return.
            var previous = portal ? await state.Execute<Guid?>("portal_current", new {
                owner.Principal, cfg.Resource, cfg.PatEnvironment, session = session.Id, login = owner.LoginKey
            }, ct) : null;
            await state.Check("pat_begin", new { owner.Principal, login = owner.LoginKey, session = session.Id,
                digest, @sealed = portal ? vault.Seal(context, new Renewal(verifier, previous)) : vault.Seal(context, verifier) }, ct);
            if (cfg.Native)
            {
                await res.WriteAsJsonAsync(new { state = nonce }, ct);
                return;
            }
            var scopes = new[] {"openid", "offline_access"}.Concat(cfg.Rules.Where(r => r.Allows(owner))
                .Select(r => r.Scope)).Distinct();
            var url = QueryHelpers.AddQueryString(cfg.Issuer + "/protocol/openid-connect/auth",
                new Dictionary<string,string?> {
                    ["response_type"] = "code", ["client_id"] = cfg.Agent, ["state"] = nonce,
                    ["scope"] = string.Join(' ', scopes), ["redirect_uri"] = cfg.Required("DELEGATED_REDIRECT"),
                    ["code_challenge_method"] = "S256", ["prompt"] = "login",
                    ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
                });
            await res.WriteAsJsonAsync(new { url }, ct);
            return;
        }
        if (path == "authorization/complete")
        {
            var input = Input<Callback>(req, body);
            Require(input.State is { Length: 43 } && (cfg.Native ? input.Code == null : input.Code is { Length: > 0 and < 4096 }) &&
                input.Email is { Length: > 0 } && input.Password is { Length: > 0 }, 400);
            var digest = Vault.Hash(input.State);
            var sealedVerifier = await state.Execute<string>("pat_finish", new {
                owner.Principal, login = owner.LoginKey, session = session.Id, digest
            }, ct) ?? throw new Rejected();
            var context = "pkce/" + session.Id + "/" + digest;
            var renewal = portal ? vault.Open<Renewal>(context, sealedVerifier) :
                new Renewal(vault.Open<string>(context, sealedVerifier), null);
            var kc = cfg.Native ? null : await identity.AgentToken(new() {
                ["grant_type"] = "authorization_code", ["code"] = input.Code!,
                ["redirect_uri"] = cfg.Required("DELEGATED_REDIRECT"),
                ["code_verifier"] = renewal.Verifier
            }, owner.Principal, ct);
            var sb = await identity.Authenticate(new {input.Email, input.Password}, false, ct);
            var delegated = await identity.InspectDelegated((kc ?? sb).Access, owner.Principal, ct);
            Require((await identity.Account(sb.Access, ct)).Actor == session.Actor);
            var current = await Current(owner, desktop.Access);
            var offline = await Current(delegated, sb.Access);
            Require(offline.Epoch == current.Epoch, 409);
            var permitted = TokenRight.Available(cfg.Candidate!, new(
                current.Tools.Intersect(offline.Tools).ToHashSet(StringComparer.Ordinal),
                current.Resources.Intersect(offline.Resources).ToArray()));
            var until = identity.Now + 30 * 86400;
            var id = await storage.Create(owner, session, new(kc, sb, until), ct, permitted, renewal.Previous);
            res.StatusCode = 201;
            await res.WriteAsJsonAsync(new {id, until, tools = permitted}, ct);
            return;
        }
        var rotate = specific && parts.Length == 3 && parts[2] == "rotate";
        Require(path == "tokens" || rotate, 404);
        Require(Guid.TryParseExact(req.Headers["Idempotency-Key"].ToString(), "D", out var request) &&
            request != Guid.Empty, 400);
        var issue = rotate ? null : Input<Issue>(req, body);
        var version = rotate ? Input<Rotate>(req, body).Version : 0;
        if (issue != null)
        {
            issue.Validate(cfg.ActiveDigest);
            TokenRight.Validate(issue.Tools, TokenRight.Available(cfg.Candidate!, await Current(owner, desktop.Access)));
        }
        else Require(version > 0, 400);
        var token = keys.Generate();
        var created = await state.Execute<Guid?>(rotate ? "pat_replace" : "pat_mint", new {
            owner.Principal, login = owner.LoginKey, session = session.Id, cfg.PatEnvironment, cfg.Resource,
            policy = cfg.ActiveDigest, request, pat = token.Id, previous = pat, version,
            token.KeyId, token.Verifier, rights = issue?.Tools, name = issue?.Name?.Trim(), days = issue?.TtlDays
        }, ct) ?? throw new Rejected(409);
        if (created != token.Id)
        {
            await res.WriteAsJsonAsync(new { id = created.ToString("N"), replay = true }, ct);
            return;
        }
        res.StatusCode = 201;
        await res.WriteAsJsonAsync(new { id = created.ToString("N"), version = version + 1, token = token.Token }, ct);
    }
}
