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
using static GenericMcp.Tests.ReadSnapshot;

namespace GenericMcp.Tests;

public sealed partial class ReadOnlyHttpIntegrationTests
{
    // Independent of releaseId: a business registration can change only the delegated policy.
    private sealed record Head(string Environment, long Revision, long Epoch, ReadSnapshot Data);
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
    private static Approval Prepare(Head current, ReadSnapshot next) =>
        new(current, new(current.Environment, current.Revision + 1, current.Epoch + 1, next),
            Hash($"policy/{current.Revision}/{next.Digest}"), Hash(string.Join(',', next.Reads.Keys.Order(StringComparer.Ordinal))));

    private static void Activate(TrialWindow window, Approval plan) =>
        window.Switch(plan, Recipients, Recipients.ToDictionary(id => id, _ => plan.Required));

    private static TableInfo TrialTable => Stock with { AllowWrite = false };

    private static string EmptyJson => """{"releaseId":"empty","tables":{},"views":{}}""";
    private static ReadSnapshot Empty() => new(EmptyJson, [], [], Evidence(EmptyJson, [], []));

    private static ReadSnapshot StockVersion(bool sku, bool all)
    {
        var json = JsonNode.Parse(Example)!;
        var stock = json["tables"]!["stock_items"]!.AsObject();
        if (!sku) stock["columns"] = new JsonArray("id", "available");
        if (!all)
            foreach (var op in new[] { "row.list", "row.count", "row.export" })
                stock["operations"]!.AsObject().Remove(op);
        var content = json.ToJsonString();
        Binding[] rules = [new("stock_items", all ? ["available"] : [], all ? ["id", "available"] : [],
            "inventory__check_stock", ["id", "available"])];
        return new(content, [TrialTable], rules, Evidence(content, [TrialTable], rules));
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
                empty.Headers.ContentRange = new ContentRangeHeaderValue(4);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = empty });
            }
            Check(request.Method == HttpMethod.Get);
            var rows = Target.Contains("select=id,sku,available", StringComparison.Ordinal)
                ? """[{"id":"11111111-1111-4111-8111-111111111111","sku":"ABC","available":9}]"""
                : """[{"id":"11111111-1111-4111-8111-111111111111","available":9}]""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body ?? rows) });
        }
    }

    private static WebApplication BuildTrial(TrialWindow window, StockSchema db, SnapshotReadTrial executor)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
        services.AddSingleton<IAuthProvider, TrialAuth>();
        services.AddSingleton<ISchemaIntrospector>(db);
        services.AddSingleton<IAuditSink, LoggingAuditSink>();
        services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        services.AddSingleton<ToolGuard>();
        services.AddScoped(_ => window.Active);
        services.AddScoped<ITablePermissions>(sp => sp.GetRequiredService<Head>().Data);

        // Register only the three existing discovery methods. No per-table SDK types.
        var discovery = new ToolCatalog(new(), null, []);
        services.AddMcpServer().WithHttpTransport(o => o.Stateless = true)
            .WithTools(discovery.Tools)
            .WithRequestFilters(filters => filters
                .AddListToolsFilter(next => async (context, ct) =>
                {
                    var sp = context.Services!;
                    var head = sp.GetRequiredService<Head>();
                    var user = await sp.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
                    var result = await next(context, ct);
                    var live = await db.ListTablesAsync(ct);
                    foreach (var read in head.Data.Reads.Values)
                        if (read.Allows(user) && live.Any(t => t.Name == read.Table && head.Data.Matches(t)))
                            result.Tools.Add(read.Description);
                    window.Verify(head);
                    return result;
                })
                .AddCallToolFilter(next => async (context, ct) =>
                {
                    var sp = context.Services!;
                    var head = sp.GetRequiredService<Head>();
                    var user = await sp.GetRequiredService<ICurrentPrincipalAccessor>().GetRequiredAsync(ct);
                    var name = context.Params.Name;
                    if (discovery.Find(name) != null)
                    {
                        var result = await next(context, ct);
                        window.Verify(head);
                        return result;
                    }
                    try
                    {
                        var guard = sp.GetRequiredService<ToolGuard>();
                        var text = await guard.RunAsync(head.Data.Reads.ContainsKey(name) ? name : "tools/denied",
                            user, true, async token =>
                            {
                                window.Verify(head);
                                if (!head.Data.Reads.TryGetValue(name, out var read)) throw new UnauthorizedAccessException();
                                var body = await executor.ExecuteAsync(head.Data, read, context.Params.Arguments ??
                                    new Dictionary<string, JsonElement>(), user, null, token);
                                window.Verify(head);
                                return body;
                            }, ct);
                        window.Verify(head);
                        return new CallToolResult { Content = [new TextContentBlock { Text = text }] };
                    }
                    catch (Exception e) when (e is InvalidDataException or UnauthorizedAccessException
                        or JsonException or FormatException or InvalidOperationException or HttpRequestException)
                    {
                        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "Rejected" }] };
                    }
                }));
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
        var reader = new SnapshotReadTrial(upstream, db);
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
            if (denied)
            {
                Assert.Equal("Rejected", root.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
            }
            return denied ? "" : root.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        var baseline = await ListAsync(http, ct);
        Assert.Equal(3, baseline.Length);
        var pending = Prepare(window.Active, StockVersion(false, false));
        Assert.False(pending.Next.Data.Matches(TrialTable with { AllowWrite = true }));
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
        var snap = window.Active.Data;
        var user = await new TrialAuth().ValidateAsync("user", ct);
        var args = new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(key.id) };
        var grant = new SnapshotReadTrial.Grant("inventory__check_stock", Guid.Parse(key.id));
        Assert.DoesNotContain("sku", await reader.ExecuteAsync(snap, snap.Reads[get], args, user, grant, ct));
        Assert.DoesNotContain("sku", transport.Target!);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ExecuteAsync(snap, snap.Reads[get], args,
            user, grant with { Source = "order__check_order" }, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ExecuteAsync(snap, snap.Reads[get], args,
            user, grant with { Id = Guid.NewGuid() }, ct));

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
    public void DynamicProjectionRejectsUnapprovedBindingsAndKeepsCompiledGuard()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "stock-items.example.json");
        var json = File.ReadAllText(file);
        Assert.Throws<InvalidOperationException>(() => ApprovedProjection.Load(file,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))));
        Binding[] valid = [new("stock_items", ["available"], ["id"])];
        var digest = Evidence(json, [TrialTable], valid);
        var extra = TrialTable with { Columns = [.. TrialTable.Columns, new("extra", "text", true, false, null)] };
        Assert.Equal(digest, Evidence(json, [extra], valid));
        var drift = TrialTable with { Columns = TrialTable.Columns.Select(c =>
            c.Name == "available" ? c with { DataType = "text" } : c).ToArray() };
        Assert.Throws<InvalidDataException>(() => new ReadSnapshot(json, [drift], valid, digest));
        Assert.Throws<InvalidDataException>(() => new ReadSnapshot(json + " ", [TrialTable], valid, digest));
        Binding[] different = [valid[0] with { Export = ["sku"] }];
        Assert.Throws<InvalidDataException>(() => new ReadSnapshot(json, [TrialTable], different, digest));
        Binding[] leaked = [valid[0] with { Filters = ["private_note"] }];
        Assert.Throws<InvalidDataException>(() => new ReadSnapshot(json, [TrialTable], leaked,
            Evidence(json, [TrialTable], leaked)));
    }
}
