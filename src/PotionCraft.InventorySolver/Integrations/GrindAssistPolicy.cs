using System;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Planning;

namespace PotionCraftInventorySolver.Integrations;

// Plugin-only policy; linked into the contract runner without loading Unity.
internal static class GrindAssistPolicy
{
    public static float Target(RecipeStep step)
    {
        return GrindExecution.Target(step);
    }

    public static string? Check(bool enabled, bool inAlchemy, RecipeStep? step, string? mortarId, float current)
    {
        if (!enabled) return "设置已关闭。";
        if (!inAlchemy) return "请回到局内炼金室后操作。";
        if (step == null || step.Action != RecipeAction.Ingredient) return "当前步骤无需研磨材料。";
        if (string.IsNullOrEmpty(mortarId)) return "研钵内没有材料。";
        if (mortarId != step.IngredientId) return "研钵材料与当前步骤不符，请核对。";
        var target = Target(step);
        if (float.IsNaN(current) || float.IsInfinity(current) || current < 0 || current > 1 ||
            float.IsNaN(target) || target < 0 || target > 1) return "研磨读数异常，本次未执行。";
        if (target <= current + InputEpsilon) return "已达到或超过目标；无法还原已磨碎的材料。";
        return null;
    }

    private const float InputEpsilon = 1e-6f;
    internal const float Tolerance = .00002f;

    // The solver can land a few ulps above zero. The manual assist cannot
    // advance by that amount, and a fresh ingredient is already on target.
    internal static bool AtTarget(RecipeStep step, float current)
    {
        var target = Target(step);
        return Unit(current) && Unit(target) && Unit(step.GrindFraction) &&
            Math.Abs(current - target) <= InputEpsilon && Math.Abs(current - step.GrindFraction) <= Tolerance;
    }

    // A change in the path inputs invalidates the step. The game accumulates
    // segment fractions; Core cuts at total length * fraction. Comparing those
    // two different float reductions is not a snapshot identity test.
    internal static bool SameCurve(CubicSegment expected, CubicSegment live)
    {
        static bool Same(Point2 a, Point2 b) => a.X == b.X && a.Y == b.Y;
        return Same(expected.P0, live.P0) && Same(expected.P1, live.P1) &&
               Same(expected.P2, live.P2) && Same(expected.P3, live.P3) &&
               expected.SamplingLength == live.SamplingLength;
    }

    internal readonly struct NativePrefix
    {
        public NativePrefix(Point2 end, float length) { End = end; Length = length; }
        public Point2 End { get; }
        public float Length { get; }
        public bool Valid => Finite(End.X) && Finite(End.Y) && Finite(Length) && Length >= 0;
        public bool Matches(NativePrefix actual) => Valid && actual.Valid &&
            End.DistanceTo(actual.End) <= .00005f && Math.Abs(Length - actual.Length) <= .00005f;
    }

    // Stack.UpdateOverallGrindStatus uses Lerp(leaves, pile, weight). Solve for
    // the pile from the measured leaves, never by overwriting the aggregate.
    internal static bool TryPile(float leaves, float current, float weight, float target, out float pile)
    {
        pile = current;
        if (!Unit(leaves) || !Unit(current) || !Unit(weight) || !Unit(target)) return false;
        if (weight > 0)
            pile = Math.Max(current, Math.Min(1f, (float)(leaves + ((double)target - leaves) / weight)));
        return Math.Abs(leaves + (pile - leaves) * weight - target) <= Tolerance;
    }

    internal static bool Unit(float n) => Finite(n) && n >= 0 && n <= 1;

    internal static bool MayBreak(float leaves, float delta, bool finishesLeaves,
        float weight, float pile, float target, out float next)
    {
        next = finishesLeaves ? 1 : Math.Min(1, leaves + delta);
        return Unit(leaves) && Finite(delta) && delta >= 0 && Unit(weight) && Unit(pile) && Unit(target)
            && next + (pile - next) * weight <= target + 1e-6f;
    }

    // Invert native pile increments starting at the actual current clock. Each interval
    // is a possible native <= 1-tick movement; no pestle input, sound or particle calls.
    public static bool TryAdvancePileClock(float current, float target, float ticks, int fullTicks,
        float totalCurveValue, Func<float, float> curve, out float nextTicks)
    {
        nextTicks = ticks;
        if (!Finite(current) || !Finite(target) || target < current - 1e-6f || target > 1 || current < 0 || !Finite(ticks) || ticks < 0 ||
            fullTicks <= 0 || fullTicks > 8192 || ticks > fullTicks || !Finite(totalCurveValue) || totalCurveValue <= 0) return false;
        if (target == 1) { nextTicks = fullTicks; return true; }
        if (target <= current + 1e-6f) return true;
        var value = (double)current; var clock = (double)ticks;
        while (clock < fullTicks - 1e-7)
        {
            var amount = Math.Min(1, fullTicks - clock);
            var sample = curve((float)((clock + amount) / fullTicks));
            if (!Finite(sample) || sample < 0) return false;
            var addition = sample / totalCurveValue * amount;
            if (value + addition >= target)
            {
                var low = 0d; var high = amount;
                for (var i = 0; i < 32; i++)
                {
                    var middle = (low + high) * 0.5;
                    var c = curve((float)((clock + middle) / fullTicks));
                    if (!Finite(c) || c < 0) return false;
                    if (value + c / totalCurveValue * middle < target) low = middle; else high = middle;
                }
                nextTicks = (float)(clock + (low + high) * 0.5);
                return nextTicks < fullTicks;
            }
            value += addition; clock += amount;
        }
        return false; // The native final tick jumps to 100%; do not invent an intermediate state.
    }

    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}
