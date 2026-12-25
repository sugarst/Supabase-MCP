using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Confirmation;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Tools;
using GenericMcp.Tools.Generated;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Supabase.Postgrest.Interfaces;
using Supabase.Postgrest.Models;

namespace GenericMcp.Tests;

/// <summary>
/// 生成工具 <c>delete_orders</c> 的真实 HTTP 集成测试：
/// 无状态 HTTP 传输 + 协议 2026-07-28（MRTR）走完"首轮确认请求 → 用户确认 → 重试执行"。
/// </summary>
public class MrtrHttpIntegrationTests
{
    private static readonly string Secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private static readonly Guid OrderId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private sealed class FixedPrincipalAccessor : ICurrentPrincipalAccessor
    {
        public static readonly AuthenticatedPrincipal Principal = new(
            "user-1", "tenant-a", new HashSet<string>(StringComparer.Ordinal), "jwt-token", new ClaimsPrincipal());

        public Task<AuthenticatedPrincipal> GetRequiredAsync(CancellationToken ct = default) =>
            Task.FromResult(Principal);

        public Task<AuthenticatedPrincipal?> TryGetAsync(CancellationToken ct = default) =>
            Task.FromResult<AuthenticatedPrincipal?>(Principal);
    }

    private sealed class CollectingAuditSink : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class AllowWriteIntrospector : ISchemaIntrospector
    {
        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TableInfo>>([]);

        public Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default) =>
            Task.FromResult<TableInfo?>(new TableInfo(
                "public",
                tableName,
                null,
                [new ColumnInfo("id", "uuid", false, true, null)],
                AllowWrite: true));

        public Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class RecordingGateway : IPostgrestTableGateway, IPostgrestGateway
    {
        public int DeleteCalls { get; private set; }

        public Task<IReadOnlyList<T>> GetAsync<T>(
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure, string userJwt, CancellationToken ct = default)
            where T : BaseModel, new() => Task.FromResult<IReadOnlyList<T>>([]);

        public Task<int> CountAsync<T>(
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure, string userJwt, CancellationToken ct = default)
            where T : BaseModel, new() => Task.FromResult(0);

        public Task<string> GetCsvAsync<T>(
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure, string userJwt, CancellationToken ct = default)
            where T : BaseModel, new() => Task.FromResult(string.Empty);

        public Task<T?> InsertAsync<T>(T row, string userJwt, CancellationToken ct = default)
            where T : BaseModel, new() => Task.FromResult<T?>(row);

        public Task<T?> UpdateAsync<T>(
            T row, Func<IPostgrestTable<T>, IPostgrestTable<T>> configure, string userJwt, CancellationToken ct = default)
            where T : BaseModel, new() => Task.FromResult<T?>(row);

        public Task<IReadOnlyList<T>> DeleteAsync<T>(
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure, string userJwt, CancellationToken ct = default)
            where T : BaseModel, new()
        {
            throw new InvalidOperationException("Direct DML is forbidden.");
        }

        public Task<string> RpcAsync(string functionName, IReadOnlyDictionary<string, object> parameters,
            string userJwt, CancellationToken ct = default)
        {
            if (functionName == "mcp_order_revision") return Task.FromResult("""{"revision":"72"}""");
            Assert.Equal("mcp_apply_order", functionName);
            Assert.Equal("delete_orders", parameters["p_tool"]);
            Assert.Equal("72", parameters["p_revision"]);
            DeleteCalls++;
            return Task.FromResult("""{"deletedCount":1}""");
        }
    }

