using System.Security.Cryptography;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

internal sealed class PersonalRuntime(Settings cfg, PersonalKeys keys, State state, Identity identity,
    Vault vault, PersonalAuthorizations storage)
{
    private sealed record Snapshot(Guid Authorization, string Actor, TokenRight[] Rights, long Until,
        long Expires, string? Keycloak, string Supabase, long KcGeneration, long SbGeneration, bool Busy);

    internal sealed record Connection(Login Login, Session Session, Credentials Data, string AccountId,
        string Access, string Verifier)
    {
        public override string ToString() => "[personal session]";
    }

    private string Context(string principal, Snapshot row, string provider, long generation) =>
        storage.Context(principal, row.Actor, row.Authorization, row.Until, provider, generation);

    private async Task<bool> Refresh(PersonalKeys.Proof proof, Guid pat, string login, Snapshot row,
        Credentials old, string provider, long generation, CancellationToken ct)
    {
        var lease = Guid.NewGuid();
        var claim = new { pat, login, proof.Principal, proof.Verifier, cfg.Resource, cfg.PatEnvironment,
            policy = cfg.ActiveDigest, provider, generation, lease };
        if (!await state.Try("pat_claim", claim, ct)) return false;
        try
        {
            Require(!string.IsNullOrEmpty(old.Refresh));
            Credentials next;
            if (provider == "keycloak")
                next = await identity.AgentToken(new() {["grant_type"]="refresh_token",
                    ["refresh_token"]=old.Refresh!}, proof.Principal, ct);
            else
            {
                next = await identity.Authenticate(new { refresh_token = old.Refresh }, true, ct);
                Require(PersonalAuthorizations.SessionId(next.Access) == PersonalAuthorizations.SessionId(old.Access));
                if (cfg.Native)
                {
                    var live = await identity.InspectDelegated(next.Access, proof.Principal, ct);
                    Require(live.Has("offline_access") && live.Exp == next.Exp && live.NativeData?.Actor == row.Actor);
                }
                else Require((await identity.Account(next.Access, ct)).Actor == row.Actor);
            }
            Require(!string.IsNullOrEmpty(next.Refresh) && next.Refresh != old.Refresh && next.Exp > identity.Now + (provider == "keycloak" ? 35 : 20));
            await state.Check("pat_commit", new { pat, login, proof.Principal, proof.Verifier, cfg.Resource,
                cfg.PatEnvironment, policy = cfg.ActiveDigest, provider, generation, lease,
                @sealed = vault.Seal(Context(proof.Principal, row, provider, generation+1), next)
            }, ct);
            return true;
        }
        catch
        {
            // The request may have reached the provider. Do not release the lease for
            // another attempt with the same credential, even on client cancellation.
            await state.Try("pat_abort", claim, CancellationToken.None);
            throw;
        }
    }

    internal async Task<Connection> Connect(string raw, Guid? reservation, CancellationToken ct)
    {
        Require(cfg.AcceptPat, 401);
        var pat = PersonalKeys.Parse(raw);
        var proof = keys.Verify(raw, await state.Execute<PersonalKeys.Proof>("pat_lookup",
            new {pat, cfg.PatEnvironment, cfg.Resource}, ct));
        var login = "pat:" + pat.ToString("D");
        var request = new {pat, login, proof.Principal, proof.Verifier, cfg.Resource, cfg.PatEnvironment,
            policy = cfg.ActiveDigest};
        await state.Check("quota", new {actor = Vault.Key("pat",login), limit = cfg.Limit}, ct, 429);
        var rotated = new HashSet<string>();
        for (int i = 0; i < 150; i++)
        {
            var row = await state.Execute<Snapshot>("pat_read", request, ct) ?? throw new Rejected();
            if (row.Busy)
            {
                await Task.Delay(100, ct);
                continue;
            }
            Require((row.Keycloak == null) == cfg.Native);
            var kc = row.Keycloak == null ? null : vault.Open<Credentials>(Context(proof.Principal, row, "keycloak", row.KcGeneration), row.Keycloak);
            var sb = vault.Open<Credentials>(Context(proof.Principal, row, "supabase", row.SbGeneration), row.Supabase);
            var provider = kc?.Exp <= identity.Now + 35 ? "keycloak" : sb.Exp <= identity.Now + 20 ? "supabase" : null;
            if (provider != null)
            {
                var generation = provider == "keycloak" ? row.KcGeneration : row.SbGeneration;
                var attempt = provider + "/" + generation;
                Require(!rotated.Contains(attempt), 503);
                // Losing a claim never contacts the provider. Only count actual rotations.
                if (await Refresh(proof, pat, login, row, provider == "keycloak" ? kc! : sb, provider, generation, ct))
                    rotated.Add(attempt);
                else await Task.Delay(100, ct);
                continue;
            }
            var credential = kc ?? sb;
            var user = await identity.InspectDelegated(credential.Access, proof.Principal, ct);
            Require(user.Has("offline_access") && user.Exp == credential.Exp);
            var actor = user.NativeData is { } native
                ? (native.Account, native.Actor, user.Subject)
                : await identity.Account(sb.Access, ct);
            if (actor.Actor != row.Actor)
            {
                await state.Try("pat_suspend", request, CancellationToken.None);
                throw new Rejected();
            }
            user = user with {LoginKey = login, Pat = pat, Rights = row.Rights, Exp = Math.Min(user.Exp, row.Expires)};
            var id = Guid.NewGuid();
            var data = sb with {Refresh = null};
            var session = await state.Execute<Session>("pat_open", new {pat, login, proof.Principal, proof.Verifier,
                cfg.Resource, cfg.PatEnvironment, policy = cfg.ActiveDigest, row.KcGeneration, row.SbGeneration,
                id, reservation, @sealed = vault.Seal("data/" + id, data)}, ct);
            if (session != null)
            {
                Require(session.Actor == row.Actor && user.Exp > identity.Now);
                return new(user, session, data, actor.Subject, credential.Access, proof.Verifier);
            }
            await Task.Delay(100, ct);
        }
        throw new Rejected(503);
    }

    internal const string Prefix = "mcp_s1_";

    private string Binding(Connection c, string handle) =>
        Vault.Key("transport/v1", cfg.PatEnvironment, cfg.Resource, c.Login.Principal, c.Login.LoginKey, handle);

    internal async Task<string> Save(Connection c, string upstream, CancellationToken ct)
    {
        Require(upstream.Length is > 0 and <= 8192 && !upstream.Any(char.IsControl), 502);
        var value = Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var handle = Vault.Hash(value);
        await state.Check("pat_link", new { c.Login.Pat, c.Login.Principal, login = c.Login.LoginKey, c.Verifier,
            cfg.PatEnvironment, cfg.Resource, policy = cfg.ActiveDigest, c.Session.Id, handle,
            @sealed = vault.Seal(Binding(c,handle), upstream) }, ct);
        return value;
    }

    internal async Task<string> Resolve(Connection c, string value, CancellationToken ct)
    {
        Require(value.Length == Prefix.Length + 64 && value.StartsWith(Prefix, StringComparison.Ordinal), 404);
        var handle = Vault.Hash(value);
        var sealedId = await state.Execute<string>("pat_transport", new { c.Login.Pat, c.Login.Principal,
            login = c.Login.LoginKey, c.Verifier, cfg.PatEnvironment, cfg.Resource, policy = cfg.ActiveDigest,
            handle }, ct) ?? throw new Rejected(404);
        return vault.Open<string>(Binding(c,handle), sealedId);
    }

    internal Task<bool> Drop(Connection c, string value, CancellationToken ct) =>
        state.Try("pat_drop", new { c.Login.Pat, c.Login.Principal, login = c.Login.LoginKey, c.Verifier,
            cfg.PatEnvironment, cfg.Resource, policy = cfg.ActiveDigest, handle = Vault.Hash(value) }, ct);
}
