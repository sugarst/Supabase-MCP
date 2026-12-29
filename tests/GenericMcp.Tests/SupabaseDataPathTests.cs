using System.Net;
using System.Text;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Host;
using GenericMcp.Tools.Generated.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

public sealed class SupabaseDataPathTests
{
    [Theory]
    [InlineData(false, "/healthz", 503, 200, 0)]
    [InlineData(true, "/mcp", 503, 200, 0)]
    [InlineData(true, "/healthz", 200, 200, 1)]
    [InlineData(true, "/healthz", 503, 503, 1)]
    [InlineData(true, "/healthz", 302, 503, 1)]
    [InlineData(true, "/healthz", -1, 503, 1)]
    [InlineData(true, "/healthz", -2, 503, 1)]
    public async Task OnlyLocalReadinessRequiresAHealthySidecar(bool sidecar, string path, int status,
        int expected, int calls)
    {
        using var probe = new ReadyHandler(status);
        await using var services = new ServiceCollection().AddSingleton<IHttpClientFactory>(probe).BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UsePostgrestReadiness(sidecar);
        app.Run(ctx =>
        {
            ctx.Response.Headers["X-Catalog-Test"] = "active";
            return Task.CompletedTask;
        });
        var context = new DefaultHttpContext { RequestAborted = TestContext.Current.CancellationToken };
        context.Request.Path = path;
        context.Request.Headers.Authorization = "Bearer test";
        await app.Build()(context);
        Assert.Equal(expected, context.Response.StatusCode);
        Assert.Equal(expected == 200, context.Response.Headers.ContainsKey("X-Catalog-Test"));
        Assert.Equal(calls, probe.Calls);
    }

    private sealed class ReadyHandler(int status) : HttpMessageHandler, IHttpClientFactory
    {
        internal int Calls { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(PostgrestReadiness.ClientName, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(HttpMethod.Head, request.Method);
            Assert.Equal("http://127.0.0.1:3001/ready", request.RequestUri!.AbsoluteUri);
            Assert.Empty(request.Headers);
            return status switch
            {
                -1 => throw new HttpRequestException(),
                -2 => throw new TaskCanceledException(),
                _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status))
            };
        }
    }

    [Fact]
    public async Task InsertUsesDatabaseDefaultsAndPatchOmitsUnspecifiedColumns()
    {
        using var handler = new BodyRecorder();
        using var http = new HttpClient(handler);
        var gateway = new SupabaseTableGateway(Provider(http));
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        await gateway.InsertAsync(new OrdersRow { UserId = id, Amount = 0 }, "user-token", ct);
        var insert = handler.Body;
        Assert.Equal(id, insert.GetProperty("user_id").GetGuid());
        Assert.Equal(0, insert.GetProperty("amount").GetDecimal());
        Assert.Equal(2, insert.EnumerateObject().Count());
        await gateway.UpdateAsync(new OrdersRow { Id = id, Status = "paid" },
            t => t.Filter("id", Supabase.Postgrest.Constants.Operator.Equals, id), "user-token", ct);
        Assert.Equal("paid", handler.Body.GetProperty("status").GetString());
        Assert.Single(handler.Body.EnumerateObject());
        Assert.Contains(id.ToString(), handler.Url);
    }

    [Fact]
    public async Task FunctionSendsUserTokenAndJsonBodySeparately()
    {
        using var handler = new BodyRecorder();
        using var http = new HttpClient(handler);
        var gateway = new SupabaseFunctionsGateway(Provider(http));
        await gateway.InvokeAsync("whoami", """{"probe":"test"}""", "user-token", TestContext.Current.CancellationToken);
        Assert.Equal("test", handler.Body.GetProperty("probe").GetString());
        Assert.EndsWith("/functions/v1/whoami", handler.Url);
    }

    [Fact]
    public async Task SidecarIsUsedOnlyForDataAndNeverChangesTheUserBearer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var handler = new BodyRecorder();
        using var http = new HttpClient(handler);
        var provider = Provider(http, sidecar: true);
        await new SupabaseTableGateway(provider).InsertAsync(new OrdersRow { Amount = 2 }, "user-token", ct);
        Assert.Equal("http://127.0.0.1:3000/orders", new Uri(handler.Url).GetLeftPart(UriPartial.Path));
        await new SupabasePostgrestGateway(provider).RpcAsync("mcp_select_rows",
            new Dictionary<string, object> { ["p_spec"] = new { table = "orders" } }, "user-token", ct);
        Assert.Equal("http://127.0.0.1:3000/rpc/mcp_select_rows", new Uri(handler.Url).GetLeftPart(UriPartial.Path));
        await new SupabaseFunctionsGateway(provider).InvokeAsync("hello", "{}", "user-token", ct);
        Assert.Equal("https://project.example.com/functions/v1/hello", handler.Url);
    }

    private static SupabaseClientProvider Provider(HttpClient http, bool sidecar = false) => new(Options.Create(new SupabaseOptions
    {
        UsePostgrestSidecar = sidecar,
        Url = "https://project.example.com",
        PublishableKey = "sb_publishable_test-key"
    }), new ClientFactory(http));

    private sealed class BodyRecorder : HttpMessageHandler
    {
        public JsonElement Body { get; private set; }
        public string Url { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer user-token", request.Headers.Authorization?.ToString());
            Url = request.RequestUri!.ToString();
            Body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task TypedReadSendsPublishableKeyAndSeparateUserBearer()
    {
        const string publishableKey = "sb_publishable_test-key";
        const string userToken = "verified-user-token";
        using var handler = new RecordingPostgrest(publishableKey, userToken);
        using var http = new HttpClient(handler);
        var provider = new SupabaseClientProvider(Options.Create(new SupabaseOptions
        {
            Url = "https://project.example.com",
            PublishableKey = publishableKey
        }), new ClientFactory(http));
        var gateway = new SupabaseTableGateway(provider);

        var rows = await gateway.GetAsync<OrdersRow>(table => table.Limit(1), userToken, TestContext.Current.CancellationToken);

        Assert.Empty(rows);
        Assert.Equal(1, handler.Requests);
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(SupabaseClientProvider.HttpClientName, name);
            return client;
        }
    }

    private sealed class RecordingPostgrest(string publishableKey, string userToken) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal("/rest/v1/orders", request.RequestUri!.AbsolutePath);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(publishableKey, Assert.Single(request.Headers.GetValues("apikey")));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(userToken, request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            });
        }
    }
}
