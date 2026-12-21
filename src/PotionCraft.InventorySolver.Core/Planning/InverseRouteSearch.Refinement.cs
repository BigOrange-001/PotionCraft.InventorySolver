using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class InverseRouteSearch
{
    private void RefineSeeds(IReadOnlyList<SearchCandidate> seeds)
    {
        var frontier = seeds.Where(c => c.Plan.PredictedTier == 3 && c.Plan.MeetsOrder)
            .OrderBy(c => c.Plan.MaterialCost?.Added).ToArray();
        // Follow cheap routes through successive salt reductions. A large
        // discrete change often leaves the same attraction basin entirely.
        foreach (var seed in frontier)
        {
            if (Done) return;
            if (seed.Plan.SaltGrains > 0 && seed.Plan.MaterialCost!.Added <= _pool.GoalGold(3, seed.Plan.IngredientCount))
                ReduceTurns(seed);
        }
        foreach (var seed in frontier)
        {
            if (Done) return;
            var steps = seed.Plan.Steps.Take(seed.Plan.Steps.Count - 1).ToList();
            // Recompute the least possible final salt correction after moving the
            // stop. Intermediate turns are discrete search variables.
            while (steps.Count != 0 && steps[^1].Action == RecipeAction.Salt) steps.RemoveAt(steps.Count - 1);
            if (seed.Plan.SaltGrains > 0) Polish(new List<RecipeStep>(steps));
            foreach (var index in Enumerable.Range(0, steps.Count).OrderByDescending(i =>
                         _prices.Price(steps[i].IngredientId) * steps[i].Amount))
            {
                if (Done) return;
                var action = steps[index];
                if (action.Action == RecipeAction.Salt)
                {
                    foreach (var grains in new[] { 0, action.Amount / 2, action.Amount - 5, action.Amount - 1 })
                    {
                        if (grains < 0 || Done) continue;
                        var trial = new List<RecipeStep>(steps);
                        if (grains == 0) trial.RemoveAt(index);
                        else trial[index] = Turn(action.IngredientId, grains, action.ExpectedPosition!.Value, action.ExpectedAngle);
                        Polish(trial);
                    }
                }
                if (action.Action != RecipeAction.Ingredient || action.QueueOnly || !action.StirToEnd) continue;
                var reduced = new List<RecipeStep>(steps);
                reduced.RemoveAt(index);
                Polish(reduced);
                foreach (var m in _materials)
                {
                    if (Done || m.Price >= _prices.Price(action.IngredientId)) break;
                    if (_order.MaxIngredientTypes == 1 && seed.Plan.IngredientCount > 1) continue;
                    var trial = new List<RecipeStep>(steps);
                    trial[index] = Add(m, m.Path.Length, action.ExpectedPosition!.Value);
                    Polish(trial);
                }
            }
        }
    }

    private void ReduceTurns(SearchCandidate seed)
    {
        var count = seed.Plan.IngredientCount;
        var stop = _attempts + _maxTrials / 2;
        for (var iteration = 0; iteration < 24 && !Done && _attempts < stop; iteration++)
        {
            var actions = seed.Plan.Steps.Take(seed.Plan.Steps.Count - 1).ToList();
            while (actions.Count > 0 && actions[^1].Action == RecipeAction.Salt) actions.RemoveAt(actions.Count - 1);
            var progress = false;
            for (var i = 0; i < actions.Count && !progress; i++)
            {
                var action = actions[i];
                if (action.Action != RecipeAction.Salt) continue;
                for (var cut = Math.Clamp(action.Amount / 3, 1, 12); cut >= 1 && !Done; cut /= 2)
                {
                    var trial = new List<RecipeStep>(actions);
                    if (cut == action.Amount) trial.RemoveAt(i);
                    else trial[i] = Turn(action.IngredientId, action.Amount - cut, action.ExpectedPosition!.Value, action.ExpectedAngle);
                    Polish(trial);
                    var next = _pool.At(count);
                    if (next == null || next.Plan.PredictedTier != 3 ||
                        next.Plan.MaterialCost!.Added >= seed.Plan.MaterialCost!.Added - .00001) continue;
                    seed = next;
                    progress = true;
                    break;
                }
            }
            if (!progress) break;
        }
    }

    // Damped least squares in the two-dimensional endpoint space. Each
    // column describes a simultaneous change in a grind, stir, pour or pulse.
    private void Polish(List<RecipeStep> actions)
    {
        if (Done || actions.Count == 0 || !Useful(actions.Count(s => s.Action == RecipeAction.Ingredient),
                _prices.Estimate(actions).Added)) return;
        var controls = new List<(int Index, float Scale, bool Grind)>();
        for (var i = 0; i < actions.Count; i++)
        {
            var s = actions[i];
            if (s.Action == RecipeAction.Ingredient) controls.Add((i, .05f, true));
            if ((s.Action == RecipeAction.Stir || s.Action == RecipeAction.Ingredient && !s.QueueOnly &&
                !s.IsTeleportation) && !s.StirToEnd) controls.Add((i, .4f, false));
            if (s.Action == RecipeAction.VortexPulse) controls.Add((i, .015f, false));
            if (s.Action == RecipeAction.Pour) controls.Add((i, .3f, false));
        }
        var derivatives = new Point2[controls.Count];
        for (var round = 0; round < 6 && !Done; round++)
        {
            Probes++;
            var result = Evaluate(actions);
            if (_trace.Count != actions.Count) return;
            var error = _target - result.Position;
            if (error.Length > 12 || error.Length < .0001f || controls.Count == 0)
            {
                Finish(result);
                return;
            }
            if (error.Length < .06f && Finish(result) && !actions.Any(s => s.Action == RecipeAction.Salt)) return;
            var xx = .001f;
            var xy = 0f;
            var yy = .001f;
            for (var j = 0; j < controls.Count; j++)
            {
                if (Done) return;
                var (index, scale, grind) = controls[j];
                var old = actions[index];
                var h = grind && old.GrindFraction >= .99f ? -.02f : .02f;
                actions[index] = Adjust(old, index, grind, scale * h);
                var probe = Evaluate(actions);
                actions[index] = old;
                if (_trace.Count != actions.Count)
                {
                    h = -h;
                    actions[index] = Adjust(old, index, grind, scale * h);
                    probe = Evaluate(actions);
                    actions[index] = old;
                }
                var d = _trace.Count == actions.Count ? (probe.Position - result.Position) / h : default;
                if (d.Length > 20) d = default;
                derivatives[j] = d;
                xx += d.X * d.X;
                xy += d.X * d.Y;
                yy += d.Y * d.Y;
            }
            var determinant = xx * yy - xy * xy;
            if (determinant <= 1e-9f) return;
            var solution = new Point2(yy * error.X - xy * error.Y, xx * error.Y - xy * error.X) / determinant;
            for (var j = 0; j < controls.Count; j++)
            {
                var (index, scale, grind) = controls[j];
                actions[index] = Adjust(actions[index], index, grind,
                    scale * Math.Clamp(Point2.Dot(derivatives[j], solution), -1, 1));
            }
        }

        RecipeStep Adjust(RecipeStep s, int i, bool grind, float change)
        {
            var g = s.GrindFraction;
            var arc = s.TravelDistance;
            var heat = s.TargetHeat;
            var position = s.ExpectedPosition;
            var instruction = s.Instruction;
            if (s.Action == RecipeAction.VortexPulse)
            {
                heat = Math.Clamp(heat + change, 0, 1);
                instruction = $"加热至 {heat:P2} 后停火，等待冷却";
            }
            else if (s.Action == RecipeAction.Pour)
            {
                var start = i > 0 ? actions[i - 1].ExpectedPosition ?? _origin : _origin;
                var vector = start - _origin;
                var distance = vector.Length;
                if (distance > .0001f)
                {
                    arc = Math.Clamp(arc + change, 0, distance);
                    position = _origin + vector * (1 - arc / distance);
                }
            }
            else if (grind) g = Math.Clamp(g + change, 0, 1);
            else arc = Math.Max(.0001f, arc + change);
            return new RecipeStep(s.IngredientId, s.Name, g, instruction, position, s.Action, s.ExpectedAngle,
                arc, s.StirToEnd, false, s.IsTeleportation, s.Amount, heat, queueOnly: s.QueueOnly);
        }
    }
}
