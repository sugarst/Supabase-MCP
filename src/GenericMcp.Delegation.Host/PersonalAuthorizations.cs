using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using static GenericMcp.Delegation.Rejected;

namespace GenericMcp.Delegation;

// Only server-side OAuth and Supabase Auth service exchanges supply these credentials.
internal sealed class PersonalAuthorizations(Settings cfg, Identity identity, State state, Vault vault)
{
    internal sealed record Envelopes(string? Keycloak, string Supabase, long Until);
    internal sealed record Pair(Credentials? Keycloak, Credentials Supabase, long Until)
    {
        public override string ToString() => "[personal authorization]";
    }

    internal string Context(string principal, string actor, Guid id, long until, string source, long generation = 0) =>
        Vault.Key("personal/v2", cfg.PatEnvironment, cfg.Resource, cfg.Agent!, principal, actor,
            id.ToString("D"), until.ToString(System.Globalization.CultureInfo.InvariantCulture), source,
            generation.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private string Context(Login owner, Session session, Guid id, long until, string source) =>
        cfg.Personal ? Context(owner.Principal, session.Actor, id, until, source) :
        Vault.Key("personal/v1", cfg.Resource, cfg.Agent!, owner.Principal, session.Actor,
                  id.ToString("D"), until.ToString(System.Globalization.CultureInfo.InvariantCulture), source);

    // Only use this extra restriction on tokens authenticated by Supabase Auth service. Different
    // access/refresh bytes alone might be a rotation of the same desktop session.
    internal static Guid SessionId(string access)
    {
        var parts = access.Split('.');
        Require(parts.Length == 3);
        var claims = JsonSerializer.Deserialize<JsonElement>(WebEncoders.Base64UrlDecode(parts[1]));
        Require(Guid.TryParseExact(claims.Text("session_id"), "D", out var id) && id != Guid.Empty);
        return id;
    }

    private void RequireOwner(Login owner)
    {
        Require(cfg.Guarded && cfg.Agent != null && (owner.Source == AuthenticationSource.OAuth ||
                cfg.Portal && owner.Source == AuthenticationSource.Portal) &&
                owner.Exp > identity.Now);
    }

    internal async Task<Guid> Create(Login owner, Session session, Pair pair, CancellationToken ct, TokenRight[]? permitted = null, Guid? prior = null)
    {
        RequireOwner(owner);
        Require(pair.Until > identity.Now && pair.Until <= identity.Now + 30 * 86400 &&
            (cfg.Native ? pair.Keycloak == null : !string.IsNullOrEmpty(pair.Keycloak?.Refresh) &&
                pair.Supabase.Refresh != pair.Keycloak.Refresh) && !string.IsNullOrEmpty(pair.Supabase.Refresh) && pair.Supabase.Exp > identity.Now);
        var desktop = vault.Open<Credentials>("data/" + session.Id, session.Sealed);
        Require(desktop.Refresh != pair.Supabase.Refresh && desktop.Access != pair.Supabase.Access);
        var delegated = pair.Keycloak ?? pair.Supabase;
        var login = await identity.InspectDelegated(delegated.Access, owner.Principal, ct);
        Require(login.Exp == delegated.Exp && login.Has("offline_access"));
        Require((await identity.Account(pair.Supabase.Access, ct)).Actor == session.Actor);
        Require(SessionId(desktop.Access) != SessionId(pair.Supabase.Access));
        Require(prior == null || owner.Source == AuthenticationSource.Portal);
        var id = prior ?? Guid.NewGuid();
        Require(!cfg.Personal || permitted is { Length: > 0 });
        await state.Check(prior != null ? "portal_renew" : cfg.Personal ? "pat_consent" : "authorize", new {
            patEnvironment = cfg.Personal ? cfg.PatEnvironment : null, policy = cfg.ActiveDigest, permitted,
            owner.Principal, login = owner.LoginKey, session = session.Id, session.Actor, cfg.Resource, id, pair.Until,
            native = cfg.Native, keycloak = pair.Keycloak == null ? null : vault.Seal(Context(owner, session, id, pair.Until, "keycloak"), pair.Keycloak),
            supabase = vault.Seal(Context(owner, session, id, pair.Until, "supabase"), pair.Supabase)
        }, ct);
        return id;
    }

    internal async Task<Pair> Read(Login owner, Session session, Guid id, CancellationToken ct)
    {
        RequireOwner(owner);
        var row = await state.Execute<Envelopes>("authorization", new {
            owner.Principal, login = owner.LoginKey, session = session.Id, session.Actor, cfg.Resource, id
        }, ct) ?? throw new Rejected();
        Require(row.Until > identity.Now);
        Require((row.Keycloak == null) == cfg.Native);
        return new(row.Keycloak == null ? null : vault.Open<Credentials>(Context(owner, session, id, row.Until, "keycloak"), row.Keycloak),
            vault.Open<Credentials>(Context(owner, session, id, row.Until, "supabase"), row.Supabase), row.Until);
    }

    internal async Task Revoke(Login owner, Session session, Guid id, CancellationToken ct)
    {
        RequireOwner(owner);
        await state.Check("revoke_authorization", new {
            owner.Principal, login = owner.LoginKey, session = session.Id, session.Actor, cfg.Resource, id
        }, ct);
    }
}
