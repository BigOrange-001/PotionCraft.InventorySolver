namespace PotionCraftInventorySolver.Core.Planning;

public static class SearchPolicy
{
    public static float SafetyPreference(float health, float preferred) =>
        preferred > 0 ? System.Math.Max(0, preferred - health) / preferred * 0.1f : 0;
    public const bool AllowVortexByDefault = true;
    public const bool SafeOnlyByDefault = true;
    public const double LightweightBudgetFraction = 0.5;
    public const float InitialWeight = 1.9f;
    public const float ImprovementWeight = 1.2f;
    public const float FinalWeight = 1;
}
