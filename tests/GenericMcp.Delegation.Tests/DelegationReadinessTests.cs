using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed class DelegationReadinessTests
{
    private static async Task Probe(HttpFixture f, HttpStatusCode expected)
    {
        using var response = await f.Client.GetAsync("/healthz", Ct);
        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
        if (expected == HttpStatusCode.NoContent) Assert.True(response.Headers.Contains("X-Test-Catalog"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentProbesShareOneColdRetryWithoutUpstreamBusinessCalls(bool native)
    {
        var calls = new ConcurrentQueue<string>();
        await using var f = await Start(native: native, configure: host => host.OnIdentity = (req, _) =>
        {
            calls.Enqueue(req.RequestUri!.AbsolutePath);
            return Task.FromResult<HttpResponseMessage?>(calls.Count == 1 ? new(HttpStatusCode.ServiceUnavailable) : null);
        });
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Probe(f, HttpStatusCode.NoContent)));
        string[] expected = native
            ? ["/.well-known/jwks.json", "/.well-known/jwks.json"]
            : ["/realms/fixture/protocol/openid-connect/token", "/realms/fixture/protocol/openid-connect/token",
               "/admin/realms/fixture/events/config", "/admin/realms/fixture/admin-events"];
        Assert.Equal(expected, calls.ToArray());
        Assert.Empty(f.Queries);
        Assert.Equal(0, f.Forwarded);
        f.Status = null;
        await Probe(f, HttpStatusCode.ServiceUnavailable);
        f.Status = new(2, []);
        await Probe(f, HttpStatusCode.NoContent);
        if (!native)
        {
            f.Clock.Fixed = DateTimeOffset.UtcNow.AddSeconds(61);
            await Probe(f, HttpStatusCode.ServiceUnavailable);
        }
        Assert.Equal(expected, calls.ToArray());
    }

    [Fact]
    public async Task ProbeTimeoutDoesNotCancelWorkerOrAdmitTraffic()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var f = await Start(configure: host => host.OnIdentity = async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(ct);
            return null;
        });
        await Probe(f, HttpStatusCode.ServiceUnavailable);
        using var blocked = await f.Client.GetAsync("/mcp", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        Assert.Equal(1, calls);
        release.SetResult();
        await Probe(f, HttpStatusCode.NoContent);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("native_ready")]
    [InlineData("keys")]
    [InlineData("pat_keys")]
    [InlineData("portal_keys")]
    public async Task NativeChecksRemainLiveAfterStartup(string operation)
    {
        await using var f = await Start(native: true);
        f.FailedCheck = operation;
        await Probe(f, HttpStatusCode.ServiceUnavailable);
        f.FailedCheck = null;
        await Probe(f, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task BackgroundRecoveryRechecksCatalogAndNeverExtendsStaleHistoryOnFailure()
    {
        await using var f = await Start(configure: host =>
        {
            host.Clock.ControlIntervals = true;
            host.Clock.Fixed = DateTimeOffset.UtcNow;
            host.Status = null;
        });
        await Probe(f, HttpStatusCode.ServiceUnavailable);
        f.Status = new(1, []);
        await f.Clock.AdvanceInterval();
        await Probe(f, HttpStatusCode.NoContent);
        f.OnIdentity = (_, _) => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.ServiceUnavailable));
        f.Clock.Fixed = f.Clock.Fixed!.Value.AddSeconds(59);
        await f.Clock.AdvanceInterval();
        await Probe(f, HttpStatusCode.NoContent);
        f.Clock.Fixed = f.Clock.Fixed.Value.AddSeconds(1);
        await Probe(f, HttpStatusCode.ServiceUnavailable);
        f.OnIdentity = null;
        await f.Clock.AdvanceInterval();
        await Probe(f, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task InvalidReaderDoesNotTriggerProbeDrivenRetries()
    {
        int calls = 0;
        await using var f = await Start(configure: host => host.OnIdentity = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.Forbidden));
        });
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Probe(f, HttpStatusCode.ServiceUnavailable)));
        Assert.Equal(1, calls);
        Assert.Equal(0, f.Forwarded);
    }

    [Fact]
    public void OnlyTransientFailuresUseBoundedStartupBackoff()
    {
        static (bool Fast, TimeSpan Delay) Retry(Exception ex, int attempt = 1, double seconds = 0, bool fast = true) =>
            DelegationReadiness.Retry(ex, attempt, TimeSpan.FromSeconds(seconds), fast);

        var connection = new HttpRequestException(HttpRequestError.ConnectionError);
        foreach (var (n, minimum) in new[] { (1, 250), (2, 500), (3, 1000), (4, 2000), (50, 2000) })
        {
            var plan = Retry(connection, n);
            Assert.True(plan.Fast);
            Assert.InRange(plan.Delay.TotalMilliseconds, minimum, minimum + 99);
        }
        Assert.False(Retry(connection, seconds: 29.9).Fast);
        Assert.False(Retry(connection, fast: false).Fast);
        Assert.True(Retry(new TimeoutException()).Fast);
        Assert.False(Retry(new HttpRequestException(HttpRequestError.ConnectionError, null, new AuthenticationException())).Fast);
        Assert.False(Retry(new Rejected(503)).Fast);
        foreach (int code in new[] { 400, 401, 403, 404, 429, 500, 408, 502, 503, 504 })
            Assert.Equal(code is 408 or 502 or 503 or 504, Retry(new HttpRequestException(null, null, (HttpStatusCode)code)).Fast);

        var clock = new TestClock { Fixed = DateTimeOffset.UnixEpoch };
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
        Assert.Equal((true, TimeSpan.FromSeconds(4)), Retry(new IdentityResponseError(response, clock)));
        response.Headers.RetryAfter = new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(45));
        Assert.Equal((false, TimeSpan.FromSeconds(45)), Retry(new IdentityResponseError(response, clock)));
    }
}
