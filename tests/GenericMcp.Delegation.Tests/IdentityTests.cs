using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.Extensions.Configuration;

namespace GenericMcp.Delegation.Tests;

public sealed class IdentityTests
{
    private const string Issuer = "https://issuer.invalid/realms/test";
    private const string Resource = "https://gateway.invalid/mcp";

    private sealed class Stub(Func<object> payload) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(Issuer + "/protocol/openid-connect/token/introspect", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload()) });
        }
    }

    private static Identity Setup(bool renew, Func<object> claims, bool discovery = false)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AUTH_MODE"] = "Keycloak", ["ISSUER"] = Issuer, ["RESOURCE"] = Resource, ["AUTH_URL"] = "https://auth.invalid",
            ["EXCHANGE_CLIENT"] = "exchange", ["EXCHANGE_SECRET"] = Guid.NewGuid().ToString(),
            ["WEB_CLIENT"] = "desktop", ["RENEW_SESSIONS"] = renew.ToString(),
            ["GATEWAY_TOKEN_AUDIENCE"] = "https://router.invalid/mcp"
        }).Build();
        {
            config["CATALOG_MODE"] = "enforce";
            config["CATALOG_FILE"] = HttpFixture.ReleaseFile;
            config["CATALOG_SHA256"] = Vault.Hash(File.ReadAllText(HttpFixture.ReleaseFile));
            config["CATALOG_APPROVED_SHA256"] = config["CATALOG_SHA256"];
            config["GENERIC"] = "https://generic.invalid/mcp";
            config["CAPABILITIES"] = "https://generic.invalid/internal/capabilities";
            config["OAUTH_DISCOVERY_ENABLED"] = discovery.ToString();
            config["OAUTH_ADDITIONAL_CLIENTS"] = "native";
            config["GATEWAY_TOKEN_AUDIENCE"] = "https://router.invalid/mcp";
        }
        return new Identity(new Settings(config), new Stub(claims), TimeProvider.System, new FixtureGuard());
    }

    private static object Claims(string sid = "session", bool active = true, string client = "desktop",
        string scope = "generic.read", long? exp = null, string[]? aud = null) => new
    {
        active, mcp_auth_time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), iss = Issuer, azp = client, sub = "user", sid, scope,
        exp = exp ?? DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds(), aud = aud ?? [Resource, "exchange"]
    };

    [Fact]
    public async Task IntrospectionRejectsInactiveExpiredWrongClientWrongScopeAndNestedAudience()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var payload in new[]
        {
            Claims(active: false), Claims(exp: 1), Claims(client: "other"), Claims(sid: ""),
            Claims(scope: "generic.read.more"), Claims(aud: [Resource]),
            Claims(aud: [Resource, "exchange", "order-mcp"])
        })
        {
            var service = Setup(true, () => payload);
            var failure = await Assert.ThrowsAsync<Rejected>(() => service.Inspect("token", ct));
            Assert.Equal(403, failure.Status);
        }
    }

    [Fact]
    public async Task DiscoveryDistinguishesInvalidAuthenticationFromMissingScope()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var claims in new[] { Claims(active:false), Claims(exp:1), Claims(client:"unregistered"),
            Claims(aud:["exchange"]), Claims(aud:[Resource,"exchange","https://router.invalid/mcp"]) })
        {
            var auth = Setup(true, () => claims, true);
            Assert.Equal(401, (await Assert.ThrowsAsync<Rejected>(() => auth.Inspect("token",ct))).Status);
        }
        var missing = Setup(true, () => Claims(scope:"openid"), true);
        var rejected = await Assert.ThrowsAsync<Rejected>(() => missing.Inspect("token",ct));
        Assert.Equal(403,rejected.Status);
        Assert.Equal("generic.read",rejected.RequiredScope);
    }

    [Fact]
    public async Task NativeLoginIsNotAManagementCredentialAndCannotReuseDesktopBindingSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = "native";
        var auth = Setup(true, () => Claims(client:client), true);
        var native = await auth.Inspect("token",ct);
        Assert.Equal(403, (await Assert.ThrowsAsync<Rejected>(() => auth.Inspect("token",ct,management:true))).Status);
        client = "desktop";
        var desktop = await auth.Inspect("token",ct,management:true);
        Assert.Equal(native.Principal,desktop.Principal);
        Assert.NotEqual(native.LoginKey,desktop.LoginKey);
    }

    [Fact]
    public async Task RenewalRequiresSameSidAndExplicitOptIn()
    {
        var ct = TestContext.Current.CancellationToken;
        var initial = Setup(false, () => Claims());
        Assert.NotEqual((await initial.Inspect("v1", ct)).LoginKey, (await initial.Inspect("v2", ct)).LoginKey);
        var session = "initial";
        var renewing = Setup(true, () => Claims(session));
        var first = await renewing.Inspect("v1", ct);
        Assert.Equal(first.LoginKey, (await renewing.Inspect("v2", ct)).LoginKey);
        session = "replacement";
        var other = await renewing.Inspect("v2", ct);
        Assert.NotEqual(first.LoginKey, other.LoginKey);
        Assert.Equal(first.Principal, other.Principal);
    }
}
