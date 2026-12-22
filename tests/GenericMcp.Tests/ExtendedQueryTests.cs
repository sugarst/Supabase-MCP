using System.Security.Claims;
using System.Text.Json;
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Csv;
using Microsoft.Extensions.Options;

namespace GenericMcp.Tests;

public class ExtendedQueryTests
{
    private static readonly TableInfo Orders = new("public", "orders", null,
        [new("status", "text", false, false, null), new("amount", "numeric", false, false, null)]);
    private static readonly AuthenticatedPrincipal Principal =
        new("u", null, new HashSet<string>(), "user-jwt", new ClaimsPrincipal());

    private sealed class Gateway : IPostgrestGateway, ISchemaIntrospector
    {
        public int Calls { get; private set; }
        public JsonElement Spec { get; private set; }
        public bool Exposed { get; set; } = true;

        public Task<string> RpcAsync(string functionName, IReadOnlyDictionary<string, object> parameters,
            string userJwt, CancellationToken ct = default)
        {
            Assert.Equal("mcp_select_rows", functionName);
            Assert.Equal("user-jwt", userJwt);
            Assert.True(ct.CanBeCanceled);
            Spec = JsonSerializer.SerializeToElement(Assert.Single(parameters).Value);
            Calls++;
            return Task.FromResult("[]");
        }

        public Task<TableInfo?> DescribeTableAsync(string tableName, CancellationToken ct = default) =>
            Task.FromResult(Exposed && tableName == "orders" ? Orders : null);

        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListViewsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private readonly Gateway _gateway = new();
    private Task<string> Query(string sql) =>
        new PostgrestRpcSqlExecutor(_gateway, _gateway, Options.Create(new DatabaseOptions { MaxRows = 20 }))
            .ExecuteReadOnlyAsync(sql, Principal, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("select * from orders")]
    [InlineData(" SELECT amount FROM public.orders LIMIT 20; ")]
    [InlineData("select count(*) from orders where amount >= 1")]
    [InlineData("select status from orders where amount > -10.5 and status != 'pending' order by amount desc")]
    public async Task BoundedProjection(string sql)
    {
        await Query(sql);
        Assert.Equal(1, _gateway.Calls);
        Assert.Equal(20, _gateway.Spec.GetProperty("limit").GetInt32());
        Assert.Equal("orders", _gateway.Spec.GetProperty("table").GetString());
        Assert.Equal(sql.Contains("count"), _gateway.Spec.GetProperty("count").GetBoolean());
    }

    [Fact]
    public async Task ExportProjectionAndLiteralsRemainData()
    {
        var sql = ExportQueryBuilder.Build(Orders, ["amount"], "status = 'it''s; fine'", "status desc", 8);
        await Query(sql);
        var spec = _gateway.Spec;
        Assert.Equal("amount", spec.GetProperty("columns")[0].GetString());
        Assert.Equal("it's; fine", spec.GetProperty("filters")[0].GetProperty("value").GetString());
        Assert.True(spec.GetProperty("order")[0].GetProperty("desc").GetBoolean());
        Assert.Equal(8, spec.GetProperty("limit").GetInt32());
        _gateway.Exposed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Query(sql));
        Assert.Equal(1, _gateway.Calls);
    }

    [Theory]
    [InlineData("select * from orders; select * from orders")]
    [InlineData("select * from orders limit 21")]
    [InlineData("select * from orders limit 0")]
    [InlineData("select * from orders limit 1.5")]
    [InlineData("select missing from orders")]
    [InlineData("select status from orders order by missing")]
    [InlineData("select * from mcp_exposed_tables")]
    [InlineData("select * from other.orders")]
    [InlineData("select * from orders where status = 'unfinished")]
    [InlineData("select * from orders where status = upper('x')")]
    [InlineData("select * from orders for update")]
    [InlineData("select * from orders /* unsupported */")]
    [InlineData("select now() from orders")]
    [InlineData("select * from orders union select * from orders")]
    [InlineData("select * into copy from orders")]
    [InlineData("with q as (select * from orders) select * from q")]
    [InlineData("delete from orders")]
    public async Task RejectBeforeRpc(string sql)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Query(sql));
        Assert.Equal(0, _gateway.Calls);
    }

    [Fact]
    public void ExtendedProfileRequiresExplicitAdminAndNamedResources()
    {
        var features = new FeatureOptions();
        Assert.False(features.Extended || features.RunSql || features.Crud.Write || features.AdminTools);
        features.Extended = features.AdminTools = true;
        Assert.Throws<InvalidOperationException>(() => features.ValidateExtended(new AuthOptions()));
        features.DirectorySubjects = ["u"];
        Assert.Throws<InvalidOperationException>(() => features.ValidateExtended(new AuthOptions()));
        features.AdminTools = false;
        features.ReadOnlyFunctions = ["../example"];
        Assert.Throws<InvalidOperationException>(() => features.ValidateExtended(new AuthOptions()));
    }
}
