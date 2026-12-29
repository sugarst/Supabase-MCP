using GenericMcp.Business.Testing;
using Context = GenericMcp.Business.Testing.TestContext;

public class CapabilityTests
{
    private static readonly Context Context = new(new string('a', 32));

    [Fact]
    public async Task MissingRecordIsNotVisible()
    {
        var id = Guid.NewGuid();
        var fixture = new SingleReadFixture(id, "null");
        var answer = await new ReadHandler<FirstFact>(fixture, _ => true).ExecuteAsync(id, Context, Xunit.TestContext.Current.CancellationToken);
        Assert.Equal("not_visible", answer.Result);
        Assert.Equal(1, fixture.Calls);
    }

    [Fact]
    public async Task InvalidOrCancelledInputNeverReads()
    {
        var id = Guid.NewGuid();
        var fixture = new SingleReadFixture(id, "null");
        var handler = new ReadHandler<FirstFact>(fixture, _ => true);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            handler.ExecuteAsync(Guid.Empty, Context, Xunit.TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handler.ExecuteAsync(id, Context, new CancellationToken(true)));
        Assert.Equal(0, fixture.Calls);
    }

    [Fact]
    public async Task RejectWrongRowOrInvalidScore()
    {
        var id = Guid.NewGuid();
        foreach (var row in new object[] { new { id = Guid.Empty, score = 10 }, new { id },
            new { id, score = -1 }, new { id, score = 1.5 }, new { id, score = 1, private_note = "extra" } })
        {
            var fixture = new SingleReadFixture(id, System.Text.Json.JsonSerializer.Serialize(row).Replace("\"score\"", "\"firstFieldSeed\""));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new ReadHandler<FirstFact>(fixture, _ => true).ExecuteAsync(id, Context, Xunit.TestContext.Current.CancellationToken));
            Assert.Equal(1, fixture.Calls);
        }
    }
}
