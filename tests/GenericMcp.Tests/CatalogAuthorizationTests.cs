using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Generator;
using GenericMcp.Host;
using GenericMcp.Tools.Generated.Stock;
using GenericMcp.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

public sealed partial class ReadOnlyHttpIntegrationTests
{
    private static string Example => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "stock-items.example.json"));
    private static TableInfo Stock => new("public", "stock_items", null, [
        new("id", "uuid", false, true, null), new("sku", "text", false, false, null),
        new("available", "integer", false, false, null), new("private_note", "text", true, false, null)], true);

    [Fact]
    public void CatalogSnapshotOfStockProjectionAndGenerator()
    {
        var plan = TablePlan.From(Stock, ReadCatalog.Parse(Example));
        Assert.False(plan.AllowWrite);
        const string ns = "GenericMcp.Tools.Generated.Stock";
        Verify("StockItemsRow", TableModelEmitter.Emit(plan, ns + ".Models"));
        Verify("StockItemsTools", TableToolsEmitter.Emit(plan, ns, ns + ".Models"));

        if (Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            var tools = new ToolCatalog(new(), ReadCatalog.Parse(Example), [typeof(StockItemsTools)]);
            var reads = tools.Tools.Where(t => tools.Find(t.ProtocolTool.Name)?.Table == Stock.Name)
                .Select(t => new { sdk = t.ProtocolTool, operation = tools.Find(t.ProtocolTool.Name)!.Operation });
            File.WriteAllText(Path.Combine(output, "stock.json"), JsonSerializer.Serialize(reads));
            var discovery = tools.Tools.Where(t => tools.Find(t.ProtocolTool.Name)?.Table == null).Select(t => t.ProtocolTool);
            File.WriteAllText(Path.Combine(output, "discovery.json"), JsonSerializer.Serialize(discovery));
        }

        static void Verify(string name, string source)
        {
            Assert.DoesNotContain("private_note", source, StringComparison.OrdinalIgnoreCase);
            var file = Path.Combine(AppContext.BaseDirectory, "StockFixture", name + ".cs");
            Assert.Equal(File.ReadAllText(file).ReplaceLineEndings(), source.ReplaceLineEndings());
        }
    }

    [Theory]
    [InlineData("[\"generic.read\", \"inventory.read\"]", "[]")]
    [InlineData("row.list", "row.insert")]
    [InlineData("row.list", "row.get")]
    [InlineData("metadataScopes", "metadataScope")]
    [InlineData("available", "sku")]
    [InlineData("available", "available,*")]
    [InlineData("inventory.export", "inventory.read")]
    [InlineData("stock_items", "mcp_exposed_tables")]
    [InlineData("inventory.export", "")]
    public void InvalidReadPolicyFailsClosed(string from, string to) =>
        Assert.Throws<JsonException>(() => ReadCatalog.Parse(Example.Replace(from, to)));

    [Fact]
    public void MissingKeyColumnOperationOrStaleBuildStopsPublication()
    {
        var catalog = ReadCatalog.Parse(Example);
        var resource = catalog.Tables[Stock.Name];
        Assert.Throws<InvalidOperationException>(() => resource.Project(Stock with { Columns = Stock.Columns.Skip(1).ToArray() }));
        Assert.Throws<InvalidOperationException>(() => (resource with { Columns = ["sku"] }).Project(Stock));
        Assert.Throws<InvalidOperationException>(() => resource.Project(Stock with
            { Columns = Stock.Columns.Append(new ColumnInfo("second_key", "text", false, true, null)).ToArray() }));
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(new(), catalog, []));
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(new(), null, [typeof(StockItemsTools)]));
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(new(), catalog with { ReleaseId = "other" }, [typeof(StockItemsTools)]));
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(new(), catalog, [typeof(StockItemsTools), typeof(StockItemsTools)]));
        var narrower = ReadCatalog.Parse(Example.Replace("\"sku\", \"available\"]", "\"sku\"]"));
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(new(), narrower, [typeof(StockItemsTools)]));
        var disabled = new ToolCatalog(new() { ExportCsv = false }, catalog, [typeof(StockItemsTools)]);
        Assert.Null(disabled.Find("export_stock_items_csv"));
        Assert.NotNull(disabled.Find("list_stock_items"));
    }

    private sealed class StockSchema : ISchemaIntrospector
    {
        public TableInfo? Current { get; set; } = Stock;
        public TableInfo? Additional { get; init; }
        public bool Fail { get; set; }
        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default)
        {
            if (Fail) throw new HttpRequestException("schema unavailable");
            var other = Additional ?? Stock with { Name = "unapproved" };
            return Task.FromResult<IReadOnlyList<TableInfo>>(Current == null ? [other] : [other, Current]);
        }

        public async Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default) =>
            (await ListTablesAsync(ct)).SingleOrDefault(t => t.Name == tableName);
        public Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(["stock_view", "private_view"]);
    }

    private sealed class StockAuth : IAuthProvider
    {
        public AuthMode Mode => AuthMode.Supabase;
        public HashSet<string> Scopes { get; } = ["generic.read", "inventory.read", "inventory.export"];
        public async Task<AuthenticatedPrincipal> ValidateAsync(string bearerToken, CancellationToken ct = default)
        {
            var principal = await new TestAuth().ValidateAsync(bearerToken, ct);
            return principal with { UserId = principal.Claims.FindFirst("sub")!.Value, Scopes = new HashSet<string>(Scopes) };
        }
    }

    private sealed class StockTransport : HttpMessageHandler, IHttpClientFactory
    {
        public List<Uri> Requests { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            Assert.Equal("Bearer user", request.Headers.Authorization?.ToString());
            Assert.Equal("/rest/v1/stock_items", request.RequestUri!.AbsolutePath);
            var rows = """[{"id":"11111111-1111-1111-1111-111111111111","sku":"sample-sku","available":12,"private_note":"secret-value"}]""";
            var content = new StringContent(rows, Encoding.UTF8, "application/json");
            content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 1);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static WebApplicationBuilder StockHost(StockSchema schema, StockAuth auth, StockTransport transport,
        bool extended = false, ReadCatalog? profile = null)
    {
        var builder = WebApplication.CreateBuilder();
        var features = new FeatureOptions { Extended = extended, RunSql = true, Crud = new() { Write = true } };
        var provider = new SupabaseClientProvider(Options.Create(new SupabaseOptions
            { Url = "https://project.example.com", PublishableKey = "sb_publishable_test-key" }), transport);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
        builder.Services.AddSingleton<IAuthProvider>(auth);
        builder.Services.AddSingleton<ISchemaIntrospector>(schema);
        builder.Services.AddSingleton<IPostgrestTableGateway>(new SupabaseTableGateway(provider));
        builder.Services.AddSingleton(Options.Create(features));
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions()));
        builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<ToolGuard>();
        builder.Services.AddToolCatalog(features, profile ?? ReadCatalog.Parse(Example),
            [typeof(StockItemsTools), typeof(GenericMcp.Tools.Generated.OrdersTools)]);
        return builder;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockCatalogAppliesToActualDataRequestsAndCachedCalls(bool extended)
    {
        var ct = TestContext.Current.CancellationToken;
        var auth = new StockAuth();
        var schema = new StockSchema();
        using var transport = new StockTransport();
        var profile = ReadCatalog.Parse(Example);
        profile.Views.Add("stock_view", ["inventory.read"]);
        var builder = StockHost(schema, auth, transport, extended, profile);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapAuthenticatedMcp();
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "user");

        async Task<string> Call(string name, object? args = null, bool denied = false)
        {
            using var response = await RequestAsync(http, "tools/call", ct, new { name, arguments = args ?? new { } });
            using var json = await ParseAsync(response, ct);
            var root = json.RootElement;
            Assert.True(denied == IsError(root), name + " " + root);
            if (denied) return "";
            var result = root.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.DoesNotContain("private", result, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret-value", result);
            return result;
        }

        var names = await ListAsync(http, ct);
        Assert.Equal(new[] { "count_stock_items", "describe_table", "export_stock_items_csv", "get_stock_items",
            "list_stock_items", "list_tables", "list_views" }, names.Order(StringComparer.Ordinal));
        using (var listing = await RequestAsync(http, "tools/list", ct))
            Assert.DoesNotContain("private", await listing.Content.ReadAsStringAsync(ct), StringComparison.OrdinalIgnoreCase);
        var table = new { tableName = Stock.Name };
        using (var list = JsonDocument.Parse(await Call("list_tables")))
            Assert.Equal(3, Assert.Single(list.RootElement.EnumerateArray()).GetProperty("ColumnCount").GetInt32());
        Assert.Equal("""["stock_view"]""", await Call("list_views"));
        Assert.Equal("null", await Call("describe_table", new { tableName = "unapproved" }));
        using (var info = JsonDocument.Parse(await Call("describe_table", table)))
        {
            Assert.Equal(3, info.RootElement.GetProperty("Columns").GetArrayLength());
            Assert.Equal(new TablePermissions(true, true, false, false, false),
                info.RootElement.GetProperty("Permissions").Deserialize<TablePermissions>());
        }
        Assert.Contains("sample-sku", await Call("list_stock_items", new { sku = "sample-sku" }));
        Assert.Contains("sample-sku", await Call("get_stock_items", new { id = DirectoryId }));
        Assert.StartsWith("id,sku,available", await Call("export_stock_items_csv"));
        Assert.Equal("""{"count":1}""", await Call("count_stock_items"));
        Assert.Equal(4, transport.Requests.Count);
        Assert.All(transport.Requests, uri =>
        {
            Assert.Equal("id,sku,available", QueryHelpers.ParseQuery(uri.Query)["select"].ToString());
            Assert.DoesNotContain("private", uri.Query);
        });
        Assert.Equal("eq.sample-sku", QueryHelpers.ParseQuery(transport.Requests[0].Query)["sku"].ToString());

        await Call("list_stock_items", new { privateNote = "no" }, denied: true);
        await Call("run_sql", denied: true);
        await Call("list_orders", denied: true);
        auth.Scopes.Remove("inventory.export");
        Assert.DoesNotContain("export_stock_items_csv", await ListAsync(http, ct));
        await Call("export_stock_items_csv", denied: true);
        auth.Scopes.Clear();
        Assert.Equal(3, (await ListAsync(http, ct)).Length);
        Assert.Equal("[]", await Call("list_tables"));
        Assert.Equal("[]", await Call("list_views"));
        Assert.Equal("null", await Call("describe_table", table));
        await Call("list_stock_items", denied: true);
        auth.Scopes.Add("inventory.read");
        await Call("list_stock_items", denied: true);
        auth.Scopes.Add("generic.read");
        Assert.Contains("list_stock_items", await ListAsync(http, ct));
        schema.Current = Stock with { Columns = Stock.Columns.Select(c => c with { IsPrimaryKey = c.Name == "sku" }).ToArray() };
        await Call("get_stock_items", new { id = DirectoryId }, denied: true);
        schema.Current = Stock with { Columns = Stock.Columns.Take(2).ToArray() };
        Assert.DoesNotContain("list_stock_items", await ListAsync(http, ct));
        Assert.Equal("null", await Call("describe_table", table));
        await Call("list_stock_items", denied: true);
        schema.Current = null;
        await Call("get_stock_items", new { id = DirectoryId }, denied: true);
        schema.Fail = true;
        await Call("list_stock_items", denied: true);
        Assert.Equal(4, transport.Requests.Count);
    }

    [Fact]
    public async Task MetadataDoesNotGrantRowAccessAndRestrictionsApplyToPermissions()
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = ReadCatalog.Parse(Example);
        catalog.Tables[Stock.Name].Operations.Remove("row.list");
        var auth = new StockAuth();
        var subject = await auth.ValidateAsync("user", ct);
        var tools = new ToolCatalog(new(), catalog, [typeof(StockItemsTools)]);
        Assert.Null(tools.Find("list_stock_items"));
        using var services = new ServiceCollection().BuildServiceProvider();
        var access = new CatalogAuthorization(tools, new StockSchema(), services);
        access.Restrict(new(catalog.ReleaseId, subject.UserId, "direct", true, ["generic__describe_table"], ["public.stock_items"]), subject);
        Assert.NotNull(access.VisibleTable(Stock, subject));
        Assert.Equal(new TablePermissions(true, false, false, false, false), await access.ResolveAsync(Stock, subject, ct));
        Assert.False(await access.CanCallAsync(tools.Find("count_stock_items")!, subject, ct));
        Assert.Equal(["describe_table"], (await access.VisibleAsync(subject, ct)).ToArray());
        Assert.Throws<UnauthorizedAccessException>(() => access.Restrict(
            new(catalog.ReleaseId, subject.UserId, "direct", true, ["generic__get_stock_items"], ["public.stock_items"]), subject));
    }

    [Theory]
    [InlineData(false, false, 7)]
    [InlineData(false, true, 7)]
    [InlineData(true, false, 10)]
    [InlineData(true, true, 11)]
    public async Task AddingStockDoesNotChangeOrderGrants(bool read, bool export, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var orders = Assert.Single(await new ToggleSchema { Writable = true }.ListTablesAsync(ct));
        var schema = new StockSchema { Additional = orders };
        var profile = ReadCatalog.Parse(Example);
        profile.Tables.Add("orders", new(orders.Columns.Select(c => c.Name).ToArray(), ["generic.read"],
            profile.Tables[Stock.Name].Operations.Keys.ToDictionary(k => k, _ => new[] { "generic.read" })));
        var auth = new StockAuth();
        if (!read) auth.Scopes.Remove("inventory.read");
        if (!export) auth.Scopes.Remove("inventory.export");
        var user = await auth.ValidateAsync("user", ct);
        using var transport = new StockTransport();
        await using var app = StockHost(schema, auth, transport, extended: true, profile).Build();
        using var scope = app.Services.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<CatalogAuthorization>();
        var tools = app.Services.GetRequiredService<ToolCatalog>();
        var names = await access.VisibleAsync(user, ct);
        Assert.Equal(expected, names.Count);
        Assert.Contains("get_orders", names);
        Assert.Contains("export_orders_csv", names);
        Assert.Equal(read, names.Contains("list_stock_items"));
        Assert.Equal(read && export, names.Contains("export_stock_items_csv"));
        Assert.Equal(read, access.VisibleTable(Stock, user) != null);
        Assert.Equal(read, (await access.ResolveAsync(Stock, user, ct)).CanRead);
        Assert.Equal(new TablePermissions(true, true, false, false, false), await access.ResolveAsync(orders, user, ct));
        foreach (var tool in tools.Entries)
            Assert.Equal(names.Contains(tool.Name), await access.CanCallAsync(tool, user, ct));

        access.Restrict(new(profile.ReleaseId, user.UserId, "direct", true,
            tools.Entries.Select(t => "generic__" + t.Name).ToArray(), ["public.orders", "public.stock_items"]), user);
        var result = await access.CapabilitiesAsync(user, ct);
        Assert.Equal(names.Select(n => "generic__" + n).Order(StringComparer.Ordinal), result.Tools);
        Assert.Equal(read ? new[] { "public.orders", "public.stock_items" } : ["public.orders"], result.Resources);
        Assert.Empty(transport.Requests);
    }

    private static X509Certificate2 Certificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(15));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    [Fact]
    public async Task IndependentRegistrationsCanNarrowProjections()
    {
        var ct = TestContext.Current.CancellationToken;
        var profile = ReadCatalog.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "generic-candidate.json"), ct));
        var user = await new TestAuth().ValidateAsync("user", ct);
        var schema = new ToggleSchema();
        var services = new ServiceCollection();
        services.AddSingleton<ISchemaIntrospector>(schema);
        var features = new FeatureOptions();
        var original = new ToolCatalog(features, profile, [typeof(GenericMcp.Tools.Generated.OrdersTools)]);
        Assert.Equal(7, original.Tools.Count);
        profile = ReadCatalog.Parse(JsonSerializer.Serialize(profile, JsonSerializerOptions.Web));
        profile.Tables["orders"].Operations.Remove("row.export");
        services.AddSingleton(original);
        services.AddScoped<CatalogAuthorization>();
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<CatalogAuthorization>();
        var live = await access.VisibleAsync(user, ct);
        Assert.Equal(7, live.Count);
        var preview = new CatalogAuthorization(new ToolCatalog(features, profile, [typeof(GenericMcp.Tools.Generated.OrdersTools)]),
            schema, scope.ServiceProvider);
        var candidate = await preview.VisibleAsync(user, ct);
        Assert.Equal(6, candidate.Count);
        Assert.Equal(["export_orders_csv"], live.Except(candidate).ToArray());
        Assert.Contains("export_orders_csv", await access.VisibleAsync(user, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapabilitiesRequirePinnedPeerAuthenticatedSubjectAndExactRelease(bool delegated)
    {
        var ct = TestContext.Current.CancellationToken;
        var auth = new StockAuth();
        auth.Scopes.Remove("inventory.export");
        var subject = (await auth.ValidateAsync("user", ct)).UserId;
        using var server = Certificate("server");
        using var peer = Certificate("delegation");
        using var other = Certificate("other-service");
        using var transport = new StockTransport();
        var schema = new StockSchema();
        var builder = StockHost(schema, auth, transport);
        using var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        int port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        builder.Configuration["Catalog:CapabilitiesPort"] = port.ToString();
        builder.Configuration["Catalog:DelegatedOnly"] = delegated.ToString();
        builder.Configuration["Catalog:DelegationCertificateSha256"] = peer.GetCertHashString(HashAlgorithmName.SHA256);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, port, listen => listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = server, ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                ClientCertificateValidation = (cert, _, _) => cert.Equals(peer) || cert.Equals(other)
            }));
        });
        await using var app = builder.Build();
        app.UseCapabilities();
        app.MapAuthenticatedMcp();
        portProbe.Stop();
        await app.StartAsync(ct);
        HttpClient Client(X509Certificate2 cert) => new(new HttpClientHandler
        {
            ClientCertificates = { cert },
            ServerCertificateCustomValidationCallback = (_, actual, _, _) => server.Equals(actual)
        }) { BaseAddress = new Uri($"https://127.0.0.1:{port}") };

        using var http = Client(peer);
        using var wrong = Client(other);
        using var main = new HttpClient { BaseAddress = new Uri(app.Urls.Single(u => u.StartsWith("http://", StringComparison.Ordinal))) };
        const string path = "/internal/capabilities";
        var input = new CapabilityRequest("stock-example-v1", subject, "direct", true,
            ["generic__list_stock_items", "generic__export_stock_items_csv"], ["public.stock_items"]);
        async Task<string> Send(HttpClient client, object body, HttpStatusCode status, string uri = path)
        {
            using var content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web),
                Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(uri, content, ct);
            Assert.Equal(status, response.StatusCode);
            return await response.Content.ReadAsStringAsync(ct);
        }

        await Send(main, input, delegated ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound);
        await Send(http, input, delegated ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound, "/mcp");
        await Send(http, input, HttpStatusCode.Unauthorized);
        wrong.DefaultRequestHeaders.Authorization = new("Bearer", "user");
        await Send(wrong, input, HttpStatusCode.Forbidden);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "privileged");
        await Send(http, input, HttpStatusCode.Forbidden);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "user");
        await Send(http, input with { Subject = "someone-else" }, HttpStatusCode.Forbidden);
        await Send(http, input with { ReleaseId = "old" }, HttpStatusCode.Forbidden);
        await Send(http, input with { Kind = "other" }, HttpStatusCode.Forbidden);
        await Send(http, input with { ReadOnly = false }, HttpStatusCode.Forbidden);
        await Send(http, input with { Kind = "nested" }, HttpStatusCode.Forbidden);
        await Send(http, input with { Kind = "nested", Tools = ["generic__list_stock_items"] }, HttpStatusCode.Forbidden);
        Assert.Contains("generic__get_stock_items", await Send(http,
            input with { Kind = "nested", Tools = ["generic__get_stock_items"] }, HttpStatusCode.OK));
        Assert.Contains("public.stock_items", await Send(http,
            input with { Kind = "nested", Tools = ["generic__describe_table"] }, HttpStatusCode.OK));
        await Send(http, input with { Kind = "nested", Tools = ["generic__list_tables"] }, HttpStatusCode.Forbidden);
        await Send(http, input with { Tools = ["generic__get_orders"] }, HttpStatusCode.Forbidden);
        await Send(http, input with { Tools = [input.Tools[0], input.Tools[0]] }, HttpStatusCode.Forbidden);
        await Send(http, input with { Resources = ["public.unapproved"] }, HttpStatusCode.Forbidden);
        await Send(http, new { input.ReleaseId, input.Subject, input.Kind, input.ReadOnly, input.Tools, input.Resources, scopes = new[] { "inventory.export" } },
            HttpStatusCode.BadRequest);
        await Send(http, new { input.ReleaseId, input.Subject, input.Kind, input.ReadOnly, input.Tools }, HttpStatusCode.BadRequest);
        var result = await Send(http, input, HttpStatusCode.OK);
        Assert.Equal("""{"releaseId":"stock-example-v1","tools":["generic__list_stock_items"],"resources":["public.stock_items"]}""", result);
        var empty = await Send(http, input with { Resources = [] }, HttpStatusCode.OK);
        Assert.Equal("""{"releaseId":"stock-example-v1","tools":[],"resources":[]}""", empty);
        if (delegated)
        {
            var list = new { jsonrpc = "2.0", id = 22, method = "tools/list" };
            await Send(main, list, HttpStatusCode.Forbidden, "/mcp");
            await Send(http, list, HttpStatusCode.Forbidden, "/mcp");
            var restriction = input with { Tools = ["generic__list_stock_items"] };
            var bodySha256 = Convert.ToHexStringLower(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(list, JsonSerializerOptions.Web)));
            var header = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { restriction, bodySha256 },
                JsonSerializerOptions.Web));
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
            http.DefaultRequestHeaders.Add("X-Mcp-Context", header);
            await Send(http, list, HttpStatusCode.Forbidden, "/mcp");
            http.DefaultRequestHeaders.Add("X-Mcp-Read-Only", "true");
            await Send(http, new { jsonrpc = "2.0", id = 23, method = "tools/list" }, HttpStatusCode.Forbidden, "/mcp");
            var reply = await Send(http, list, HttpStatusCode.OK, "/mcp");
            Assert.Contains("list_stock_items", reply);
            Assert.DoesNotContain("count_stock_items", reply);
            Assert.DoesNotContain("list_tables", reply);
            http.DefaultRequestHeaders.Remove("X-Mcp-Context");
        }
        auth.Scopes.Clear();
        Assert.Equal(empty, await Send(http, input, HttpStatusCode.OK));
        schema.Fail = true;
        await Send(http, input, HttpStatusCode.ServiceUnavailable);
        Assert.Empty(transport.Requests);
    }
}
