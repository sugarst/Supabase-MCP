using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Delegation.Tests;

public sealed class OAuthDiscoveryTests
{
    private const string Resource = "https://mcp.example.org:30443/mcp";
    private const string Issuer = "https://id.example.org/realms/mcp";
    private const string Audience = "https://gateway.internal/mcp";
    private const string Signer = "https://delegation.internal";

    private static Settings Create(string? field = null, string? value = null)
    {
        var digest = Vault.Hash(File.ReadAllText(HttpFixture.ReleaseFile));
        var values = new Dictionary<string, string?> {
            ["RESOURCE"] = Resource, ["AUTH_MODE"] = "Keycloak", ["ISSUER"] = Issuer, ["WEB_CLIENT"] = "desktop", ["EXCHANGE_CLIENT"] = "exchange",
            ["EVENTS_CLIENT"] = "events", ["IDENTITY_GUARD"] = "true", ["RENEW_SESSIONS"] = "true",
            ["CATALOG_MODE"] = "enforce", ["CATALOG_FILE"] = HttpFixture.ReleaseFile,
            ["CATALOG_SHA256"] = digest, ["CATALOG_APPROVED_SHA256"] = digest, ["GENERIC"] = "https://generic/mcp",
            ["CAPABILITIES"] = "https://generic/internal/capabilities", ["OAUTH_DISCOVERY_ENABLED"] = "true",
            ["OAUTH_ADDITIONAL_CLIENTS"] = "mcp-native", ["GATEWAY_TOKEN_ISSUER"] = Signer,
            ["GATEWAY_TOKEN_AUDIENCE"] = Audience, ["GATEWAY_SIGNING_KID"] = "signer-1", ["GATEWAY_SIGNING_PEM"] = "test"
        };
        if (field != null) values[field] = value;
        return new Settings(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    [Fact]
    public void LivePolicyValidatesTheProjectedPairWithoutStartupDigestVariables()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "delegation.json");
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CATALOG_FILE"] = file, ["CATALOG_MODE"] = "enforce", ["CATALOG_ENVIRONMENT"] = "fixture",
                ["GENERIC"] = "https://generic:8445/mcp", ["CAPABILITIES"] = "https://generic:8445/internal/capabilities",
                ["AUTH_MODE"] = "Supabase", ["AUTH_URL"] = "https://auth.invalid", ["RESOURCE"] = Resource,
                ["PUBLISHABLE_KEY"] = "sb_publishable_fixture", ["SEAL_KEY"] = "fixture",
                ["IDENTITY_GUARD"] = "true", ["RENEW_SESSIONS"] = "true", ["GATEWAY"] = Audience,
                ["GATEWAY_TOKEN_ISSUER"] = Signer, ["GATEWAY_TOKEN_AUDIENCE"] = Audience,
                ["GATEWAY_SIGNING_KID"] = "fixture", ["GATEWAY_SIGNING_PEM"] = "fixture"
            }).Build();
            var files = LivePolicy.Create(cfg);
            var direct = new[] { "list_tables", "list_views", "describe_table" }.Select(name =>
                new DirectRead("generic__" + name, "metadata", "public", ["generic.read"])).ToArray();
            var policy = new ReleasePolicy("fixture", "generic.read", direct, [], 1, new());
            File.WriteAllText(file, JsonSerializer.Serialize(policy, ReleasePolicy.Json));
            var projection = Path.Combine(dir.FullName, "generic.json");
            File.WriteAllText(projection, """{"releaseId":"fixture","tables":{},"views":{}}""");
            // Prepare the native workload issuer before there are any registered backends.
            Assert.Throws<InvalidOperationException>(() => files.Prepare());
            cfg["WORKLOAD_TOKEN_ISSUER"] = "https://workload.invalid";
            cfg["WORKLOAD_SIGNING_KID"] = "workload";
            cfg["WORKLOAD_SIGNING_PEM"] = "dedicated-workload-key";
            var first = files.Prepare();
            var settings = new Settings(cfg, first);
            Assert.Equal(Vault.Hash(File.ReadAllText(file)), settings.ActiveDigest);
            Assert.Equal(Vault.Hash(File.ReadAllText(projection)), settings.Projection);
            File.WriteAllText(file, JsonSerializer.Serialize(policy with { Revision = 2 }, ReleasePolicy.Json));
            var next = files.Prepare();
            Assert.NotEqual(first.Policy, next.Policy);
            Assert.Equal(first.Projection, next.Projection);
            var rule = new Rule("iris", "iris-mcp", "iris__check", "iris.check", "id", "get_stock");
            var proof = new string('a',64);
            var hashed = Vault.Hash(proof);
            settings.Pin(next with { Verifiers = new Dictionary<string,string> { ["iris"] = hashed } });
            settings.VerifyWorkload(rule,proof);
            Assert.Throws<Rejected>(() => settings.VerifyWorkload(rule,hashed));
            settings.Pin(first);
            Assert.Throws<Rejected>(() => settings.VerifyWorkload(rule,proof));
            File.WriteAllText(projection, """{"releaseId":"fixture","tables":{"orders":{}},"views":{}}""");
            Assert.Throws<InvalidDataException>(() => files.Prepare());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("RESOURCE","https://mcp.example.org/mcp/")]
    [InlineData("RESOURCE","https://mcp.example.org/mcp?tenant=a")]
    [InlineData("OAUTH_ADDITIONAL_CLIENTS","native,desktop")]
    [InlineData("OAUTH_ADDITIONAL_CLIENTS","events")]
    [InlineData("OAUTH_ADDITIONAL_CLIENTS","exchange")]
    [InlineData("OAUTH_ADDITIONAL_CLIENTS","order-mcp")]
    [InlineData("OAUTH_ADDITIONAL_CLIENTS","native,native")]
    [InlineData("OAUTH_ADDITIONAL_CLIENTS","*")]
    [InlineData("GATEWAY_TOKEN_AUDIENCE",Resource)]
    [InlineData("GATEWAY_TOKEN_ISSUER",Issuer)]
    [InlineData("GATEWAY_SIGNING_KID","")]
    [InlineData("GATEWAY_SIGNING_PEM",null)]
    [InlineData("RENEW_SESSIONS","false")]
    [InlineData("IDENTITY_GUARD","false")]
    public void RejectUnsafeDiscovery(string field, string? value) =>
        Assert.Throws<InvalidOperationException>(() => OAuthDiscovery.Validate(Create(field,value)));

    [Fact]
    public async Task MetadataUsesConfiguredAuthorityAndOnlyApprovedScopes()
    {
        var cfg = Create();
        OAuthDiscovery.Validate(cfg);
        var ctx = new DefaultHttpContext();
        ctx.Request.Host = new HostString("untrusted.invalid");
        ctx.Response.Body = new MemoryStream();
        await OAuthDiscovery.Metadata(ctx.Response, cfg, TestContext.Current.CancellationToken);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body, cancellationToken:TestContext.Current.CancellationToken);
        var data = doc.RootElement;
        Assert.Equal(Resource, data.Text("resource"));
        Assert.Equal(Issuer, data.Field("authorization_servers")[0].GetString());
        Assert.Equal(["generic.read", "order.check"], data.Field("scopes_supported").Deserialize<string[]>()!);
        Assert.Equal("header", data.Field("bearer_methods_supported")[0].GetString());
        Assert.Equal(4, data.EnumerateObject().Count());
    }

    [Theory]
    [InlineData(401,null,false,null)]
    [InlineData(401,null,true,"invalid_token")]
    [InlineData(403,"generic.read order.check",true,"insufficient_scope")]
    [InlineData(403,null,true,null)]
    [InlineData(503,null,false,null)]
    public void ChallengeOnlyWhenActionable(int status, string? required, bool supplied, string? error)
    {
        var response = new DefaultHttpContext().Response;
        response.StatusCode = status;
        OAuthDiscovery.Challenge(response, Create(), required, supplied);
        var challenge = response.Headers.WWWAuthenticate.ToString();
        if (status != 401 && error == null) Assert.Empty(challenge);
        else
        {
            Assert.StartsWith("Bearer resource_metadata=\"https://mcp.example.org:30443/.well-known/oauth-protected-resource/mcp\"", challenge);
            Assert.Contains($"scope=\"{required ?? "generic.read"}\"", challenge);
            if (error != null) Assert.Contains(error, challenge);
            else Assert.DoesNotContain("error=", challenge);
        }
    }

    private static Login Actor(long exp) => new("principal","private-session","actor",exp,"generic.read",true,false);

    [Fact]
    public void DenialsDoNotSuggestAPathToMorePrivileges()
    {
        var policy = Create().Candidate!;
        var user = Actor(42);
        var allowed = new Decision(["generic__get_orders"], ["public.orders"]);
        const string tool = "order__check_order";
        var error = Assert.Throws<Rejected>(() => OAuthDiscovery.CheckScope(policy,user,tool,null,allowed));
        Assert.Equal("generic.read order.check", error.RequiredScope);
        OAuthDiscovery.CheckScope(policy,user with { Pilot = false },tool,null,allowed);
        OAuthDiscovery.CheckScope(policy,user with { Source = AuthenticationSource.Delegated },tool,null,allowed);
        OAuthDiscovery.CheckScope(policy,user with { Pat = Guid.NewGuid() },tool,null,allowed);
        OAuthDiscovery.CheckScope(policy,user,tool,new CatalogStatus(1,["service:order"]),allowed);
        OAuthDiscovery.CheckScope(policy,user,tool,null,new Decision([],[]));
        OAuthDiscovery.CheckScope(policy,user,"unknown__tool",null,allowed);
    }

    [Fact]
    public void DiscoveryRollbackKeepsSigningEnabledAndPartialKeySettingsFailClosed()
    {
        var disabled = Create("OAUTH_DISCOVERY_ENABLED", "false");
        Assert.False(disabled.Discovery);
        OAuthDiscovery.Validate(disabled);
        var partial = new Settings(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string,string?> { ["GATEWAY_SIGNING_KID"] = "one" }).Build());
        Assert.Throws<InvalidOperationException>(() => OAuthDiscovery.Validate(partial));
    }

    [Fact]
    public void SigningCannotStartWithAShortOrPublicOnlyKey()
    {
        using var weak = RSA.Create(2048);
        Assert.Throws<InvalidOperationException>(() =>
            new GatewayTokens(Create("GATEWAY_SIGNING_PEM",weak.ExportPkcs8PrivateKeyPem())));
        using var publicOnly = RSA.Create(3072);
        Assert.ThrowsAny<CryptographicException>(() =>
            new GatewayTokens(Create("GATEWAY_SIGNING_PEM",publicOnly.ExportSubjectPublicKeyInfoPem())));
    }

    [Fact]
    public async Task RouterOnlyReceivesAShortSignedSubsetForItsAudience()
    {
        using var rsa = RSA.Create(3072);
        var cfg = Create("GATEWAY_SIGNING_PEM", rsa.ExportPkcs8PrivateKeyPem());
        using var signer = new GatewayTokens(cfg);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var actor = Actor(now + 90) with { Scope = "generic.read order.check generic.write offline_access openid" };
        var token = signer.Issue(actor, new Decision(["order__check_order"], []), now);
        var publicKey = new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "signer-1" };
        var parameters = new TokenValidationParameters {
            ValidIssuer = Signer, ValidAudience = Audience, ValidAlgorithms = ["RS256"],
            IssuerSigningKey = publicKey, ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.Zero
        };
        var handler = new JsonWebTokenHandler();
        Assert.True((await handler.ValidateTokenAsync(token, parameters)).IsValid);
        var jwt = handler.ReadJsonWebToken(token);
        Assert.Equal("signer-1",jwt.Kid);
        Assert.Equal("actor",jwt.Subject);
        Assert.Equal(Audience, Assert.Single(jwt.Audiences));
        Assert.Equal("generic.read order.check",jwt.GetPayloadValue<string>("scope"));
        Assert.Equal("enabled",jwt.GetPayloadValue<string>("pilot"));
        Assert.Equal(["order__check_order"], jwt.GetPayloadValue<string[]>("business_tools"));
        Assert.Empty(ReducedBusiness(actor with { Pilot = false }));
        string[] ReducedBusiness(Login login) => handler.ReadJsonWebToken(
            signer.Issue(login, new Decision(["order__check_order"], []), now)).GetPayloadValue<string[]>("business_tools");
        Assert.Equal(now + 45,jwt.GetPayloadValue<long>("exp"));
        Assert.DoesNotContain(jwt.Claims, c => c.Type is "sid" or "writer" or "email" or "pat");
        var direct = new Decision(["generic__count_orders", "generic__unknown"], ["public.orders"]);
        var signed = handler.ReadJsonWebToken(signer.Issue(actor, direct, now));
        Assert.Equal(["count_orders"], signed.GetPayloadValue<string[]>("generic_tools"));
        Assert.Empty(jwt.GetPayloadValue<string[]>("generic_tools"));
        var initial = cfg.Candidate!;
        var active = initial with { Direct = initial.Direct.Where(d => d.Tool != "generic__count_orders").ToArray() };
        await Task.Run(async () =>
        {
            cfg.Pin(new("policy-2", "projection-2", 2, active));
            await Task.Yield();
            Assert.Same(active, cfg.Candidate);
            Assert.Equal("policy-2", cfg.ActiveDigest);
            Assert.Equal("projection-2", cfg.Projection);
            var after = handler.ReadJsonWebToken(signer.Issue(actor, direct, now));
            Assert.Empty(after.GetPayloadValue<string[]>("generic_tools"));
        }, TestContext.Current.CancellationToken);
        Assert.Same(initial, cfg.Candidate);
        parameters.ValidAudience = Resource;
        Assert.False((await handler.ValidateTokenAsync(token,parameters)).IsValid);
        parameters.ValidAudience = Audience;
        parameters.ValidIssuer = Issuer;
        Assert.False((await handler.ValidateTokenAsync(token,parameters)).IsValid);
        var reduced = handler.ReadJsonWebToken(signer.Issue(actor with { Exp = now + 5 },new Decision([],[]),now));
        Assert.Equal("generic.read", reduced.GetPayloadValue<string>("scope"));
        Assert.Equal(now + 5,reduced.GetPayloadValue<long>("exp"));
        Assert.Throws<Rejected>(() => signer.Issue(actor,null,actor.Exp));
    }
}
