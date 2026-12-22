using System.Net;
using System.Text;
using GenericMcp.Core;
using GenericMcp.Host;
using GenericMcp.Tools.Generated.Models;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

public sealed class SupabaseDataPathTests
{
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
            AnonKey = publishableKey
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
