using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using Microsoft.Extensions.Logging.Abstractions;
using BusinessMcp;

namespace OrderMcp.Tests;

public class BoundaryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string RandomKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return send(request, ct);
        }
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://test.invalid/mcp") };
    }

    private static AuthenticatedPrincipal User(string? grant) => new(Guid.NewGuid().ToString(), null,
        new HashSet<string>(), "private-user-token",
        new ClaimsPrincipal(new ClaimsIdentity(grant is null ? [] : new[] { new Claim("order_grant", grant) })));

    [Fact]
    public async Task MissingGrantNeverContactsBackend()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException());
        using var http = handler.CreateClient("orders");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new SingleReadClient(http, OrderCatalog.Policy).GetAsync(User(null), Guid.NewGuid(), Token));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task BackendDenialNeverFallsBackToUserBearer()
    {
        var grant = RandomKey();
        var user = User(grant);
        using var handler = new Handler((request, _) =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Equal(grant, Assert.Single(request.Headers.GetValues("X-Order-Grant")));
            Assert.Equal(user.UserId, Assert.Single(request.Headers.GetValues("X-Order-Subject")));
            Assert.Equal("/mcp", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        });
        using var http = handler.CreateClient("orders");
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new SingleReadClient(http, OrderCatalog.Policy).GetAsync(user, Guid.NewGuid(), Token));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CancellationStopsPendingRequest()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var handler = new Handler(async (_, ct) =>
        {
            cancel.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        });
        using var http = handler.CreateClient("orders");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SingleReadClient(http, OrderCatalog.Policy).GetAsync(User(RandomKey()), Guid.NewGuid(), cancel.Token));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AuditSendsOnlyAllowlistedFields(bool success, bool legacy)
    {
        var key = RandomKey();
        var record = new AuditRecord("check_order", "private-actor", "private-tenant", "private-params",
            success, 10, success ? null : "denied", DateTimeOffset.UtcNow)
            { TraceId = new string('a', 32), SpanId = new string('b', 16) };
        using var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal(legacy ? "/internal/order-audit" : "/internal/order-audit/check_order", request.RequestUri!.AbsolutePath);
            Assert.Equal(key, request.Headers.Authorization!.Parameter);
            var body = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("private-", body);
            Assert.DoesNotContain(key, body);
            var sent = JsonSerializer.Deserialize<ReadAuditResult>(body)!;
            Assert.Equal(record.CallId, sent.CallId);
            Assert.Equal(success ? "ok" : "denied", sent.Outcome);
            Assert.Matches("^[a-f0-9]{64}$", sent.ActorRef);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var sink = new WorkloadAuditSink(handler, new LoggingAuditSink(NullLogger<LoggingAuditSink>.Instance), OrderCatalog.Policy, key, legacy);
        await sink.WriteAsync(record, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sink.WriteAsync(record with { ToolName = "other" }, Token));
        Assert.Equal(1, handler.Calls);
    }
}
