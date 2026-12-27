using GenericMcp.Business.Testing;

public sealed class CapabilityTests
{
    [Theory]
    [InlineData("order_visible")]
    [InlineData("stock_visible")]
    public async Task OnlyOneRead(string label)
    {
        var id = Guid.NewGuid();
        var fixture = new SingleReadFixture(id, "null");
        var context = new GenericMcp.Business.Testing.TestContext(new string('a', 32));
        var result = await new Visibility(fixture, _ => label).ExecuteAsync(id, context, Xunit.TestContext.Current.CancellationToken);
        Assert.Equal("not_visible", result.Result);
        Assert.Equal(1, fixture.Calls);
    }
}
