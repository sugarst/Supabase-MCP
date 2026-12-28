using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Delegation;

// Only for Supabase mode. Never forward a user's data token to a business service.
internal sealed class WorkloadTokens : IDisposable
{
    private readonly RSA key = RSA.Create();
    private readonly SigningCredentials signing;
    private readonly Settings cfg;
    internal object Jwks { get; }

    public WorkloadTokens(Settings cfg)
    {
        this.cfg = cfg;
        try
        {
            key.ImportFromPem(cfg.Required("WORKLOAD_SIGNING_PEM"));
            using var gateway = RSA.Create();
            gateway.ImportFromPem(cfg.Required("GATEWAY_SIGNING_PEM"));
            if (!cfg.Native || key.KeySize < 3072 ||
                key.ExportSubjectPublicKeyInfo().SequenceEqual(gateway.ExportSubjectPublicKeyInfo()))
                throw new InvalidOperationException("Use a separate 3072-bit or stronger RSA workload key.");
            _ = key.SignData([], HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var kid = cfg.Required("WORKLOAD_SIGNING_KID");
            signing = new(new RsaSecurityKey(key) {
                KeyId = kid, CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
            }, SecurityAlgorithms.RsaSha256);
            var pub = key.ExportParameters(false);
            Jwks = new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid,
                n = WebEncoders.Base64UrlEncode(pub.Modulus!), e = WebEncoders.Base64UrlEncode(pub.Exponent!) } } };
        }
        catch { key.Dispose(); throw; }
    }

    internal (string Token, string Reference, long Exp) Issue(Login user, Rule rule, long now)
    {
        Rejected.Require(user.Exp > now && rule.Allows(user) && cfg.Rules.Contains(rule));
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var issued = DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime;
        var exp = Math.Min(user.Exp, now + 45);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = cfg.WorkloadIssuer, Audience = rule.Audience, IssuedAt = issued, NotBefore = issued,
            Expires = DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime,
            SigningCredentials = signing, TokenType = "at+jwt",
            Claims = new Dictionary<string, object> {
                ["sub"] = user.Subject, ["scope"] = rule.Scope, ["azp"] = cfg.Exchange, ["jti"] = id
            }
        });
        return (token, Vault.Hash(id), exp);
    }

    public void Dispose() => key.Dispose();
}
