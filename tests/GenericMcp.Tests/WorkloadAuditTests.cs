using System.Net;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using BusinessMcp;
using GenericMcp.Core.Auditing;
using Microsoft.Extensions.Logging.Abstractions;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

public sealed class WorkloadAuditTests
{
    [Fact]
    public void ProjectedVerifierFollowsSecretRotationAndChecksExactBytes()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "order");
            var first = new string('a', 64);
            var second = new string('b', 64);
            if (!OperatingSystem.IsWindows())
            {
                // Match kubelet's key -> ..data/key -> version/key projection.
                Directory.CreateDirectory(Path.Combine(dir.FullName, "v1"));
                Directory.CreateDirectory(Path.Combine(dir.FullName, "v2"));
                File.WriteAllText(Path.Combine(dir.FullName, "v1", "order"), first);
                File.WriteAllText(Path.Combine(dir.FullName, "v2", "order"), second);
                var data = Path.Combine(dir.FullName, "..data");
                Directory.CreateSymbolicLink(data, "v1");
                File.CreateSymbolicLink(path, "..data/order");
                Assert.Equal(first, CatalogVerifiers.Load(dir.FullName, ["order"])["order"]);
                Directory.Delete(data);
                Directory.CreateSymbolicLink(data, "v2");
            }
            else File.WriteAllText(path, second);
            Assert.Equal(second, CatalogVerifiers.Load(dir.FullName, ["order"])["order"]);
            foreach (var invalid in new[] { second[..63], second + "\n", second.ToUpperInvariant(), "\uFEFF" + second })
            {
                File.WriteAllText(path, invalid);
                Assert.Throws<InvalidDataException>(() => CatalogVerifiers.Load(dir.FullName, ["order"]));
            }
        }
        finally { dir.Delete(true); }
    }

    private sealed class Receiver : IWorkloadAuditSink
    {
        internal readonly List<(string Service, string Tool, ReadAuditResult Result)> Events = [];
        public Task RecordWorkloadAsync(string service, string tool, ReadAuditResult value, CancellationToken ct)
        {
            Events.Add((service, tool, value));
            return Task.CompletedTask;
        }

        public Task WriteAsync(AuditRecord record, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Sender(string endpoint) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { BaseAddress = new Uri(endpoint) };
    }

    [Fact]
    public async Task RealSenderAndReceiverPreserveIdsAndRejectRetiredWorkload()
    {
        var ct = TestContext.Current.CancellationToken;
        var receiver = new Receiver();
        var key = Key();
        var entry = new AuditRecord("check_stock", "private-subject", "private-tenant", true,
            17, null, DateTimeOffset.UtcNow) { TraceId = Key()[..32], SpanId = Key()[..16] };
        WorkloadAuditSink SenderFor(WebApplication app) => new(new Sender(app.Urls.Single()),
            new LoggingAuditSink(NullLogger<LoggingAuditSink>.Instance),
            new Workload("inventory", "inventory.check", "check_stock", "get_stock_items"), key);
        await using var active = Build();
        active.Configuration["Audit:Workloads:inventory:Tools:check_stock:Key"] = key;
        active.UseWorkloadAudit(receiver);
        await active.StartAsync(ct);
        await SenderFor(active).WriteAsync(entry, ct);
        var (service, tool, result) = Assert.Single(receiver.Events);
        Assert.Equal(("inventory", entry.ToolName, entry.CallId, entry.TraceId, entry.SpanId, "ok"),
            (service, tool, result.CallId, result.TraceId, result.SpanId, result.Outcome));
        Assert.Matches("^[0-9a-f]{64}$", result.ActorRef);

        await using var retired = Build();
        retired.Configuration["Audit:Workloads:order:Tools:check_order:Key"] = Key();
        retired.UseWorkloadAudit(receiver);
        await retired.StartAsync(ct);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => SenderFor(retired).WriteAsync(entry, ct));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Equal(result, Assert.Single(receiver.Events).Result);
    }

    private static string Key() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    [Fact]
    public async Task AuditFollowsTheActiveDirectoryAndUsesOnlyTheVerifierForThatTool()
    {
        var ct = TestContext.Current.CancellationToken;
        var receiver = new Receiver();
        IReadOnlyDictionary<string,string> current = new Dictionary<string,string>();
        var data = new ToolCatalog(new(), GenericMcp.Core.ReadCatalog.Parse("""{"releaseId":"audit","tables":{},"views":{}}"""));
        await using var app = Build(() => new RuntimeCatalog(data, new CatalogGate("", "", "", ""), current));
        app.UseWorkloadAudit(receiver);
        await app.StartAsync(ct);
        var proof = Key();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        async Task<HttpStatusCode> Send(string key)
        {
            http.DefaultRequestHeaders.Authorization = new("Bearer", key);
            var value = new ReadAuditResult(Guid.NewGuid(), Key()[..32], Key()[..16], Key(), 5, "ok");
            using var content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8,"application/json");
            using var response = await http.PostAsync("/internal/iris-audit/check_stock",content,ct);
            return response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.NotFound, await Send(proof));
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(proof)));
            File.WriteAllText(Path.Combine(dir.FullName,"iris__check_stock"),hash);
            current = CatalogVerifiers.Load(dir.FullName, ["iris__check_stock"]);
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(hash));
            Assert.Equal(HttpStatusCode.NoContent, await Send(proof));
            File.WriteAllText(Path.Combine(dir.FullName,"other__check_stock"),hash);
            Assert.Throws<InvalidDataException>(() => CatalogVerifiers.Load(dir.FullName,
                ["iris__check_stock","other__check_stock"]));
            current = new Dictionary<string,string>();
            Assert.Equal(HttpStatusCode.NotFound, await Send(proof));
            Assert.Single(receiver.Events);
        }
        finally { dir.Delete(true); }
    }

    private static WebApplication Build(Func<RuntimeCatalog>? runtime = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions()));
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        if (runtime != null) builder.Services.AddScoped(_ => runtime());
        var app = builder.Build();
        app.Use((context, next) =>
        {
            // The loopback listener uses a random port. Simulate the internal listener after TLS termination.
            context.Connection.LocalPort = 8082;
            return next(context);
        });
        return app;
    }

    [Theory]
    [InlineData("Audit:OrderIngressKey", "Audit:Workloads:order:Tools:check_order:Key", false)]
    [InlineData("Audit:Workloads:review:Tools:visible:Key", "Audit:Workloads:review:Tools:schema:Key", true)]
    [InlineData("Audit:Workloads:review:Tools:visible:Key", "Audit:Workloads:inventory:Tools:check_stock:Key", true)]
    public async Task RejectsAmbiguousProofs(string first, string second, bool reuse)
    {
        await using var app = Build();
        app.Configuration[first] = Key();
        app.Configuration[second] = reuse ? app.Configuration[first] : Key();
        Assert.Throws<InvalidOperationException>(() => app.UseWorkloadAudit(new Receiver()));
    }

    [Fact]
    public async Task ReceiverBindsEachEventToTheRegisteredServiceAndTool()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = Build();
        var receiver = new Receiver();
        var inventory = Key();
        var visible = Key();
        var schema = Key();
        app.Configuration["Audit:Workloads:inventory:Tools:check_stock:Key"] = inventory;
        app.Configuration["Audit:Workloads:review:Tools:visible:Key"] = visible;
        app.Configuration["Audit:Workloads:review:Tools:schema:Key"] = schema;
        app.UseWorkloadAudit(receiver);
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var audit = new ReadAuditResult(Guid.NewGuid(), Key()[..32], Key()[..16], Key(), 5, "ok");
        async Task Send(string path, string key, HttpStatusCode status, object? body = null)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", key);
            using var payload = new StringContent(JsonSerializer.Serialize(body ?? audit), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/internal/" + path, payload, ct);
            Assert.Equal(status, response.StatusCode);
        }
        await Send("review-audit/visible", schema, HttpStatusCode.Unauthorized);
        await Send("review-audit/schema", visible, HttpStatusCode.Unauthorized);
        await Send("review-audit/schema", inventory, HttpStatusCode.Unauthorized);
        await Send("review-audit", schema, HttpStatusCode.NotFound);
        await Send("order-audit/check_order", inventory, HttpStatusCode.NotFound);
        var forged = JsonSerializer.SerializeToNode(audit)!.AsObject();
        forged["tool"] = "check_stock";
        await Send("review-audit/schema", schema, HttpStatusCode.BadRequest, forged);
        Assert.Empty(receiver.Events);
        await Send("review-audit/schema", schema, HttpStatusCode.NoContent);
        var second = audit with { CallId = Guid.NewGuid() };
        await Send("inventory-audit/check_stock", inventory, HttpStatusCode.NoContent, second);
        Assert.Collection(receiver.Events,
            first => Assert.Equal(("review", "schema", audit), first),
            last => Assert.Equal(("inventory", "check_stock", second), last));
    }
}
