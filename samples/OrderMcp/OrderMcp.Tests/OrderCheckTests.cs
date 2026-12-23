using OrderMcp.Host;

namespace OrderMcp.Tests;

public class OrderCheckTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static string Row(string status = "paid") =>
        System.Text.Json.JsonSerializer.Serialize(new { id = Id, amount = 12.3m, status, tenant_id = "private" });

    [Theory]
    [InlineData(null, null)]
    [InlineData("1e3", "paid")]
    [InlineData("1,20", null)]
    [InlineData("-1", "created")]
    [InlineData("1.000", null)]
    [InlineData("12345678901", null)]
    [InlineData("1\n", null)]
    [InlineData("", null)]
    [InlineData("0", "PAID")]
    [InlineData("1", "unknown")]
    public void RejectInvalidInputs(string? amount, string? status) =>
        Assert.Throws<ArgumentException>(() => OrderCheck.Parse(Id, amount, status));

    [Fact]
    public void RejectEmptyId() =>
        Assert.Throws<ArgumentException>(() => OrderCheck.Parse(Guid.Empty, "0", "paid"));

    [Theory]
    [InlineData("12.30", "paid", "match", "")]
    [InlineData(null, "paid", "match", "")]
    [InlineData("12.30", null, "match", "")]
    [InlineData("9999999999.99", null, "mismatch", "amount")]
    [InlineData("12.3", "cancelled", "mismatch", "status")]
    [InlineData("0", "created", "mismatch", "amount,status")]
    public void ReportOnlyExpectedFields(string? amount, string? status, string expected, string differences)
    {
        var result = OrderCheck.Parse(Id, amount, status).Compare(Row());
        Assert.Equal(expected, result.Result);
        Assert.Equal(differences, string.Join(",", result.Differences));
        Assert.Equal(amount is null || status is null ? 1 : 2, result.Checked.Length);
    }

    [Fact]
    public void DistinguishMissingUnknownAndMalformed()
    {
        var check = OrderCheck.Parse(Id, "12.30", "paid");
        Assert.Equal("not_found_or_not_visible", check.Compare("null").Result);
        Assert.Equal("needs_review", check.Compare(Row("unknown")).Result);
        Assert.Throws<InvalidDataException>(() => check.Compare("{}"));
        Assert.Throws<InvalidDataException>(() => check.Compare(Row().Replace(Id.ToString(), Guid.NewGuid().ToString())));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => check.Compare("{"));
    }
}
