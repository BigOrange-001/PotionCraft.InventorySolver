using System;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Trading;

public enum AutoHaggleAction
{
    None,
    StartHaggle,
    ClickBonus,
    ClickDeal
}

public readonly struct HaggleBonusSlot
{
    public HaggleBonusSlot(int index, float position, float size, bool isDeal, bool isSpent)
    {
        Index = index;
        Position = position;
        Size = size;
        IsDeal = isDeal;
        IsSpent = isSpent;
    }

    public int Index { get; }
    public float Position { get; }
    public float Size { get; }
    public bool IsDeal { get; }
    public bool IsSpent { get; }
}

public readonly struct AutoHaggleResult
{
    public AutoHaggleResult(AutoHaggleAction action, int bonusIndex)
    {
        Action = action;
        BonusIndex = bonusIndex;
    }

    public AutoHaggleAction Action { get; }
    public int BonusIndex { get; }
}

/// <summary>
/// Pure decision helper for native hit-tested haggling without touching Unity state.
/// Evaluates whether the moving pointer sits safely inside an active bonus or final deal target.
/// </summary>
public static class AutoHaggleDecision
{
    public static AutoHaggleResult Evaluate(
        float pointerPosition,
        bool pointerMoving,
        bool isDifficultyNotSelected,
        bool isActiveHaggle,
        bool autoStart,
        bool reachedMaxProfit,
        IReadOnlyList<HaggleBonusSlot>? bonuses,
        float edgeSafetyMargin = 0.002f)
    {
        if (isDifficultyNotSelected)
        {
            return autoStart
                ? new AutoHaggleResult(AutoHaggleAction.StartHaggle, -1)
                : default;
        }

        if (!isActiveHaggle || !pointerMoving || bonuses == null || bonuses.Count == 0 ||
            !Finite(pointerPosition) || pointerPosition < 0 || pointerPosition > 1 ||
            !Finite(edgeSafetyMargin) || edgeSafetyMargin < 0)
        {
            return default;
        }

        var activeMiddleCount = 0;
        for (var i = 0; i < bonuses.Count; i++)
        {
            var slot = bonuses[i];
            if (!slot.IsDeal && !slot.IsSpent)
            {
                activeMiddleCount++;
            }
        }

        for (var i = 0; i < bonuses.Count; i++)
        {
            var slot = bonuses[i];
            // Native CheckBonuses takes the FIRST geometrically matching list entry,
            // including a final-stage entry still fading out. A later selectable entry
            // must never hide that hit or the native handler will act on a different slot.
            if (!Finite(slot.Position) || !Finite(slot.Size) || slot.Size < 0) return default;
            var half = slot.Size * 0.5f;
            var error = MathF.Abs(slot.Position - pointerPosition);
            if (error > half) continue;
            if (slot.IsSpent || half <= 0) return default;
            var margin = slot.Size > edgeSafetyMargin * 4f ? edgeSafetyMargin : 0f;
            if (error > half - margin) return default;
            if (slot.IsDeal) return reachedMaxProfit || activeMiddleCount == 0
                ? new AutoHaggleResult(AutoHaggleAction.ClickDeal, slot.Index) : default;
            return reachedMaxProfit ? default : new AutoHaggleResult(AutoHaggleAction.ClickBonus, slot.Index);
        }

        return default;
    }
    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
