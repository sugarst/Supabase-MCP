using System.Security.Claims;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Confirmation;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Tools;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace GenericMcp.Tests;

/// <summary>
/// MRTR 写操作确认流测试（<see cref="WriteToolExecutor"/>）：
/// 首轮返回确认请求，重试校验用户确认与签名令牌后执行并写入确认流水号。
/// </summary>
public class WriteToolExecutorTests
{
    private const string Secret = "unit-test-secret-0123456789abcdef0123456789abcdef";
    private static readonly Guid OrderId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private sealed class FakeIntrospector(bool allowWrite, bool exists = true) : ISchemaIntrospector
    {
        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TableInfo>>([]);

        public Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default) =>
            Task.FromResult(exists
                ? new TableInfo("public", tableName, null,
                    [new ColumnInfo("id", "uuid", false, true, null)], allowWrite)
                : null);

        public Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class CollectingAuditSink : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public Task WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            if (!record.ToolName.EndsWith(".confirm", StringComparison.Ordinal)) Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class Harness
    {
        public required VersionedGateway Rpc { get; init; }
        public required WriteToolExecutor Executor { get; init; }
        public required CollectingAuditSink Audit { get; init; }
        public required FeatureOptions Features { get; init; }
        public required FakeTimeProvider Time { get; init; }
    }

