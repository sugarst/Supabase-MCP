using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GenericMcp.Tests;

public sealed partial class ReadOnlyHttpIntegrationTests
{
    [Fact]
    public void TelemetryIsOptInAndIndependentOfTheAuditPath()
    {
        var builder = WebApplication.CreateBuilder();
        var count = builder.Services.Count;
        builder.Configuration["Telemetry:Enabled"] = "false";
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://user@collector.invalid";
        builder.Services.AddMcpTelemetry(builder.Configuration, "stock");
        Assert.Equal(count, builder.Services.Count);
        builder.Configuration["Telemetry:Enabled"] = "true";
        Assert.Throws<InvalidOperationException>(() => builder.Services.AddMcpTelemetry(builder.Configuration, "stock"));
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://collector.invalid:4317";
        builder.Services.AddMcpTelemetry(builder.Configuration, "stock");
        Assert.Contains(builder.Services, d => d.ServiceType == typeof(OpenTelemetry.Trace.TracerProvider));
        Assert.Contains(builder.Services, d => d.ServiceType == typeof(OpenTelemetry.Metrics.MeterProvider));
    }

    private sealed class BusinessTransport : HttpMessageHandler
    {
        internal bool Offline;
        internal bool Slow;
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var service = request.RequestUri!.Host;
            var generic = service == "delegation";
            if (generic)
            {
                Assert.Equal("https://delegation:8080/generic", request.RequestUri.ToString());
                Assert.Null(request.Headers.Authorization);
                Assert.Equal("only-for-generic", request.Headers.GetValues("X-Generic-Grant").Single());
                Assert.DoesNotContain(request.Headers, p => p.Key.EndsWith("-Token", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                Assert.Equal($"https://{service}:8443/mcp", request.RequestUri.ToString());
                Assert.Equal("Bearer " + service, request.Headers.Authorization!.ToString());
                Assert.DoesNotContain(request.Headers, p => p.Key.StartsWith("X-", StringComparison.OrdinalIgnoreCase));
            }
            var local = generic ? "get_stock" : "check_stock";
            if (Slow && service == "iris") await Task.Delay(Timeout.Infinite, ct);
            if (Offline && service == "iris") throw new HttpRequestException();
            var rpc = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (!rpc.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            object result;
            var info = new { name = service, version = "1" };
            switch (rpc.GetProperty("method").GetString())
            {
                case "initialize":
                    result = new { protocolVersion = rpc.GetProperty("params").GetProperty("protocolVersion"),
                        capabilities = new { tools = new { } }, serverInfo = info };
                    break;
                case "server/discover":
                    result = new { supportedVersions = new[] { "2026-07-28" }, capabilities = new { tools = new { } },
                        serverInfo = info, ttlMs = 0, cacheScope = "private" };
                    break;
                case "tools/list":
                    result = new { tools = new[] { local, "extra" }.Select(name =>
                        new { name, inputSchema = new { type = "object", properties = new { } } }) };
                    break;
                default:
                    Assert.Equal("tools/call", rpc.GetProperty("method").GetString());
                    Assert.Equal(local, rpc.GetProperty("params").GetProperty("name").GetString());
                    Interlocked.Increment(ref Calls);
                    result = new { content = new[] { new { type = "text", text = service } } };
                    break;
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { jsonrpc = "2.0", id, result }) };
        }
    }

