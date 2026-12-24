using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core.Auth;

namespace OrderMcp.Host;

internal static class OrderGrant
{
    // Signature, issuer and lifetime have already been checked by the auth provider.
    internal static AuthenticatedPrincipal? Bind(AuthenticatedPrincipal user, string? exchangeClient)
    {
        if (!user.HasScope("order.check") || !Guid.TryParse(user.UserId, out var subject) || subject == Guid.Empty)
            return null;

        var claims = user.Claims;
        if (string.IsNullOrWhiteSpace(exchangeClient) ||
            claims.FindAll("azp").ToArray() is not [var client] || client.Value != exchangeClient ||
            claims.FindAll("aud").ToArray() is not [{ Value: "order-mcp" }] ||
            claims.FindAll("jti").ToArray() is not [var id] || string.IsNullOrWhiteSpace(id.Value) ||
            claims.HasClaim(c => c.Type == "order_grant"))
            return null;

        // A reference is not a bearer credential. Redeeming it requires workload proof and a live binding.
        var reference = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id.Value)));
        var bound = new ClaimsPrincipal(claims.Identities);
        bound.AddIdentity(new ClaimsIdentity([new Claim("order_grant", reference)]));
        return user with { Claims = bound };
    }
}