    private static Harness Create(bool allowWrite = true, bool writeEnabled = true, bool exists = true,
        VersionedGateway? gateway = null, IDurableAuditSink? durable = null)
    {
        var audit = new CollectingAuditSink();
        gateway ??= new VersionedGateway();
        var features = new FeatureOptions { Extended = true, WriteAdapter = OrderWriteAdapter.Name };
        features.Crud.Write = writeEnabled;
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions { Enabled = false }));
        var guard = new ToolGuard(durable is null ? audit : durable, limiter);
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-22T00:00:00Z"));
        var confirmation = new ConfirmationService(
            new ConfirmationOptions { Secret = Secret, TtlSeconds = 180 }, time);

        return new Harness
        {
            Executor = new WriteToolExecutor(
                confirmation, guard, new FakeIntrospector(allowWrite, exists), Options.Create(features), gateway, new OrderWriteAdapter()),
            Rpc = gateway,
            Audit = audit,
            Features = features,
            Time = time,
        };
    }

    private static AuthenticatedPrincipal Principal(string userId = "user-1", string? tenantId = "tenant-a") =>
        new(userId, tenantId, new HashSet<string>(StringComparer.Ordinal), "jwt-token", new ClaimsPrincipal());

    private static Dictionary<string, object?> Args(Guid id) => new() { ["id"] = id };

    private static Dictionary<string, InputResponse> Accept(bool confirm = true) => new()
    {
        ["confirm"] = InputResponse.FromElicitResult(new ElicitResult
        {
            Action = "accept",
            Content = new Dictionary<string, JsonElement>
            {
                ["confirm"] = JsonSerializer.SerializeToElement(confirm),
            },
        }),
    };

    private static Dictionary<string, InputResponse> Decline() => new()
    {
        ["confirm"] = InputResponse.FromElicitResult(new ElicitResult { Action = "decline" }),
    };

    [Fact]
    public async Task FirstRound_MrtrUnsupported_RejectsExplicitly()
    {
        var h = Create();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            mrtrSupported: false,
            requestState: null,
            inputResponses: null,
            Principal(),
            "orders",
            "delete_orders",
            Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains("MRTR", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, h.Rpc.Writes);
        Assert.Empty(h.Audit.Records);
    }

    [Fact]
    public async Task FirstRound_ThrowsInputRequiredWithConfirmationFormAndSignedState()
    {
        var h = Create();

        var ex = await Assert.ThrowsAsync<InputRequiredException>(() => h.Executor.ExecuteCoreAsync(
            mrtrSupported: true,
            requestState: null,
            inputResponses: null,
            Principal(),
            "orders",
            "delete_orders",
            Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Equal(0, h.Rpc.Writes);
        Assert.Empty(h.Audit.Records);
        Assert.False(string.IsNullOrWhiteSpace(ex.Result.RequestState));

        var request = Assert.Single(ex.Result.InputRequests!).Value;
        Assert.Equal("confirm", ex.Result.InputRequests!.Keys.Single());
        Assert.Equal("elicitation/create", request.Method);

        var elicit = request.ElicitationParams;
        Assert.NotNull(elicit);
        Assert.Contains("delete_orders", elicit!.Message, StringComparison.Ordinal);
        Assert.Contains("orders", elicit.Message, StringComparison.Ordinal);
        Assert.Contains(OrderId.ToString(), elicit.Message, StringComparison.Ordinal);
        Assert.Contains("confirm", elicit.RequestedSchema!.Required!);
        Assert.IsType<ElicitRequestParams.BooleanSchema>(elicit.RequestedSchema.Properties!["confirm"]);
    }

    [Fact]
    public async Task ConfirmedWriteCannotBypassFailedAuditIntent()
    {
        var sink = new AuditFailureTests.Sink(failIntent: true) { FailResult = false };
        var h = Create(durable: sink);
        var token = await FirstRoundToken(h);
        Assert.DoesNotContain(sink.Events, e => e.Phase == "intent");
        Task<string> Confirm() => h.Executor.ExecuteCoreAsync(true, token, Accept(), Principal(),
            "orders", "delete_orders", Args(OrderId), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(Confirm);
        await Assert.ThrowsAsync<InvalidOperationException>(Confirm);
        Assert.Single(sink.Events, e => e.Phase == "intent");
        Assert.Equal(0, h.Rpc.Writes);
    }

    [Fact]
    public async Task Retry_Accepted_ExecutesAndWritesConfirmationIdToAudit()
    {
        var h = Create();
        var token = await FirstRoundToken(h);

        var result = await h.Executor.ExecuteCoreAsync(
            true, token, Accept(), Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken);

        Assert.Equal("committed", result);
        Assert.Equal(1, h.Rpc.Writes);

        var record = Assert.Single(h.Audit.Records);
        Assert.True(record.Success);
        Assert.Equal("delete_orders", record.ToolName);
        Assert.False(string.IsNullOrWhiteSpace(record.ConfirmationId));
    }

    [Fact]
    public async Task Retry_ReplayedToken_Rejected()
    {
        var h = Create();
        var token = await FirstRoundToken(h);


        await h.Executor.ExecuteCoreAsync(true, token, Accept(), Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, Accept(), Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains("已被使用", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, h.Rpc.Writes);
        Assert.Equal(2, h.Audit.Records.Count);
        Assert.False(h.Audit.Records[1].Success);
        Assert.Equal("failed", h.Audit.Records[1].Error);
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    [InlineData("accept-unchecked")]
    [InlineData("missing-value")]
    [InlineData("wrong-key")]
    public async Task Retry_NotConfirmed_CancelsWithoutExecuting(string mode)
    {
        var h = Create();
        var token = await FirstRoundToken(h);
        var responses = mode switch
        {
            "accept-unchecked" => Accept(confirm: false),
            "missing-value" => new Dictionary<string, InputResponse>
            {
                ["confirm"] = InputResponse.FromElicitResult(new ElicitResult { Action = "accept" })
            },
            "wrong-key" => new Dictionary<string, InputResponse> { ["other"] = Accept()["confirm"] },
            "cancel" => new Dictionary<string, InputResponse>
            {
                ["confirm"] = InputResponse.FromElicitResult(new ElicitResult { Action = "cancel" }),
            },
            _ => Decline(),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, responses, Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains("用户未确认操作", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, h.Rpc.Consumed);
        Assert.Equal(0, h.Rpc.Writes);
        var record = Assert.Single(h.Audit.Records);
        Assert.False(record.Success);
        Assert.Null(record.ConfirmationId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, Accept(), Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RetryChecksProtocolAndReadOnlyClaim()
    {
        var h = Create();
        var token = await FirstRoundToken(h);
        var restricted = Principal() with
        {
            Claims = new ClaimsPrincipal(new ClaimsIdentity([new Claim("read_only", "True")]))
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, Accept(), restricted, "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            false, token, Accept(), Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Retry_MissingInputResponses_Cancels()
    {
        var h = Create();
        var token = await FirstRoundToken(h);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, null, Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains("用户未确认操作", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retry_TamperedParameters_Rejected()
    {
        var h = Create();
        var token = await FirstRoundToken(h, Args(OrderId));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, Accept(), Principal(), "orders", "delete_orders", Args(Guid.NewGuid()),
            TestContext.Current.CancellationToken));

        Assert.Contains("不匹配", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, h.Rpc.Writes);
        Assert.False(Assert.Single(h.Audit.Records).Success);
    }

    [Fact]
    public async Task Retry_DifferentUserOrTool_Rejected()
    {
        var h = Create();
        var token = await FirstRoundToken(h);

        var wrongUser = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, Accept(), Principal(userId: "user-2"), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains("用户", wrongUser.Message, StringComparison.Ordinal);

        // 令牌未被消费：换回正确用户却换工具名仍被拒
        var wrongTool = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, Accept(), Principal(), "orders", "update_orders", Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains("工具", wrongTool.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retry_ExpiredToken_Rejected()
    {
        var h = Create();
        var token = await FirstRoundToken(h);
        h.Time.UtcNow = h.Time.UtcNow.AddSeconds(181);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, token, Accept(), Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains("过期", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteFeatureDisabled_RejectsBeforeConfirmation()
    {
        var h = Create(writeEnabled: false);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, null, null, Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains("Features:Crud:Write=false", ex.Message, StringComparison.Ordinal);
        Assert.Empty(h.Audit.Records);
    }

    [Theory]
    [InlineData(false, true, "allow_write=false")]
    [InlineData(true, false, "不在白名单")]
    public async Task TableNotWritable_RejectsBeforeConfirmation(bool allowWrite, bool exists, string expected)
    {
        var h = Create(allowWrite: allowWrite, exists: exists);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, null, null, Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Empty(h.Audit.Records);
    }

    private sealed class VersionedGateway : IPostgrestGateway
    {
        public int Writes { get; private set; }
        public bool Fail { get; init; }
        public int Consumed { get; private set; }

        public Task<string> RpcAsync(string functionName, IReadOnlyDictionary<string, object> parameters,
            string userJwt, CancellationToken ct = default)
        {
            Assert.Equal("jwt-token", userJwt);
            if (functionName == "mcp_consume_confirmation") { Consumed++; return Task.FromResult("true"); }
            if (functionName == "mcp_order_revision")
            {
                Assert.Equal(OrderId, parameters["p_id"]);
                return Task.FromResult("""{"revision":"812"}""");
            }
            Assert.Equal("mcp_apply_order", functionName);
            Assert.Equal("812", parameters["p_revision"]);
            Assert.NotNull(parameters["p_nonce"]);
            Writes++;
            if (Fail) throw new HttpRequestException();
            return Task.FromResult("committed");
        }
    }

    [Fact]
    public async Task AtomicWrite_BindsOriginalRowRevision_AndNeverFallsBackToLegacyWrite()
    {
        var gateway = new VersionedGateway();
        var h = Create(gateway: gateway);
        var state = await FirstRoundToken(h);
        Assert.StartsWith("812:", state, StringComparison.Ordinal);
        Task<string> Submit(string token) => h.Executor.ExecuteCoreAsync(true, token, Accept(),
            Principal(), "orders", "delete_orders", Args(OrderId),
            TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Submit("813" + state[3..]));
        Assert.Equal(0, gateway.Writes);
        Assert.Equal("committed", await Submit(state));
        Assert.Equal(1, gateway.Writes);
    }

    [Fact]
    public async Task AtomicWrite_ReferenceIsAvailableBeforeConfirmationAndMatchesAudit()
    {
        var h = Create(gateway: new VersionedGateway());
        var ct = TestContext.Current.CancellationToken;
        var ex = await Assert.ThrowsAsync<InputRequiredException>(() => h.Executor.ExecuteCoreAsync(
            true, null, null, Principal(), "orders", "delete_orders", Args(OrderId),
            ct));
        var message = Assert.Single(ex.Result.InputRequests!).Value.ElicitationParams!.Message;
        var reference = System.Text.RegularExpressions.Regex.Match(message, "操作号 ([A-F0-9]{64})").Groups[1].Value;
        Assert.Equal(64, reference.Length);
        await h.Executor.ExecuteCoreAsync(true, ex.Result.RequestState, Accept(), Principal(), "orders", "delete_orders",
            Args(OrderId), ct);
        Assert.Contains(h.Audit.Records, r => r.Success && r.ConfirmationId == reference);
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("adapter")]
    [InlineData("disabled")]
    [InlineData("table")]
    public async Task RecheckingPolicyRejectsOldConfirmation(string change)
    {
        var h = Create();
        var state = await FirstRoundToken(h);
        if (change == "policy") h.Features.WritePolicyVersion++;
        if (change == "adapter") h.Features.WriteAdapter = "another";
        if (change == "disabled") h.Features.Crud.Write = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Executor.ExecuteCoreAsync(
            true, state, Accept(), Principal(), change == "table" ? "stock_items" : "orders",
            "delete_orders", Args(OrderId), TestContext.Current.CancellationToken));
        Assert.Equal(0, h.Rpc.Writes);
    }

    [Fact]
    public async Task RpcFailureIsReportedOnceAndNeverRetried()
    {
        var h = Create(gateway: new VersionedGateway { Fail = true });
        var state = await FirstRoundToken(h);
        Task<string> Retry() => h.Executor.ExecuteCoreAsync(true, state, Accept(), Principal(), "orders",
            "delete_orders", Args(OrderId), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<HttpRequestException>(Retry);
        Assert.Equal("outcome_unknown", Assert.Single(h.Audit.Records).Error);
        await Assert.ThrowsAsync<InvalidOperationException>(Retry);
        Assert.Equal(1, h.Rpc.Writes);
        Assert.Equal(0, h.Rpc.Consumed);
    }

    private static async Task<string> FirstRoundToken(Harness h, Dictionary<string, object?>? arguments = null)
    {
        var ex = await Assert.ThrowsAsync<InputRequiredException>(() => h.Executor.ExecuteCoreAsync(
            true, null, null, Principal(), "orders", "delete_orders", arguments ?? Args(OrderId),
            TestContext.Current.CancellationToken));
        return ex.Result.RequestState!;
    }
}
