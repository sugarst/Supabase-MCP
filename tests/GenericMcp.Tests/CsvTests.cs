using GenericMcp.Core;
using GenericMcp.Core.Csv;

namespace GenericMcp.Tests;

public sealed class CsvTests
{
    private static TableInfo Orders() => new(
        "public",
        "orders",
        "订单表",
        [
            new ColumnInfo("id", "uuid", false, true, null),
            new ColumnInfo("customer", "text", true, false, null),
            new ColumnInfo("amount", "numeric", true, false, null)
        ]);

    // ---------------------------------------------------------------------
    // CsvWriter
    // ---------------------------------------------------------------------

    [Fact]
    public void Write_OutputsHeaderAndRows()
    {
        var csv = CsvWriter.Write(
            ["id", "name"],
            [["1", "alice"], ["2", "bob"]]);

        Assert.Equal("id,name\r\n1,alice\r\n2,bob\r\n", csv);
    }

    [Fact]
    public void Write_WithoutHeader_SkipsHeaderRow()
    {
        var csv = CsvWriter.Write(["id", "name"], [["1", "alice"]], includeHeader: false);

        Assert.Equal("1,alice\r\n", csv);
    }

    [Fact]
    public void Write_QuotesFieldsWithCommaQuoteAndNewline()
    {
        var csv = CsvWriter.Write(
            ["a"],
            [["x,y"], ["say \"hi\""], ["line1\nline2"]]);

        Assert.Equal("a\r\n\"x,y\"\r\n\"say \"\"hi\"\"\"\r\n\"line1\nline2\"\r\n", csv);
    }

    [Fact]
    public void Write_RendersNullAsEmptyField()
    {
        var csv = CsvWriter.Write(["a", "b"], [[null, "x"]]);

        Assert.Equal("a,b\r\n,x\r\n", csv);
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("-cmd", "'-cmd")]
    [InlineData("  =1+1", "'  =1+1")]
    [InlineData("-1+1", "'-1+1")]
    [InlineData("\t=1+1", "'\t=1+1")]
    public void Escape_NeutralizesFormulaInjection(string input, string expected) =>
        Assert.Equal(expected, CsvWriter.Escape(input));

    [Theory]
    [InlineData("-123")]
    [InlineData("-0.5")]
    [InlineData("normal")]
    public void Escape_KeepsSafeValues(string input) =>
        Assert.Equal(input, CsvWriter.Escape(input));

    [Fact]
    public void Escape_SkipsNeutralizationWhenDisabled() =>
        Assert.Equal("=1+1", CsvWriter.Escape("=1+1", neutralizeFormulas: false));

    [Fact]
    public void Write_ThrowsWhenRowFieldCountMismatch() =>
        Assert.Throws<ArgumentException>(() => CsvWriter.Write(["a", "b"], [["only-one"]]));

    [Fact]
    public void Format_UsesInvariantCultureAndIsoDates()
    {
        Assert.Equal("1.5", CsvWriter.Format(1.5m));
        Assert.Equal("true", CsvWriter.Format(true));
        Assert.Equal("2026-01-02T03:04:05.0000000Z", CsvWriter.Format(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)));
        Assert.Null(CsvWriter.Format(null));
    }

    // ---------------------------------------------------------------------
    // JsonToCsv
    // ---------------------------------------------------------------------

    [Fact]
    public void Convert_UsesGivenColumnOrderNotJsonKeyOrder()
    {
        // jsonb 会重排键序，列顺序必须由元数据决定
        var json = """[{"amount":10.5,"customer":"alice","id":"u1"}]""";

        var csv = JsonToCsv.Convert(json, ["id", "customer", "amount"]);

        Assert.Equal("id,customer,amount\r\nu1,alice,10.5\r\n", csv);
    }

    [Fact]
    public void Convert_RendersMissingAndNullPropertiesAsEmpty()
    {
        var json = """[{"id":"u1"},{"id":null}]""";

        var csv = JsonToCsv.Convert(json, ["id", "customer"]);

        Assert.Equal("id,customer\r\nu1,\r\n,\r\n", csv);
    }

    [Fact]
    public void Convert_KeepsNumericPrecision()
    {
        var json = """[{"amount":12345678901234567890.123}]""";

        var csv = JsonToCsv.Convert(json, ["amount"]);

        Assert.Contains("12345678901234567890.123", csv);
    }

    [Fact]
    public void Convert_ThrowsWhenRootIsNotArray() =>
        Assert.Throws<InvalidOperationException>(() => JsonToCsv.Convert("""{"a":1}""", ["a"]));

    // ---------------------------------------------------------------------
    // ExportQueryBuilder
    // ---------------------------------------------------------------------

    [Fact]
    public void Build_SelectsAllColumnsByDefault()
    {
        var sql = ExportQueryBuilder.Build(Orders(), null, null, null, 100);

        Assert.Equal("""select "id", "customer", "amount" from "public"."orders" limit 100""", sql);
    }

    [Fact]
    public void Build_SelectsRequestedColumnsInRequestedOrder()
    {
        var sql = ExportQueryBuilder.Build(Orders(), ["amount", "id"], null, null, 10);

        Assert.Equal("""select "amount", "id" from "public"."orders" limit 10""", sql);
    }

    [Fact]
    public void Build_AppendsWhereAndOrderBy()
    {
        var sql = ExportQueryBuilder.Build(
            Orders(), null, "amount > 100 and customer = 'alice'", "amount desc, id asc", 50);

        Assert.Equal(
            """select "id", "customer", "amount" from "public"."orders" where (amount > 100 and customer = 'alice') order by "amount" desc, "id" asc limit 50""",
            sql);
    }

    [Fact]
    public void Build_AllowsWhereOnColumnNotSelected()
    {
        var sql = ExportQueryBuilder.Build(Orders(), ["id"], "amount > 0", null, 5);

        Assert.Contains("where (amount > 0)", sql);
    }

    [Fact]
    public void Build_RejectsUnknownColumn() =>
        Assert.Throws<ArgumentException>(() =>
            ExportQueryBuilder.Build(Orders(), ["nope"], null, null, 10));

    [Theory]
    [InlineData("1=1 union select * from users")]
    [InlineData("id in (select id from users)")]
    [InlineData("pg_sleep(5) = 1")]
    [InlineData("id = 1; drop table orders")]
    [InlineData("id = 1 -- comment")]
    [InlineData("amount > (1")]
    public void Build_RejectsUnsafeWhereFragment(string where) =>
        Assert.Throws<ArgumentException>(() =>
            ExportQueryBuilder.Build(Orders(), null, where, null, 10));

    [Theory]
    [InlineData("id; drop table orders")]
    [InlineData("pg_sleep(1)")]
    [InlineData("id sideways")]
    public void Build_RejectsUnsafeOrderByFragment(string orderBy) =>
        Assert.Throws<ArgumentException>(() =>
            ExportQueryBuilder.Build(Orders(), null, null, orderBy, 10));

    [Fact]
    public void Build_RejectsOrderByUnknownColumn() =>
        Assert.Throws<ArgumentException>(() =>
            ExportQueryBuilder.Build(Orders(), null, null, "secret", 10));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(10_001)]
    public void Build_RejectsInvalidLimit(int limit) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ExportQueryBuilder.Build(Orders(), null, null, null, limit));

    [Fact]
    public void Build_AcceptsInListAndBetween()
    {
        var sql = ExportQueryBuilder.Build(
            Orders(), null, "customer in ('a','b') and amount between 1 and 9", null, 10);

        Assert.Contains("where (customer in ('a','b') and amount between 1 and 9)", sql);
    }
}
