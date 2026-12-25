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

// Exercise the production request delegate on loopback. Only the external dependencies are replaced.
// PostgreSQL locking, leases, TLS peers and migrations are tested separately in the k3s lab.
internal sealed class HttpFixture : HttpMessageHandler, IHttpClientFactory, IAsyncDisposable
{
    private const string Issuer = "https://issuer.invalid";
    private const string Gateway = "https://gateway.invalid/mcp";
    private readonly WebApplication app;
    private readonly Store store = new();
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
    internal bool Writer;
    internal bool Active = true;
    internal bool Expired;
    internal string? Reference;
    internal int Forwarded;
    internal Func<CancellationToken, Task>? OnForward;
    internal HttpClient Client { get; private set; } = null!;

    private HttpFixture(bool renew)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0").ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 65536);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RENEW_SESSIONS"] = renew.ToString(), ["ISSUER"] = Issuer, ["RESOURCE"] = Gateway, ["GATEWAY"] = Gateway,
            ["GENERIC"] = "https://generic.invalid/mcp", ["AUTH_URL"] = "https://auth.invalid",
            ["WEB_CLIENT"] = "desktop", ["EXCHANGE_CLIENT"] = "exchange", ["WORKLOAD_KEY"] = proof,
            ["ANON_KEY"] = Key(), ["EXCHANGE_SECRET"] = Key(), ["SEAL_KEY"] = Key(), ["ENABLE_MRTR"] = "true",
            ["RULES"] = """[{"service":"order","audience":"order-mcp","scope":"order.check","tool":"order__check_order","from":"orderId","target":"get_orders"}]"""
        }).Build();
        var cfg = new Settings(config);
        cfg.Validate();
        builder.Services.AddSingleton(cfg).AddSingleton(TimeProvider.System)
            .AddSingleton(new Vault(cfg.Required("SEAL_KEY"))).AddSingleton<State>(store)
            .AddSingleton<IHttpClientFactory>(this).AddSingleton<Identity>().AddSingleton<Delegation>();
        app = builder.Build();
        app.Run(DelegationEndpoint.Create(app));
    }

    internal static async Task<HttpFixture> Start(bool renew = false)
    {
        var f = new HttpFixture(renew);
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
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        switch (req.RequestUri!.AbsoluteUri)
        {
            case Issuer + "/protocol/openid-connect/token/introspect":
                var token = QueryHelpers.ParseQuery(await req.Content!.ReadAsStringAsync(ct))["token"].ToString();
                return Json(new { active = Active && token != "invalid", iss = Issuer, azp = "desktop",
                    aud = new[] { Gateway, "exchange" }, sub = token is "alice" or "refreshed" ? Subject : "other", sid = Sid,
                    exp = Expired ? now - 1 : now + 300, scope = Scope, pilot = "enabled", writer = Writer ? "enabled" : "" });
            case Issuer + "/protocol/openid-connect/token":
                var claims = new { iss = Issuer, azp = "exchange", aud = "order-mcp", sub = Subject,
                    scope = "order.check", exp = now + 50, jti = Key() };
                return Json(new { access_token = "test." + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(claims)) + ".test" });
            case "https://auth.invalid/token?grant_type=password":
                if (await req.Content!.ReadFromJsonAsync<Proof>(ct) != LinkBody)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                return Json(new { access_token = "data-only", expires_at = now + 300, refresh_token = Key() });
            case "https://auth.invalid/user" when req.Headers.Authorization?.Parameter == "data-only":
                return Json(new { role = "authenticated", id = "account", app_metadata = new { tenant_id = Tenant } });
            case Gateway when req.Headers.Authorization?.Parameter is "alice" or "refreshed":
                Interlocked.Increment(ref Forwarded);
                if (OnForward != null) await OnForward(ct);
                if (req.Headers.TryGetValues("X-Generic-Grant", out var values))
                    Reference = values.Single();
                else
                {
                    var ticket = req.Headers.GetValues("X-Order-Token").Single();
                    var payload = JsonSerializer.Deserialize<JsonElement>(WebEncoders.Base64UrlDecode(ticket.Split('.')[1]));
                    Reference = Vault.Hash(payload.Need("jti"));
                }
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"result\":{}}\n\n", Encoding.UTF8, "text/event-stream")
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
            req.Headers["X-Order-Grant"] = Reference;
            req.Headers["X-Order-Subject"] = subject ?? Subject;
            req.Headers["X-Order-Workload"] = key ?? proof;
        }
        var data = await app.Services.GetRequiredService<Delegation>().Redeem(req, JsonSerializer.SerializeToElement(call), peer, Ct);
        LastReadOnly = data.ReadOnly;
        return data.Access;
    }

    // Keep only the rows touched by these single-login tests. Unknown operations must fail.
    private sealed class Store : State
    {
        private Session? session;
        private string? login;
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
                        if (current != null) { session = null; tickets.Clear(); }
                        result = current != null;
                        break;
                    case "quota": result = true; break;
                    case "issue": result = tickets.TryAdd(digest, new(current!.Id, data.Need("sealed"))); break;
                    case "peek": result = tickets.GetValueOrDefault(digest); break;
                    case "consume": result = current != null && used.Add(digest); break;
                    case "live": result = current != null && tickets.ContainsKey(digest); break;
                    default: throw new InvalidOperationException(op);
                }
                return Task.FromResult(result is null ? default : (T)result);
            }
        }
    }
}
