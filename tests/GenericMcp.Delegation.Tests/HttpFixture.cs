using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericMcp.Delegation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GenericMcp.Delegation.Tests;

internal sealed class FixtureGuard : IIdentityGuard
{
    public bool Ready => true;
    public Task Check(Login login, CancellationToken ct) => Task.CompletedTask;
}

// Exercise the production request delegate on loopback. Only the external dependencies are replaced.
// PostgreSQL locking, leases, TLS peers and migrations are tested separately in the k3s lab.
internal sealed class HttpFixture : HttpMessageHandler, IHttpClientFactory, IAsyncDisposable
{
    private const string Issuer = "https://issuer.invalid/realms/fixture";
    private const string Gateway = "https://gateway.invalid/mcp";
    private readonly WebApplication app;
    private readonly Store store;
    private readonly string seal;
    internal readonly string InventoryProof = Key();
    internal readonly string ReviewProof = Key();
    private readonly string proof = Key();
    private static string Key() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;
    internal sealed record Proof(string email, string password);
    internal static readonly Proof LinkBody = new("alice@example.invalid", Key());
    internal static readonly object Init = new { jsonrpc = "2.0", id = 1, method = "initialize" };
    internal readonly string Subject = Guid.NewGuid().ToString();
    internal string Tenant = "north";
    internal string Sid = "login";
    internal string Scope = "generic.read order.check generic.write";
    internal CatalogStatus? Status { get => store.Status; set => store.Status = value; }
    internal sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset? Fixed;
        public override DateTimeOffset GetUtcNow() => Fixed ?? DateTimeOffset.UtcNow;
    }
    internal readonly TestClock Clock = new();
    internal int DataLifetime = 300;
    internal int Refreshes;
    internal Func<Task>? OnRefresh;
    internal Func<Task>? OnAccount;
    internal Task Contention => store.Contention.Task;
    internal int Reservations => store.Reservations.Count;
    internal long GrantUntil => store.GrantUntil;
    internal Func<Task>? OnCapability;
    internal bool Writer;
    internal bool Pilot = true;
    internal bool Active = true;
    internal bool Expired;
    internal string? Reference;
    internal int Forwarded;
    internal Func<CancellationToken, Task>? OnForward;
    internal HttpClient Client { get; private set; } = null!;

    private static readonly Lazy<string> Pem = new(() =>
    {
        using var key = RSA.Create(3072);
        return key.ExportPkcs8PrivateKeyPem();
    });
    internal static string[] Reads => JsonSerializer.Deserialize<ReleasePolicy>(
        File.ReadAllText(ReleaseFile), ReleasePolicy.Json)!.Direct.Select(t => t.Tool[9..]).ToArray();
    internal static string ReleaseFile => Path.Combine(AppContext.BaseDirectory, "release-policy.json");
    internal Func<CapabilityQuery, CapabilityResponse> Capability = q => new(q.ReleaseId, q.Tools, q.Resources);
    internal List<CapabilityQuery> Queries { get; } = [];
    internal Func<HttpContent>? GatewayContent;
    internal CapabilityQuery? LastContext { get; private set; }
    internal bool Exchanged { get; private set; }

    private HttpFixture(bool renew, string? mode, string? policy, HttpFixture? previous)
    {
        store = previous?.store ?? new();
        seal = previous?.seal ?? Key();
        if (previous != null)
        {
            Subject = previous.Subject;
            Reference = previous.Reference;
            Scope = previous.Scope;
            proof = previous.proof;
            InventoryProof = previous.InventoryProof;
            ReviewProof = previous.ReviewProof;
        }
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0").ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 65536);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RENEW_SESSIONS"] = renew.ToString(), ["ISSUER"] = Issuer, ["RESOURCE"] = Gateway, ["GATEWAY"] = Gateway,
            ["GENERIC"] = "https://generic.invalid/mcp", ["AUTH_URL"] = "https://auth.invalid",
            ["WEB_CLIENT"] = "desktop", ["EXCHANGE_CLIENT"] = "exchange",
            ["PUBLISHABLE_KEY"] = "sb_publishable_" + Key(), ["EXCHANGE_SECRET"] = Key(), ["SEAL_KEY"] = seal,
            ["IDENTITY_GUARD"] = "true", ["EVENTS_CLIENT"] = "events", ["EVENTS_SECRET"] = Key(),
            ["GATEWAY_TOKEN_ISSUER"] = "https://signer.invalid", ["GATEWAY_TOKEN_AUDIENCE"] = "https://internal.invalid",
            ["GATEWAY_SIGNING_KID"] = "test", ["GATEWAY_SIGNING_PEM"] = Pem.Value,
            ["CATALOG_ENVIRONMENT"] = "fixture", ["CATALOG_GENERIC_SHA256"] = new string('a', 64),
            ["ORDER_WORKLOAD_KEY"] = proof, ["INVENTORY_WORKLOAD_KEY"] = InventoryProof, ["REVIEW_WORKLOAD_KEY"] = ReviewProof,
            ["CATALOG_MODE"] = mode ?? "enforce", ["CATALOG_FILE"] = policy ?? ReleaseFile,
            ["CAPABILITIES"] = "https://generic.invalid/internal/capabilities"
        }).Build();
        config["CATALOG_APPROVED_SHA256"] = config["CATALOG_SHA256"] = Vault.Hash(File.ReadAllText(policy ?? ReleaseFile));
        var cfg = new Settings(config);
        cfg.Validate();
        builder.Services.AddSingleton(cfg).AddSingleton<IIdentityGuard,FixtureGuard>().AddSingleton<GatewayTokens>().AddSingleton<TimeProvider>(Clock)
            .AddSingleton(new Vault(cfg.Required("SEAL_KEY"))).AddSingleton<State>(store)
            .AddSingleton<IHttpClientFactory>(this).AddSingleton<Identity>().AddSingleton<ReleaseAuthorization>().AddSingleton<Delegation>();
        app = builder.Build();
        app.Run(DelegationEndpoint.Create(app));
    }

    internal static async Task<HttpFixture> Start(bool renew = true, string? mode = null,
        string? policy = null, HttpFixture? previous = null)
    {
        var f = new HttpFixture(renew, mode, policy, previous);
        await f.app.StartAsync(Ct);
        f.Client = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri(f.app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", "alice");
        return f;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.DisposeAsync();
        Dispose();
    }

    public HttpClient CreateClient(string name) => new(this, false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        var now = Clock.GetUtcNow().ToUnixTimeSeconds();
        switch (req.RequestUri!.AbsoluteUri)
        {
            case Issuer + "/protocol/openid-connect/token/introspect":
                var token = QueryHelpers.ParseQuery(await req.Content!.ReadAsStringAsync(ct))["token"].ToString();
                return Json(new { active = Active && token != "invalid", iss = Issuer, azp = "desktop",
                    aud = new[] { Gateway, "exchange" }, sub = token is "alice" or "refreshed" ? Subject : "other", sid = Sid,
                    mcp_auth_time = now, exp = Expired ? now - 1 : now + 300, scope = Scope, pilot = Pilot ? "enabled" : "", writer = Writer ? "enabled" : "" });
            case Issuer + "/protocol/openid-connect/token":
                var exchange = QueryHelpers.ParseQuery(await req.Content!.ReadAsStringAsync(ct));
                var claims = new { iss = Issuer, azp = "exchange", aud = exchange["audience"].ToString(), sub = Subject,
                    scope = exchange["scope"].ToString(), exp = now + 50, jti = Key() };
                return Json(new { access_token = "test." + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(claims)) + ".test" });
            case "https://auth.invalid/token?grant_type=password":
                if (await req.Content!.ReadFromJsonAsync<Proof>(ct) != LinkBody)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                return Json(new { access_token = "data-only", expires_at = now + DataLifetime, refresh_token = Key() });
            case "https://auth.invalid/token?grant_type=refresh_token":
                Interlocked.Increment(ref Refreshes);
                if (OnRefresh != null) await OnRefresh();
                return Json(new { access_token = "data-only", expires_at = now + DataLifetime, refresh_token = Key() });
            case "https://auth.invalid/user" when req.Headers.Authorization?.Parameter == "data-only":
                if (OnAccount != null) await OnAccount();
                return Json(new { role = "authenticated", id = "account", app_metadata = new { tenant_id = Tenant } });
            case "https://generic.invalid/internal/capabilities":
                Assert.Equal("data-only", req.Headers.Authorization?.Parameter);
                Assert.True(req.Content!.Headers.ContentLength > 0);
                var query = await req.Content.ReadFromJsonAsync<CapabilityQuery>(ReleasePolicy.Json, ct);
                Assert.NotNull(query);
                Queries.Add(query);
                Assert.Equal("account", query.Subject);
                Assert.True(query.ReadOnly);
                if (OnCapability != null) await OnCapability();
                return Json(Capability(query));
            case Gateway:
                Assert.Equal(3, req.Headers.Authorization!.Parameter!.Split('.').Length);
                Exchanged = req.Headers.Contains("X-Order-Token");
                Assert.False(req.Headers.Contains("X-Mcp-Context"));
                Interlocked.Increment(ref Forwarded);
                if (req.Headers.TryGetValues("X-Generic-Grant", out var values))
                    Reference = values.Single();
                else
                {
                    var ticket = req.Headers.Single(h => h.Key.EndsWith("-Token", StringComparison.OrdinalIgnoreCase)).Value.Single();
                    var payload = JsonSerializer.Deserialize<JsonElement>(WebEncoders.Base64UrlDecode(ticket.Split('.')[1]));
                    Reference = Vault.Hash(payload.Need("jti"));
                }
                if (OnForward != null) await OnForward(ct);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = GatewayContent?.Invoke() ?? new StringContent("data: {\"result\":{}}\n\n", Encoding.UTF8, "text/event-stream")
                };
                response.Headers.Add("mcp-session-id", "session");
                response.Headers.Add("X-Internal", "private");
                return response;
            default: throw new InvalidOperationException("Unexpected upstream request");
        }
    }

    internal bool? LastReadOnly { get; private set; }
    internal async Task<string> Redeem(object call, string peer = "order", string? key = null, string? subject = null)
    {
        var req = new DefaultHttpContext().Request;
        req.Path = peer == "gateway" ? "/generic" : "/mcp";
        if (peer == "gateway") req.Headers["X-Generic-Grant"] = Reference;
        else
        {
            req.Headers[$"X-{peer}-Grant"] = Reference;
            req.Headers[$"X-{peer}-Subject"] = subject ?? Subject;
            req.Headers[$"X-{peer}-Workload"] = key ?? (peer switch
            {
                "inventory" => InventoryProof,
                "review" => ReviewProof,
                _ => proof
            });
        }
        var data = await app.Services.GetRequiredService<Delegation>().Redeem(req, JsonSerializer.SerializeToElement(call), peer, Ct);
        LastReadOnly = data.ReadOnly;
        LastContext = data.Context;
        return data.Access;
    }

    // Keep only the rows touched by these single-login tests. Unknown operations must fail.
    private sealed class Store : State
    {
        internal CatalogStatus? Status = new(1, []);
        internal long GrantUntil;
        private Session? session;
        private string? login;
        private Guid? lease;
        internal readonly HashSet<Guid> Reservations = [];
        internal readonly TaskCompletionSource Contention = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, Receipt> tickets = [];
        private readonly HashSet<string> used = [];

        internal override Task<T?> Execute<T>(string op, object payload, CancellationToken ct) where T : default
        {
            ct.ThrowIfCancellationRequested();
            var data = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
            lock (tickets)
            {
                var current = data.Text("login") == login ? session : null;
                var digest = data.Text("digest") ?? "";
                object? result;
                if (data.Text("environment") != null && op is "issue" or "consume" or "live" &&
                    data.Field("epoch").GetInt64() != Status?.Epoch) return Task.FromResult(default(T));
                switch (op)
                {
                    case "session": case "authorized_session": result = current; break;
                    case "link":
                        if (session != null) { result = false; break; }
                        login = data.Need("login");
                        session = new(data.Field("id").GetGuid(), data.Need("actor"), data.Need("sealed"),
                            1, data.Field("until").GetInt64(), false);
                        result = true;
                        break;
                    case "unlink": case "logout": case "suspend":
                        if (current != null) { session = null; tickets.Clear(); Reservations.Clear(); }
                        result = current != null;
                        break;
                    case "catalog": result = Status; break;
                    case "quota": result = true; break;
                    case "reserve":
                        if (current == null || current.Id != data.Field("id").GetGuid()) { result = null; break; }
                        result = !current.Busy && current.Generation == data.Field("generation").GetInt64()
                            && Reservations.Add(data.Field("reservation").GetGuid());
                        break;
                    case "finish":
                        result = session?.Id == data.Field("id").GetGuid() && Reservations.Remove(data.Field("reservation").GetGuid());
                        break;
                    case "issue":
                        if (current is not { Busy: false } || current.Generation != data.Field("generation").GetInt64()
                            || !Reservations.Contains(data.Field("reservation").GetGuid())) { result = false; break; }
                        GrantUntil = data.Field("until").GetInt64();
                        result = tickets.TryAdd(digest, new(current!.Id, data.Need("sealed")));
                        break;
                    case "peek": result = tickets.GetValueOrDefault(digest); break;
                    case "consume": result = current != null && used.Add(digest); break;
                    case "abandon":
                        Contention.TrySetResult();
                        result = false; // The short fixture lease has not expired.
                        break;
                    case "claim":
                        if (Reservations.Count != 0) Contention.TrySetResult();
                        result = Reservations.Count == 0 && current is { Busy: false } && current.Generation == data.Field("generation").GetInt64();
                        if ((bool)result)
                        {
                            lease = data.Field("lease").GetGuid();
                            session = current! with { Busy = true };
                        }
                        break;
                    case "rotate":
                        result = current is { Busy: true } && current.Generation == data.Field("generation").GetInt64()
                            && lease == data.Field("lease").GetGuid();
                        if ((bool)result)
                        {
                            session = current! with { Busy = false, Generation = current.Generation + 1, Sealed = data.Need("sealed") };
                            lease = null;
                        }
                        break;
                    case "live":
                        result = current is { Busy: false } && current.Generation == data.Field("generation").GetInt64()
                            && tickets.ContainsKey(digest) && used.Contains(digest) == data.Field("call").GetBoolean();
                        break;
                    default: throw new InvalidOperationException(op);
                }
                return Task.FromResult(result is null ? default : (T)result);
            }
        }
    }
}
