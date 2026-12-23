namespace PotionCraftInventorySolver.Integrations;

internal enum FertilizerUse { Skip, IncreaseYield, Accelerate }

internal static class GardenPolicy
{
    public static float PlantingRadius(float original, bool enabled) => enabled ? original / 3f : original;
    public const int Tier = 3;
    public const string Growth = "WildGrowth";
    public const string Stone = "StoneSkin";

    // The game stores tier III as three identical effects, not one effect with a tier field.
    public static bool PureFertilizer(int count, string? first, string? second, string? third) =>
        count == Tier && first is Growth or Stone && first == second && first == third;

    public static FertilizerUse Classify(int phase, int phaseCount, bool fertilized, bool usedToday)
    {
        if (fertilized || usedToday || phase < 0 || phase >= phaseCount) return FertilizerUse.Skip;
        return phaseCount - 1 - phase <= Tier ? FertilizerUse.IncreaseYield : FertilizerUse.Accelerate;
    }
}
