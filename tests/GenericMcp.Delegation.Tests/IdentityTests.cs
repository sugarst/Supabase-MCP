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

    private static Identity Setup(bool renew, Func<object> claims)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ISSUER"] = Issuer, ["RESOURCE"] = Resource, ["AUTH_URL"] = "https://auth.invalid",
            ["EXCHANGE_CLIENT"] = "exchange", ["EXCHANGE_SECRET"] = Guid.NewGuid().ToString(),
            ["WEB_CLIENT"] = "desktop", ["RENEW_SESSIONS"] = renew.ToString(),
            ["RULES"] = """[{"service":"review","audience":"review-mcp","scope":"review.read","tool":"review__visible","from":"item","target":"get_orders"}]"""
        }).Build();
        return new Identity(new Settings(config), new Stub(claims), TimeProvider.System);
    }

    private static object Claims(string sid = "session", bool active = true, string client = "desktop",
        string scope = "generic.read", long? exp = null, string[]? aud = null) => new
    {
        active, iss = Issuer, azp = client, sub = "user", sid, scope,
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
            Claims(aud: [Resource, "exchange", "review-mcp"])
        })
        {
            var service = Setup(true, () => payload);
            var failure = await Assert.ThrowsAsync<Rejected>(() => service.Inspect("token", ct));
            Assert.Equal(403, failure.Status);
        }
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
