using System.Security.Claims;
using GenericMcp.Core.Auth;
using BusinessMcp;

namespace OrderMcp.Tests;

public class OrderGrantTests
{
    private static AuthenticatedPrincipal Principal(params Claim[] claims) =>
        new(Guid.NewGuid().ToString(), null, new HashSet<string> { "order.check" }, "unused",
            new ClaimsPrincipal(new ClaimsIdentity(claims)));

    private static Claim[] Valid() =>
        [new("azp", "exchange"), new("aud", "order-mcp"), new("jti", "id")];

    [Fact]
    public void BindsWithoutChangingVerifiedClaims()
    {
        var user = Principal(Valid());
        var bound = OrderCatalog.Policy.Bind(user, "exchange");
        Assert.NotNull(bound);
        Assert.Matches("^[a-f0-9]{64}$", Assert.Single(bound.Claims.FindAll("order_grant")).Value);
        Assert.Empty(user.Claims.FindAll("order_grant"));
        Assert.Null(OrderCatalog.Policy.Bind(user, "different"));
        Assert.Null(OrderCatalog.Policy.Bind(user with { UserId = Guid.Empty.ToString() }, "exchange"));
        Assert.Null(OrderCatalog.Policy.Bind(user with { Scopes = new HashSet<string>() }, "exchange"));
    }

    [Theory]
    [InlineData("azp")]
    [InlineData("aud")]
    [InlineData("jti")]
    public void RequiresExactlyOneClaim(string name)
    {
        Assert.Null(OrderCatalog.Policy.Bind(Principal(Valid().Where(c => c.Type != name).ToArray()), "exchange"));
        Assert.Null(OrderCatalog.Policy.Bind(Principal([.. Valid(), new Claim(name, "other")]), "exchange"));
    }

    [Fact]
    public void CannotSupplyAnExchangedGrant()
    {
        var grant = new Claim("order_grant", new string('f', 64));
        Assert.Null(OrderCatalog.Policy.Bind(Principal([.. Valid(), grant]), "exchange"));
        Assert.Null(OrderCatalog.Policy.Bind(Principal(grant), null));
        Assert.Null(OrderCatalog.Policy.Bind(Principal(Valid()), null));
        Assert.Null(OrderCatalog.Policy.Bind(Principal(Valid()), " "));
        Assert.Null(OrderCatalog.Policy.Bind(Principal(grant, grant), null));
        Assert.Null(OrderCatalog.Policy.Bind(Principal(new Claim("order_grant", "invalid")), null));
    }
}
