public class PolicyTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(10, true)]
    public void ApprovedExamples(int score, bool expected)
    {
        Assert.Equal(expected, BizSeed.Domain.Policy.MeetsThreshold(score));
    }
}
