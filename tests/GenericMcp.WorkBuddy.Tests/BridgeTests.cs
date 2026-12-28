using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;

public sealed class BridgeTests
{
    private static readonly ClientPolicy Policy = new("synthetic-r1", ["openid", "order.check"], ["read", "once"], ["read"]);

    [Fact]
    public void PolicyOnlyAcceptsCurrentReleaseAndRetryableTools()
    {
        const string current = """{"releaseId":"r1","scopes":["openid","stock.read"],"tools":["generic__list_tables"],"retryOnSession404":[]}""";
        static ClientPolicy Read(string json) => ClientPolicy.Parse(Encoding.UTF8.GetBytes(json), "r1");
        Assert.Single(Read(current).Tools);
        Assert.Throws<InvalidDataException>(() => Read(current.Replace("r1", "r2")));
        Assert.Throws<InvalidDataException>(() => Read(current.Replace("stock.read", "stock.read stock.export")));
        Assert.Throws<InvalidDataException>(() => Read(current.Replace("[]", """["removed__tool"]""")));
        Assert.Throws<JsonException>(() => Read(current.Replace("{", "{\"tools\":[],", StringComparison.Ordinal)));
        Assert.Throws<JsonException>(() => Read(current.Replace("{", "{\"other\":true,", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserCallback(bool denied)
    {
        var gateway = new Gateway();
        using var upstream = new HttpClient(gateway) { BaseAddress = Gateway.Origin };
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        string? challenge = null;
        async Task Launch(Uri request, Uri local)
        {
            var q = QueryHelpers.ParseQuery(request.Query);
            Assert.Equal("S256", q["code_challenge_method"].ToString());
            Assert.Equal("http://127.0.0.1:18763/callback", q["redirect_uri"].ToString());
            Assert.True(q.ContainsKey("resource"));
            challenge = q["code_challenge"];
            var state = q["state"].ToString();
            var issuer = Gateway.Issuer;
            Assert.Equal(issuer + "/protocol/openid-connect/auth", request.GetLeftPart(UriPartial.Path));
            Assert.Equal("https://example.invalid/mcp", q["resource"].ToString());
            async Task Send(string query, HttpStatusCode status)
            {
                using var response = await client.GetAsync(local.AbsoluteUri + "?" + query, stop.Token);
                Assert.Equal(status, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
            }
            await Send($"state=other&iss={issuer}&code=ignored", HttpStatusCode.BadRequest);
            await Send($"state={state}&iss=https://other.invalid&code=ignored", HttpStatusCode.BadRequest);
            await Send($"state={state}&code=ignored", HttpStatusCode.BadRequest);
            var result = denied ? "error=access_denied" : "code=accepted";
            await Send($"state={state}&iss={issuer}&{result}", HttpStatusCode.OK);
        }
        var task = new Login(upstream, Policy, Gateway.Issuer).Browser(stop.Token, Launch);
        if (denied)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.False(stop.IsCancellationRequested);
            Assert.Equal(0, gateway.Rotations);
            return;
        }
        Assert.Equal("new", (await task).Access);
        var form = QueryHelpers.ParseQuery(gateway.Refresh);
        Assert.Equal("accepted", form["code"].ToString());
        Assert.True(form.ContainsKey("resource"));
        Assert.Equal(challenge, WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))));
    }

    private sealed class Gateway : HttpMessageHandler
    {
        public int Rotations, Starts, Calls;
        public bool RejectRefresh, Foreign;
        public HttpStatusCode Next = HttpStatusCode.OK;
        public string? Refresh;
        public static readonly Uri Origin = new("https://example.invalid");
        public const string Issuer = "https://sso.example.invalid:9443/realms/team";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var path = request.RequestUri!.AbsolutePath;
            var identity = path.EndsWith("/token", StringComparison.Ordinal) ||
                path.Contains("well-known", StringComparison.Ordinal) && !path.Contains("oauth-protected-resource", StringComparison.Ordinal);
            Assert.Equal(identity ? new Uri(Issuer).Authority : Origin.Authority, request.RequestUri.Authority);
            if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                Assert.Equal(Issuer + "/protocol/openid-connect/token", request.RequestUri.AbsoluteUri);
                Interlocked.Increment(ref Rotations);
                if (RejectRefresh) throw new HttpRequestException();
                Refresh = await request.Content!.ReadAsStringAsync(cancel);
                return Json(new { access_token="new", refresh_token="next", expires_in=600 });
            }
            if (path == "/.well-known/oauth-protected-resource/mcp")
                return Json(new { resource="https://example.invalid/mcp", authorization_servers=new[]{Foreign ? "https://other.invalid" : Issuer},
                    scopes_supported=new[]{"generic.read","order.check"} });
            if (path.Contains("well-known", StringComparison.Ordinal))
                return Json(new { issuer=Issuer, authorization_endpoint=Issuer + "/protocol/openid-connect/auth",
                    token_endpoint=Issuer + "/protocol/openid-connect/token", response_types_supported=new[]{"code"},
                    code_challenge_methods_supported=new[]{"S256"} });
            if (request.Headers.Authorization == null) return new(HttpStatusCode.Unauthorized);
            if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
            var method = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancel)).GetProperty("method").GetString();
            if (method == "initialize")
            {
                var response = Json(new { result=new { protocolVersion="2025-06-18" } });
                response.Headers.Add("Mcp-Session-Id", "upstream-" + Interlocked.Increment(ref Starts));
                return response;
            }
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            Interlocked.Increment(ref Calls);
            var status = Next;
            Next = HttpStatusCode.OK;
            return new(status) { Content = new StringContent("data: {}\n\n") };
        }
        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
    }

    [Theory]
    [InlineData("http://sso.example.invalid/realms/team")]
    [InlineData("https://user@sso.example.invalid/realms/team")]
    [InlineData("https://sso.example.invalid/realms/team?x=1")]
    [InlineData("https://sso.example.invalid/realms/team/")]
    [InlineData("https://sso.example.invalid/realms/../other")]
    public void InvalidIssuerIsRejectedBeforeDiscovery(string issuer)
    {
        using var upstream = new HttpClient(new Gateway()) { BaseAddress = Gateway.Origin };
        Assert.Throws<Rejected>(() => new Login(upstream, Policy, issuer));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Metadata(bool foreign)
    {
        using var upstream = new HttpClient(new Gateway { Foreign = foreign }) { BaseAddress=Gateway.Origin };
        var login = new Login(upstream, Policy, Gateway.Issuer);
        if (foreign) await Assert.ThrowsAsync<Rejected>(() => login.Discover(TestContext.Current.CancellationToken));
        else Assert.Equal("generic.read openid order.check", await login.Discover(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Relay(bool refreshFailure)
    {
        var cancel = TestContext.Current.CancellationToken;
        var gateway = new Gateway { RejectRefresh=refreshFailure };
        using var upstream = new HttpClient(gateway) { BaseAddress=Gateway.Origin };
        var relay = new Bridge(new Login(upstream, Policy, Gateway.Issuer), new("first", "initial", DateTimeOffset.UtcNow), TimeProvider.System);
        await using var app = Loopback.Listen(0);
        app.Run(relay.Handle);
        await app.StartAsync(cancel);
        using var client = new HttpClient(new HttpClientHandler { UseProxy=false }) { BaseAddress=new Uri(app.Urls.Single()) };
        Task<HttpResponseMessage> Rpc(string method, string? name=null) =>
            client.PostAsJsonAsync("/mcp", new { jsonrpc="2.0", method, @params=new { name } }, cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc("initialize")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", relay.Key);
        client.DefaultRequestHeaders.Add("Origin","https://other.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await Rpc("initialize")).StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        Assert.Equal(HttpStatusCode.NotFound, (await Rpc("ping")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Rpc("tools/call","write")).StatusCode);
        var first = await Task.WhenAll(Rpc("initialize"),Rpc("initialize"));
        Assert.Equal(1,gateway.Rotations);
        if (refreshFailure)
        {
            Assert.All(first, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
            Assert.True(relay.Expired);
            return;
        }
        Assert.Contains("resource=https%3A%2F%2Fexample.invalid%2Fmcp",gateway.Refresh);
        var key = first[0].Headers.GetValues("Mcp-Session-Id").Single();
        Assert.DoesNotContain("upstream",key);
        client.DefaultRequestHeaders.Add("Mcp-Session-Id",key);
        gateway.Next = HttpStatusCode.NotFound;
        Assert.Equal(HttpStatusCode.NotFound,(await Rpc("tools/call","once")).StatusCode);
        gateway.Next = HttpStatusCode.NotFound;
        Assert.Equal("data: {}\n\n",await (await Rpc("tools/call","read")).Content.ReadAsStringAsync(cancel));
        Assert.Equal(3,gateway.Starts);
        Assert.Equal(3,gateway.Calls);
        gateway.Next = HttpStatusCode.Forbidden;
        Assert.Equal(HttpStatusCode.Forbidden,(await Rpc("tools/list")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await client.DeleteAsync("/mcp",cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await Rpc("ping")).StatusCode);
        client.DefaultRequestHeaders.Remove("Mcp-Session-Id");
        client.DefaultRequestHeaders.Add("Mcp-Session-Id",first[1].Headers.GetValues("Mcp-Session-Id").Single());
        gateway.Next = HttpStatusCode.Unauthorized;
        Assert.Equal(HttpStatusCode.Unauthorized,(await Rpc("ping")).StatusCode);
        Assert.True(relay.Expired);
    }
}
