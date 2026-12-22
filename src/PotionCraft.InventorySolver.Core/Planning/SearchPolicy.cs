using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static class SearchPolicy
{
    public static float SafetyPreference(float health, float preferred) =>
        preferred > 0 ? System.Math.Max(0, preferred - health) / preferred * 0.1f : 0;
    public const bool AllowVortexByDefault = true;
    public const bool AllowMineralsByDefault = false;

    // Restrict only future additions. Keep salts, the live backpack and
    // anything already in the cauldron (including a queued crystal) intact.
    public static GameSnapshot ForSearch(GameSnapshot state, bool allowMinerals)
    {
        static bool Mineral(InventoryEntry item) => item.IsIngredient && item.Category is "Crystal" or "Mineral";
        if (allowMinerals || !state.Inventory.Any(Mineral)) return state;
        return new GameSnapshot(state.Sequence, state.Availability, state.Message, state.BaseId, state.BaseName,
            state.Order, state.Brew, state.Inventory.Where(i => !Mineral(i)), state.Targets);
    }
    public const bool SafeOnlyByDefault = true;
    public const double LightweightBudgetFraction = 0.5;
    public const float InitialWeight = 1.9f;
    public const float ImprovementWeight = 1.2f;
    public const float FinalWeight = 1;
}
