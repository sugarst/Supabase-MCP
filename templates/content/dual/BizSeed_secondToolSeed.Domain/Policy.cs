namespace BizSeed_secondToolSeed.Domain;

public static class Policy
{
    // Synthetic threshold. Replace the projection and rule during initial registration.
    public static bool MeetsThreshold(int score) => score >= 5;
}
