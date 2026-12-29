using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public enum RainbowCapMode { Avoid, Plain, Salted }

public static class SearchPolicy
{
    public static float SafetyPreference(float health, float preferred) =>
        preferred > 0 ? System.Math.Max(0, preferred - health) / preferred * 0.1f : 0;
    public const bool AllowVortexByDefault = true;
    public const bool AllowMineralsByDefault = false;
    public const bool AllowSaltedRainbowCapByDefault = false;
    public const string RainbowCapId = "RainbowCap";
    public const string PhantomSkirtId = "PhantomSkirt";
    public const int MaxSkirts = SharedParetoPool.MaxCount;

    public static RainbowCapMode RainbowMode(GameSnapshot state, IEnumerable<RequirementSnapshot> active,
        bool allowSalted, bool fallback)
    {
        if (allowSalted) return RainbowCapMode.Salted;
        if (!state.Inventory.Any(i => i.IsIngredient && i.Id == RainbowCapId && i.Count > 0) ||
            active.Any(r => r.ItemId == RainbowCapId && r.Type == "QuestRequirementNoParticularIngredient"))
            return RainbowCapMode.Avoid;
        if (fallback || !state.Inventory.Any(i => i.IsIngredient && i.Id != RainbowCapId && i.Count > 0) ||
            active.Any(r => r.ItemId == RainbowCapId && r.Type is "QuestRequirementNeedOneParticularIngredient" or "QuestRequirementMainIngredient"))
            return RainbowCapMode.Plain;
        return RainbowCapMode.Avoid;
    }

    // Exclude future additions before looking up routes or building search lanes.
    // Ingredients already in the cauldron and their remaining paths stay intact.
    internal static GameSnapshot ForRainbowMode(GameSnapshot state, RainbowCapMode mode)
    {
        if (mode != RainbowCapMode.Avoid || !state.Inventory.Any(i => i.Id == RainbowCapId)) return state;
        return new GameSnapshot(state.Sequence, state.Availability, state.Message, state.BaseId, state.BaseName,
            state.Order, state.Brew, state.Inventory.Where(i => i.Id != RainbowCapId), state.Targets);
    }

    public static bool TryPlainCapInRemainingTime(SearchBudget budget, double elapsed, bool advancing) =>
        budget.Seconds - elapsed >= .32 && (!advancing ||
            budget.Seconds - elapsed <= SearchBudget.SegmentSeconds + .32);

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
