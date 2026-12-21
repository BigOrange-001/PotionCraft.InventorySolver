using System;

namespace PotionCraftInventorySolver.Core.Planning;

/// <summary>
/// Manages user-selected target tier caps ("自动最高" / "I 级" / "II 级") constrained by
/// the remaining effect slots on the 5-slot potion limit.
/// </summary>
public static class TargetTierPolicy
{
    public const int MaxTotalSlots = 5;

    public static int NormalizeCap(int maxTargetTier) =>
        maxTargetTier == 1 || maxTargetTier == 2 ? maxTargetTier : 3;

    public static int RemainingSlots(int collectedCount) =>
        Math.Max(0, MaxTotalSlots - Math.Max(0, collectedCount));

    public static int EffectiveCap(int maxTargetTier, int collectedCount) =>
        Math.Min(NormalizeCap(maxTargetTier), RemainingSlots(collectedCount));

    public static int GoalTier(int requiredTier, int maxTargetTier) =>
        Math.Min(Math.Max(1, Math.Min(3, requiredTier)), NormalizeCap(maxTargetTier));

    public static int Next(int maxTargetTier) => NormalizeCap(maxTargetTier) switch
    {
        3 => 1,
        1 => 2,
        _ => 3
    };

    public static string Label(int maxTargetTier) => NormalizeCap(maxTargetTier) switch
    {
        1 => "I 级",
        2 => "II 级",
        _ => "自动最高"
    };
}
