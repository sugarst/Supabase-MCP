using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Host;
using GenericMcp.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using static GenericMcp.Host.ReadSnapshot;

namespace GenericMcp.Tests;

public sealed partial class ReadOnlyHttpIntegrationTests
{
    [Fact]
    public async Task ColdReplicaLoadsBothGenerationsButNeverFallsBackAfterActivation()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var ct = TestContext.Current.CancellationToken;
            string Put(string name, object data)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
                File.WriteAllBytes(Path.Combine(dir.FullName, name + ".json"), bytes);
                return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            }
            var previousPolicy = Put("previous-delegation", new { revision = 10, releaseId = "ten" });
            var previousProjection = Put("previous-generic", new { releaseId = "ten" });
            var policy = Put("delegation", new { revision = 11, releaseId = "eleven" });
            var projection = Put("generic", new { releaseId = "eleven" });
            var pair = new { previousPolicy, previousProjection, policy, projection };
            Put("transition", pair);
            CatalogFiles<string> Cold() => new(dir.FullName, (p, _) => p);
            var missing = Cold();
            missing.RequireRevision(10, "different", previousProjection);
            Assert.Throws<InvalidDataException>(() => missing.ReportStaged(new Microsoft.AspNetCore.Http.HeaderDictionary()));
            var activated = Cold();
            activated.RequireRevision(11, policy, projection);
            var head = new Microsoft.AspNetCore.Http.HeaderDictionary();
            activated.ReportStaged(head);
            Assert.Equal(policy, head["X-Catalog-Policy"]);
            var router = Cold();
            var headers = new Microsoft.AspNetCore.Http.HeaderDictionary();
            router.ReportStaged(headers);
            Assert.Equal(previousPolicy, headers["X-Catalog-Policy"]);
            Assert.Equal(projection, headers["X-Catalog-Staged-Projection"]);
            Task<CatalogVersion<string>> Resolve(int revision) =>
                router.ResolveAsync((v, _) => Task.FromResult(v.Revision == revision), ct);
            Assert.Equal(10, (await Resolve(10)).Revision);
            Assert.Equal(11, (await Resolve(11)).Revision);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Resolve(10));
            Put("transition", pair with { previousPolicy = policy });
            Assert.Throws<InvalidDataException>(() => Cold().ReportStaged(headers));
            Put("transition", pair);
            File.Delete(Path.Combine(dir.FullName, "previous-generic.json"));
            Assert.Throws<InvalidDataException>(() => Cold().ReportStaged(headers));
            router.RequireRevision(12, "new", "new");
            Assert.Throws<InvalidDataException>(() => router.ReportStaged(headers));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Resolve(11));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ConcurrentApprovalsCannotSwapProofsUnderOneRevision()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var proof = new string('a', 64);
            var files = new CatalogFiles<string>(dir.FullName, (policy, _) => policy,
                verifiers: _ => new Dictionary<string,string> { ["iris"] = proof });
            void Write(int revision) => File.WriteAllText(Path.Combine(dir.FullName, "delegation.json"),
                JsonSerializer.Serialize(new { releaseId = "sample", revision }));
            File.WriteAllText(Path.Combine(dir.FullName, "generic.json"), """{"releaseId":"sample"}""");
            Write(1);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = files.ResolveAsync((_, _) => release.Task, TestContext.Current.CancellationToken);
            Write(2);
            files.Prepare();
            Write(1);
            proof = new string('b', 64);
            files.Prepare();
            var winner = await files.ResolveAsync((_, _) => Task.FromResult(true), TestContext.Current.CancellationToken);
            release.SetResult(true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => slow);
            Assert.Equal(proof, winner.Verifiers!["iris"]);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task MountedPairRequiresOneApprovedRevisionAndNeverReactivatesOldBytes()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var files = new CatalogFiles<ToolCatalog>(directory.FullName,
                (policy, projection) => RuntimeCatalogRegistration.Compile(policy, projection, new()));
            string FileAt(string name) => Path.Combine(directory.FullName, name);
            void Write(int revision, string release)
            {
                var direct = new[] { "list_views", "list_tables", "describe_table" }.Select(name =>
                    new { tool = "generic__" + name, resource = "public", operation = "metadata" });
                File.WriteAllText(FileAt("delegation.json"), JsonSerializer.Serialize(new
                    { releaseId = release, revision, direct, rules = Array.Empty<object>() }));
                File.WriteAllText(FileAt("generic.json"), JsonSerializer.Serialize(new
                    { releaseId = release, tables = new { }, views = new { } }));
            }
            Write(1, "first");
            var first = files.Prepare();
            CatalogVersion<ToolCatalog>? approved = null;
            Task<CatalogVersion<ToolCatalog>> Resolve() => files.ResolveAsync((item, _) =>
                Task.FromResult(item.Policy == approved?.Policy && item.Projection == approved?.Projection), default);
            await Assert.ThrowsAsync<InvalidOperationException>(Resolve);
            approved = first;
            Assert.Same(first, await Resolve());
            Write(2, "second");
            var second = files.Prepare();
            Assert.Same(first, await Resolve());
            var headers = new Microsoft.AspNetCore.Http.HeaderDictionary();
            files.Report(headers, first);
            Assert.Equal(first.Policy, headers["X-Catalog-Policy"]);
            Assert.Equal(second.Projection, headers["X-Catalog-Staged-Projection"]);
            approved = second with { Projection = first.Projection };
            await Assert.ThrowsAsync<InvalidOperationException>(Resolve);
            approved = second;
            Assert.Same(second, await Resolve());
            Assert.Equal("first", first.Value.Profile!.ReleaseId);
            File.WriteAllText(FileAt("generic.json"), """{"releaseId":"first","tables":{},"views":{}}""");
            Assert.Throws<InvalidDataException>(() => files.Prepare());
            Write(2, "other");
            approved = files.Prepare();
            await Assert.ThrowsAsync<InvalidOperationException>(Resolve);
            Write(1, "first");
            approved = files.Prepare();
            await Assert.ThrowsAsync<InvalidOperationException>(Resolve);
            approved = null;
            await Assert.ThrowsAsync<InvalidOperationException>(Resolve);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task DynamicProjectionBindsMetadataAndRowReadsToDistinctBusinessGrants()
    {
        var account = await new TrialAuth().ValidateAsync("user", TestContext.Current.CancellationToken);
        var user = account with { UserId = account.Claims.FindFirst("sub")!.Value };
        var data = StockVersion(true, true);
        var direct = data.Catalog.Entries.Select(t => new
        {
            tool = "generic__" + t.Name,
            operation = t.Table == null ? "metadata" : t.Operation,
            resource = t.Table == null ? "public" : "public." + t.Table
        });
        const string tool = "inventory__check_stock";
        var rules = new[] { new { tool, target = "describe_table", table = "stock_items" } };
        var catalog = RuntimeCatalogRegistration.Compile(JsonSerializer.Serialize(new { direct, rules }),
            JsonSerializer.Serialize(data.Profile, JsonSerializerOptions.Web), new());
        using var services = new ServiceCollection().BuildServiceProvider();
        var access = new CatalogAuthorization(catalog, new StockSchema(), services);
        var grant = new CapabilityRequest(data.Profile.ReleaseId, user.UserId, "nested", true,
            ["generic__describe_table"], ["public.stock_items"], Source: tool);
        Assert.Throws<UnauthorizedAccessException>(() => access.Restrict(grant with { Source = "other__check_stock" }, user));
        Assert.Throws<UnauthorizedAccessException>(() => access.Restrict(grant with { Tools = ["generic__get_stock_items"] }, user));
        access.Restrict(grant, user);
        Assert.Equal(["id","available"], access.VisibleTable(TrialTable, user)!.Columns.Select(c => c.Name));
    }

    // Independent of releaseId: a business registration can change only the delegated policy.
    private sealed record TrialData(ReadCatalog Profile)
    {
        internal string Digest => Hash(JsonSerializer.Serialize(Profile));
        internal ToolCatalog Catalog { get; } = new(new FeatureOptions(), Profile);
    }
    private static string Hash(string text) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    private sealed record Head(string Environment, long Revision, long Epoch, TrialData Data);
    private sealed class TrialGate(TrialWindow window, Head head) : ICatalogGate
    {
        public Task CheckAsync(CapabilityRequest? request, CancellationToken ct)
        {
            window.Verify(head);
            return Task.CompletedTask;
        }
    }
    private sealed record Receipt(string Environment, long Revision, long Epoch, string Data, string Policy, string Routes);
    private sealed record Approval(Head Previous, Head Next, string Policy, string Routes)
    {
        public Receipt Required => new(Next.Environment, Next.Revision, Next.Epoch, Next.Data.Digest, Policy, Routes);
    }

    // Offline model of an activation transaction. An acknowledgement belongs to the entire
    // approved tuple and the observed set of recipients, not just the data file.
    private sealed class TrialWindow(Head initial)
    {
        private Head current = initial;
        public Head Active => Volatile.Read(ref current);
        public void Verify(Head observed) => Check(ReferenceEquals(Active, observed));
        public void Switch(Approval plan, string[] expected, Dictionary<string, Receipt> loaded)
        {
            var next = plan.Next;
            Check(expected.Length > 0 && expected.Distinct().Count() == expected.Length &&
                  loaded.Count == expected.Length && expected.All(id => loaded.GetValueOrDefault(id) == plan.Required));
            Check(next.Environment == plan.Previous.Environment && next.Revision > plan.Previous.Revision &&
                  next.Epoch == plan.Previous.Epoch + 1);
            Check(ReferenceEquals(Interlocked.CompareExchange(ref current, next, plan.Previous), plan.Previous));
        }

        public void Revoke()
        {
            var old = Active;
            Check(ReferenceEquals(Interlocked.CompareExchange(ref current, old with { Epoch = old.Epoch + 1 }, old), old));
        }
    }

    private static readonly string[] Recipients = ["generic-1", "generic-2", "delegation", "gateway"];
    private static Approval Prepare(Head current, TrialData next) =>
        new(current, new(current.Environment, current.Revision + 1, current.Epoch + 1, next),
            Hash($"policy/{current.Revision}/{next.Digest}"), Hash(string.Join(',', next.Catalog.Runtime!.Reads.Keys.Order(StringComparer.Ordinal))));

    private static void Activate(TrialWindow window, Approval plan) =>
        window.Switch(plan, Recipients, Recipients.ToDictionary(id => id, _ => plan.Required));

    private static TableInfo TrialTable => Stock with { AllowWrite = false };

    private static string EmptyJson => """{"releaseId":"empty","tables":{},"views":{}}""";
    private static TrialData Empty() => new(ReadCatalog.Parse(EmptyJson));

    private static TrialData StockVersion(bool sku, bool all)
    {
        var json = JsonNode.Parse(Example)!;
        var stock = json["tables"]!["stock_items"]!.AsObject();
        if (!sku) stock["columns"] = new JsonArray("id", "available");
        if (!all)
            foreach (var op in new[] { "row.list", "row.count", "row.export" })
                stock["operations"]!.AsObject().Remove(op);
        var types = TrialTable.Columns.Where(c => c.Name is "id" or "available" || sku && c.Name == "sku")
            .ToDictionary(c => c.Name, c => c.DataType);
        stock["shape"] = JsonSerializer.SerializeToNode(new ReadShape(types, all ? ["available"] : [],
            all ? ["id", "available"] : [], new() { ["inventory__check_stock"] = ["id","available"] }),
            JsonSerializerOptions.Web);
        return new(ReadCatalog.Parse(json.ToJsonString()));
    }

    private sealed class TrialAuth : IAuthProvider
    {
        public AuthMode Mode => AuthMode.Supabase;
        public async Task<AuthenticatedPrincipal> ValidateAsync(string token, CancellationToken ct = default)
        {
            var principal = await new TestAuth().ValidateAsync(token, ct);
            var scopes = new HashSet<string> { "generic.read" };
            if (token != "directory") scopes.Add("inventory.read");
            if (token == "user") scopes.Add("inventory.export");
            return principal with { Scopes = scopes };
        }
    }

    private sealed class ProjectionTransport : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Body { get; set; }
        public Action? DuringRead { get; set; }
        public string? Target { get; private set; }
        public string? Bearer { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Bearer = request.Headers.Authorization?.Parameter;
            Target = request.RequestUri!.PathAndQuery;
            Check(request.RequestUri.AbsolutePath == "/rest/v1/stock_items");
            DuringRead?.Invoke();
            if (request.Method == HttpMethod.Head)
            {
                Check(request.Headers.GetValues("Prefer").Single() == "count=exact");
                var empty = new StringContent("");
                Check(empty.Headers.TryAddWithoutValidation("Content-Range", "*/4"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = empty });
            }
            Check(request.Method == HttpMethod.Get);
            var rows = Target.Contains("select=id,sku,available", StringComparison.Ordinal)
                ? """[{"id":"11111111-1111-4111-8111-111111111111","sku":"ABC","available":9}]"""
                : """[{"id":"11111111-1111-4111-8111-111111111111","available":9}]""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body ?? rows) });
        }
    }

    private sealed class TrialAudit : IAuditSink
    {
        public Action? OnSuccess { get; set; }

        public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            if (record.Success) OnSuccess?.Invoke();
            return Task.CompletedTask;
        }
    }

    private static WebApplication BuildTrial(TrialWindow window, StockSchema db, SnapshotReader executor)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
        services.AddSingleton<IAuthProvider, TrialAuth>();
        services.AddSingleton<ISchemaIntrospector>(db);
        services.AddSingleton<IAuditSink>(new TrialAudit());
        services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        services.AddSingleton<ToolGuard>();
        services.AddScoped(_ => window.Active);
        services.AddScoped(sp => sp.GetRequiredService<Head>().Data.Catalog);
        services.AddScoped<ICatalogGate>(sp => new TrialGate(window, sp.GetRequiredService<Head>()));
        services.AddSingleton(executor);
        services.AddRuntimeCatalog(new FeatureOptions());
        var app = builder.Build();
        app.MapAuthenticatedMcp();
        return app;
    }

    [Fact]
    public async Task DynamicProjectionChangesDiscoveryAndReadsWithoutRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = new StockSchema { Current = null };
        using var transport = new ProjectionTransport();
        using var upstream = new HttpClient(transport) { BaseAddress = new Uri("https://test.invalid/") };
        var reader = new SnapshotReader(upstream, db);
        var window = new TrialWindow(new("offline", 1, 1, Empty()));
        await using var app = BuildTrial(window, db, reader);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "user");
        const string get = "get_stock_items";
        const string list = "list_stock_items";
        const string export = "export_stock_items_csv";
        var key = new { id = "11111111-1111-4111-8111-111111111111" };
        var describe = new { tableName = "stock_items" };

        async Task<string> Call(string name, object args, bool denied = false)
        {
            using var response = await RequestAsync(http, "tools/call", ct, new { name, arguments = args });
            using var doc = await ParseAsync(response, ct);
            var root = doc.RootElement;
            Assert.Equal(denied, IsError(root));
            Assert.DoesNotContain("private_note", root.GetRawText());
            if (denied) Assert.False(root.TryGetProperty("error", out _), root.GetRawText());
            return denied ? "" : root.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        var baseline = await ListAsync(http, ct);
        Assert.Equal(3, baseline.Length);
        var pending = Prepare(window.Active, StockVersion(false, false));
        Assert.False(pending.Next.Data.Catalog.Runtime!.Matches(TrialTable with { AllowWrite = true }));
        db.Current = TrialTable with { Columns = TrialTable.Columns.Where(c => c.Name != "sku").ToArray() };
        await Call(get, key, true);
        Assert.Equal(baseline, await ListAsync(http, ct));
        Activate(window, pending);
        Assert.Contains(get, await ListAsync(http, ct));
        using (var metadata = JsonDocument.Parse(await Call("list_tables", new { })))
        {
            var item = Assert.Single(metadata.RootElement.EnumerateArray());
            Assert.Equal("stock_items", item.GetProperty("Name").GetString());
            Assert.Equal(2, item.GetProperty("ColumnCount").GetInt32());
        }
        Assert.DoesNotContain("sku", await Call("describe_table", describe));
        Assert.DoesNotContain("sku", await Call(get, key));
        Assert.Equal("/rest/v1/stock_items?select=id,available&id=eq." + key.id + "&limit=1", transport.Target);
        Assert.Equal("user", transport.Bearer);
        await Call(list, new { }, true);
        Assert.Equal(1, transport.Calls);

        db.Current = TrialTable;
        Assert.DoesNotContain("sku", await Call("describe_table", describe));
        Assert.DoesNotContain("sku", await Call(get, key));
        Activate(window, Prepare(window.Active, StockVersion(true, false)));
        Assert.Equal(4, (await ListAsync(http, ct)).Length);
        Assert.Contains("sku", await Call("describe_table", describe));
        Assert.Contains("ABC", await Call(get, key));

        Activate(window, Prepare(window.Active, StockVersion(true, true)));
        Assert.Equal(7, (await ListAsync(http, ct)).Length);
        using (var response = await RequestAsync(http, "tools/list", ct))
        using (var doc = await ParseAsync(response, ct))
        {
            var tools = doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray();
            var argsSchema = tools.Single(t => t.GetProperty("name").GetString() == list)
                .GetProperty("inputSchema").GetProperty("properties");
            Assert.Equal(["limit", "offset", "available"], argsSchema.EnumerateObject().Select(p => p.Name));
            Assert.DoesNotContain("private_note", doc.RootElement.GetRawText());
        }
        Assert.Contains("ABC", await Call(list, new { available = 9, limit = 2, offset = 1 }));
        Assert.Equal("/rest/v1/stock_items?select=id,sku,available&limit=2&offset=1&available=eq.9", transport.Target);
        Assert.Equal("""{"count":4}""", await Call("count_stock_items", new { }));
        var csv = await Call(export, new { });
        Assert.StartsWith("id,available", csv);
        Assert.DoesNotContain("ABC", csv);
        var calls = transport.Calls;
        await Call(list, new { sku = "ABC" }, true);
        await Call(list, new { available = "9&select=*" }, true);
        await Call(list, new { limit = 1001 }, true);
        await Call(get, new { id = key.id, select = "*" }, true);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "reader");
        Assert.DoesNotContain(export, await ListAsync(http, ct));
        await Call(export, new { }, true);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "directory");
        Assert.Equal(baseline, await ListAsync(http, ct));
        await Call(get, key, true);
        Assert.Equal("null", await Call("describe_table", describe));
        Assert.Equal(calls, transport.Calls);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "user");

        // The nested grant comes from the trusted side, never from the MCP caller.
        var snap = window.Active.Data.Catalog.Runtime!;
        var user = await new TrialAuth().ValidateAsync("user", ct);
        var args = new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(key.id) };
        Assert.DoesNotContain("sku", await reader.ExecuteAsync(snap, snap.Reads[get], args, user, "inventory__check_stock", ct));
        Assert.DoesNotContain("sku", transport.Target!);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ExecuteAsync(snap, snap.Reads[get], args,
            user, "order__check_order", ct));

        transport.DuringRead = () => db.Current = null;
        await Call(get, key, true);
        transport.DuringRead = null;
        db.Current = TrialTable;
        transport.Body = "[]";
        Assert.Equal("null", await Call(get, key));
        transport.Body = """[{"id":"11111111-1111-4111-8111-111111111111","sku":"ABC","available":9,"private_note":"secret"}]""";
        await Call(get, key, true);
        transport.Body = """[{"id":"11111111-1111-4111-8111-111111111112","sku":"ABC","available":9}]""";
        await Call(get, key, true);
        transport.Body = """[{"id":"11111111-1111-4111-8111-111111111111","sku":"ABC","available":"9"}]""";
        await Call(get, key, true);
        transport.Body = null;
        db.Current = TrialTable with { Columns = TrialTable.Columns.Select(c =>
            c.Name == "available" ? c with { DataType = "text" } : c).ToArray() };
        Assert.Equal(baseline, await ListAsync(http, ct));
        await Call(get, key, true);
        db.Current = TrialTable;

        var audit = (TrialAudit)app.Services.GetRequiredService<IAuditSink>();
        audit.OnSuccess = window.Revoke;
        await Call(get, key, true);
        using (var reply = await RequestAsync(http, "tools/list", ct))
        using (var doc = await ParseAsync(reply, ct))
        {
            Assert.True(IsError(doc.RootElement));
            Assert.DoesNotContain(get, doc.RootElement.GetRawText());
        }
        audit.OnSuccess = null;

        // Force a withdrawal between sending PostgREST the query and returning its result.
        var withdrawal = Prepare(window.Active, StockVersion(false, false));
        transport.DuringRead = () => Activate(window, withdrawal);
        await Call(get, key, true);
        transport.DuringRead = null;
        Assert.DoesNotContain("sku", await Call(get, key));
        Assert.DoesNotContain("sku", await Call("describe_table", describe));
        Activate(window, Prepare(window.Active, Empty()));
        Assert.Equal(baseline, await ListAsync(http, ct));
        await Call(get, key, true);
        Assert.Equal("null", await Call("describe_table", describe));
    }

    [Fact]
    public async Task DynamicProjectionOnlyOneCandidateCanConsumeTheSamePredecessor()
    {
        var first = new Head("offline", 1, 1, Empty());
        var window = new TrialWindow(first);
        var plans = new[] { Prepare(first, StockVersion(false, false)), Prepare(first, StockVersion(true, true)) };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contenders = plans.Select(async plan =>
        {
            await start.Task;
            return Record.Exception(() => Activate(window, plan));
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(contenders);
        var winner = Array.IndexOf(results, null);
        Assert.InRange(winner, 0, 1);
        Assert.IsType<InvalidDataException>(results[1 - winner]);
        Assert.Same(plans[winner].Next, window.Active);
    }

    [Fact]
    public void DynamicProjectionRejectsMixedRecipientsAndStaleEpoch()
    {
        var first = new Head("offline", 1, 1, Empty());
        var window = new TrialWindow(first);
        var next = Prepare(first, StockVersion(false, false));
        var votes = Recipients.ToDictionary(id => id, _ => next.Required);
        votes.Remove("generic-2");
        Assert.Throws<InvalidDataException>(() => window.Switch(next, Recipients, votes));
        votes["generic-2"] = next.Required with { Policy = "wrong" };
        Assert.Throws<InvalidDataException>(() => window.Switch(next, Recipients, votes));
        votes["generic-2"] = next.Required;
        votes["gateway"] = next.Required with { Routes = "wrong" };
        Assert.Throws<InvalidDataException>(() => window.Switch(next, Recipients, votes));
        votes["gateway"] = next.Required;
        votes["delegation"] = next.Required with { Data = StockVersion(true, false).Digest };
        Assert.Throws<InvalidDataException>(() => window.Switch(next, Recipients, votes));
        votes["delegation"] = next.Required with { Environment = "other" };
        Assert.Throws<InvalidDataException>(() => window.Switch(next, Recipients, votes));
        votes["delegation"] = next.Required;
        Assert.Throws<InvalidDataException>(() => window.Switch(next, [.. Recipients, "generic-3"], votes));
        Assert.Same(first, window.Active);
        window.Revoke();
        Assert.Throws<InvalidDataException>(() => Activate(window, next));
        var fresh = Prepare(window.Active, next.Next.Data);
        Activate(window, fresh);
        Assert.Throws<InvalidDataException>(() => Activate(window, fresh));
        Assert.Same(fresh.Next, window.Active);
    }

    [Fact]
    public void DynamicProjectionRejectsUnapprovedBindingsAndStructureDrift()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "stock-items.example.json");
        Assert.Throws<InvalidOperationException>(() => ApprovedProjection.Load(file, new string('0', 64)));
        var profile = StockVersion(true, true).Profile;
        var original = profile.Tables["stock_items"];
        var snapshot = new ReadSnapshot(profile);
        var extra = TrialTable with { Columns = [.. TrialTable.Columns, new("extra", "text", true, false, null)] };
        Assert.True(snapshot.Matches(extra));
        Assert.False(snapshot.Matches(TrialTable with { Columns = TrialTable.Columns.Select(c =>
            c.Name == "available" ? c with { DataType = "text" } : c).ToArray() }));
        profile.Tables["stock_items"] = original with { Shape = original.Shape! with { Filters = ["private_note"] } };
        Assert.Throws<InvalidDataException>(() => new ReadSnapshot(profile));
        profile.Tables["stock_items"] = original with { Shape = null };
        Assert.Throws<InvalidDataException>(() => new ReadSnapshot(profile));
    }
}
