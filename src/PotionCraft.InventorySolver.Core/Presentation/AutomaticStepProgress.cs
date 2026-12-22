using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Presentation;

// Consumes immutable observations. It never issues a game command or inspects inventory
// deltas: an ingredient in the player's hand has not yet been added to this cauldron.
public sealed class AutomaticStepProgress
{
    public const float PositionTolerance = 0.02f;
    public const float AngleTolerance = 1;
    public const float PathTolerance = 0.03f;
    private RecipePlan? _plan;
    private readonly HashSet<int> _manualPending = new HashSet<int>();
    private int[] _requiredCounts = Array.Empty<int>();
    private string _effectId = "";
    private int _initialEffectCount;
    private int _active = -1, _stable;
    private long _sequence;
    private BrewSnapshot? _start, _previous;
    private float _maximumPath;
    private bool _moved, _stirred, _poured, _teleported, _vortex;

    public bool IsManualPending(int index) => _manualPending.Contains(index);
    public void Clear()
    {
        _plan = null; _manualPending.Clear(); _requiredCounts = Array.Empty<int>();
        _active = -1; _start = _previous = null;
    }

    public void Begin(RecipePlan plan, GameSnapshot baseline, StepProgress progress, GameSnapshot? current = null)
    {
        Clear(); _plan = plan; progress.Reset(plan.Steps.Count);
        var counts = baseline.Brew?.UsedComponents.ToDictionary(i => i.Id, i => i.Count, StringComparer.Ordinal) ??
            new Dictionary<string, int>(StringComparer.Ordinal);
        _requiredCounts = new int[plan.Steps.Count];
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (step.Action != RecipeAction.Ingredient && step.Action != RecipeAction.Salt) continue;
            counts.TryGetValue(step.IngredientId, out var before);
            counts[step.IngredientId] = before + (step.Action == RecipeAction.Salt ? step.Amount : 1);
            _requiredCounts[i] = counts[step.IngredientId];
        }
        _effectId = plan.Steps.FirstOrDefault(s => s.Action == RecipeAction.Collect)?.IngredientId ?? "";
        if (_effectId.StartsWith("effect:", StringComparison.Ordinal)) _effectId = _effectId.Substring(7);
        _initialEffectCount = baseline.Brew?.CollectedEffects.Count(e => e == _effectId) ?? 0;
        var live = current ?? baseline; _sequence = live.Sequence;
        Activate(progress.ActiveIndex, live.Brew);
    }

    public void SetManual(int index, bool completed, StepProgress progress, GameSnapshot current)
    {
        if (_plan == null || index < 0 || index >= _plan.Steps.Count) return;
        // An explicit uncheck means "leave this for me" until checked manually or replanned.
        // Automatic observations never undo a manual check or immediately recheck an uncheck.
        if (completed) _manualPending.Remove(index); else _manualPending.Add(index);
        progress.SetCompleted(index, completed);
        _sequence = Math.Max(_sequence, current.Sequence);
        if (_active != progress.ActiveIndex || index == _active) Activate(progress.ActiveIndex, current.Brew);
    }

    public bool Observe(GameSnapshot snapshot, StepProgress progress)
    {
        if (_plan == null || !snapshot.IsReady || snapshot.Brew == null || snapshot.Sequence <= _sequence) return false;
        _sequence = snapshot.Sequence;
        var brew = snapshot.Brew;
        if (_active != progress.ActiveIndex) Activate(progress.ActiveIndex, _previous ?? brew);
        if (_active < 0 || _active >= _plan.Steps.Count) { _previous = brew; return false; }
        var step = _plan.Steps[_active]; var motion = brew.Motion;
        if (_start != null)
            _moved |= brew.Position.DistanceTo(_start.Position) > PositionTolerance ||
                Math.Abs(TierRules.DeltaAngle(brew.Angle, _start.Angle)) > AngleTolerance;
        if (motion != null)
        {
            _maximumPath = Math.Max(_maximumPath, motion.RemainingPathLength);
            _stirred |= motion.Stirring; _poured |= motion.Pouring;
            _teleported |= motion.Teleporting; _vortex |= motion.InVortex;
        }
        var stable = _previous != null && brew.Position.DistanceTo(_previous.Position) <= 0.003f &&
            Math.Abs(TierRules.DeltaAngle(brew.Angle, _previous.Angle)) <= 0.5f;
        var completed = !_manualPending.Contains(_active) && Satisfied(step, brew);
        _stable = completed ? stable ? _stable + 1 : 1 : 0;
        _previous = brew;
        if (_stable < 2) return false;
        progress.SetCompleted(_active, true);
        Activate(progress.ActiveIndex, brew);
        return true;
    }

    private bool Satisfied(RecipeStep step, BrewSnapshot brew)
    {
        var collect = _plan!.Steps.Skip(_active).FirstOrDefault(s => s.Action == RecipeAction.Collect);
        var id = collect != null && collect.IngredientId.StartsWith("effect:", StringComparison.Ordinal)
            ? collect.IngredientId.Substring(7) : _effectId;
        var level = _plan.Steps.Count(s => s.Action == RecipeAction.Collect) > 1 ||
            _plan.TargetId.Contains("/") && !_plan.TargetId.EndsWith("/" + id, StringComparison.Ordinal)
            ? collect?.Amount ?? 0 : _plan.PredictedTier;
        var received = brew.CollectedEffects.Count(e => e == id) - (id == _effectId ? _initialEffectCount : 0);
        if (step.Action == RecipeAction.Collect) return id.Length > 0 && received == level;
        if (!step.ExpectedPosition.HasValue || brew.Position.DistanceTo(step.ExpectedPosition.Value) > step.PositionTolerance ||
            Math.Abs(TierRules.DeltaAngle(brew.Angle, step.ExpectedAngle)) > AngleTolerance) return false;
        if (_active + 1 < _plan!.Steps.Count && _plan.Steps[_active + 1].Action == RecipeAction.Collect &&
            !(brew.TouchingEffectId == id && brew.LiveTier == level) && received != level) return false;
        var motion = brew.Motion;
        if (motion == null || motion.Teleporting) return false;
        if (step.Action == RecipeAction.Ingredient || step.Action == RecipeAction.Salt)
        {
            var count = brew.UsedComponents.FirstOrDefault(i => i.Id == step.IngredientId)?.Count ?? 0;
            if (count < _requiredCounts[_active]) return false;
        }
        if (step.Action == RecipeAction.Salt) return !motion.Pouring && !motion.Stirring;
          if (step.QueueOnly) return !motion.Stirring && !motion.Teleporting && !motion.Pouring;
        if (step.Action == RecipeAction.Pour) return !motion.Pouring && (_poured || _moved);
        if (step.Action is RecipeAction.VortexPulse or RecipeAction.VortexArc)
            return (_vortex || _teleported || _moved) && brew.Heat <= 0.001f;
        if (step.Action == RecipeAction.Vortex)
            return !motion.InVortex && (_vortex || _teleported || _moved) && brew.Heat <= 0.001f;

        var expectedTail = step.ExpectedRemainingPathLength;
        var pathMatches = expectedTail.HasValue && Math.Abs(motion.RemainingPathLength - expectedTail.Value) <= PathTolerance;
        // The game retains a final empty fixed hint; hint count alone does not mean usable path.
        var allConsumed = motion.RemainingPathLength <= PathTolerance;
        var consumed = _maximumPath - motion.RemainingPathLength > PathTolerance || _moved || _stirred || _teleported;
        if (step.IsTeleportation || step.Action == RecipeAction.Teleport)
            return !motion.InVortex && (consumed || allConsumed) && (pathMatches || allConsumed || !expectedTail.HasValue);
        if (step.Action != RecipeAction.Ingredient && step.Action != RecipeAction.Stir) return false;
        if (motion.Stirring && !allConsumed) return false; // A partial stop must really have stopped.
        if (step.MinimumGrind || step.AdaptiveStir) return consumed || allConsumed;
        return pathMatches || allConsumed && (!expectedTail.HasValue || expectedTail.Value <= PathTolerance);
    }

    private void Activate(int index, BrewSnapshot? brew)
    {
        _active = index; _start = _previous = brew; _stable = 0;
        _maximumPath = brew?.Motion?.RemainingPathLength ?? 0;
        _moved = _stirred = _poured = _teleported = _vortex = false;
    }
}
