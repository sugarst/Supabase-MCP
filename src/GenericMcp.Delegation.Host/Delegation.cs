using System.Security.Cryptography;
using System.Text.Json;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

internal sealed class Delegation(Settings cfg, Identity identity, State state, Vault vault, ReleaseAuthorization authorization)
{
    // The external client owns refresh. Only the current request's verified bearer
    // can authorize data access, even when a different replica opened this session.
    internal async Task EnsureNativeSession(Login user, CancellationToken ct)
    {
        Require(cfg.Native && user.NativeData != null && user.Pat == null);
        var key = new { user.Principal, login = user.LoginKey };
        if (await state.Execute<Session>("authorized_session", key, ct) != null) return;
        var actor = user.NativeData!;
        var id = Guid.NewGuid();
        if (!await state.Try("link", new
        {
            id, user.Principal, user.AuthTime, actor.Account, actor.Actor, login = user.LoginKey,
            until = identity.Now + 28800, idle = 1800, reverify = user.AuthTime >= identity.Now - 300,
            @sealed = vault.Seal("data/" + id, actor.Data)
        }, ct))
            _ = await state.Get(user, ct); // Concurrent first requests may share the same login.
    }

    internal async Task Link(Login user, JsonElement body, CancellationToken ct)
    {
        Require(!cfg.Native);
        Require(body.Text("email") is { Length: > 0 } && body.Text("password") is { Length: > 0 }, 400);
        var current = await state.Execute<Session>("session", new { user.Principal, login = user.LoginKey }, ct);
        Require(current == null, 409);
        var data = await identity.Authenticate(new { email = body.Need("email"), password = body.Need("password") }, false, ct);
        var actor = await identity.Account(data.Access, ct);
        var id = Guid.NewGuid();
        var until = cfg.Renew ? identity.Now + 28800 : Math.Min(identity.Now + 300, Math.Min(data.Exp, user.Exp));
        Require(user.Exp > identity.Now && until > identity.Now);
        await state.Check("link", new
        {
            id, user.Principal, user.AuthTime, actor.Account, actor.Actor, login = user.LoginKey, until,
            reverify = body.Field("reverify").ValueKind == JsonValueKind.True,
            idle = cfg.Renew ? 1800 : 300, @sealed = vault.Seal("data/" + id, data)
        }, ct, 409);
    }

    internal async Task Logout(Login user, CancellationToken ct)
    {
        var session = await state.Execute<Session>("session", new { user.Principal, login = user.LoginKey }, ct);
        if (session != null)
            await state.Try("logout", new { session.Id, user.Principal, login = user.LoginKey }, ct);
    }

    internal async Task Unlink(Login user, CancellationToken ct) =>
        _ = await state.Try("unlink", new { user.Principal, login = user.LoginKey }, ct);

    private async Task<string> VerifyActor(Login user, Session session, string access, CancellationToken ct)
    {
        var actor = await identity.Account(access, ct);
        if (actor.Actor == session.Actor) return actor.Subject;
        await state.Try("suspend", new { session.Id, user.Principal, login = user.LoginKey }, CancellationToken.None);
        throw new Rejected();
    }

    internal async Task<(Session Session, Credentials Data, string AccountId)> Current(Login user, Grant? pinned, CancellationToken ct)
    {
        Guid? original = pinned?.Session;
        for (int i = 0; i < 150; i++)
        {
            var session = await state.Get(user, ct);
            original ??= session.Id;
            Require(original == session.Id && (pinned == null || pinned.Generation == session.Generation));
            if (cfg.Native && user.Pat == null)
            {
                var current = user.NativeData ?? throw new Rejected();
                Require(!session.Busy && current.Data.Exp > identity.Now);
                if (current.Actor != session.Actor)
                {
                    await state.Try("suspend", new { session.Id, user.Principal, login = user.LoginKey }, ct);
                    throw new Rejected();
                }
                return (session, current.Data, user.Subject);
            }
            var data = vault.Open<Credentials>("data/" + session.Id, session.Sealed);
            if (session.Busy)
            {
                if (user.Pat == null && i == 0 && await state.Try("abandon", new { session.Id, user.Principal, login = user.LoginKey }, ct))
                    throw new Rejected();
                await Task.Delay(100, ct);
                continue;
            }
            // Only a new request may rotate credentials. An in-flight grant must use
            // its original, still-valid generation through the final live check.
            if (pinned == null && data.Refresh != null && cfg.Renew && data.Exp <= identity.Now + 60)
            {
                var lease = Guid.NewGuid();
                var claim = new { session.Id, user.Principal, login = user.LoginKey, session.Generation, lease };
                if (!await state.Try("claim", claim, ct))
                {
                    // Another request is still using this generation, or won the lease.
                    await Task.Delay(100, ct);
                    continue;
                }
                // A lost refresh response must never trigger a second use of the old refresh token.
                try
                {
                    var rotated = await identity.Authenticate(new { refresh_token = data.Refresh }, true, ct);
                    var actor = await VerifyActor(user, session, rotated.Access, ct);
                    await state.Check("rotate", new { session.Id, user.Principal, login = user.LoginKey, session.Generation,
                        lease, @sealed = vault.Seal("data/" + session.Id, rotated) }, ct);
                    return (session with { Generation = session.Generation + 1 }, rotated, actor);
                }
                catch
                {
                    await state.Try("logout", claim, CancellationToken.None);
                    throw;
                }
            }
            Require(data.Exp > identity.Now);
            return (session, data, await VerifyActor(user, session, data.Access, ct));
        }
        throw new Rejected(503);
    }

