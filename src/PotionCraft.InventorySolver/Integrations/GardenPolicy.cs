namespace PotionCraftInventorySolver.Integrations;

internal static class GardenPolicy
{
    public const int Tier = 3;
    public const string Growth = "WildGrowth";
    public const string Stone = "StoneSkin";

    // The game stores tier III as three identical effects, not one effect with a tier field.
    public static bool PureFertilizer(int count, string? first, string? second, string? third) =>
        count == Tier && first is Growth or Stone && first == second && first == third;

    public static bool CanIncreaseYield(int phase, int phaseCount, bool fertilized, bool usedToday) =>
        !fertilized && !usedToday && phase >= 0 && phaseCount > 0 &&
        phase < phaseCount && phaseCount - 1 - phase <= Tier;
}
