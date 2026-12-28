using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Delegation;
using GenericMcp.Host;
using GenericMcp.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

internal sealed class PlatformCheck : IAuthProvider
{
    public AuthMode Mode => AuthMode.Supabase;
    public Task<AuthenticatedPrincipal> ValidateAsync(string bearerToken, CancellationToken ct = default)
    {
        if (bearerToken != "fixture") throw new UnauthorizedAccessException();
        const string id = "11111111-1111-1111-1111-111111111111";
        var claims = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("role", "authenticated"), new Claim("sub", id), new Claim("iss", "fixture")], "test"));
        return Task.FromResult(new AuthenticatedPrincipal(id, "a",
            new HashSet<string> { "generic.read", "inventory.read", "inventory.export" }, bearerToken, claims));
    }

    private static ReadCatalog LoadProfile(string root)
    {
        var output = Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT");
        if (string.IsNullOrEmpty(output))
            return ReadCatalog.Parse(File.ReadAllText(Path.Combine(root, "catalog/stock-items.example.json")));

        // Exercise the generated release with the actual platform loaders, including an empty business set.
        ReadCatalog? active = null;
        for (var revision = 1; revision <= 3; revision++)
        {
            var bundle = Path.Combine(output, "inventory-only", $"r{revision}");
            var file = Path.Combine(bundle, "delegation.json");
            var digest = Vault.Hash(File.ReadAllText(file));
            using var config = new ConfigurationManager
            {
                ["CATALOG_ENVIRONMENT"] = "fixture",
                ["CATALOG_GENERIC_SHA256"] = Vault.Hash(File.ReadAllText(Path.Combine(bundle, "generic.json"))),
                ["CATALOG_MODE"] = "enforce", ["CATALOG_FILE"] = file,
                ["CATALOG_SHA256"] = digest, ["CATALOG_APPROVED_SHA256"] = digest,
                ["GENERIC"] = "https://generic/mcp", ["CAPABILITIES"] = "https://generic/internal/capabilities",
                ["GATEWAY"] = "https://gateway/mcp", ["AUTH_MODE"] = "Keycloak", ["ISSUER"] = "https://issuer/realms/test",
                ["RESOURCE"] = "https://gateway/mcp", ["AUTH_URL"] = "https://auth",
                ["IDENTITY_GUARD"] = "true", ["RENEW_SESSIONS"] = "true", ["EVENTS_CLIENT"] = "events",
                ["EVENTS_SECRET"] = "fixture-4", ["GATEWAY_TOKEN_ISSUER"] = "https://signer",
                ["GATEWAY_TOKEN_AUDIENCE"] = "https://internal", ["GATEWAY_SIGNING_KID"] = "test",
                ["GATEWAY_SIGNING_PEM"] = "fixture", ["WEB_CLIENT"] = "desktop", ["EXCHANGE_CLIENT"] = "exchange",
                ["EXCHANGE_SECRET"] = "fixture-1", ["PUBLISHABLE_KEY"] = "sb_publishable_fixture", ["SEAL_KEY"] = "fixture-3"
            };
            if (revision == 2) config["INVENTORY_WORKLOAD_KEY"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var settings = new Settings(config);
            settings.Validate();
            var profile = ReadCatalog.Parse(File.ReadAllText(Path.Combine(bundle, "generic.json")));
            var policy = settings.Candidate!;
            if (policy.ReleaseId != profile.ReleaseId || policy.Revision != revision ||
                policy.Direct.Length != 7 || policy.Rules.Length != (revision == 2 ? 1 : 0))
                throw new InvalidOperationException("Generated release and platform disagree.");
            if (revision == 2) active = profile;
        }
        Console.WriteLine("PASS platform loads inventory-only r1/r2/r3 without legacy credentials");
        return active!;
    }

    internal static async Task Run(NpgsqlConnection db, NpgsqlConnectionStringBuilder connection, string root)
    {
        if (new[] { typeof(ToolCatalog), typeof(DiscoveryTools), typeof(FeatureOptions), typeof(ReleasePolicy) }
            .Any(type => type.Assembly.GetTypes().Any(t => t.Name is "OrdersTools" or "OrderWriteAdapter" or "OrderReceiptTools")))
            throw new InvalidOperationException("Unexpected platform extension.");
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using (var grant = new NpgsqlCommand($"alter role mcp_readonly login password '{password}'", db))
            await grant.ExecuteNonQueryAsync();
        var reader = new NpgsqlConnectionStringBuilder(connection.ConnectionString)
            { Username = "mcp_readonly", Password = password };
        var features = new FeatureOptions();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.AddSingleton<IAuthProvider>(new PlatformCheck());
        using var transport = new InventoryTransport(db);
        var provider = new SupabaseClientProvider(Options.Create(new SupabaseOptions
            { Url = "https://fixture.invalid", PublishableKey = "sb_publishable_fixture-key" }), transport);
        services.AddSingleton<IPostgrestTableGateway>(new SupabaseTableGateway(provider));
        services.AddScoped<ICurrentPrincipalAccessor, HttpCurrentPrincipalAccessor>();
        services.AddSingleton(Options.Create(new DatabaseOptions { ReadOnlyConnectionString = reader.ConnectionString }));
        services.AddSingleton<ISchemaIntrospector, SchemaIntrospector>();
        services.AddSingleton(Options.Create(features));
        services.AddSingleton(Options.Create(new RateLimitOptions()));
        services.AddSingleton<IRateLimiter, ToolRateLimiter>();
        services.AddSingleton<IAuditSink, LoggingAuditSink>();
        services.AddSingleton<ToolGuard>();
        services.AddToolCatalog(features, LoadProfile(root), [typeof(GenericMcp.Tools.Generated.Stock.StockItemsTools)]);
        await using var app = builder.Build();
        app.MapAuthenticatedMcp();
        await app.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        http.DefaultRequestHeaders.Authorization = new("Bearer", "fixture");
        async Task<JsonElement> Rpc(string method, object args)
        {
            using var response = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method, @params = args });
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync();
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                body = body.Split('\n').First(s => s.StartsWith("data:", StringComparison.Ordinal))[5..];
            return JsonSerializer.Deserialize<JsonElement>(body).GetProperty("result");
        }

        var list = await Rpc("tools/list", new { });
        var names = list.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order();
        if (!names.SequenceEqual(["count_stock_items","describe_table","export_stock_items_csv","get_stock_items",
            "list_stock_items","list_tables","list_views"]))
            throw new InvalidOperationException("Unexpected discovery result: " + string.Join(',', names));
        var result = await Rpc("tools/call", new { name = "describe_table", arguments = new { tableName = "stock_items" } });
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        if (!text.Contains("available") || text.Contains("private_note") || text.Contains("tenant_id"))
            throw new InvalidOperationException("Unexpected inventory projection.");
        async Task<string> Call(string name, object args)
        {
            var reply = await Rpc("tools/call", new { name, arguments = args });
            var body = reply.GetProperty("content")[0].GetProperty("text").GetString()!;
            if (reply.TryGetProperty("isError", out var failed) && failed.GetBoolean())
                throw new InvalidOperationException("Inventory call failed: " + name + " " + body);
            return body;
        }
        var tables = JsonSerializer.Deserialize<JsonElement>(await Call("list_tables", new { }));
        if (tables.GetArrayLength()!=1 || tables[0].GetProperty("ColumnCount").GetInt32()!=3 ||
            await Call("list_views",new { })!="[]" ||
            await Call("describe_table",new { tableName="unapproved" })!="null")
            throw new InvalidOperationException("Unexpected visible objects.");
        var rows = JsonSerializer.Deserialize<JsonElement>(await Call("list_stock_items",new { limit=10 }));
        var second = JsonSerializer.Deserialize<JsonElement>(await Call("list_stock_items",new { limit=1, offset=1 }));
        if (rows.GetArrayLength()!=2 || second.GetArrayLength()!=1 || !JsonElement.DeepEquals(second[0],rows[1]) ||
            await Call("count_stock_items",new { })!="""{"count":2}""")
            throw new InvalidOperationException("RLS or paging mismatch.");
        var csv = (await Call("export_stock_items_csv", new { })).ReplaceLineEndings("\n").TrimEnd().Split('\n');
        if (csv.Length!=3 || csv[0]!="id,sku,available") throw new InvalidOperationException("Unexpected CSV.");
        for (var i=0; i<2; i++)
        {
            var row = rows[i];
            var key = row.GetProperty("id").GetGuid();
            var single = JsonSerializer.Deserialize<JsonElement>(await Call("get_stock_items",new { id=key }));
            if (!JsonElement.DeepEquals(row,single) || row.EnumerateObject().Count()!=3 ||
                csv[i+1]!=$"{key},{row.GetProperty("sku")},{row.GetProperty("available")}")
                throw new InvalidOperationException("List, single lookup and CSV disagree.");
        }
        foreach (var hidden in new[] { "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", "cccccccc-cccc-cccc-cccc-cccccccccccc" })
            if (await Call("get_stock_items",new { id=hidden })!="null")
                throw new InvalidOperationException("Cross-user or cross-tenant row returned.");
        Console.WriteLine("PASS seven inventory HTTP tools, SDK projection, RLS, pagination and CSV reconciliation");
        await using (var close = new NpgsqlCommand("update public.mcp_exposed_tables set exposed=false", db))
            await close.ExecuteNonQueryAsync();
        var stale = await Rpc("tools/call", new { name = "get_stock_items", arguments = new { id = Guid.NewGuid() } });
        if (!stale.GetProperty("isError").GetBoolean() ||
            (await Rpc("tools/list", new { })).GetProperty("tools").GetArrayLength() != 3)
            throw new InvalidOperationException("Cached table remained callable.");
        Console.WriteLine("PASS platform assemblies and real HTTP discovery 7 -> 3, projected columns and stale call rejection");
    }
}
