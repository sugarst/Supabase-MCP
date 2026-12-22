using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Core.Auth;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Tests;

public sealed class JwksTokenValidatorTests
{
    private const string Issuer = "https://issuer.example.com";
    private const string Audience = "authenticated";

    [Fact]
    public async Task RawJwksValidatesSignatureIssuerAudienceAndLifetime()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "first" };
        using var documents = new JwksResponse(key);
        using var http = new HttpClient(documents);
        var validator = new JwksTokenValidator(Issuer + "/jwks", Issuer, Audience, http, TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;

        Assert.True((await validator.ValidateAsync(CreateToken(key), ct)).IsValid);
        Assert.False((await validator.ValidateAsync(CreateToken(key, issuer: "https://other.example.com"), ct)).IsValid);
        Assert.False((await validator.ValidateAsync(CreateToken(key, audience: "another-api"), ct)).IsValid);
        Assert.False((await validator.ValidateAsync(CreateToken(key, expired: true), ct)).IsValid);
        using var unrelated = RSA.Create(2048);
        Assert.False((await validator.ValidateAsync(CreateToken(new RsaSecurityKey(unrelated) { KeyId = key.KeyId }), ct)).IsValid);
        Assert.Equal(1, documents.Requests);
    }

    [Fact]
    public async Task UnknownKeyRefreshesOnceAndLaterRequestsReuseNewKeys()
    {
        using var first = RSA.Create(2048);
        using var second = RSA.Create(2048);
        var firstKey = new RsaSecurityKey(first) { KeyId = "first" };
        var secondKey = new RsaSecurityKey(second) { KeyId = "second" };
        using var documents = new JwksResponse(firstKey);
        using var http = new HttpClient(documents);
        var clock = new TestClock();
        var validator = new JwksTokenValidator(Issuer + "/jwks", Issuer, Audience, http, clock);
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await validator.ValidateAsync(CreateToken(firstKey), ct)).IsValid);

        documents.Key = secondKey;
        Assert.False((await validator.ValidateAsync(CreateToken(secondKey), ct)).IsValid);
        Assert.Equal(1, documents.Requests);

        clock.Now = clock.Now.AddSeconds(31);
        Assert.True((await validator.ValidateAsync(CreateToken(secondKey), ct)).IsValid);
        Assert.False((await validator.ValidateAsync(CreateToken(firstKey), ct)).IsValid);
        Assert.Equal(2, documents.Requests);
    }

    private static string CreateToken(SecurityKey key, string issuer = Issuer, string audience = Audience, bool expired = false)
    {
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = now.AddMinutes(-10),
            Expires = expired ? now.AddMinutes(-2) : now.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        });
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class JwksResponse(RsaSecurityKey key) : HttpMessageHandler
    {
        public RsaSecurityKey Key { get; set; } = key;
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(Issuer + "/jwks", request.RequestUri!.AbsoluteUri);
            Requests++;
            var parameters = Key.Rsa.ExportParameters(false);
            var content = JsonSerializer.Serialize(new
            {
                keys = new[] { new
                {
                    kty = "RSA",
                    use = "sig",
                    kid = Key.KeyId,
                    n = Base64UrlEncoder.Encode(parameters.Modulus),
                    e = Base64UrlEncoder.Encode(parameters.Exponent)
                } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }
}
