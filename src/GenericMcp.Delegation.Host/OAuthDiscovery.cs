using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Delegation;

internal static class OAuthDiscovery
{
    internal const string Path = "/.well-known/oauth-protected-resource/mcp";
    internal static string Origin(string resource) => new Uri(resource).GetLeftPart(UriPartial.Authority);

    internal static void Validate(Settings cfg)
    {
        static bool Fixed(string value) => Uri.TryCreate(value, UriKind.Absolute, out var url) &&
            url.Scheme == "https" && url.UserInfo + url.Query + url.Fragment == "" &&
            url.AbsoluteUri.TrimEnd('/') == value;
        var signer = cfg.Required("GATEWAY_TOKEN_ISSUER");
        var audience = cfg.Required("GATEWAY_TOKEN_AUDIENCE");
        if (!cfg.Guarded || !cfg.Enforce || !cfg.Renew || cfg.Writes || !Fixed(cfg.Issuer) ||
            !Fixed(signer) || !Fixed(audience) || cfg.Resource != Origin(cfg.Resource) + "/mcp" ||
            cfg.Portal && Origin(cfg.Resource) != cfg.Origin ||
            new HashSet<string> { signer, audience, cfg.Issuer, cfg.Resource }.Count != 4 ||
            !Regex.IsMatch(cfg.Required("GATEWAY_SIGNING_KID"), @"^[a-zA-Z0-9_-]{1,64}\z"))
            throw new InvalidOperationException("Discovery requires guarded read-only access and a dedicated gateway trust domain.");
        _ = cfg.Required("GATEWAY_SIGNING_PEM");
        if (cfg.Native) return;
        var reserved = new[] { cfg.Web, cfg.Exchange, cfg.Agent, cfg.Required("EVENTS_CLIENT"),
            cfg.Portal ? cfg.PortalClient : null }.Concat(cfg.Rules.Select(r => r.Audience));
        if (cfg.AdditionalClients.Length > 16 || cfg.AdditionalClients.Distinct().Count() != cfg.AdditionalClients.Length ||
            cfg.AdditionalClients.Any(c => !Regex.IsMatch(c, @"^[a-zA-Z0-9._-]{1,80}\z") || reserved.Contains(c)))
            throw new InvalidOperationException("Expected distinct, pre-registered OAuth clients.");
    }

    internal static string[] Supported(ReleasePolicy policy) => policy.Direct.SelectMany(d => d.Scopes)
        .Concat(policy.Rules.Select(r => r.Scope)).Concat((policy.Metadata ?? []).Values.SelectMany(v => v))
        .Prepend(policy.EntryScope).Distinct(StringComparer.Ordinal).ToArray();

    internal static Task Metadata(HttpResponse response, Settings cfg, CancellationToken ct)
    {
        response.Headers.CacheControl = "no-store";
        return response.WriteAsJsonAsync(new
        {
            resource = cfg.Resource,
            authorization_servers = new[] { cfg.Issuer },
            scopes_supported = Supported(cfg.Candidate!),
            bearer_methods_supported = new[] { "header" }
        }, ct);
    }

    internal static void Challenge(HttpResponse response, Settings cfg, string? required, bool supplied)
    {
        if (response.StatusCode != 401 && !(response.StatusCode == 403 && required != null)) return;
        var error = required != null ? ", error=\"insufficient_scope\"" : supplied ? ", error=\"invalid_token\"" : "";
        response.Headers.CacheControl = "no-store";
        response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{Origin(cfg.Resource)}{Path}\", " +
            $"scope=\"{required ?? cfg.Candidate!.EntryScope}\"{error}";
    }

    // Only advertise scopes from the approved policy. A denied resource or a PAT cannot request escalation.
    internal static void CheckScope(ReleasePolicy policy, Login user, string requested, CatalogStatus? status, Decision decision)
    {
        if (user.Source != AuthenticationSource.OAuth || user.Pat != null || status?.Allows(requested) == false) return;
        var rule = policy.Rules.SingleOrDefault(r => r.Tool == requested);
        var direct = policy.Direct.SingleOrDefault(d => d.Tool == requested);
        if (rule != null && user.Pilot && !user.Has(rule.Scope) && decision.Tools.Contains("generic__" + rule.Target) &&
            (rule.Table == null || decision.Resources.Contains("public." + rule.Table)))
            throw new Rejected(403, policy.EntryScope + " " + rule.Scope);
        if (direct != null && !direct.Scopes.All(user.Has) && status?.Denied.Contains("resource:" + direct.Resource) != true)
            throw new Rejected(403, string.Join(' ', direct.Scopes));
    }
}

// The router trusts this key only. No Keycloak, Supabase or PAT credentials appear in its claims.
internal sealed class GatewayTokens : IDisposable
{
    private readonly RSA key;
    private readonly SigningCredentials signing;
    private readonly string issuer;
    private readonly string audience;
    private readonly Settings settings;

    public GatewayTokens(Settings cfg)
    {
        issuer = cfg.Required("GATEWAY_TOKEN_ISSUER");
        audience = cfg.Required("GATEWAY_TOKEN_AUDIENCE");
        settings = cfg;
        key = RSA.Create();
        try
        {
            key.ImportFromPem(cfg.Required("GATEWAY_SIGNING_PEM"));
            if (key.KeySize < 3072) throw new InvalidOperationException("Expected a dedicated RSA signing key.");
            signing = new SigningCredentials(new RsaSecurityKey(key) {
                KeyId = cfg.Required("GATEWAY_SIGNING_KID"),
                CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
            }, SecurityAlgorithms.RsaSha256);
            _ = key.SignData([], HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    internal string Issue(Login user, Decision? decision, long now)
    {
        var policy = settings.Candidate ?? throw new Rejected(503);
        Rejected.Require(user.Exp > now && user.Has(policy.EntryScope), 401);
        // The internal router authorizes exact local names on every request, including discovery.
        var generic = policy.Direct.Where(d => decision?.Tools.Contains(d.Tool) == true && d.Scopes.All(user.Has))
            .Select(d => d.Tool["generic__".Length..]).Order(StringComparer.Ordinal).ToArray();
        var business = policy.Rules.Where(r => decision?.Tools.Contains(r.Tool) == true && r.Allows(user))
            .Select(r => r.Tool).Order(StringComparer.Ordinal).ToArray();
        var scopes = policy.Direct.Where(d => decision?.Tools.Contains(d.Tool) == true).SelectMany(d => d.Scopes)
            .Concat(policy.Rules.Where(r => decision?.Tools.Contains(r.Tool) == true && r.Allows(user)).Select(r => r.Scope))
            .Prepend(policy.EntryScope).Where(user.Has).Distinct(StringComparer.Ordinal);
        var issued = DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer, Audience = audience, IssuedAt = issued, NotBefore = issued,
            Expires = DateTimeOffset.FromUnixTimeSeconds(Math.Min(user.Exp, now + 45)).UtcDateTime,
            SigningCredentials = signing, TokenType = "at+jwt",
            Claims = new Dictionary<string, object> {
                ["sub"] = user.Subject, ["scope"] = string.Join(' ', scopes),
                ["pilot"] = user.Pilot ? "enabled" : "disabled",
                ["generic_tools"] = generic, ["business_tools"] = business,
                ["catalog_policy"] = settings.ActiveDigest!, ["catalog_projection"] = settings.MountedProjection ?? "",
                ["catalog_revision"] = policy.Revision, ["catalog_epoch"] = decision?.Epoch ?? 0
            }
        });
    }

    public void Dispose() => key.Dispose();
}
