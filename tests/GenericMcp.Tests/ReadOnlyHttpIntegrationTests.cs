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

public sealed class ReadOnlyHttpIntegrationTests
{
    [Theory]
    [InlineData("user", true, false)]
    [InlineData("reader", false, false)]
    [InlineData("directory", true, true)]
    public async Task ExtendedCatalogChecksCallerAndLiveWriteFlag(string token, bool writes, bool directory)
    {
        var ct = TestContext.Current.CancellationToken;
        var schema = new ToggleSchema { Writable = true };
        var features = new FeatureOptions
        {
            Extended = true, AdminTools = true, DirectorySubjects = ["directory"],
            StorageBuckets = ["mcp-demo"], Crud = new() { Write = true }
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
        builder.Services.AddSingleton<IAuthProvider, TestAuth>();
        builder.Services.AddSingleton<ISchemaIntrospector>(schema);
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions()));
        builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<ToolGuard>();
        builder.Services.AddToolCatalog(features);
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
        Assert.Equal(writes, tools.Contains("insert_orders"));
        Assert.Equal(directory, tools.Contains("auth_list_users"));
        Assert.Contains("list_files", tools);
        Assert.DoesNotContain("invoke_function", tools);
        Assert.DoesNotContain("run_sql", tools);
        Assert.DoesNotContain("export_table_csv", tools);
        schema.Writable = false;
        tools = await ListAsync(http, ct);
        Assert.Contains("list_orders", tools);
        Assert.DoesNotContain("insert_orders", tools);
        Assert.DoesNotContain("delete_orders", tools);
        Assert.DoesNotContain("update_orders", tools);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogAndCallsEnforceTheReadOnlyLaunch(bool exportEnabled)
    {
        var ct = TestContext.Current.CancellationToken;
        var schema = new ToggleSchema();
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
        builder.Services.AddSingleton(Options.Create(new RateLimitOptions { PermitsPerMinute = 4 }));
        builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
        builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        builder.Services.AddSingleton<ToolGuard>();
        builder.Services.AddToolCatalog(features);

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
        Assert.DoesNotContain("list_orders", await ListAsync(http, ct));
        using var withdrawn = await RequestAsync(http, "tools/call", ct, new { name = "list_orders", arguments = new { } });
        using var denied = await ParseAsync(withdrawn, ct);
        Assert.True(IsError(denied.RootElement));
        Assert.Equal(1, gateway.ReadCalls);

        using var limited = await RequestAsync(http, "tools/call", ct, new { name = "list_tables", arguments = new { } });
        using var limitedResult = await ParseAsync(limited, ct);
        Assert.True(IsError(limitedResult.RootElement));
    }

    private static Task<HttpResponseMessage> RequestAsync(
        HttpClient http, string method, CancellationToken ct, object? parameters = null) =>
        http.PostAsJsonAsync("mcp", new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } }, ct);

    private static async Task<string[]> ListAsync(HttpClient http, CancellationToken ct)
    {
        using var response = await RequestAsync(http, "tools/list", ct);
        using var document = await ParseAsync(response, ct);
        return document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()!).ToArray();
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

        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TableInfo>>(Exposed ? [new("public", "orders", null, [], Writable)] : []);

        public Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default) =>
            Task.FromResult<TableInfo?>(Exposed && tableName == "orders" ? new("public", "orders", null, [], Writable) : null);

        public Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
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
                [new Claim("role", role), new Claim("sub", bearerToken), new Claim("read_only", (bearerToken == "reader").ToString())], "test"));
            return Task.FromResult(new AuthenticatedPrincipal("test-user", "tenant-a", new HashSet<string>(), bearerToken, claims));
        }
    }
}