    [Fact]
    public async Task DeleteOrders_RequiresMrtrConfirmation_ThenExecutes()
    {
        var audit = new CollectingAuditSink();
        var gateway = new RecordingGateway();
        var principal = new FixedPrincipalAccessor();
        var features = new FeatureOptions { Extended = true, WriteAdapter = OrderWriteAdapter.Name };
        features.Crud.Write = true;
        var featuresOptions = Options.Create(features);
        var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions { Enabled = false }));
        var guard = new ToolGuard(audit, limiter);
        var confirmation = new ConfirmationService(new ConfirmationOptions { Secret = Secret, TtlSeconds = 180 });
        var introspector = new AllowWriteIntrospector();
        var writer = new WriteToolExecutor(confirmation, guard, introspector, featuresOptions, gateway, new OrderWriteAdapter());
        var ordersTools = new OrdersTools(gateway, principal, guard, featuresOptions, introspector, writer);

        var deleteTool = McpServerTool.Create(
            typeof(OrdersTools).GetMethod(nameof(OrdersTools.DeleteOrders))!,
            ordersTools);
        Assert.Equal("delete_orders", deleteTool.ProtocolTool.Name);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddMcpServer()
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools([deleteTool]);

        await using var app = builder.Build();
        app.MapMcp("/mcp");
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            // 1) 首轮：不带 requestState → 返回 input_required（确认表单），不执行写操作
            var first = await CallToolAsync(http, "delete_orders", new Dictionary<string, object?>
            {
                ["id"] = OrderId,
            }, requestState: null, inputResponses: null, ct: ct);

            var firstResult = first.GetProperty("result");
            Assert.Equal("input_required", firstResult.GetProperty("resultType").GetString());

            var token = firstResult.GetProperty("requestState").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            var elicitParams = firstResult.GetProperty("inputRequests").GetProperty("confirm").GetProperty("params");
            Assert.Equal("form", elicitParams.GetProperty("mode").GetString());
            Assert.Contains("delete_orders", elicitParams.GetProperty("message").GetString()!, StringComparison.Ordinal);
            Assert.Equal(0, gateway.DeleteCalls);
            Assert.Equal("delete_orders.confirm", Assert.Single(audit.Records).ToolName);

            // 2) 重试：带 requestState + 用户确认 → 校验通过后执行并审计
            var retry = await CallToolAsync(http, "delete_orders", new Dictionary<string, object?>
            {
                ["id"] = OrderId,
            }, token, new Dictionary<string, object?>
            {
                ["confirm"] = new Dictionary<string, object?>
                {
                    ["action"] = "accept",
                    ["content"] = new Dictionary<string, object?> { ["confirm"] = true },
                },
            }, ct);

            var text = retry.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
            Assert.Contains("deletedCount", text, StringComparison.Ordinal);
            Assert.Equal(1, gateway.DeleteCalls);

            var record = Assert.Single(audit.Records, r => r.ToolName == "delete_orders");
            Assert.True(record.Success);
            Assert.Equal("delete_orders", record.ToolName);
            Assert.False(string.IsNullOrWhiteSpace(record.ConfirmationId));

            // 3) 重放同一令牌 → 拒绝
            var replay = await CallToolAsync(http, "delete_orders", new Dictionary<string, object?>
            {
                ["id"] = OrderId,
            }, token, new Dictionary<string, object?>
            {
                ["confirm"] = new Dictionary<string, object?>
                {
                    ["action"] = "accept",
                    ["content"] = new Dictionary<string, object?> { ["confirm"] = true },
                },
            }, ct);

            var error = replay.GetProperty("result").GetProperty("isError").GetBoolean();
            Assert.True(error);
            Assert.Equal(1, gateway.DeleteCalls);
        }
        finally
        {
            await app.StopAsync(ct);
        }
    }

    private static async Task<JsonElement> CallToolAsync(
        HttpClient http,
        string name,
        Dictionary<string, object?> arguments,
        string? requestState,
        Dictionary<string, object?>? inputResponses,
        CancellationToken ct)
    {
        // 2026-07-28 无状态协议：不握手，每次请求在 params._meta 携带版本与客户端能力。
        var parameters = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["arguments"] = arguments,
            ["_meta"] = new Dictionary<string, object?>
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new Dictionary<string, object?>
                {
                    ["elicitation"] = new Dictionary<string, object?> { ["form"] = new Dictionary<string, object?>() },
                },
                ["io.modelcontextprotocol/clientInfo"] = new Dictionary<string, object?>
                {
                    ["name"] = "generic-mcp-tests",
                    ["version"] = "1.0",
                },
            },
        };

        if (requestState is not null)
        {
            parameters["requestState"] = requestState;
        }

        if (inputResponses is not null)
        {
            parameters["inputResponses"] = inputResponses;
        }

        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = parameters,
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = content };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        var json = ExtractJson(body);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string ExtractJson(string body)
    {
        // Streamable HTTP 以 SSE 返回（event: message\ndata: {...}）；兼容纯 JSON 响应
        foreach (var line in body.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("data:", StringComparison.Ordinal))
            {
                return trimmed["data:".Length..].Trim();
            }
        }

        return body.Trim();
    }
}
