using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Host;
using GenericMcp.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

public sealed partial class ReadOnlyHttpIntegrationTests
{
    // Exercise production registration, HTTP filters and serialization with a synthetic data source.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogSnapshotOfReadTools(bool extended)
    {
        var ct = TestContext.Current.CancellationToken;
        var features = new FeatureOptions { Extended = extended };
        var row = new GenericMcp.Tools.Generated.Models.OrdersRow
        {
            Id = Guid.Parse("11111111-1111-4111-8111-111111111111"),
            UserId = Guid.Parse("22222222-2222-4222-8222-222222222222"),
            TenantId = "fixture", CreatedAt = DateTime.UnixEpoch, Amount = 12.50m, Status = "paid"
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
        builder.Services.AddSingleton<IAuthProvider, TestAuth>();
        builder.Services.AddSingleton<IToolRoleStore>(new TestRoles());
        builder.Services.AddSingleton<ISchemaIntrospector>(new ToggleSchema { Writable = true, Sample = true });
        var gateway = new GeneratedToolsTests.FakeTables { Row = row, CountResult = 1 };
        builder.Services.AddSingleton<IPostgrestTableGateway>(gateway);
        builder.Services.AddSingleton(Options.Create(features));
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions()));
        builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<ToolGuard>();
        builder.Services.AddToolCatalog(features, generatedTypes: [typeof(GenericMcp.Tools.Generated.OrdersTools)],
            adapter: features.Extended && features.Crud.Write ? new OrderWriteAdapter() : null);
        await using var app = builder.Build();
        app.MapAuthenticatedMcp();
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "user");
        using var response = await RequestAsync(http, "tools/list", ct);
        using var document = await ParseAsync(response, ct);
        var tools = document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .OrderBy(t => t.GetProperty("name").GetString(), StringComparer.Ordinal).ToArray();
        var inputs = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["list_tables"] = new { }, ["list_views"] = new { }, ["describe_table"] = new { tableName = "orders" },
            ["list_orders"] = new { }, ["get_orders"] = new { id = row.Id },
            ["count_orders"] = new { }, ["export_orders_csv"] = new { }
        };
        Assert.Equal(inputs.Keys, tools.Select(t => t.GetProperty("name").GetString()));
        var samples = new Dictionary<string, object>();
        foreach (var (name, arguments) in inputs)
        {
            using var call = await RequestAsync(http, "tools/call", ct, new { name, arguments });
            using var result = await ParseAsync(call, ct);
            Assert.False(IsError(result.RootElement), name);
            var block = Assert.Single(result.RootElement.GetProperty("result").GetProperty("content").EnumerateArray());
            Assert.Equal("text", block.GetProperty("type").GetString());
            var text = block.GetProperty("text").GetString()!;
            object[] rejectedArguments = name switch
            {
                "list_orders" => [new { limit = 0 }, new { limit = 1001 }, new { offset = -1 }],
                "export_orders_csv" => [new { limit = 0 }, new { limit = 1001 }],
                _ => []
            };
            var reads = gateway.ReadCalls;
            foreach (var invalid in rejectedArguments)
            {
                using var denied = await RequestAsync(http, "tools/call", ct, new { name, arguments = invalid });
                using var error = await ParseAsync(denied, ct);
                Assert.True(IsError(error.RootElement), name);
                Assert.Equal(reads, gateway.ReadCalls);
            }
            samples.Add(name, new { arguments, text, rejectedArguments });
        }
        if (Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            var authorization = app.Services.GetRequiredService<ToolCatalog>().Entries.ToDictionary(t => t.Name, t => new
            {
                operation = t.Operation.StartsWith("metadata.", StringComparison.Ordinal) ? "metadata" : t.Operation,
                resource = t.Table == null ? "public" : "public." + t.Table
            });
            await File.WriteAllTextAsync(Path.Combine(output, extended ? "generic-extended.json" : "generic.json"),
                JsonSerializer.Serialize(new { tools, samples, authorization }), ct);
        }
    }

    [Theory]
    [InlineData("review", "schema", true)]
    [InlineData("generic", "schema", false)]
    [InlineData("review", "../orders", false)]
    public async Task InvalidScopedAuditRegistrationFailsBeforeStartup(string service, string tool, bool reuse)
    {
        var builder = WebApplication.CreateBuilder();
        var key = new string('a', 64);
        builder.Configuration["Audit:Workloads:order:Tools:check_order:Key"] = key;
        builder.Configuration[$"Audit:Workloads:{service}:Tools:{tool}:Key"] =
            reuse ? key.ToUpperInvariant() : new string('b', 64);
        await using var app = builder.Build();
        var sink = new LoggingAuditSink(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LoggingAuditSink>.Instance);
        var error = Assert.Throws<InvalidOperationException>(() => app.UseWorkloadAudit(sink));
        Assert.Contains("Invalid audit workload", error.Message);
    }

    [Theory]
    [InlineData("user", 0)]
    [InlineData("reader", 8)]
    [InlineData("user", 1)]
    [InlineData("user", 2)]
    [InlineData("user", 4)]
    [InlineData("user", 3)]
    [InlineData("user", 8)]
    [InlineData("directory", 2)]
    [InlineData("directory", 8)]
    public async Task ExtendedCatalogChecksCallerAndLiveWriteFlag(string token, int mask)
    {
        var ct = TestContext.Current.CancellationToken;
        var grants = new TestRoles { Current = (ToolRoles)mask };
        var effective = token == "reader" ? 0 : mask;
        var writes = (effective & 10) != 0;
        var directory = token == "directory" && effective == 8;
        var schema = new ToggleSchema { Writable = true };
        var features = new FeatureOptions
        {
            Extended = true, WriteAdapter = "orders-v1", AdminTools = true, DirectorySubjects = [DirectoryId], RunSql = true,
            StorageBuckets = ["mcp-demo"], Crud = new() { Write = true }
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
        builder.Services.AddSingleton<IAuthProvider, TestAuth>();
        builder.Services.AddSingleton<ISchemaIntrospector>(schema);
        builder.Services.AddSingleton<IToolRoleStore>(grants);
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions()));
        builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<ToolGuard>();
        builder.Services.AddToolCatalog(features, generatedTypes: [typeof(GenericMcp.Tools.Generated.OrdersTools)],
            adapter: features.Extended && features.Crud.Write ? new OrderWriteAdapter() : null);
        await using var app = builder.Build();
        app.MapAuthenticatedMcp("/extended/mcp");
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/extended/") };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        using (var unauthorized = await RequestAsync(http, "tools/list", ct))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using (var other = await http.PostAsJsonAsync("/mcp", new { }, ct))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var tools = await ListAsync(http, ct);
        await AssertPermissions(http, true, writes, effective == 8, ct);
        http.DefaultRequestHeaders.Add("X-Mcp-Read-Only", "true");
        await AssertPermissions(http, true, false, false, ct);
        Assert.DoesNotContain("insert_orders", await ListAsync(http, ct));
        http.DefaultRequestHeaders.Remove("X-Mcp-Read-Only");
        Assert.Equal(writes, tools.Contains("insert_orders"));
        Assert.Equal(writes, tools.Contains("get_order_operation"));
        Assert.Equal(directory, tools.Contains("auth_list_users"));
        Assert.Equal((effective & 12) != 0, tools.Contains("list_files"));
        Assert.DoesNotContain("invoke_function", tools);
        Assert.Equal((effective & 9) != 0, tools.Contains("run_sql"));
        Assert.Equal((effective & 9) != 0, tools.Contains("export_table_csv"));
        Assert.Equal(effective == 8, tools.Contains("delete_orders"));
        Assert.Equal(writes, tools.Contains("update_orders"));
        grants.Current = ToolRoles.Reader;
        await AssertPermissions(http, true, false, false, ct);
        Assert.Equal(7, (await ListAsync(http, ct)).Length);
        foreach (var name in new[] { "insert_orders", "update_orders", "delete_orders", "run_sql",
                     "get_order_operation", "export_table_csv", "list_files", "auth_list_users", "INSERT_ORDERS" })
        {
            using var response = await RequestAsync(http, "tools/call", ct, new { name, arguments = new { } });
            using var result = await ParseAsync(response, ct);
            Assert.True(IsError(result.RootElement));
            Assert.Contains("当前身份无权", result.RootElement.GetProperty("result")
                .GetProperty("content")[0].GetProperty("text").GetString());
        }
        grants.Current = (ToolRoles)mask;
        schema.Writable = false;
        await AssertPermissions(http, false, false, false, ct);
        tools = await ListAsync(http, ct);
        Assert.Contains("list_orders", tools);
        Assert.DoesNotContain("insert_orders", tools);
        Assert.DoesNotContain("delete_orders", tools);
        Assert.DoesNotContain("update_orders", tools);
        Assert.DoesNotContain("get_order_operation", tools);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogAndCallsEnforceTheReadOnlyLaunch(bool exportEnabled)
    {
        var ct = TestContext.Current.CancellationToken;
        var schema = new ToggleSchema { Writable = true };
        var gateway = new GeneratedToolsTests.FakeTables();
        var features = new FeatureOptions { RunSql = true, AdminTools = true, ExportCsv = exportEnabled };
        features.Crud.Write = true;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
        builder.Services.AddSingleton<IAuthProvider, TestAuth>();
        builder.Services.AddSingleton<ISchemaIntrospector>(schema);
        builder.Services.AddSingleton<IPostgrestTableGateway>(gateway);
        builder.Services.AddSingleton(Options.Create(features));
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions { PermitsPerMinute = 6 }));
        builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<ToolGuard>();
        builder.Services.AddToolCatalog(features, generatedTypes: [typeof(GenericMcp.Tools.Generated.OrdersTools)],
            adapter: features.Extended && features.Crud.Write ? new OrderWriteAdapter() : null);

        await using var app = builder.Build();
        app.MapAuthenticatedMcp();
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");

        using (var anonymous = await RequestAsync(http, "tools/list", ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "privileged");
        using (var privileged = await RequestAsync(http, "tools/list", ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, privileged.StatusCode);
        }

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "user");
        var tools = await ListAsync(http, ct);
        await AssertPermissions(http, true, false, false, ct);
        Assert.Contains("list_tables", tools);
        Assert.Contains("list_orders", tools);
        Assert.Equal(exportEnabled, tools.Contains("export_orders_csv"));
        foreach (var name in new[] { "run_sql", "export_table_csv", "auth_list_users", "invoke_function", "insert_orders", "update_orders", "delete_orders" })
        {
            Assert.DoesNotContain(name, tools);
            using var response = await RequestAsync(http, "tools/call", ct, new { name, arguments = new { } });
            using var result = await ParseAsync(response, ct);
            Assert.True(IsError(result.RootElement), name);
        }

        using (var response = await RequestAsync(http, "tools/call", ct, new { name = "list_orders", arguments = new { } }))
        using (var result = await ParseAsync(response, ct))
        {
            Assert.False(IsError(result.RootElement), result.RootElement.GetRawText());
        }
        Assert.Equal(1, gateway.ReadCalls);

        schema.Exposed = false;
        using (var hidden = await RequestAsync(http, "tools/call", ct,
            new { name = "describe_table", arguments = new { tableName = "orders" } }))
        using (var result = await ParseAsync(hidden, ct))
            Assert.Equal("null", result.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("list_orders", await ListAsync(http, ct));
        using var withdrawn = await RequestAsync(http, "tools/call", ct, new { name = "list_orders", arguments = new { } });
        using var denied = await ParseAsync(withdrawn, ct);
        Assert.True(IsError(denied.RootElement));
        Assert.Equal(1, gateway.ReadCalls);

        using var limited = await RequestAsync(http, "tools/call", ct, new { name = "list_tables", arguments = new { } });
        using var limitedResult = await ParseAsync(limited, ct);
        Assert.True(IsError(limitedResult.RootElement));
    }

    private static async Task AssertPermissions(HttpClient http, bool writable, bool writer, bool admin, CancellationToken ct)
    {
        using var response = await RequestAsync(http, "tools/call", ct,
            new { name = "describe_table", arguments = new { tableName = "orders" } });
        using var result = await ParseAsync(response, ct);
        using var table = JsonDocument.Parse(result.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.False(table.RootElement.TryGetProperty("AllowWrite", out _));
        var permissions = table.RootElement.GetProperty("Permissions").Deserialize<TablePermissions>();
        Assert.Equal(new TablePermissions(writable, true, writer, writer, admin), permissions);
    }

    private static Task<HttpResponseMessage> RequestAsync(
        HttpClient http, string method, CancellationToken ct, object? parameters = null) =>
        http.PostAsJsonAsync("mcp", new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } }, ct);

    private static async Task<string[]> ListAsync(HttpClient http, CancellationToken ct)
    {
        using var response = await RequestAsync(http, "tools/list", ct);
        using var document = await ParseAsync(response, ct);
        var catalog = document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        foreach (var name in new[] { "list_tables", "list_views", "describe_table" })
        {
            var item = Assert.Single(catalog, t => t.GetProperty("name").GetString() == name);
            Assert.True(item.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        }
        return catalog.Select(tool => tool.GetProperty("name").GetString()!).ToArray();
    }

    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            body = body.Split('\n').First(line => line.StartsWith("data:", StringComparison.Ordinal))[5..];
        }

        return JsonDocument.Parse(body);
    }

    private static bool IsError(JsonElement root) =>
        root.TryGetProperty("error", out _) ||
        root.TryGetProperty("result", out var result) &&
        result.TryGetProperty("isError", out var error) && error.GetBoolean();

    private sealed class ToggleSchema : ISchemaIntrospector
    {
        public bool Exposed { get; set; } = true;
        public bool Writable { get; set; }
        public bool Sample { get; init; }
        private ColumnInfo[] Columns =>
        [
            new("id", "uuid", false, true, null), new("user_id", "uuid", false, false, null),
            new("tenant_id", "text", true, false, null), new("status", "text", false, false, null),
            new("amount", "numeric", false, false, null),
            new("created_at", "timestamp with time zone", false, false, null)
        ];

        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TableInfo>>(Exposed ? [new("public", "orders", null, Columns, Writable)] : []);

        public Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default) =>
            Task.FromResult<TableInfo?>(Exposed && tableName == "orders" ? new("public", "orders", null, Columns, Writable) : null);

        public Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Sample ? ["fixture_view"] : []);
    }

    private const string DirectoryId = "11111111-1111-1111-1111-111111111111";

    private sealed class TestRoles : IToolRoleStore
    {
        public ToolRoles Current { get; set; }
        public Task<ToolRoles> LoadAsync(string issuer, Guid subject, CancellationToken ct)
        {
            Assert.Equal("https://test.invalid", issuer);
            Assert.NotEqual(Guid.Empty, subject);
            return Task.FromResult(Current);
        }
    }

    private sealed class TestAuth : IAuthProvider
    {
        public AuthMode Mode => AuthMode.Supabase;

        public Task<AuthenticatedPrincipal> ValidateAsync(string bearerToken, CancellationToken ct = default)
        {
            var role = bearerToken switch
            {
                "user" or "reader" or "directory" => "authenticated",
                "privileged" => "service_role",
                _ => throw new UnauthorizedAccessException()
            };
            var claims = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("role", role), new Claim("iss", "https://test.invalid"),
                 new Claim("sub", bearerToken == "directory" ? DirectoryId : "22222222-2222-2222-2222-222222222222"),
                 new Claim("user_metadata", """{"role":"admin"}"""),
                 new Claim("read_only", (bearerToken == "reader").ToString())], "test"));
            return Task.FromResult(new AuthenticatedPrincipal("test-user", "tenant-a", new HashSet<string>(), bearerToken, claims));
        }
    }
}
