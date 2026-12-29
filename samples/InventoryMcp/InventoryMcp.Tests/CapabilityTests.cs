using GenericMcp.Business.Testing;

public sealed class CapabilityTests
{
    [Fact]
    public async Task CheckReadsExactlyOneBoundRow()
    {
        var id = Guid.NewGuid();
        var fixture = new SingleReadFixture(id, "null");
        var result = await new CheckStock(fixture).ExecuteAsync(new(id, 1),
            new GenericMcp.Business.Testing.TestContext(new string('a', 32)), Xunit.TestContext.Current.CancellationToken);
        Assert.Equal("not_visible", result.Result);
        Assert.Equal(1, fixture.Calls);
        Assert.Throws<InvalidOperationException>(() => { _ = fixture.ReadAsync<StockFact>(id, Xunit.TestContext.Current.CancellationToken); });
    }
}