    // Resolve contention before authorization, quota, exchange, issuance or forwarding.
    // A replacement login must never inherit a pending request.
    internal async Task<(Session Session, Credentials Data, string AccountId)> Begin(
        Login user, Guid? reservation, CancellationToken ct)
    {
        Guid? original = null;
        for (int i = 0; i < 5; i++)
        {
            var current = await Current(user, null, ct);
            var session = current.Session;
            original ??= session.Id;
            Require(session.Id == original);
            if (reservation == null) return current;
            var acquired = await state.Execute<bool?>("reserve", new { session.Id, session.Generation,
                user.Principal, login = user.LoginKey, reservation }, ct);
            Require(acquired.HasValue);
            if (acquired == true) return current;
            await Task.Delay(50, ct);
        }
        throw new Rejected(503);
    }

    internal static string Fingerprint(JsonElement parameters)
    {
        // Keep absence distinct from a null value. Normalize object property order across MCP transports.
        string Part(string name) => parameters.Field(name) is { ValueKind: not JsonValueKind.Undefined } item
            ? Canonical(item) : "";
        return Vault.Key(Part("arguments"), Part("requestState"), Part("inputResponses"));
    }

    private static string Canonical(JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(',', item.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canonical(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(',', item.EnumerateArray().Select(Canonical)) + "]",
        JsonValueKind.String => JsonSerializer.Serialize(item.GetString()),
        _ => item.GetRawText()
    };

    internal async Task<Decision?> Issue(HttpRequest request, HttpRequestMessage target, JsonElement body,
        Login user, string token, Session session, Credentials data, string accountId, Guid reservation, CancellationToken ct)
    {
        var method = body.Need("method");
        var parameters = body.Field("params");
        var name = method == "tools/call" ? parameters.Need("name") : null;
        var generic = name?.StartsWith("generic__", StringComparison.Ordinal) == true ? name[9..] : null;
        if (request.Headers.TryGetValue("mcp-method", out var mirror)) Require(mirror == method, 400);
        if (request.Headers.TryGetValue("mcp-name", out var mirroredName))
            Require(name != null && mirroredName == name, 400);
        Require(method is "initialize" or "notifications/initialized" or "ping" or "tools/list" or "tools/call");
        var decision = await authorization.Evaluate(user, accountId, data.Access, "issue", name, null, ct) ?? throw new Rejected(503);
        if (user.Pat != null)
        {
            Require(cfg.AcceptPat && cfg.Enforce && user.Source == AuthenticationSource.Delegated &&
                user.Rights != null);
            decision = TokenRight.Restrict(decision, user.Rights!, name);
        }
        if (name != null)
        {
            Require(decision.Tools.Contains(name));
            if (generic == null)
            {
                var mapped = cfg.Rules.Single(r => r.Tool == name);
                var argument = parameters.Field("arguments").Text(mapped.From);
                Require(mapped.Table != null ? argument == mapped.Table :
                    Guid.TryParseExact(argument, "D", out var key) && key != Guid.Empty, 400);
            }
            await state.Check("quota", new { session.Actor, limit = cfg.Limit }, ct, 429);
        }
        async Task Save(string reference, long expiry, Rule? rule)
        {
            var digest = Vault.Hash(reference);
            var until = Math.Min(Math.Min(user.Exp, data.Exp), Math.Min(expiry, session.Until));
            Require(until > identity.Now);
            var allowed = decision?.Tools.ToArray();
            // One business call may authorize its approved dependency only inside
            // this exact mTLS ticket. The public directory and direct ticket never gain it.
            if (user.Pat != null && name != null && rule != null)
                allowed = [rule.Tool, "generic__" + rule.Target];
            var grant = new Grant(session.Id, session.Generation, token, user.Principal, user.LoginKey, user.Subject, name,
                rule?.Version, rule == null ? null : parameters.Field("arguments").Text(rule.From),
                generic == null ? null : Fingerprint(parameters), cfg.ActiveDigest,
                allowed, decision?.Resources,
                name == null ? "discovery" : rule == null ? "direct" : "nested", decision?.Epoch, user.Pat);
            await state.Check("issue", new { digest, session.Id, session.Generation, reservation, user.Principal, user.Pat, login = user.LoginKey,
                environment = cfg.EnvironmentName, policy = cfg.ActiveDigest, epoch = decision?.Epoch,
                until, @sealed = vault.Seal("grant/" + digest, grant) }, ct);
        }
        if (name == null || generic != null)
        {
            var reference = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            await Save(reference, identity.Now + 60, null);
            target.Headers.Add("X-Generic-Grant", reference);
        }
        // Discovery forwards one ticket per service. Calls always use the exact tool's policy.
        foreach (var rule in cfg.Rules.Where(r => r.Allows(user) && (name == null || r.Tool == name) &&
                     (decision == null || decision.Tools.Contains(r.Tool)))
                     .DistinctBy(r => r.Service))
        {
            var ticket = await identity.Exchange(user, token, rule, ct);
            await Save(ticket.Reference, ticket.Exp, rule);
            target.Headers.Add($"X-{rule.Service}-Token", "Bearer " + ticket.Token);
        }
        var latest = await state.Get(user, ct);
        Require(user.Exp > identity.Now && data.Exp > identity.Now && latest.Id == session.Id &&
            !latest.Busy && latest.Generation == session.Generation);
        return decision;
    }

    internal async Task<(string Access, bool ReadOnly, CapabilityQuery? Context)> Redeem(HttpRequest req, JsonElement body, string peer, CancellationToken ct)
    {
        Require(!req.Headers.ContainsKey("X-Mcp-Context") && !req.Headers.ContainsKey("authorization") && !cfg.Rules.Any(r => req.Headers.ContainsKey($"X-{r.Service}-Token")));
        var nested = req.Path == "/mcp";
        Require(nested ? cfg.Rules.Any(r => r.Service == peer) : peer == "gateway");
        var service = nested ? peer : "generic";
        var reference = req.Headers[$"X-{service}-Grant"].ToString();
        Require(reference.Length == 64 && reference.All(char.IsAsciiHexDigit));
        var digest = Vault.Hash(reference);
        var row = await state.Execute<Receipt>("peek", new { digest }, ct) ?? throw new Rejected();
        var g = vault.Open<Grant>("grant/" + digest, row.Sealed);
        var rule = nested ? cfg.Rules.SingleOrDefault(r => r.Service == peer && r.Version == g.Policy)
            ?? throw new Rejected() : null;
        Require(g.Policy == rule?.Version && g.Session == row.Id && g.Release == cfg.ActiveDigest &&
            g.Epoch > 0);
        var method = body.Need("method");
        var parameters = body.Field("params");
        var call = method == "tools/call";
        if (rule != null)
        {
            Require(req.Headers[$"X-{service}-Subject"] == g.Subject);
            var proof = req.Headers[$"X-{service}-Workload"].ToString();
            Rule.VerifyProof(proof, cfg.Workload(rule));
        }
        if (call)
        {
            Require(g.Kind == (nested ? "nested" : "direct"));
            var tool = parameters.Need("name");
            if (rule != null)
            {
                Require(g.Tool == rule.Tool);
                rule.Verify(parameters, g.Argument);
            }
            else Require(g.Tool == "generic__" + tool && g.Fingerprint == Fingerprint(parameters) &&
                         g.Allowed?.Contains(g.Tool) == true);
            await state.Check("consume", new { digest, row.Id, g.Principal, g.Pat, login = g.LoginKey,
                environment = cfg.EnvironmentName, policy = cfg.ActiveDigest, g.Epoch }, ct);
        }
        else Require(method is "server/discover" or "initialize" or "notifications/initialized" or "ping" ||
                     (!nested && method == "tools/list"));

        Require(g.Pat == null || cfg.AcceptPat);
        var user = g.Pat == null ? await identity.Inspect(g.Bearer, ct)
            : await identity.InspectDelegated(g.Bearer, g.Principal, ct);
        if (g.Pat != null)
        {
            Require(user.Has("offline_access") && g.LoginKey == "pat:" + g.Pat.Value.ToString("D"));
            user = user with { LoginKey = g.LoginKey, Pat = g.Pat };
        }
        Require(user.Principal == g.Principal && user.LoginKey == g.LoginKey && user.Subject == g.Subject &&
                (rule == null || rule.Allows(user)));
        var (session, data, accountId) = await Current(user, g, ct);
        CapabilityQuery restriction = new(cfg.Candidate!.ReleaseId, accountId, "direct", true, [], [], g.Epoch, g.Release, Environment: cfg.EnvironmentName);
        if (call || method == "tools/list")
        {
            var decision = await authorization.Evaluate(user, accountId, data.Access, "redeem",
                call ? g.Tool : null, rule, ct);
            {
                Require(call || (g.Kind == "discovery" && g.Tool == null));
                Require(decision!.Epoch == g.Epoch);
                var effective = decision.Intersect(g);
                var local = "generic__" + parameters.Text("name");
                if (call) Require(effective.Tools.Contains(g.Tool!) && effective.Tools.Contains(local));
                restriction = new(cfg.Candidate!.ReleaseId, accountId, nested ? "nested" : "direct", true,
                    effective.Tools.Where(t => t.StartsWith("generic__", StringComparison.Ordinal)).ToArray(),
                    effective.Resources, g.Epoch, g.Release, rule?.Tool, cfg.EnvironmentName);
            }
        }
        await state.Check("live", new { digest, row.Id, g.Principal, g.Pat, g.Generation, login = g.LoginKey, call,
            environment = cfg.EnvironmentName, policy = cfg.ActiveDigest, g.Epoch }, ct);
        Require(user.Exp > identity.Now && data.Exp > identity.Now);
        return (data.Access, true, restriction);
    }
}
