using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.Extensions.Configuration;

namespace GenericMcp.Delegation.Tests;

public sealed class IdentityGuardTests
{
    private const string Issuer = "https://example.invalid/realms/mcp";
    private const string Resource = "https://example.invalid/mcp";
    private const string Auth = "https://auth.invalid";
    private const long Now = 2_000_000_000;
    private static string Access(int session) => "header." + Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
        JsonSerializer.SerializeToUtf8Bytes(new { session_id = $"11111111-1111-1111-1111-{session:D12}" })) + ".test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private sealed class Clock : TimeProvider
    {
        internal long Seconds = Now;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Seconds);
    }

    private sealed class Store : State
    {
        internal JsonElement Saved;
        internal JsonElement Observed;
        internal bool Blocked;
        internal override Task<T?> Execute<T>(string op, object payload, CancellationToken ct) where T : default
        {
            var p = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
            object? result;
            switch (op)
            {
                case "observe":
                    Observed = p;
                    result = Blocked ? null : 1L;
                    break;
                case "authorize":
                    Saved = p;
                    result = true;
                    break;
                case "authorization":
                    result = Saved.ValueKind == JsonValueKind.Undefined ? null : Saved;
                    break;
                case "revoke_authorization":
                    Saved = default;
                    result = true;
                    break;
                default: throw new InvalidOperationException(op);
            }
            return Task.FromResult(result == null ? default : JsonSerializer.SerializeToElement(result)
                .Deserialize<T>(JsonSerializerOptions.Web));
        }
    }

    private sealed class Fixture : HttpMessageHandler, IHttpClientFactory
    {
        internal readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["AUTH_MODE"] = "Keycloak", ["ISSUER"] = Issuer, ["RESOURCE"] = Resource, ["AUTH_URL"] = Auth,
                ["GATEWAY_TOKEN_AUDIENCE"] = "https://internal.invalid", ["GATEWAY"] = Resource, ["GENERIC"] = "https://generic.invalid/mcp",
                ["GATEWAY_TOKEN_ISSUER"] = "https://signer.invalid", ["GATEWAY_SIGNING_KID"] = "test",
                ["GATEWAY_SIGNING_PEM"] = "test", ["ORDER_WORKLOAD_KEY"] = new string('e',64),
                ["CATALOG_FILE"] = HttpFixture.ReleaseFile, ["CATALOG_MODE"] = "enforce",
                ["CATALOG_SHA256"] = Vault.Hash(File.ReadAllText(HttpFixture.ReleaseFile)),
                ["CATALOG_APPROVED_SHA256"] = Vault.Hash(File.ReadAllText(HttpFixture.ReleaseFile)),
                ["CATALOG_ENVIRONMENT"] = "test", ["CATALOG_GENERIC_SHA256"] = new string('a',64),
                ["CAPABILITIES"] = "https://generic.invalid/internal/capabilities",
                ["EXCHANGE_CLIENT"] = "exchange", ["EXCHANGE_SECRET"] = "exchange-test",
                ["PUBLISHABLE_KEY"] = "sb_publishable_test", ["SEAL_KEY"] = new string('a', 64),
                ["WEB_CLIENT"] = "desktop", ["RENEW_SESSIONS"] = "true", ["DELEGATED_CLIENT"] = "agent",
                ["IDENTITY_GUARD"] = "true", ["EVENTS_CLIENT"] = "reader", ["EVENTS_SECRET"] = "reader-test"
            }).Build();
        internal readonly Settings Settings;
        internal readonly Store State = new();
        internal readonly Clock Clock = new();
        internal readonly IdentityGuard Guard;
        internal readonly Identity Identity;
        internal readonly Vault Vault = new(new string('a', 64));
        internal readonly PersonalAuthorizations Consents;
        internal int Requests;
        internal int ReaderTokens;
        internal int ConfigUnauthorized;
        internal object? AuthTime = Now - 10;
        internal string Client = "desktop";
        internal string Tenant = "north";
        internal string Path = "users/person";
        internal bool Events = true;
        internal bool Details;
        internal bool Offline = true;
        internal bool Unavailable;

        internal Fixture()
        {
            Settings = new(Config);
            Guard = new(Settings, State, this, Clock);
            Identity = new(Settings, this, Clock, Guard);
            Consents = new(Settings, Identity, State, Vault);
        }

        internal Session Session()
        {
            var id = Guid.NewGuid();
            var actor = Vault.Key(Vault.Key(Auth, "employee"), JsonSerializer.Serialize("north"));
            return new(id, actor, Vault.Seal("data/" + id, new Credentials(Access(1), "desktop-refresh", Now + 90)),
                0, Now + 90, false);
        }

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var uri = request.RequestUri!;
            const string admin = "https://example.invalid/admin/realms/mcp";
            object result;
            var target = uri.GetLeftPart(UriPartial.Path);
            if (Config["KEYCLOAK_BACKCHANNEL"] != null && !target.StartsWith(Auth + "/", StringComparison.Ordinal))
            {
                Assert.Equal("iam.keycloak.svc.cluster.local:9443", uri.Authority);
                target = "https://example.invalid" + uri.AbsolutePath;
            }
            switch (target)
            {
                case Issuer + "/protocol/openid-connect/token/introspect":
                    result = new {
                        active = true, iss = Issuer, azp = Client, sub = "person", sid = "sid",
                        scope = "generic.read generic.write" + (Offline ? " offline_access" : ""),
                        pilot = "enabled", writer = "enabled", exp = Now + 600,
                        aud = new[] {Resource, "exchange"}, iat = Now, mcp_auth_time = AuthTime
                    };
                    break;
                case Issuer + "/protocol/openid-connect/token":
                    var form = await request.Content!.ReadAsStringAsync(ct);
                    Assert.Contains("client_id=reader", form);
                    Assert.Contains("grant_type=client_credentials", form);
                    ReaderTokens++;
                    result = new { access_token = "reader-access", expires_in = 90 };
                    break;
                case admin + "/events/config":
                    Assert.Equal("Bearer reader-access", request.Headers.Authorization?.ToString());
                    if (ConfigUnauthorized > 0)
                    {
                        ConfigUnauthorized--;
                        return new(HttpStatusCode.Unauthorized);
                    }
                    result = new {adminEventsEnabled = Events, adminEventsDetailsEnabled = Details};
                    break;
                case admin + "/admin-events":
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.Equal("Bearer reader-access", request.Headers.Authorization?.ToString());
                    Assert.True(uri.Query.Contains("resourcePath=users%2Fperson") || uri.Query.Contains("max=100"));
                    if (Unavailable) return new(HttpStatusCode.Forbidden);
                    result = new[] {new {resourceType = "USER", operationType = "UPDATE", resourcePath = Path,
                        time = (Now - 12) * 1000}};
                    break;
                case Auth + "/user":
                    result = new {role = "authenticated", id = "employee", app_metadata = new {tenant_id = Tenant}};
                    break;
                default: throw new InvalidOperationException("Unexpected upstream");
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }

    [Theory]
    [InlineData("PAT_ACCEPT_ENABLED", "true")]
    [InlineData("PAT_ISSUANCE_ENABLED", "true")]
    [InlineData("DELEGATED_CLIENT", "exchange")]
    [InlineData("KEYCLOAK_BACKCHANNEL", "https://sso.internal/realms/other")]
    [InlineData("KEYCLOAK_BACKCHANNEL", "http://sso.internal/realms/mcp")]
    [InlineData("WORKLOAD_SIGNING_KID", "supabase-only")]
    [InlineData("EVENTS_CLIENT", "desktop")]
    [InlineData("EVENTS_SECRET", "exchange-test")]
    [InlineData("ISSUER", "https://example.invalid/no-realm")]
    [InlineData("IDENTITY_GUARD", "false")]
    public void MisconfigurationFailsStartup(string key, string value)
    {
        using var f = new Fixture();
        f.Settings.Validate();
        f.Config[key] = value;
        Assert.Throws<InvalidOperationException>(f.Settings.Validate);
    }

    [Fact]
    public async Task ReservedPrefixNeverReachesIntrospection()
    {
        using var f = new Fixture();
        var failure = await Assert.ThrowsAsync<Rejected>(() => f.Identity.Inspect("McP_PaT_v9_invalid", Ct));
        Assert.Equal(401, failure.Status);
        Assert.Equal(0, f.Requests);
    }

    [Fact]
    public async Task RefreshTimeCannotSubstituteForAuthenticationTime()
    {
        using var f = new Fixture();
        foreach (var value in new object?[] {null, "123", 0, Now + 60})
        {
            f.AuthTime = value;
            await Assert.ThrowsAsync<Rejected>(() => f.Identity.Inspect("active", Ct));
        }
        Assert.Equal(0, f.ReaderTokens);
        f.AuthTime = Now - 10;
        f.State.Blocked = true;
        await Assert.ThrowsAsync<Rejected>(() => f.Identity.Inspect("active", Ct));
        Assert.Equal(Now - 10, f.State.Observed.GetProperty("authTime").GetInt64());
        Assert.Equal((Now - 12) * 1000, f.State.Observed.GetProperty("eventMs").GetInt64());
    }

    [Fact]
    public async Task IndependentBackchannelPreservesPublicIssuersAcrossLoginAndEvents()
    {
        using var f = new Fixture();
        f.Config["KEYCLOAK_BACKCHANNEL"] = "https://iam.keycloak.svc.cluster.local:9443/realms/mcp";
        f.Config["SUPABASE_ISSUER"] = "https://project.example.org/auth/v1";
        f.Settings.Validate();
        var user = await f.Identity.Inspect("active", Ct);
        Assert.Equal(Vault.Key(Issuer, "person", f.Config["SUPABASE_ISSUER"]!), user.Principal);
        Assert.Equal(Vault.Key(f.Config["SUPABASE_ISSUER"]!, "employee"), (await f.Identity.Account("data", Ct)).Account);
        await f.Guard.Reconcile(Ct);
        Assert.Equal(user.Principal, f.State.Observed.Need("principal"));
    }

    [Fact]
    public async Task OnlyCachedReaderCanBeRefreshedOnceForBackgroundReads()
    {
        using var f = new Fixture { ConfigUnauthorized = 1 };
        Task Sync() => f.Guard.InitializeAsync(_ => { }, Ct);
        await Assert.ThrowsAsync<IdentityResponseError>(Sync);
        Assert.Equal(1, f.ReaderTokens);
        Assert.False(f.Guard.Ready);
        f.ConfigUnauthorized = 1;
        await Sync();
        Assert.Equal(2, f.ReaderTokens);
        Assert.True(f.Guard.Ready);
        f.Clock.Seconds += 59;
        f.ConfigUnauthorized = 3;
        await Assert.ThrowsAsync<IdentityResponseError>(Sync);
        Assert.Equal(3, f.ReaderTokens);
        Assert.True(f.Guard.Ready);
        f.Clock.Seconds++;
        Assert.False(f.Guard.Ready);
        await Assert.ThrowsAsync<Rejected>(() => f.Identity.Inspect("active", Ct));
        Assert.Equal(3, f.ReaderTokens);
        await Sync();
        Assert.True(f.Guard.Ready);
    }

    [Fact]
    public async Task ReconciliationAndLoginSharePrincipalAndRefreshOnlyReaderCredential()
    {
        using var f = new Fixture();
        Assert.False(f.Guard.Ready);
        await f.Guard.Reconcile(Ct);
        var subject = f.State.Observed.GetProperty("principal").GetString();
        Assert.True(f.Guard.Ready);
        Assert.Equal(subject, (await f.Identity.Inspect("active", Ct)).Principal);
        Assert.Equal(1, f.ReaderTokens);
        f.Clock.Seconds += 80;
        Assert.False(f.Guard.Ready);
        await f.Guard.Reconcile(Ct);
        Assert.Equal(2, f.ReaderTokens);
    }

    [Theory]
    [InlineData(false, false, false, "users/person")]
    [InlineData(true, true, false, "users/person")]
    [InlineData(true, false, true, "users/person")]
    [InlineData(true, false, false, "users/another")]
    [InlineData(true, false, false, "users/person/other")]
    public async Task UnverifiedHistoryFailsClosed(bool events, bool details, bool unavailable, string path)
    {
        using var f = new Fixture { Events = events, Details = details, Unavailable = unavailable, Path = path };
        var failure = await Assert.ThrowsAsync<Rejected>(() => f.Identity.Inspect("active", Ct));
        Assert.Equal(503, failure.Status);
        Assert.Equal(JsonValueKind.Undefined, f.State.Observed.ValueKind);
    }

    [Fact]
    public async Task PublicAndDelegatedCredentialsAreNotInterchangeable()
    {
        using var f = new Fixture();
        var owner = await f.Identity.Inspect("web", Ct);
        await Assert.ThrowsAsync<Rejected>(() => f.Identity.InspectDelegated("web", owner.Principal, Ct));
        f.Client = "agent";
        await Assert.ThrowsAsync<Rejected>(() => f.Identity.Inspect("agent", Ct));
        await Assert.ThrowsAsync<Rejected>(() => f.Identity.InspectDelegated("agent", "other", Ct));
        var agent = await f.Identity.InspectDelegated("agent", owner.Principal, Ct);
        Assert.Equal(AuthenticationSource.Delegated, agent.Source);
        Assert.False(agent.CanWrite);
        Assert.NotEqual(owner.LoginKey, agent.LoginKey);
    }

    [Fact]
    public async Task QuietStreamIsCancelledOnRevocationWithoutReplayingTheRequest()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        int starts = 0;
        bool cancelled = false;
        async Task Stream(CancellationToken ct)
        {
            starts++;
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { cancelled = ct.IsCancellationRequested; }
        }
        await Assert.ThrowsAsync<Rejected>(() => DelegationEndpoint.Monitor(Stream, _ => throw new Rejected(),
            TimeSpan.FromMilliseconds(10), timeout.Token));
        Assert.True(cancelled);
        Assert.Equal(1, starts);
    }

    private static readonly PersonalAuthorizations.Pair Pair = new(new("oauth", "offline-secret", Now + 600),
        new(Access(2), "independent-secret", Now + 50), Now + 3600);

    [Fact]
    public async Task ConsentBindsBothEnvelopesToOwnerResourceProviderDeadlineAndVersion()
    {
        using var f = new Fixture();
        var owner = await f.Identity.Inspect("web", Ct);
        var session = f.Session();
        f.Client = "agent";
        var id = await f.Consents.Create(owner, session, Pair, Ct);
        Assert.DoesNotContain("secret", f.State.Saved.GetRawText());
        Assert.Equal(Pair, await f.Consents.Read(owner, session, id, Ct));
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() =>
            f.Consents.Read(owner, session, Guid.NewGuid(), Ct));
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() =>
            f.Consents.Read(owner, session with { Actor = "other" }, id, Ct));
        var saved = f.State.Saved;
        f.State.Saved = JsonSerializer.SerializeToElement(new {
            keycloak = saved.GetProperty("supabase"), supabase = saved.GetProperty("keycloak"), until = Pair.Until
        });
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => f.Consents.Read(owner, session, id, Ct));
        f.State.Saved = saved;
        await f.Consents.Revoke(owner, session, id, Ct);
        await Assert.ThrowsAsync<Rejected>(() => f.Consents.Read(owner, session, id, Ct));
    }

    [Fact]
    public async Task ConsentRejectsExcessLifetimeSharedRefreshMissingOfflineScopeAndChangedTenant()
    {
        using var f = new Fixture();
        var owner = await f.Identity.Inspect("web", Ct);
        var session = f.Session();
        f.Client = "agent";
        foreach (var invalid in new[] { Pair with {Until = Now}, Pair with {Until = Now + 31 * 86400},
            Pair with {Supabase = Pair.Supabase with {Access = Access(1) + "rotated"}},
            Pair with {Supabase = Pair.Supabase with {Refresh = "desktop-refresh"}} })
            await Assert.ThrowsAsync<Rejected>(() => f.Consents.Create(owner, session, invalid, Ct));
        f.Offline = false;
        await Assert.ThrowsAsync<Rejected>(() => f.Consents.Create(owner, session, Pair, Ct));
        f.Offline = true;
        f.Tenant = "other";
        await Assert.ThrowsAsync<Rejected>(() => f.Consents.Create(owner, session, Pair, Ct));
        Assert.Equal(JsonValueKind.Undefined, f.State.Saved.ValueKind);
    }
}
