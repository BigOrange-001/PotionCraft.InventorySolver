using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Planning;

// This is stricter than passive guidance. At a settled boundary all consumed items
// must match this exact prefix, including consecutive uses of the same ingredient.
internal sealed class AutoBrewGuard
{
    private readonly RecipePlan _plan;
    private readonly BrewSnapshot _initial;
    private readonly bool _isCompound;
    private readonly int[] _pendingCrystals;

    internal static int Grains(BrewSnapshot brew) =>
        brew.UsedComponents.Where(i => i.Category == "Salt").Sum(i => i.Count);

    internal static string SaltSummary(int planned, int measured, bool confirmed) =>
        (confirmed ? "整锅实际用盐" : "上次确认用盐") + $" {measured} 粒" +
        (planned == measured ? "" : measured == planned + 1 ? $"（原计划 {planned} 粒，补 1 粒）" : $"（原计划 {planned} 粒）");

    internal AutoBrewGuard(RecipePlan plan, BrewSnapshot initial, int pendingCrystals, bool isCompound = false)
    {
        _plan = plan;
        _initial = initial;
        _isCompound = isCompound;
        if (plan.Steps.Count == 0 || plan.Steps[plan.Steps.Count - 1].Action != RecipeAction.Collect)
            throw new InvalidOperationException("请选择包含收效步骤的完整路线");
        _pendingCrystals = new int[plan.Steps.Count + 1];
        _pendingCrystals[0] = pendingCrystals;
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            // Immediate crystal ingredients are both added and consumed in one step.
            // A separate Teleport action consumes one already in the cauldron.
            if (step.Action == RecipeAction.Ingredient && step.IsTeleportation && step.QueueOnly) pendingCrystals++;
            if (step.Action == RecipeAction.Teleport)
            {
                if (pendingCrystals == 0) throw new InvalidOperationException("路线缺少待传送的晶体，请重新求解");
                pendingCrystals--;
            }
            _pendingCrystals[i + 1] = pendingCrystals;
            if (step.Action == RecipeAction.Ingredient &&
                (step.Amount != 1 || !(step.GrindFraction >= 0 && step.GrindFraction <= 1) ||
                 !(Math.Abs(GrindExecution.Target(step) - step.GrindFraction) <= 1e-6f)))
                throw new InvalidOperationException("研磨目标未同步，请重新求解");
            if (step.Action == RecipeAction.Collect && (!step.IngredientId.StartsWith("effect:", StringComparison.Ordinal) ||
                step.IngredientId.Length <= 7 || Tier(step) < 1 || Tier(step) > 3))
                throw new InvalidOperationException("缺少明确的收效目标");
        }
    }

    // A resumed compound plan may contain only a secondary Collect. PredictedTier
    // still belongs to the primary. Single-effect plans can leave Amount at 1.
    private int Tier(RecipeStep step) => _isCompound ? step.Amount : _plan.PredictedTier;

    private static bool OffTarget(RecipeStep step, BrewSnapshot brew) =>
        step.ExpectedPosition is { } target && !(brew.Position.DistanceTo(target) <= step.PositionTolerance) ||
        !(Math.Abs(TierRules.DeltaAngle(brew.Angle, step.ExpectedAngle)) <= AutomaticStepProgress.AngleTolerance);

    private static bool TailChanged(RecipeStep step, BrewSnapshot brew) =>
        step.ExpectedRemainingPathLength is { } tail &&
        !(Math.Abs(brew.Motion!.RemainingPathLength - tail) <= AutomaticStepProgress.PathTolerance);

    internal bool NeedsCollectionRecovery(BrewSnapshot brew, int completed)
    {
        if (completed < 0 || completed >= _plan.Steps.Count || brew.Motion == null || !(brew.Health > 0)) return false;
        var next = _plan.Steps[completed];
        return next.Action == RecipeAction.Collect &&
            (brew.Motion.InVortex || next.IngredientId != "effect:" + brew.TouchingEffectId || brew.LiveTier != Tier(next));
    }

    // Rebind after a significant displacement (including a swamp crossing).
    // A marker mismatch alone is never a reason to cancel a brew.
    internal bool NeedsMotionRecovery(BrewSnapshot brew, int completed)
    {
        if (completed <= 0 || completed >= _plan.Steps.Count || brew.Motion == null || !(brew.Health > 0)) return false;
        var last = _plan.Steps[completed - 1];
        if (last.Action is not (RecipeAction.Stir or RecipeAction.Pour or RecipeAction.Ingredient or RecipeAction.Teleport)) return false;
        if (_plan.Steps[completed].Action == RecipeAction.Collect) return false;
        return OffTarget(last, brew) || TailChanged(last, brew);
    }

    internal bool NeedsVortexRecovery(BrewSnapshot brew, int completed)
    {
        if (completed <= 0 || completed >= _plan.Steps.Count || brew.Motion == null || !(brew.Health > 0)) return false;
        var last = _plan.Steps[completed - 1];
        if (last.Action != RecipeAction.Vortex && last.Action != RecipeAction.VortexPulse && last.Action != RecipeAction.VortexArc) return false;
        var next = _plan.Steps[completed];
        if (next.Action == RecipeAction.Collect)
            return NeedsCollectionRecovery(brew, completed);
        return OffTarget(last, brew) || TailChanged(last, brew);
    }

    // Call only after PlanExecutionGuard has validated the order, effect sequence,
    // upper bounds on usage and stock for the rest of the plan.
    internal void Check(BrewSnapshot brew, int completed, bool beforeAction, Action<string>? log = null)
    {
        if (!(brew.Health > 0) || brew.Motion == null || brew.Motion.Stirring || brew.Motion.Pouring || brew.Motion.Teleporting)
            throw new InvalidOperationException("药瓶尚未稳定，请检查当前锅");
        if (!float.IsFinite(brew.Position.X) || !float.IsFinite(brew.Position.Y) ||
            !float.IsFinite(brew.Angle) || !float.IsFinite(brew.Motion.RemainingPathLength) ||
            brew.Motion.RemainingPathLength < 0)
            throw new InvalidOperationException("药瓶位置、角度或余路读数无效");
        if (brew.MortarIngredientId.Length != 0)
            throw new InvalidOperationException("请先清空研钵，再重新求解");
        if (brew.Motion.PendingCrystals != _pendingCrystals[completed])
            throw new InvalidOperationException("待传送的晶体数量已变化，请重新求解");
        var expected = _initial.UsedComponents.ToDictionary(i => i.Id, i => i.Count);
        var slots = _initial.CollectedEffects.Count;
        for (var i = 0; i < completed; i++)
        {
            var s = _plan.Steps[i];
            if (s.Action == RecipeAction.Collect) slots += Tier(s);
            if (s.Action != RecipeAction.Ingredient && s.Action != RecipeAction.Salt) continue;
            expected.TryGetValue(s.IngredientId, out var count);
            expected[s.IngredientId] = count + s.Amount;
        }
        if (brew.CollectedEffects.Count != slots)
            throw new InvalidOperationException("实际收效数量与进度不符");
        if (brew.UsedComponents.Count != expected.Count ||
            brew.UsedComponents.Any(i => !expected.TryGetValue(i.Id, out var count) || count != i.Count))
            throw new InvalidOperationException("锅内材料与执行进度不符，请重新求解");

        var next = completed < _plan.Steps.Count ? _plan.Steps[completed] : null;
        // Completed inputs are authoritative. Never repeat a debit or stop at an
        // estimated marker. Report once, after settling, not again at BeforeAction.
        if (!beforeAction && completed > 0 && next != null && log != null)
        {
            var last = _plan.Steps[completed - 1];
            if (OffTarget(last, brew) || TailChanged(last, brew))
            {
                var positionError = last.ExpectedPosition?.DistanceTo(brew.Position);
                var angleError = Math.Abs(TierRules.DeltaAngle(brew.Angle, last.ExpectedAngle));
                var tailError = brew.Motion.RemainingPathLength - last.ExpectedRemainingPathLength;
                log(FormattableString.Invariant($"[AutoBrew] drift step={completed} action={last.Action} positionError={positionError:F6} limit={last.PositionTolerance:F6} angleError={angleError:F4} angleLimit={AutomaticStepProgress.AngleTolerance:F4} tailDelta={tailError:F6} tailLimit={AutomaticStepProgress.PathTolerance:F4} continuing={completed + 1}"));
            }
        }
        if (!beforeAction || next?.Action != RecipeAction.Collect) return;
        // The live game is authoritative at the collection point, even if the
        // predicted coordinates differ by a few pixels.
        if (brew.Motion.InVortex || next.IngredientId != "effect:" + brew.TouchingEffectId)
            throw new InvalidOperationException("没有对准目标药效，未拉风箱");
        if (brew.LiveTier != Tier(next))
            throw new InvalidOperationException($"目标 {Tier(next)} 级，实际 {brew.LiveTier} 级，未拉风箱");
    }
}
