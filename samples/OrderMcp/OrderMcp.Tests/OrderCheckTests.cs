using OrderMcp.Host;

namespace OrderMcp.Tests;

public class OrderCheckTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static OrderFact Row(string status = "paid") => new(Id, 12.3m, status);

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
        Assert.Equal("not_found_or_not_visible", check.Compare(null).Result);
        Assert.Equal("needs_review", check.Compare(Row("unknown")).Result);
        Assert.Equal("needs_review", check.Compare(Row() with { Amount = 12.345m }).Result);
        Assert.Throws<InvalidDataException>(() => check.Compare(Row() with { Id = Guid.NewGuid() }));
        foreach (var invalid in new[] { "{}", "{", $$"""{"id":"{{Id}}","amount":null,"status":"paid"}""",
            $$"""{"id":"{{Id}}","amount":12,"status":"paid","tenant_id":"private"}""",
            $$"""{"id":"{{Id}}","amount":12,"status":"paid","status":"created"}""" })
            Assert.Throws<InvalidDataException>(() => BusinessMcp.ReadFacts.Decode<OrderFact>(Id, invalid));
    }
}
