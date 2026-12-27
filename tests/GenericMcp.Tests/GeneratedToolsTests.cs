using System.Security.Claims;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.Auth;
using GenericMcp.Core.RateLimiting;
using GenericMcp.Tools;
using GenericMcp.Tools.Generated;
using GenericMcp.Tools.Generated.Models;
using Microsoft.Extensions.Options;
using Supabase.Postgrest.Interfaces;
using Supabase.Postgrest.Models;

namespace GenericMcp.Tests;

/// <summary>
/// 生成器产出的 <c>OrdersTools</c> 行为测试：用假网关验证工具注册、审计、校验与 RLS 走网关透传。
/// </summary>
public class GeneratedToolsTests
{
    private sealed class FakePrincipalAccessor : ICurrentPrincipalAccessor
    {
        public static readonly AuthenticatedPrincipal Principal = new(
            "user-1", "tenant-1", new HashSet<string>(StringComparer.Ordinal), "jwt-token", new ClaimsPrincipal());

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

    private sealed class FakeIntrospector(bool exposed) : ISchemaIntrospector
    {
        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TableInfo>>([]);

        public Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default) =>
            Task.FromResult<TableInfo?>(exposed ? new TableInfo(
                "public",
                tableName,
                null,
                [new ColumnInfo("id", "uuid", false, true, null)],
                AllowWrite: true) : null);

        public Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    internal sealed class FakeTables : IPostgrestTableGateway
    {
        public OrdersRow? Row { get; init; }

        public int CountResult { get; init; } = 3;

        public int ReadCalls { get; private set; }

        public Task<IReadOnlyList<T>> GetAsync<T>(
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
            string userJwt,
            CancellationToken ct = default)
            where T : BaseModel, new()
        {
            ReadCalls++;
            IReadOnlyList<T> rows = Row is T typed ? [typed] : [];
            return Task.FromResult(rows);
        }

        public Task<int> CountAsync<T>(
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
            string userJwt,
            CancellationToken ct = default)
            where T : BaseModel, new() =>
            Task.FromResult(CountResult);

        public Task<string> GetCsvAsync<T>(
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
            string userJwt,
            CancellationToken ct = default)
            where T : BaseModel, new() =>
            throw new InvalidOperationException("CSV must use typed rows.");

        public Task<T?> InsertAsync<T>(T row, string userJwt, CancellationToken ct = default)
            where T : BaseModel, new() =>
            Task.FromResult<T?>(row);

        public Task<T?> UpdateAsync<T>(
            T row,
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
            string userJwt,
            CancellationToken ct = default)
            where T : BaseModel, new() =>
            Task.FromResult<T?>(row);

        public Task<IReadOnlyList<T>> DeleteAsync<T>(
            Func<IPostgrestTable<T>, IPostgrestTable<T>> configure,
            string userJwt,
            CancellationToken ct = default)
            where T : BaseModel, new()
        {
            IReadOnlyList<T> rows = Row is T typed ? [typed] : [];
            return Task.FromResult(rows);
        }
    }

    private static OrdersRow SampleRow() => new()
    {
        Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        UserId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        TenantId = "tenant-a",
        Status = "paid",
        Amount = 199.00m,
        CreatedAt = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc)
    };

    private static (OrdersTools Tools, CollectingAuditSink Audit) CreateTools(
        FakeTables tables, bool readEnabled = true, bool exposed = true, bool exportEnabled = true)
    {
        var audit = new CollectingAuditSink();
        using var limiter = new ToolRateLimiter(Options.Create(new RateLimitOptions { Enabled = false }));
        var guard = new ToolGuard(audit, limiter);
        var features = new FeatureOptions();
        features.Crud.Read = readEnabled;
        features.ExportCsv = exportEnabled;
        var tools = new OrdersTools(
            tables, new FakePrincipalAccessor(), guard, Options.Create(features), new FakeIntrospector(exposed));
        return (tools, audit);
    }