    [Theory]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    public async Task GatewayAdmitsAndRetiresIndependentBackendsAcrossReplicas(string protocolVersion)
    {
        var ct = TestContext.Current.CancellationToken;
        using var rsa = RSA.Create(3072);
        var key = new RsaSecurityKey(rsa) { KeyId = "fixture" };
        var pub = rsa.ExportParameters(false);
        const string issuer = "https://delegation.internal", audience = "https://gateway.internal/mcp";
        var trust = JsonSerializer.SerializeToUtf8Bytes(new { issuer, audience, jwks = new { keys = new[] {
            new { kid = key.KeyId, kty = "RSA", alg = "RS256", use = "sig",
                n = Base64UrlEncoder.Encode(pub.Modulus!), e = "AQAB" } } } });
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var backend = new BusinessTransport();
            async Task<WebApplication> Replica()
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                Aggregation.Register(builder.Services);
                builder.Services.AddHttpClient("mcp-backend").ConfigurePrimaryHttpMessageHandler(() => backend);
                var app = builder.Build();
                new Aggregation(dir.FullName, trust).Map(app);
                await app.StartAsync(ct);
                return app;
            }
            static HttpClient Client(WebApplication app)
            {
                var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
                client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
                client.DefaultRequestHeaders.Add("X-iris-Token", "Bearer iris");
                client.DefaultRequestHeaders.Add("X-orchid-Token", "Bearer orchid");
                client.DefaultRequestHeaders.Add("X-Generic-Grant", "only-for-generic");
                return client;
            }
            await using var first = await Replica();
            using var a = Client(first);
            var http = a;
            async Task<string> Stage(int revision, params string[] services)
            {
                var rules = services.Select(service => new { service, tool = service + "__check_stock",
                    target = "get_stock", audience = service + "-mcp", scope = service + ".check" });
                var direct = new[] { new { tool = "generic__get_stock", scopes = new[] { "generic.read" } } };
                var policy = JsonSerializer.Serialize(new { releaseId = "test", revision, direct, rules });
                const string projection = """{"releaseId":"test"}""";
                File.WriteAllText(Path.Combine(dir.FullName, "delegation.json"), policy);
                File.WriteAllText(Path.Combine(dir.FullName, "generic.json"), projection);
                for (var attempt = 0; ; attempt++)
                {
                    using var response = await http.GetAsync("/ready", ct);
                    if (response.Headers.GetValues("X-Catalog-Staged-Policy").Single() == Hash(policy)) break;
                    Assert.True(attempt < 80);
                    await Task.Delay(25, ct);
                }
                return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = issuer, Audience = audience, Expires = DateTime.UtcNow.AddSeconds(45),
                    SigningCredentials = new(key,"RS256"), TokenType = "at+jwt",
                    Claims = new Dictionary<string,object>
                    {
                        ["sub"] = "actor", ["scope"] = "generic.read iris.check orchid.check", ["pilot"] = "enabled",
                        ["catalog_policy"] = Hash(policy), ["catalog_projection"] = Hash(projection),
                        ["catalog_revision"] = revision, ["catalog_epoch"] = revision,
                        ["generic_tools"] = revision == 5 ? new[] { "get_stock" } : Array.Empty<string>(),
                        ["business_tools"] = services.Select(s => s + "__check_stock").ToArray()
                    }
                });
            }
            async Task<string[]> List()
            {
                using var reply = await RequestAsync(http, "tools/list", ct);
                using var doc = await ParseAsync(reply, ct);
                return doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                    .Select(t => t.GetProperty("name").GetString()!).ToArray();
            }
            http.DefaultRequestHeaders.Authorization = new("Bearer", await Stage(1));
            using var init = await RequestAsync(http, "initialize", ct, new { protocolVersion,
                clientInfo = new { name = "fixture", version = "1" }, capabilities = new { } });
            using var negotiated = await ParseAsync(init, ct);
            Assert.Equal(protocolVersion, negotiated.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
            Assert.False(init.Headers.Contains("mcp-session-id"));
            a.DefaultRequestHeaders.Add("mcp-protocol-version", protocolVersion);
            await using var second = await Replica();
            using var b = Client(second);
            b.DefaultRequestHeaders.Add("mcp-protocol-version", protocolVersion);
            b.DefaultRequestHeaders.Authorization = a.DefaultRequestHeaders.Authorization;
            http = b;
            Assert.Empty(await List());
            b.DefaultRequestHeaders.Add("mcp-session-id", "external");
            using (var bad = await RequestAsync(b, "tools/list", ct))
                Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            b.DefaultRequestHeaders.Remove("mcp-session-id");
            http = a;
            var single = await Stage(2, "iris");
            http.DefaultRequestHeaders.Authorization = new("Bearer", single);
            Assert.Equal(["iris__check_stock"], await List());
            using (var early = await RequestAsync(http, "tools/call", ct, new { name = "orchid__check_stock", arguments = new { } }))
            using (var refusal = await ParseAsync(early, ct))
                Assert.True(IsError(refusal.RootElement));
            using (var viaFirst = await RequestAsync(a, "tools/call", ct,
                new { name = "iris__check_stock", arguments = new { } }))
            using (var response = await ParseAsync(viaFirst, ct))
                Assert.Contains("iris", response.RootElement.GetRawText());
            Assert.Equal(1, backend.Calls);
            backend.Calls = 0;
            b.DefaultRequestHeaders.Authorization = a.DefaultRequestHeaders.Authorization;
            http = b;
            Assert.Equal(["iris__check_stock"], await List());
            await first.StopAsync(ct);
            var both = await Stage(3, "iris", "orchid");
            http.DefaultRequestHeaders.Authorization = new("Bearer", both);
            Assert.Equal(["iris__check_stock","orchid__check_stock"], await List());
            http.DefaultRequestHeaders.Remove("X-iris-Token");
            Assert.Equal(["orchid__check_stock"], await List());
            using (var missing = await RequestAsync(http, "tools/call", ct, new { name = "iris__check_stock", arguments = new { } }))
            using (var refusal = await ParseAsync(missing, ct))
                Assert.True(IsError(refusal.RootElement));
            Assert.Equal(0, backend.Calls);
            http.DefaultRequestHeaders.Add("X-iris-Token", "Bearer iris");
            backend.Slow = true;
            Assert.Equal(["orchid__check_stock"], await List().WaitAsync(TimeSpan.FromSeconds(7), ct));
            backend.Slow = false;
            backend.Offline = true;
            Assert.Equal(["orchid__check_stock"], await List());
            using var call = await RequestAsync(http, "tools/call", ct, new { name = "orchid__check_stock", arguments = new { } });
            using var result = await ParseAsync(call, ct);
            Assert.Contains("orchid", result.RootElement.GetRawText());
            http.DefaultRequestHeaders.Authorization = new("Bearer", await Stage(4,"iris"));
            backend.Offline = false;
            Assert.Equal(["iris__check_stock"], await List());
            using var denied = await RequestAsync(http, "tools/call", ct, new { name = "orchid__check_stock", arguments = new { } });
            using var error = await ParseAsync(denied, ct);
            Assert.True(IsError(error.RootElement));
            Assert.Equal(1, backend.Calls);
            http.DefaultRequestHeaders.Authorization = new("Bearer", both);
            using var stale = await RequestAsync(http, "tools/list", ct);
            Assert.False(stale.IsSuccessStatusCode);
            http.DefaultRequestHeaders.Authorization = new("Bearer", await Stage(5));
            Assert.Equal(["generic__get_stock"], await List());
            using var read = await RequestAsync(http, "tools/call", ct, new { name = "generic__get_stock", arguments = new { } });
            using var payload = await ParseAsync(read, ct);
            Assert.Contains("delegation", payload.RootElement.GetRawText());
            Assert.Equal(2, backend.Calls);
        }
        finally { dir.Delete(true); }
    }
}
