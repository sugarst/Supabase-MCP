using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GenericMcp.Delegation;
using static GenericMcp.Delegation.Tests.HttpFixture;

namespace GenericMcp.Delegation.Tests;

public sealed partial class HttpContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalTransportSurvivesReplicaSwitchAndClosesLocally(bool native)
    {
        await using var a = await Start(native: native);
        if (!native) await Post(a, "/link", LinkBody, 204);
        await using var b = await Start(previous: a, native: native);
        using var init = await a.SendMcp(Init, null);
        init.EnsureSuccessStatusCode();
        var handle = init.Headers.GetValues("mcp-session-id").Single();
        var ping = new { jsonrpc = "2.0", id = 4, method = "ping" };
        var notify = new { jsonrpc = "2.0", method = "notifications/initialized" };
        using var missing = await b.SendMcp(ping, null);
        Assert.Equal(400, (int)missing.StatusCode);
        using var early = await b.SendMcp(ping, handle);
        Assert.Equal(400, (int)early.StatusCode);
        using var bad = await b.SendMcp(notify, handle, "2025-06-18");
        Assert.Equal(400, (int)bad.StatusCode);
        using var ready = await b.SendMcp(notify, handle);
        Assert.Equal(202, (int)ready.StatusCode);
        Assert.Equal(0, b.Forwarded);
        using var reply = await b.SendMcp(ping, handle);
        reply.EnsureSuccessStatusCode();
        Assert.False(reply.Headers.Contains("mcp-session-id"));
        using var get = await b.Client.GetAsync("/mcp", Ct);
        Assert.Equal(405, (int)get.StatusCode);
        a.Client.DefaultRequestHeaders.Add("mcp-session-id", handle);
        using var closed = await a.Client.DeleteAsync("/mcp", Ct);
        Assert.Equal(204, (int)closed.StatusCode);
        using var stale = await b.SendMcp(ping, handle);
        Assert.Equal(404, (int)stale.StatusCode);
        Assert.Equal(1, b.Forwarded);
    }

    [Fact]
    public async Task TransportHandlesAreIndependentAndUpstreamMissCannotTriggerReplay()
    {
        await using var f = await Start();
        await Post(f, "/link", LinkBody, 204);
        f.GatewayContent = () => new StringContent(InitResult, Encoding.UTF8, "application/json");
        using var first = await f.SendMcp(Init, null);
        using var second = await f.SendMcp(Init, null);
        var a = first.Headers.GetValues("mcp-session-id").Single();
        var b = second.Headers.GetValues("mcp-session-id").Single();
        Assert.NotEqual(a, b);
        using var end = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        end.Headers.Add("mcp-session-id", a);
        using var closed = await f.Client.SendAsync(end, Ct);
        Assert.Equal(204, (int)closed.StatusCode);
        var notify = new { jsonrpc = "2.0", method = "notifications/initialized" };
        using var denied = await f.SendMcp(notify, a);
        Assert.Equal(404, (int)denied.StatusCode);
        using var ready = await f.SendMcp(notify, b);
        Assert.Equal(202, (int)ready.StatusCode);
        f.GatewayStatus = System.Net.HttpStatusCode.NotFound;
        using var miss = await f.SendMcp(new { jsonrpc = "2.0", id = 4, method = "ping" }, b);
        Assert.Equal(502, (int)miss.StatusCode);
        f.Client.DefaultRequestHeaders.Add("last-event-id", "not-supported");
        using var resume = await f.SendMcp(notify, b);
        Assert.Equal(400, (int)resume.StatusCode);
        Assert.Equal(3, f.Forwarded);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-32600}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":2,"result":{"protocolVersion":"2025-11-25"}}""")]
    public async Task InvalidHandshakeCannotOpenTransport(string json)
    {
        await using var f = await Start();
        await Post(f, "/link", LinkBody, 204);
        f.GatewayContent = () => new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await f.SendMcp(Init, null);
        Assert.Equal(502, (int)response.StatusCode);
        Assert.False(response.Headers.Contains("mcp-session-id"));
    }

    private static object Call(string name, object arguments) =>
        new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name, arguments } };

    [Theory]
    [InlineData(202, "2025-11-25")]
    [InlineData(200, "2025-06-18")]
    public async Task InconsistentUpstreamCannotIssueHandle(int status, string protocol)
    {
        await using var f = await Start();
        await Post(f, "/link", LinkBody, 204);
        f.GatewayProtocol = protocol;
        f.GatewayStatus = (System.Net.HttpStatusCode)status;
        using var response = await f.SendMcp(Init, null);
        Assert.Equal(502, (int)response.StatusCode);
        Assert.False(response.Headers.Contains("mcp-session-id"));
    }

    private static async Task Post(HttpFixture f, string path, object body, int expected)
    {
        using var response = path == "/mcp" && body != Init ? await f.SendMcp(body, ExistingHandle)
            : await f.Client.PostAsJsonAsync(path, body, Ct);
        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RotationRequiresRenewalAndSameActiveSession(bool renew)
    {
        if (!renew)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Start(false));
            return;
        }
        await using var f = await Start();
        await Post(f, "/link", LinkBody, 204);
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", "refreshed");
        await Post(f, "/mcp", Init, 200);
        f.Sid = "unrelated";
        await Post(f, "/mcp", Init, 403);
        f.Sid = "login";
        f.Active = false;
        await Post(f, "/mcp", Init, 403);
        f.Active = true;
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", "alice");
        using var logout = await f.Client.DeleteAsync("/session", Ct);
        Assert.Equal(204, (int)logout.StatusCode);
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", "refreshed");
        await Post(f, "/mcp", Init, 403);
    }

    [Fact]
    public async Task SharedStateDistinguishesSingleLogoutFromFullUnlink()
    {
        await using var a = await Start();
        await using var b = await Start(previous: a);
        await Post(a, "/link", LinkBody, 204);
        await Post(b, "/mcp", Init, 200);
        await Post(b, "/link", LinkBody, 409);
        b.Sid = "second-login";
        await Post(b, "/link", LinkBody, 204);
        a.Sid = b.Sid;
        using var logout = await a.Client.DeleteAsync("/session", Ct);
        Assert.Equal(204, (int)logout.StatusCode);
        await Post(b, "/mcp", Init, 403);
        b.Sid = "login";
        await Post(b, "/mcp", Init, 200);
        await Post(a, "/link", LinkBody, 204);
        using var unlink = await b.Client.DeleteAsync("/link", Ct);
        Assert.Equal(204, (int)unlink.StatusCode);
        await Post(a, "/mcp", Init, 403);
        await Post(b, "/mcp", Init, 403);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("account")]
    public async Task LostRefreshResponseRequiresNewLink(string stage)
    {
        await using var f = await Start();
        var now = DateTimeOffset.UtcNow;
        f.Clock.Fixed = now;
        f.DataLifetime = 80;
        await Post(f, "/link", LinkBody, 204);
        f.Clock.Fixed = now.AddSeconds(20);
        if (stage == "refresh") f.OnRefresh = () => throw new HttpRequestException();
        else f.OnAccount = () => throw new TaskCanceledException();
        await Post(f, "/mcp", Init, 503);
        f.OnRefresh = f.OnAccount = null;
        await Post(f, "/mcp", Init, 403);
        Assert.Equal(1, f.Refreshes);
        Assert.Equal(0, f.Forwarded);
        Assert.Equal(0, f.Reservations);
        await Post(f, "/link", LinkBody, 204);
        await Post(f, "/mcp", Init, 200);
    }

    [Fact]
    public async Task PublicHttpContract()
    {
        await using var f = await Start();
        var file = Path.Combine(AppContext.BaseDirectory, "entry-contract.json");
        var cases = JsonSerializer.Deserialize<JsonElement[]>(await File.ReadAllTextAsync(file, Ct))!;
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            using var req = new HttpRequestMessage(new HttpMethod(c.Text("method") ?? "POST"), c.Need("path"));
            f.Client.DefaultRequestHeaders.Authorization = c.Text("token") == "anonymous"
                ? null : new("Bearer", c.Text("token") ?? "alice");
            if (c.Field("headers").ValueKind == JsonValueKind.Object)
                foreach (var h in c.Field("headers").EnumerateObject()) req.Headers.Add(h.Name, h.Value.GetString());
            if (req.Method == HttpMethod.Post)
            {
                object body = c.Text("body") switch
                {
                    "credentials" => LinkBody,
                    "badProof" => new { email = LinkBody.email, password = "invalid", reverify = true },
                    "empty" => new { },
                    "oversize" => new { pad = new string('a', 65536) },
                    _ => c.Text("tool") is string tool ? Call(tool, new { }) : Init
                };
                if (c.Text("tool") != null) req.Headers.Add("mcp-session-id", ExistingHandle);
                req.Content = new StringContent(c.Text("raw") ?? JsonSerializer.Serialize(body), Encoding.UTF8,
                    c.Text("type") ?? "application/json");
            }
            using var response = await f.Client.SendAsync(req, Ct);
            Assert.True((int)response.StatusCode == c.Field("status").GetInt32(), $"{c} got {response.StatusCode}");
            if (c.Text("body") != "stream") continue;
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.StartsWith("mcp_s1_", response.Headers.GetValues("mcp-session-id").Single());
            Assert.False(response.Headers.Contains("X-Internal"));
            Assert.Equal("data: " + InitResult + "\n\n", await response.Content.ReadAsStringAsync(Ct));
        }
    }

    [Fact]
    public async Task ClientCancellationReachesUpstreamAndNextRequestSucceeds()
    {
        await using var f = await Start();
        await Post(f, "/link", LinkBody, 204);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.OnForward = async ct =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { if (ct.IsCancellationRequested) stopped.TrySetResult(); }
        };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pending = f.Client.PostAsJsonAsync("/mcp", Init, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        f.OnForward = _ => throw new TaskCanceledException();
        await Post(f, "/mcp", Init, 503);
        f.OnForward = null;
        await Post(f, "/mcp", Init, 200);
    }

    private static async Task Denied(Func<Task<string>> redeem) =>
        Assert.Equal(403, (await Assert.ThrowsAsync<Rejected>(redeem)).Status);

    [Fact]
    public async Task CatalogSnapshotRequiresEntryScopeAndChecksEveryReadAtBothBoundaries()
    {
        await using var f = await Start();
        f.Scope = "order.check";
        await Post(f, "/link", LinkBody, 403);
        f.Scope = "generic.read";
        await Post(f, "/link", LinkBody, 204);
        foreach (var name in HttpFixture.Reads)
        {
            await Post(f, "/mcp", Call("generic__" + name, new { }), 200);
            Assert.Equal("data-only", await f.Redeem(Call(name, new { }), peer: "gateway"));
            Assert.True(f.LastReadOnly);
        }
        var check = Call("order__check_order", new { orderId = Guid.NewGuid(), expectedStatus = "paid" });
        await Post(f, "/mcp", check, 403);
        f.Scope += " order.check";
        f.Pilot = false;
        await Post(f, "/mcp", check, 403);
        f.Pilot = true;
        await Post(f, "/mcp", check, 200);
        await Post(f, "/mcp", Call("generic__get_unregistered", new { }), 403);
    }

    [Fact]
    public async Task TicketBindsWorkloadSubjectToolAndResourceAndCanBeConsumedOnlyOnce()
    {
        await using var f = await Start();
        var id = Guid.NewGuid();
        var read = Call("get_orders", new { id });
        await Post(f, "/link", LinkBody, 204);
        await Post(f, "/mcp", Call("order__check_order", new { orderId = id }), 200);
        await Denied(() => f.Redeem(read, peer: "other"));
        await Denied(() => f.Redeem(read, key: new string('a', 64)));
        await Denied(() => f.Redeem(read, subject: "other"));
        await Denied(() => f.Redeem(Call("list_orders", new { id })));
        await Denied(() => f.Redeem(Call("get_orders", new { id = Guid.NewGuid() })));
        Assert.Equal("data-only", await f.Redeem(read));
        Assert.True(f.LastReadOnly);
        await Denied(() => f.Redeem(read));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("inactive")]
    [InlineData("sid")]
    [InlineData("tenant")]
    [InlineData("scope")]
    [InlineData("logout")]
    public async Task OutstandingTicketRechecksLiveIdentity(string change)
    {
        await using var f = await Start();
        var id = Guid.NewGuid();
        await Post(f, "/link", LinkBody, 204);
        await Post(f, "/mcp", Call("order__check_order", new { orderId = id }), 200);
        switch (change)
        {
            case "expired": f.Expired = true; break;
            case "inactive": f.Active = false; break;
            case "sid": f.Sid = "new"; break;
            case "tenant": f.Tenant = "south"; break;
            case "scope": f.Scope = "generic.read"; break;
            case "logout":
                using (var r = await f.Client.DeleteAsync("/session", Ct)) Assert.Equal(204, (int)r.StatusCode);
                break;
        }
        await Denied(() => f.Redeem(Call("get_orders", new { id })));
    }

    [Fact]
    public async Task GovernedCatalogRefusesWritesEvenWithMirroredHeadersAndConfirmation()
    {
        const string version = "2026-07-28";
        const string name = "generic__update_orders";
        static object Write(string tool, bool ok = true, string state = "original") =>
            new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new
            {
                name = tool, arguments = new { status = "paid" }, requestState = state,
                inputResponses = new { ok }, _meta = new Dictionary<string,string>
                    { ["io.modelcontextprotocol/protocolVersion"] = version }
            } };
        await using var f = await Start();
        await Post(f, "/link", LinkBody, 204);
        await Post(f, "/mcp", Write(name), 403);
        f.Writer = true;
        await Post(f, "/mcp", Write(name), 403);
        var headers = f.Client.DefaultRequestHeaders;
        headers.Add("mcp-method", "tools/call");
        headers.Add("mcp-protocol-version", version);
        headers.Add("mcp-name", "generic__delete_orders");
        await Post(f, "/mcp", Write(name), 400);
        Assert.Equal(0, f.Forwarded);
        headers.Remove("mcp-name");
        headers.Add("mcp-name", name);
        await Post(f, "/mcp", Write(name), 400);
        headers.Remove("mcp-protocol-version");
        headers.Add("mcp-protocol-version", "2025-11-25");
        await Post(f, "/mcp", Write(name), 403);
        Assert.Equal(0, f.Forwarded);
    }
}
