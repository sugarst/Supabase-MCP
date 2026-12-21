using GenericMcp.Core;
using GenericMcp.Generator;

namespace GenericMcp.Tests;

/// <summary>生成器命名、类型映射与模板输出测试。</summary>
public class GeneratorTests
{
    private static TableInfo OrderTable() => new(
        "public",
        "orders",
        "订单表：记录客户下单信息",
        [
            new ColumnInfo("id", "uuid", false, true, "订单主键"),
            new ColumnInfo("user_id", "uuid", false, false, null),
            new ColumnInfo("status", "text", false, false, "订单状态：created / paid / cancelled"),
            new ColumnInfo("amount", "numeric", true, false, "订单金额（元）"),
            new ColumnInfo("created_at", "timestamp with time zone", false, false, null)
        ]);

    [Theory]
    [InlineData("orders", "Orders")]
    [InlineData("user_profile", "UserProfile")]
    [InlineData("mcp_exposed_tables", "McpExposedTables")]
    [InlineData("2fa_token", "T2faToken")]
    public void ToPascal_ConvertsSnakeCaseAndDigitPrefix(string input, string expected) =>
        Assert.Equal(expected, Naming.ToPascal(input));

    [Theory]
    [InlineData("user_id", "userId")]
    [InlineData("status", "status")]
    public void ToCamel_LowercasesFirstLetter(string input, string expected) =>
        Assert.Equal(expected, Naming.ToCamel(input));

    [Fact]
    public void Escape_PrefixesCSharpKeyword() =>
        Assert.Equal("@class", Naming.Escape("class"));

    [Theory]
    [InlineData("uuid", "Guid", true)]
    [InlineData("numeric", "decimal", true)]
    [InlineData("timestamp with time zone", "DateTime", true)]
    [InlineData("text", "string", false)]
    [InlineData("jsonb", "string", false)]
    [InlineData("some_custom_type", "string", false)]
    public void MapColumnType_MapsPostgresTypes(string pgType, string clrType, bool isValueType)
    {
        var (type, valueType) = Naming.MapColumnType(pgType);
        Assert.Equal(clrType, type);
        Assert.Equal(isValueType, valueType);
    }

    [Fact]
    public void TablePlan_DetectsSinglePrimaryKeyAndDedupesNames()
    {
        var plan = TablePlan.From(OrderTable());

        Assert.Equal("Orders", plan.PascalName);
        Assert.NotNull(plan.SinglePrimaryKey);
        Assert.Equal("id", plan.SinglePrimaryKey!.ColumnName);
        Assert.Equal("Id", plan.SinglePrimaryKey.PropertyName);
        Assert.All(plan.Columns, c => Assert.False(string.IsNullOrEmpty(c.ParamName)));
    }

    [Fact]
    public void TablePlan_CompositePrimaryKeyHasNoSinglePrimaryKey()
    {
        var table = new TableInfo(
            "public",
            "order_lines",
            null,
            [
                new ColumnInfo("order_id", "uuid", false, true, null),
                new ColumnInfo("line_no", "integer", false, true, null)
            ]);

        Assert.Null(TablePlan.From(table).SinglePrimaryKey);
    }

    [Fact]
    public void EmitModel_UsesTableColumnPrimaryKeyAttributesAndNullability()
    {
        var plan = TablePlan.From(OrderTable());
        var code = TableModelEmitter.Emit(plan, "GenericMcp.Tools.Generated.Models");

        Assert.Contains("[Table(\"orders\")]", code);
        Assert.Contains("public sealed class OrdersRow : BaseModel", code);
        Assert.Contains("[PrimaryKey(\"id\", false)]", code);
        Assert.Contains("[Column(\"user_id\")]", code);
        Assert.Contains("[JsonPropertyName(\"user_id\")]", code);
        Assert.Contains("public Guid Id { get; set; }", code);
        Assert.Contains("public decimal? Amount { get; set; }", code);
        Assert.Contains("public string Status { get; set; } = default!;", code);
        Assert.Contains("#nullable enable", code);
    }

    [Fact]
    public void EmitTools_GeneratesFourReadOnlyTools()
    {
        var plan = TablePlan.From(OrderTable());
        var code = TableToolsEmitter.Emit(
            plan, "GenericMcp.Tools.Generated", "GenericMcp.Tools.Generated.Models");

        Assert.Contains("[McpServerTool(Name = \"list_orders\")]", code);
        Assert.Contains("[McpServerTool(Name = \"get_orders\")]", code);
        Assert.Contains("[McpServerTool(Name = \"count_orders\")]", code);
        Assert.Contains("[McpServerTool(Name = \"export_orders_csv\")]", code);
        Assert.Contains("IPostgrestTableGateway tables", code);
        Assert.Contains("guard.RunAsync(", code);
        Assert.Contains("rateLimited: true", code);
        Assert.Contains("Features:Crud:Read", code);
        Assert.Contains("if (status is not null)", code);
        Assert.Contains("q = q.Filter(\"status\", Constants.Operator.Equals, status);", code);
        Assert.Contains("id.Value", code);
        Assert.DoesNotContain("Insert(", code);
        Assert.DoesNotContain("Delete(", code);
    }

    [Fact]
    public void EmitTools_WithoutSinglePrimaryKey_OmitsGetTool()
    {
        var table = new TableInfo(
            "public",
            "order_lines",
            null,
            [
                new ColumnInfo("order_id", "uuid", false, true, null),
                new ColumnInfo("line_no", "integer", false, true, null),
                new ColumnInfo("qty", "integer", false, false, null)
            ]);

        var code = TableToolsEmitter.Emit(
            TablePlan.From(table), "GenericMcp.Tools.Generated", "GenericMcp.Tools.Generated.Models");

        Assert.DoesNotContain("[McpServerTool(Name = \"get_order_lines\")]", code);
        Assert.Contains("[McpServerTool(Name = \"list_order_lines\")]", code);
    }

    [Fact]
    public void EmitTools_EscapesQuotesAndNewlinesInDescription()
    {
        var table = new TableInfo(
            "public",
            "notes",
            "备注表 \"quoted\"\n第二行",
            [new ColumnInfo("id", "uuid", false, true, null)]);

        var code = TableToolsEmitter.Emit(
            TablePlan.From(table), "GenericMcp.Tools.Generated", "GenericMcp.Tools.Generated.Models");

        // 描述必须是合法的 C# 字符串字面量：引号转义、无裸换行
        var descLine = code.Split('\n').First(l => l.Contains("[Description(", StringComparison.Ordinal));
        Assert.Contains("\\\"quoted\\\"", descLine);
        Assert.DoesNotContain("\n", descLine);
    }
}
