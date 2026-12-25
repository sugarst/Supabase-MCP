using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core.Auth;

namespace BusinessMcp;

internal sealed record Workload(string Service, string Scope, string Tool, string Target)
{
    // Signature, issuer and lifetime have already been checked by the auth provider.
    internal AuthenticatedPrincipal? Bind(AuthenticatedPrincipal user, string? exchangeClient)
    {
        if (!user.HasScope(Scope) || !Guid.TryParse(user.UserId, out var subject) || subject == Guid.Empty)
            return null;

        var claims = user.Claims;
        if (string.IsNullOrWhiteSpace(exchangeClient) ||
            claims.FindAll("azp").ToArray() is not [var client] || client.Value != exchangeClient ||
            claims.FindAll("aud").ToArray() is not [var aud] || aud.Value != Service + "-mcp" ||
            claims.FindAll("jti").ToArray() is not [var id] || string.IsNullOrWhiteSpace(id.Value) ||
            claims.HasClaim(c => c.Type == Service + "_grant"))
            return null;

        // A reference is not a bearer credential. Redeeming it requires workload proof and a live binding.
        var reference = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id.Value)));
        var bound = new ClaimsPrincipal(claims.Identities);
        bound.AddIdentity(new ClaimsIdentity([new Claim(Service + "_grant", reference)]));
        return user with { Claims = bound };
    }
}
