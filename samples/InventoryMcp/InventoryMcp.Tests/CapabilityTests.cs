using GenericMcp.Business.Testing;

public sealed class CapabilityTests
{
    private sealed record DefaultedStock(Guid Id, int Available = 100) : GenericMcp.Business.Contracts.IReadFact;

    [Fact]
    public async Task MissingColumnCannotBeReplacedByBusinessDefault()
    {
        var id = Guid.NewGuid();
        var fixture = new SingleReadFixture(id, System.Text.Json.JsonSerializer.Serialize(new { id }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ReadAsync<DefaultedStock>(id, Xunit.TestContext.Current.CancellationToken));
    }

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
