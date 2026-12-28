using Microsoft.AspNetCore.Http;
using System.Text;
using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed partial class HttpContractTests
{
    [Fact]
    public void ExplicitProviderOnly()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.True(new Settings(config).Native);
        config["AUTH_MODE"] = "Keycloak";
        Assert.False(new Settings(config).Native);
        config["AUTH_MODE"] = "auto";
        Assert.Throws<InvalidOperationException>(() => new Settings(config));
    }

    [Fact]
    public async Task NativeLogoutInvalidatesOutstandingTickets()
    {
        await using var f = await Start(native: true);
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("order__check_order", new { orderId = id }), 200);
        using var response = await f.Client.DeleteAsync("/session", Ct);
        Assert.Equal(204, (int)response.StatusCode);
        await Denied(() => f.Redeem(Call("get_orders", new { id })));
    }

    [Fact]
    public async Task NativeBearerOpensWithoutLinkAndUsesCurrentToken()
    {
        await using var f = await Start(native: true);
        await Post(f, "/link", LinkBody, 404);
        await Post(f, "/mcp", Init, 200);
        var id = Guid.NewGuid();
        var refreshed = f.NativeToken();
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", refreshed);
        await Post(f, "/mcp", Call("generic__get_orders", new { id }), 200);
        Assert.Equal(refreshed, await f.Redeem(Call("get_orders", new { id }), "gateway"));
        Assert.Equal(0, f.Refreshes);
        Assert.True(f.LastReadOnly);
    }

    [Fact]
    public async Task NativeBusinessTicketUsesDedicatedIssuerAndOneApprovedRead()
    {
        await using var f = await Start(native: true);
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("order__check_order", new { orderId = id }), 200);
        Assert.NotNull(f.Ticket);
        var jwks = new JsonWebKeySet(await f.Client.GetStringAsync("/internal/workload/jwks", Ct));
        Assert.False(jwks.Keys.Single().HasPrivateKey);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(f.Ticket, new TokenValidationParameters {
            ValidIssuer = "https://workload.invalid", ValidAudience = "order-mcp", ValidateIssuerSigningKey = true,
            IssuerSigningKeys = jwks.GetSigningKeys(), ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
        });
        Assert.True(result.IsValid);
        var token = Assert.IsType<JsonWebToken>(result.SecurityToken);
        Assert.Equal(f.Subject, token.Subject);
        Assert.Equal("order.check", token.GetClaim("scope").Value);
        Assert.Equal("mcp-delegation", token.GetClaim("azp").Value);
        Assert.Equal(Vault.Hash(token.Id), f.Reference);
        Assert.True(token.ValidTo - token.IssuedAt <= TimeSpan.FromSeconds(45));
        Assert.Equal(f.Client.DefaultRequestHeaders.Authorization!.Parameter, await f.Redeem(Call("get_orders", new { id })));
        await Denied(() => f.Redeem(Call("get_orders", new { id })));
    }

    [Fact]
    public async Task NativeSessionRevokedDuringForwardCannotReleaseResponse()
    {
        await using var f = await Start(native: true);
        f.OnForward = _ => { f.SessionActive = false; return Task.CompletedTask; };
        await Post(f, "/mcp", Init, 401);
        Assert.Equal(1, f.Forwarded);
        Assert.Equal(0, f.Reservations);
    }

    [Fact]
    public async Task NativeSessionIsRecheckedBeforeRedeem()
    {
        await using var f = await Start(native: true);
        var id = Guid.NewGuid();
        await Post(f, "/mcp", Call("order__check_order", new { orderId = id }), 200);
        f.SessionActive = false;
        var error = await Assert.ThrowsAsync<Rejected>(() => f.Redeem(Call("get_orders", new { id })));
        Assert.Equal(401, error.Status);
        await Post(f, "/mcp", Init, 401);
        Assert.Equal(1, f.Forwarded);
    }

    [Fact]
    public async Task NativePortalSupportsLoginAndSingleSessionConsentWithoutOidc()
    {
        await using var f = await Start(native: true);
        using var ready = await f.Client.GetAsync("/healthz", Ct);
        Assert.Equal(204, (int)ready.StatusCode);
        async Task<HttpResponse> Invoke(string path, string? cookie = null, object? body = null, string? csrf = null)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Scheme = "https";
            ctx.Request.Host = new HostString("gateway.invalid");
            ctx.Request.Path = "/console/" + path;
            ctx.Request.Method = body == null ? "GET" : "POST";
            if (cookie != null) ctx.Request.Headers.Cookie = cookie;
            if (body != null)
            {
                ctx.Request.ContentType = "application/json";
                ctx.Request.Headers.Origin = "https://gateway.invalid";
                ctx.Request.Headers["X-Mcp-Csrf"] = csrf;
                ctx.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body));
            }
            ctx.Response.Body = new MemoryStream();
            await f.Portal.Handle(ctx, Ct);
            ctx.Response.Body.Position = 0;
            return ctx.Response;
        }
        static string Cookie(HttpResponse res, string name) =>
            res.Headers.SetCookie.Single(h => h!.StartsWith(name + "=", StringComparison.Ordinal))!.Split(';')[0];
        var page = await Invoke("");
        var nonce = Cookie(page, "__Host-mcp-login");
        var challenge = nonce.Split('=')[1];
        Assert.Contains(challenge, Encoding.UTF8.GetString(((MemoryStream)page.Body).ToArray()));
        await Assert.ThrowsAsync<Rejected>(() => Invoke("login", nonce, LinkBody, new string('x',43)));
        var login = await Invoke("login", nonce, LinkBody, challenge);
        Assert.Equal(204, login.StatusCode);
        var cookie = Cookie(login, "__Host-mcp-console");
        var me = await Invoke("ui/me", cookie);
        var csrf = (await JsonSerializer.DeserializeAsync<JsonElement>(me.Body, cancellationToken:Ct)).Need("csrf");
        var begin = await Invoke("ui/authorization/start", cookie, new {}, csrf);
        var state = (await JsonSerializer.DeserializeAsync<JsonElement>(begin.Body, cancellationToken:Ct)).Need("state");
        var body = new { state, LinkBody.email, LinkBody.password };
        var done = await Invoke("ui/authorization/complete", cookie, body, csrf);
        Assert.Equal(201, done.StatusCode);
        Assert.True(f.NativeConsent);
        await Assert.ThrowsAsync<Rejected>(() => Invoke("ui/authorization/complete", cookie, body, csrf));
    }

    [Fact]
    public async Task NativeDoesNotFallBackOrTrustClientMetadata()
    {
        await using var f = await Start(native: true);
        foreach (var token in new[] { "alice", f.NativeToken(issuer:"https://auth.invalid"), f.NativeToken(issuer:"https://other.invalid"),
            f.NativeToken(audience:"order-mcp"), f.NativeToken(role:"service_role"),
            f.NativeToken(session:"invalid"), f.NativeToken(anonymous:true), f.NativeToken(client:"third-party") })
        {
            f.Client.DefaultRequestHeaders.Authorization = new("Bearer", token);
            await Post(f, "/mcp", Init, 401);
        }
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", f.NativeToken());
        f.Scope = "generic.read";
        await Post(f, "/mcp", Init, 403);
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", f.NativeToken());
        await Post(f, "/mcp", Call("order__check_order", new { orderId = Guid.NewGuid() }), 403);
        f.Active = false;
        await Post(f, "/mcp", Init, 401);
        Assert.Equal(0, f.Forwarded);
    }
}
