using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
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
    public Task InitializeAsync(Action<string> stage, CancellationToken ct) => Task.CompletedTask;
    public Task CheckReady(Action<string> stage, CancellationToken ct) => Task.CompletedTask;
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
    internal static readonly object Init = new { jsonrpc = "2.0", id = 1, method = "initialize",
        @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "test", version = "1" } } };
    internal static readonly string ExistingHandle = "mcp_s1_" + new string('a', 64);
    internal const string InitResult = """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-11-25","capabilities":{},"serverInfo":{"name":"gateway","version":"1"}}}""";
    internal Task<HttpResponseMessage> SendMcp(object body, string? handle, string? version = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = System.Net.Http.Json.JsonContent.Create(body) };
        if (handle != null) request.Headers.Add("mcp-session-id", handle);
        if (version != null) request.Headers.Add("mcp-protocol-version", version);
        return Client.SendAsync(request, Ct);
    }
    internal readonly string Subject = Guid.NewGuid().ToString();
    internal string Tenant = "north";
    internal string Sid = "login";
    internal string Scope = "generic.read order.check generic.write";
    internal CatalogStatus? Status { get => store.Status; set => store.Status = value; }
    internal string? FailedCheck { set => store.FailedCheck = value; }
    internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? OnIdentity { get; set; }
    internal sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset? Fixed;
        public override DateTimeOffset GetUtcNow() => Fixed ?? DateTimeOffset.UtcNow;
        private readonly Channel<ITimer> intervals = Channel.CreateUnbounded<ITimer>();
        internal bool ControlIntervals;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (!ControlIntervals || dueTime != TimeSpan.FromSeconds(15))
                return base.CreateTimer(callback, state, dueTime, period);
            var timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            intervals.Writer.TryWrite(timer);
            return timer;
        }

        internal async Task AdvanceInterval()
        {
            var timer = await intervals.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
            timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            await intervals.Reader.WaitToReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }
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
    internal string? GatewayProtocol;
    internal HttpStatusCode GatewayStatus = HttpStatusCode.OK;
    internal CapabilityQuery? LastContext { get; private set; }
    internal bool Exchanged { get; private set; }

    private static readonly Lazy<string> WorkloadPem = new(() =>
    {
        using var key = RSA.Create(3072);
        return key.ExportPkcs8PrivateKeyPem();
    });
    private static readonly Lazy<RsaSecurityKey> NativeKey = new(() => new(RSA.Create(2048)) { KeyId = "sb" });
    private readonly bool native;
    internal bool SessionActive { get => store.SessionActive; set => store.SessionActive = value; }
    internal string? Ticket;
    internal bool NativeConsent => store.NativeConsent;
    internal DeveloperPortal Portal => app.Services.GetRequiredService<DeveloperPortal>();
    internal object Metadata => new { tenant_id = Tenant, mcp_scopes = Scope, mcp_pilot = Pilot };
    internal string NativeToken(string? issuer = null, string audience = "authenticated",
        string role = "authenticated", bool anonymous = false, string? client = null, string? session = null)
    {
        var claims = new Dictionary<string,object> {
            ["sub"] = Subject, ["session_id"] = session ?? Sid, ["role"] = role, ["is_anonymous"] = anonymous,
            ["app_metadata"] = JsonSerializer.SerializeToElement(Metadata),
            ["user_metadata"] = JsonSerializer.SerializeToElement(new { mcp_scopes = "generic.read order.check" }),
            ["jti"] = Key()
        };
        if (client != null) claims["client_id"] = client;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
            Issuer = issuer ?? "https://project.example.org/auth/v1", Audience = audience,
            SigningCredentials = new(NativeKey.Value, SecurityAlgorithms.RsaSha256),
            Claims = claims, Expires = Clock.GetUtcNow().AddMinutes(5).UtcDateTime
        });
    }

    private HttpFixture(bool renew, string? mode, string? policy, HttpFixture? previous, bool native)
    {
        this.native = native;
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
            ["RENEW_SESSIONS"] = renew.ToString(), ["AUTH_MODE"] = "Keycloak", ["ISSUER"] = Issuer, ["RESOURCE"] = Gateway, ["GATEWAY"] = Gateway,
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
        if (native)
        {
            Sid = previous?.Sid ?? Guid.NewGuid().ToString();
            foreach (var name in new[] { "ISSUER","AUTH_MODE","WEB_CLIENT","EXCHANGE_CLIENT",
                "EXCHANGE_SECRET","EVENTS_CLIENT","EVENTS_SECRET" }) config[name] = null;
            config["PORTAL_ENABLED"] = config["PAT_ISSUANCE_ENABLED"] = config["PAT_ACCEPT_ENABLED"] = "true";
            config["PORTAL_ORIGIN"] = "https://gateway.invalid";
            config["PAT_ENVIRONMENT"] = "fixture";
            config["PAT_HMAC_KEY"] = Key();
            Scope += " offline_access";
            config["SUPABASE_ISSUER"] = "https://project.example.org/auth/v1";
            config["WORKLOAD_TOKEN_ISSUER"] = "https://workload.invalid";
            config["WORKLOAD_SIGNING_PEM"] = WorkloadPem.Value;
            config["WORKLOAD_SIGNING_KID"] = "workload";
        }
        var cfg = new Settings(config);
        cfg.Validate();
        if (native) builder.Services.AddSingleton<IIdentityGuard,SupabaseGuard>().AddSingleton<WorkloadTokens>()
            .AddSingleton<PersonalKeys>().AddSingleton<PersonalRuntime>().AddSingleton<PersonalManagement>()
            .AddSingleton<PersonalAuthorizations>().AddSingleton<DeveloperPortal>();
        else builder.Services.AddSingleton<IIdentityGuard,IdentityGuard>();
        builder.Services.AddSingleton<VerifyCatalog>((headers, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Rejected.Require(Status is { Epoch: > 0, Denied: not null }, 503);
            if (headers != null) headers["X-Test-Catalog"] = "active";
            return Task.CompletedTask;
        });
        builder.Services.AddDelegationReadiness();
        builder.Services.AddSingleton(cfg).AddSingleton<GatewayTokens>().AddSingleton<TimeProvider>(Clock)
            .AddSingleton(new Vault(cfg.Required("SEAL_KEY"))).AddSingleton<State>(store)
            .AddSingleton<IHttpClientFactory>(this).AddSingleton<Identity>().AddSingleton<ReleaseAuthorization>().AddSingleton<Delegation>();
        app = builder.Build();
        app.UseDelegationReadiness();
        app.Run(DelegationEndpoint.Create(app));
    }

    internal static async Task<HttpFixture> Start(bool renew = true, string? mode = null,
        string? policy = null, HttpFixture? previous = null, bool native = false, Action<HttpFixture>? configure = null)
    {
        var f = new HttpFixture(renew, mode, policy, previous, native);
        configure?.Invoke(f);
        // Materialize the fixture signing key before background JWKS discovery exports its public half.
        var bearer = native ? f.NativeToken() : "alice";
        await f.app.StartAsync(Ct);
        f.Client = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri(f.app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", bearer);
        if (configure == null)
        {
            using var ready = await f.Client.GetAsync("/healthz", Ct);
            Assert.Equal(HttpStatusCode.NoContent, ready.StatusCode);
        }
        return f;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        Dispose();
    }

    public HttpClient CreateClient(string name) => new(this, false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        var now = Clock.GetUtcNow().ToUnixTimeSeconds();
        if (OnIdentity != null && await OnIdentity(req, ct) is { } responseOverride) return responseOverride;
        switch (req.RequestUri!.AbsoluteUri)
        {
            case "https://issuer.invalid/admin/realms/fixture/events/config":
                return Json(new { adminEventsEnabled = true, adminEventsDetailsEnabled = false });
            case string url when url.StartsWith("https://issuer.invalid/admin/realms/fixture/admin-events?", StringComparison.Ordinal):
                return Json(Array.Empty<object>());
            case "https://auth.invalid/.well-known/jwks.json" when native:
                var pub = NativeKey.Value.Rsa.ExportParameters(false);
                return Json(new { keys = new[] { new { kid = "sb", use = "sig", kty = "RSA", alg = "RS256",
                    n = WebEncoders.Base64UrlEncode(pub.Modulus!), e = WebEncoders.Base64UrlEncode(pub.Exponent!) } } });
            case "https://auth.invalid/user" when native:
                return Active ? Json(new { role = "authenticated", id = Subject, app_metadata = Metadata })
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized);
            case Issuer + "/protocol/openid-connect/token/introspect":
                var token = QueryHelpers.ParseQuery(await req.Content!.ReadAsStringAsync(ct))["token"].ToString();
                return Json(new { active = Active && token != "invalid", iss = Issuer, azp = "desktop",
                    aud = new[] { Gateway, "exchange" }, sub = token is "alice" or "refreshed" ? Subject : "other", sid = Sid,
                    mcp_auth_time = now, exp = Expired ? now - 1 : now + 300, scope = Scope, pilot = Pilot ? "enabled" : "", writer = Writer ? "enabled" : "" });
            case Issuer + "/protocol/openid-connect/token":
                var exchange = QueryHelpers.ParseQuery(await req.Content!.ReadAsStringAsync(ct));
                if (exchange["client_id"] == "events") return Json(new { access_token = "reader", expires_in = 90 });
                var claims = new { iss = Issuer, azp = "exchange", aud = exchange["audience"].ToString(), sub = Subject,
                    scope = exchange["scope"].ToString(), exp = now + 50, jti = Key() };
                return Json(new { access_token = "test." + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(claims)) + ".test" });
            case "https://auth.invalid/token?grant_type=password":
                if (await req.Content!.ReadFromJsonAsync<Proof>(ct) != LinkBody)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                if (native)
                {
                    var jwt = NativeToken(session: Guid.NewGuid().ToString());
                    var exp = new JsonWebToken(jwt).GetPayloadValue<long>("exp");
                    return Json(new { access_token = jwt, expires_at = exp, refresh_token = Key() });
                }
                return Json(new { access_token = "data-only", expires_at = now + DataLifetime, refresh_token = Key() });
            case "https://auth.invalid/token?grant_type=refresh_token":
                Interlocked.Increment(ref Refreshes);
                if (OnRefresh != null) await OnRefresh();
                return Json(new { access_token = "data-only", expires_at = now + DataLifetime, refresh_token = Key() });
            case "https://auth.invalid/user" when req.Headers.Authorization?.Parameter == "data-only":
                if (OnAccount != null) await OnAccount();
                return Json(new { role = "authenticated", id = "account", app_metadata = new { tenant_id = Tenant } });
            case "https://generic.invalid/internal/capabilities":
                if (native) Assert.Equal(Subject, new JsonWebToken(req.Headers.Authorization!.Parameter!).Subject);
                else Assert.Equal("data-only", req.Headers.Authorization?.Parameter);
                Assert.True(req.Content!.Headers.ContentLength > 0);
                var query = await req.Content.ReadFromJsonAsync<CapabilityQuery>(ReleasePolicy.Json, ct);
                Assert.NotNull(query);
                Queries.Add(query);
                Assert.Equal(native ? Subject : "account", query.Subject);
                Assert.True(query.ReadOnly);
                if (OnCapability != null) await OnCapability();
                return Json(Capability(query));
            case Gateway:
                Assert.Equal(3, req.Headers.Authorization!.Parameter!.Split('.').Length);
                Assert.False(req.Headers.Contains("mcp-session-id"));
                Assert.False(req.Headers.Contains("last-event-id"));
                Exchanged = req.Headers.Contains("X-Order-Token");
                Assert.False(req.Headers.Contains("X-Mcp-Context"));
                Interlocked.Increment(ref Forwarded);
                if (req.Headers.TryGetValues("X-Generic-Grant", out var values))
                    Reference = values.Single();
                else
                {
                    var ticket = req.Headers.Single(h => h.Key.EndsWith("-Token", StringComparison.OrdinalIgnoreCase)).Value.Single();
                    Ticket = ticket.Split(' ').Last();
                    var payload = JsonSerializer.Deserialize<JsonElement>(WebEncoders.Base64UrlDecode(ticket.Split('.')[1]));
                    Reference = Vault.Hash(payload.Need("jti"));
                }
                if (OnForward != null) await OnForward(ct);
                var init = JsonSerializer.Deserialize<JsonElement>(await req.Content!.ReadAsStringAsync(ct)).Text("method") == "initialize";
                var response = new HttpResponseMessage(GatewayStatus)
                {
                    Content = GatewayContent?.Invoke() ?? new StringContent("data: " + (init ? InitResult : """{"result":{}}""") + "\n\n", Encoding.UTF8, "text/event-stream")
                };
                if (GatewayProtocol != null) response.Headers.Add("mcp-protocol-version", GatewayProtocol);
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

    // A shared store represents one subject with multiple independent logins.
    private sealed class Store : State
    {
        internal string? FailedCheck;
        internal CatalogStatus? Status = new(1, []);
        internal bool SessionActive = true;
        internal bool NativeConsent;
        private readonly Dictionary<string,string> pending = [];
        internal long GrantUntil;
        private readonly Dictionary<string,(Guid Id, string Binding, bool Ready)> transports = [];
        private readonly Dictionary<string, Session> sessions = [];
        private string? owner;
        private readonly Dictionary<Guid, Guid> leases = [];
        internal readonly Dictionary<Guid, Guid> Reservations = [];
        internal readonly TaskCompletionSource Contention = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, Receipt> tickets = [];
        private readonly HashSet<string> used = [];

        internal override Task<T?> Execute<T>(string op, object payload, CancellationToken ct) where T : default
        {
            ct.ThrowIfCancellationRequested();
            var data = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
            lock (tickets)
            {
                var login = data.Text("login") ?? "";
                var current = sessions.GetValueOrDefault(login);
                var digest = data.Text("digest") ?? "";
                object? result;
                if (data.Text("environment") != null && op is "issue" or "consume" or "live" &&
                    data.Field("epoch").GetInt64() != Status?.Epoch) return Task.FromResult(default(T));
                switch (op)
                {
                    case "portal_open": case "pat_begin": result = pending.TryAdd(digest, data.Need("sealed")); break;
                    case "portal_current": result = null; break;
                    case "portal_read":
                        result = pending.TryGetValue(digest, out var saved) ? JsonSerializer.Deserialize<T>(
                            JsonSerializer.Serialize(new { Sealed = saved, Ready = false })) : null;
                        break;
                    case "portal_info": result = JsonSerializer.SerializeToElement(new { verified = true }); break;
                    case "pat_finish": result = pending.Remove(digest, out var value) ? value : null; break;
                    case "pat_consent":
                        result = NativeConsent = data.Field("native").GetBoolean() && data.Text("keycloak") == null &&
                            data.Need("supabase").Length > 0 && data.Field("permitted").GetArrayLength() > 0;
                        break;
                    case "keys": case "pat_keys": case "portal_keys":
                    case "native_ready": result = op != FailedCheck; break;
                    case "native_session": result = SessionActive ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() : null; break;
                    case "observe": result = 0L; break;
                    case "transport_open": case "transport_initialize": case "transport_drop":
                    case "transport_get": case "transport_check":
                        result = null;
                        if (current == null || current.Id != data.Field("id").GetGuid()) break;
                        var handle = data.Need("handle");
                        var binding = data.Need("binding");
                        const string version = "2025-11-25";
                        if (op == "transport_open") transports.Add(handle, (current.Id, binding, false));
                        // Unit tests for isolated authorization paths start with one negotiated connection.
                        if (handle == Vault.Hash(ExistingHandle)) transports.TryAdd(handle, (current.Id, binding, true));
                        if (!transports.TryGetValue(handle, out var transport) || transport.Id != current.Id ||
                            transport.Binding != binding) break;
                        result = version;
                        if (data.Text("version") is string requested && requested != version ||
                            op is "transport_get" or "transport_check" && !transport.Ready) result = "invalid";
                        else if (op == "transport_initialize") transports[handle] = (current.Id, binding, true);
                        else if (op == "transport_drop") transports.Remove(handle);
                        break;
                    case "session": case "authorized_session": result = current; break;
                    case "link":
                        if (current != null || owner != null && owner != data.Need("principal")) { result = false; break; }
                        owner = data.Need("principal");
                        sessions[data.Need("login")] = new(data.Field("id").GetGuid(), data.Need("actor"), data.Need("sealed"),
                            1, data.Field("until").GetInt64(), false);
                        result = true;
                        break;
                    case "unlink": case "suspend":
                        if (owner != data.Need("principal")) { result = false; break; }
                        if (op == "unlink") owner = null;
                        sessions.Clear();
                        tickets.Clear();
                        Reservations.Clear();
                        leases.Clear();
                        result = current != null;
                        break;
                    case "logout":
                        if (current != null)
                        {
                            sessions.Remove(login);
                            leases.Remove(current.Id);
                            foreach (var pair in tickets.Where(p => p.Value.Id == current.Id).ToArray()) tickets.Remove(pair.Key);
                            foreach (var pair in Reservations.Where(p => p.Value == current.Id).ToArray()) Reservations.Remove(pair.Key);
                        }
                        result = current != null;
                        break;
                    case "catalog": result = Status; break;
                    case "quota": result = true; break;
                    case "reserve":
                        if (current == null || current.Id != data.Field("id").GetGuid()) { result = null; break; }
                        result = !current.Busy && current.Generation == data.Field("generation").GetInt64()
                            && Reservations.TryAdd(data.Field("reservation").GetGuid(), current.Id);
                        break;
                    case "finish":
                        var reservation = data.Field("reservation").GetGuid();
                        result = Reservations.GetValueOrDefault(reservation) == data.Field("id").GetGuid() && Reservations.Remove(reservation);
                        break;
                    case "issue":
                        if (current is not { Busy: false } || current.Generation != data.Field("generation").GetInt64()
                            || Reservations.GetValueOrDefault(data.Field("reservation").GetGuid()) != current.Id) { result = false; break; }
                        GrantUntil = data.Field("until").GetInt64();
                        result = tickets.TryAdd(digest, new(current!.Id, data.Need("sealed")));
                        break;
                    case "peek": result = tickets.GetValueOrDefault(digest); break;
                    case "consume":
                        result = current != null && tickets.GetValueOrDefault(digest)?.Id == current.Id && used.Add(digest);
                        break;
                    case "abandon":
                        Contention.TrySetResult();
                        result = false; // The short fixture lease has not expired.
                        break;
                    case "claim":
                        var reserved = current != null && Reservations.ContainsValue(current.Id);
                        if (reserved) Contention.TrySetResult();
                        result = !reserved && current is { Busy: false } && current.Generation == data.Field("generation").GetInt64();
                        if ((bool)result)
                        {
                            leases[current!.Id] = data.Field("lease").GetGuid();
                            sessions[login] = current with { Busy = true };
                        }
                        break;
                    case "rotate":
                        result = current is { Busy: true } && current.Generation == data.Field("generation").GetInt64()
                            && leases.GetValueOrDefault(current.Id) == data.Field("lease").GetGuid();
                        if ((bool)result)
                        {
                            sessions[login] = current! with { Busy = false, Generation = current.Generation + 1, Sealed = data.Need("sealed") };
                            leases.Remove(current.Id);
                        }
                        break;
                    case "live":
                        result = current is { Busy: false } && current.Generation == data.Field("generation").GetInt64()
                            && tickets.GetValueOrDefault(digest)?.Id == current.Id && used.Contains(digest) == data.Field("call").GetBoolean();
                        break;
                    default: throw new InvalidOperationException(op);
                }
                return Task.FromResult(result is null ? default : (T)result);
            }
        }
    }
}