    [Fact]
    public async Task ExplicitReadProjectionKeepsListGetCountAndCsvConsistent()
    {
        var row = SampleRow();
        var (tools, audit) = CreateTools(new FakeTables { Row = row, CountResult = 1 });
        var ct = TestContext.Current.CancellationToken;
        using var rows = JsonDocument.Parse(await tools.ListOrders(ct: ct));
        using var single = JsonDocument.Parse(await tools.GetOrders(row.Id!.Value, ct));
        using var count = JsonDocument.Parse(await tools.CountOrders(ct));
        var csv = await tools.ExportOrdersCsv(limit: 10, ct: ct);
        var item = Assert.Single(rows.RootElement.EnumerateArray());
        Assert.True(JsonElement.DeepEquals(item, single.RootElement));
        Assert.Equal(1, count.RootElement.GetProperty("count").GetInt32());
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("id,user_id,tenant_id,status,amount,created_at", lines[0]);
        Assert.StartsWith($"{row.Id},{row.UserId},{row.TenantId},{row.Status},", lines[1]);
        Assert.Equal(["list_orders", "get_orders", "count_orders", "export_orders_csv"],
            audit.Records.Select(r => r.ToolName));
    }

    [Fact]
    public async Task ListOrders_ReturnsJsonAndWritesAudit()
    {
        var (tools, audit) = CreateTools(new FakeTables { Row = SampleRow() });

        var json = await tools.ListOrders(limit: 10, offset: 0, ct: TestContext.Current.CancellationToken);

        Assert.Contains("\"status\":\"paid\"", json, StringComparison.Ordinal);
        Assert.Contains("\"amount\":199.00", json, StringComparison.Ordinal);

        var record = Assert.Single(audit.Records);
        Assert.Equal("list_orders", record.ToolName);
        Assert.True(record.Success);
        Assert.Equal("user-1", record.UserId);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1001, 0)]
    [InlineData(10, -1)]
    public async Task ListOrders_RejectsInvalidPaging(int limit, int offset)
    {
        var (tools, _) = CreateTools(new FakeTables());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            tools.ListOrders(limit, offset, ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListOrders_ThrowsWhenReadFeatureDisabled()
    {
        var (tools, _) = CreateTools(new FakeTables(), readEnabled: false);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tools.ListOrders(ct: TestContext.Current.CancellationToken));
        Assert.Contains("Features:Crud:Read", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetOrders_ReturnsNullWhenNotFound()
    {
        var (tools, _) = CreateTools(new FakeTables { Row = null });

        var result = await tools.GetOrders(Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal("null", result);
    }

    [Fact]
    public async Task GetOrders_ReturnsSingleRecordJson()
    {
        var row = SampleRow();
        var (tools, audit) = CreateTools(new FakeTables { Row = row });

        var json = await tools.GetOrders(row.Id!.Value, TestContext.Current.CancellationToken);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(row.Id.ToString(), doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("paid", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("get_orders", Assert.Single(audit.Records).ToolName);
    }

    [Fact]
    public async Task CountOrders_ReturnsCountEnvelope()
    {
        var (tools, _) = CreateTools(new FakeTables { CountResult = 7 });

        var json = await tools.CountOrders(TestContext.Current.CancellationToken);

        Assert.Equal(7, JsonDocument.Parse(json).RootElement.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task ExportOrdersCsv_FormatsTypedRowsAndNeutralizesFormulas()
    {
        var row = SampleRow();
        row.Status = "=SUM(1)";
        var (tools, audit) = CreateTools(new FakeTables { Row = row });

        var csv = await tools.ExportOrdersCsv(limit: 50, ct: TestContext.Current.CancellationToken);

        Assert.StartsWith("id,user_id,tenant_id,status,amount,created_at\r\n", csv);
        Assert.Contains(",'=SUM(1),", csv);
        var record = Assert.Single(audit.Records);
        Assert.Equal("export_orders_csv", record.ToolName);
    }

    [Fact]
    public async Task AllReadToolsRejectWithdrawnTable()
    {
        var gateway = new FakeTables();
        var (tools, _) = CreateTools(gateway, exposed: false);

        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ListOrders(ct: ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.GetOrders(Guid.NewGuid(), ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.CountOrders(ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExportOrdersCsv(ct: ct));
        Assert.Equal(0, gateway.ReadCalls);
    }

    [Fact]
    public async Task ExportOrdersCsv_RequiresTheExportFeature()
    {
        var gateway = new FakeTables();
        var (tools, _) = CreateTools(gateway, exportEnabled: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tools.ExportOrdersCsv(ct: TestContext.Current.CancellationToken));
        Assert.Equal(0, gateway.ReadCalls);
    }

    [Fact]
    public async Task ExportOrdersCsv_RejectsInvalidLimit()
    {
        var (tools, _) = CreateTools(new FakeTables());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            tools.ExportOrdersCsv(limit: 0, ct: TestContext.Current.CancellationToken));
    }
}
