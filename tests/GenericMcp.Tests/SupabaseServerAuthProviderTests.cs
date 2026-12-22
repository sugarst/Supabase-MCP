using System.Net;
using System.Security.Cryptography;
using System.Text;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Tests;

public sealed class SupabaseServerAuthProviderTests
{
    private const string Project = "https://supabase.example.com";
    private const string ApiKey = "sb_publishable_test";
    private const string UserId = "fbb291b8-179f-43a4-b9b7-55aaf7c8f090";
    private const string OtherUserId = "edc3b488-2b8a-4784-be3c-b65870948980";

    [Fact]
    public async Task ValidatesWithAuthAndKeepsConfirmedUserClaimsAndOriginalToken()
    {
        var accessToken = CreateToken();
        using var handler = new AuthResponse(HttpStatusCode.OK, $$"""{"id":"{{UserId}}"}""");
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client);

        var principal = await provider.ValidateAsync(accessToken, TestContext.Current.CancellationToken);

        Assert.Equal(UserId, principal.UserId);
        Assert.Equal("tenant-a", principal.TenantId);
        Assert.Equal(accessToken, principal.RawToken);
        Assert.True(principal.HasScope("orders:read"));
        Assert.Equal("authenticated", principal.Claims.FindFirst("role")?.Value);
        Assert.Equal(accessToken, handler.Bearer);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RejectsOtherwisePlausibleTokenWhenAuthDeniesIt(HttpStatusCode status)
    {
        using var handler = new AuthResponse(status, $$"""{"id":"{{UserId}}"}""");
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            provider.ValidateAsync(CreateToken(), TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("https://another.example.com", "authenticated", "authenticated", false, UserId)]
    [InlineData(Project, "another-api", "authenticated", false, UserId)]
    [InlineData(Project, "authenticated", "service_role", false, UserId)]
    [InlineData(Project, "authenticated", "anon", false, UserId)]
    [InlineData(Project, "authenticated", "authenticated", true, UserId)]
    [InlineData(Project, "authenticated", "authenticated", false, null)]
    public async Task RejectsInvalidUserClaimsBeforeCallingAuth(
        string issuer, string audience, string role, bool expired, string? subject)
    {
        using var handler = new AuthResponse(HttpStatusCode.OK, $$"""{"id":"{{UserId}}"}""");
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            provider.ValidateAsync(CreateToken(issuer, audience, role, expired, subject), TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task RejectsTokenBoundToAnotherUser()
    {
        using var handler = new AuthResponse(HttpStatusCode.OK, $$"""{"id":"{{OtherUserId}}"}""");
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CreateProvider(client).ValidateAsync(CreateToken(), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.TooManyRequests, "")]
    [InlineData(HttpStatusCode.Redirect, "")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, "not-json")]
    public async Task TreatsUnusableAuthResponsesAsAnUnavailableDependency(HttpStatusCode status, string body)
    {
        using var handler = new AuthResponse(status, body);
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            CreateProvider(client).ValidateAsync(CreateToken(), TestContext.Current.CancellationToken));
    }

    private static SupabaseServerAuthProvider CreateProvider(HttpClient client) => new(client,
        Options.Create(new AuthOptions
        {
            Supabase = new SupabaseAuthOptions { TokenValidation = SupabaseTokenValidation.AuthServer, Issuer = Project }
        }),
        Options.Create(new SupabaseOptions { Url = Project, AnonKey = ApiKey }));

    private static string CreateToken(
        string issuer = Project, string audience = "authenticated", string role = "authenticated",
        bool expired = false, string? subject = UserId)
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["role"] = role,
            ["tenant_id"] = "tenant-a",
            ["scope"] = "orders:read"
        };
        if (subject is not null)
        {
            claims.Add("sub", subject);
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = now.AddMinutes(-5),
            Expires = expired ? now.AddMinutes(-1) : now.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)), SecurityAlgorithms.HmacSha256)
        });
    }

    private sealed class AuthResponse(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Bearer { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Project + "/auth/v1/user", request.RequestUri?.AbsoluteUri);
            Assert.Equal(ApiKey, Assert.Single(request.Headers.GetValues("apikey")));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Bearer = request.Headers.Authorization?.Parameter;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
