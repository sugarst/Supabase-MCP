public class PolicyTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(10, true)]
    public void ApprovedExamples(int score, bool expected)
    {
        Assert.Equal(expected, BizSeed_firstToolSeed.Domain.Policy.MeetsThreshold(score));
        Assert.Equal(expected, BizSeed_secondToolSeed.Domain.Policy.MeetsThreshold(score));
    }
}
