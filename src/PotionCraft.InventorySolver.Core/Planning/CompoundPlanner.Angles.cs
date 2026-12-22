using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // A pour pays back some of the bottle rotation. Instead of
        // undoing the whole turn on collection, carry the angle forward
        // and solve the next salt dose at its new starting angle. Reuse
        // no simulated state: drift, pending path rotation and contact
        // with the wall must all be checked along the modified chain.
        internal void RelaxTurns(RecipePlan plan, Func<bool> expired, Func<RecipeStep[], bool> submit)
        {
            if (plan.SaltGrains == 0 || _salts.Length == 0 || plan.MaterialCost?.Complete != true) return;
            var steps = plan.Steps.ToArray();
            var ledger = new MaterialCostLedger(_request.Snapshot);
            var salts = _world.Salts;
            float Unit(string id) => id == salts.SunId ? salts.SunDeltaDegrees :
                id == salts.MoonId ? salts.MoonDeltaDegrees : 0;
            for (int i = 1; i < steps.Length - 1 && !expired(); i++)
            {
                var undo = steps[i];
                if (undo.Action != RecipeAction.Salt || steps[i - 1].Action != RecipeAction.Collect ||
                    Unit(undo.IngredientId) == 0) continue;
                int j = i + 1;
                float angle = steps[i - 1].ExpectedAngle;
                for (; j < steps.Length && steps[j].Action is not (RecipeAction.Salt or RecipeAction.Collect); j++)
                {
                    if (steps[j].Action != RecipeAction.Pour) continue;
                    if (steps[j - 1].ExpectedPosition is not { } from || steps[j].ExpectedPosition is not { } to) break;
                    angle += BrewingSimulator.PourRotation(from, to, _home, angle, _world.BaseAngle, _world.PourDegreesPerUnit);
                }
                if (j >= steps.Length) continue;
                var next = steps[j];
                bool replace = next.Action == RecipeAction.Salt && Unit(next.IngredientId) != 0;
                if (!replace && next.Action != RecipeAction.Collect) continue;
                var variants = new List<RecipeStep[]> { steps.Take(i).Concat(steps.Skip(i + 1)).ToArray() };
                float delta = TierRules.DeltaAngle(angle, next.ExpectedAngle);
                foreach (var salt in _salts)
                {
                    var unit = Unit(salt.Id);
                    if (Math.Abs(unit) < .00001f) continue;
                    var turn = unit * delta < 0 ? delta + Math.Sign(unit) * 360 : delta;
                    int n = (int)Math.Round(turn / unit);
                    if (n < 0 || n > salt.Count) continue;
                    var changed = steps.Take(i).Concat(steps.Skip(i + 1).Take(j - i - 1)).ToList();
                    if (n > 0) changed.Add(new RecipeStep(salt.Id, salt.Name, 0, "调整收效角度", next.ExpectedPosition,
                        RecipeAction.Salt, angle + n * unit, amount: n));
                    variants.Add(changed.Concat(steps.Skip(replace ? j + 1 : j)).ToArray());
                }
                foreach (var proposal in variants.OrderBy(a => ledger.Estimate(a).Added))
                {
                    if (expired()) return;
                    if (ledger.Estimate(proposal).Added >= plan.MaterialCost.Added - .0001) break;
                    var trace = new List<RecipeStep>();
                    var test = new RecipePlan(plan.SnapshotSequence, plan.TargetId, proposal, "", plan.PredictedTier);
                    if (RecipeReplay.Run(_request, test, trace: trace, correctFinalPour: false).Success &&
                        submit(trace.ToArray())) return;
                }
            }
        }

        private sealed partial class LegSearch
        {
            private float Unit(InventoryEntry salt) => salt.Id == _world.Salts.SunId
                ? _world.Salts.SunDeltaDegrees : _world.Salts.MoonDeltaDegrees;

            private static int Remaining(Stop from, InventoryEntry salt)
            {
                int left = salt.Count;
                for (var s = from; s != null; s = s.Parent)
                    if (s.Step?.Action == RecipeAction.Salt && s.Step.IngredientId == salt.Id)
                        left -= s.Step.Amount;
                return left;
            }

            private Stop? Turn(Stop from, InventoryEntry salt, int n)
            {
                if (n < 1 || n > Remaining(from, salt) || from.Cost + n * salt.BasePrice > _limit) return null;
                var delta = n * Unit(salt);
                var moved = _sim.RotateInPlace(from.At, from.Angle, delta, from.Health);
                if (!moved.Success || moved.Minimum <= _reserve) return null;
                return new Stop(from.At, moved.Health, from, new RecipeStep(salt.Id, salt.Name, 0,
                    "旋转药瓶和剩余路径", from.At, RecipeAction.Salt, from.Angle + delta, amount: n),
                    n * salt.BasePrice, from.Tail?.Rotate(delta));
            }

            // Search the angular interval at the actual crossing. No rotation
            // is needed when distance alone yields the requested grade.
            private bool CollectAt(Stop p, EffectGoal goal, EffectGoal? next, List<Stop> hits,
                float distance, bool rotate)
            {
                var target = goal.Target;
                int Grade(float angle, float d) => _world.Tiers.Tier(d, TierRules.DeltaAngle(angle, target.Rotation),
                    (p.At + _world.Physics.Offset.Rotate(angle)).DistanceTo(target.Position) <= goal.Radius
                        ? float.PositiveInfinity : -1);
                Stop Mark(Stop at, float angle) => new Stop(at.At, at.Health, at,
                    new RecipeStep("effect:" + target.EffectId, "拉风箱收集 " + target.Name + " " + PlanSummary.Grade(goal.Tier),
                        0, "确认等级后拉风箱，待冷却再继续", at.At, RecipeAction.Collect, angle, amount: goal.Tier), tail: at.Tail);
                if (Grade(p.Angle, distance) == goal.Tier && _sim.TouchingVortex(p.At, p.Angle) == null)
                {
                    hits.Add(Mark(p, p.Angle));
                    return true;
                }
                if (!rotate) return false;

                int before = hits.Count;
                foreach (var salt in _tour._salts)
                {
                    var unit = Unit(salt);
                    if (Math.Abs(unit) < .00001f) continue;
                    var delta = TierRules.DeltaAngle(p.Angle, target.Rotation);
                    if (unit * delta < 0) delta += Math.Sign(unit) * 360;
                    // Invert the monotone power curve, leaving room for
                    // stirring drift on both sides of a tier boundary.
                    float lo = 0, hi = 180;
                    for (int k = 0; k < 13; ++k)
                    {
                        float mid = (lo + hi) * .5f;
                        if (_world.Tiers.Tier(distance + .009f, mid, float.PositiveInfinity) >= goal.Tier) lo = mid;
                        else hi = mid;
                    }
                    // When already aligned, a point inside the next higher
                    // tier needs a different cut. Spending one grain here
                    // would hide the salt-free crossings on the same stroke.
                    int n = (int)Math.Ceiling((Math.Abs(delta) - lo) / Math.Abs(unit));
                    if (n <= 0) continue;
                    // A longer turn can be the only one in stock.
                    if (Math.Abs(delta) > 185 && _tour._salts.Length > 1)
                    {
                        var other = _tour._salts[0] == salt ? _tour._salts[1] : _tour._salts[0];
                        if (Unit(other) * unit < 0 && Math.Abs(Unit(other)) * Remaining(p, other) >= 360 - Math.Abs(delta))
                            continue;
                    }
                    float angle = p.Angle + n * unit;
                    if (Grade(angle, distance) != goal.Tier || _sim.TouchingVortex(p.At, angle) != null ||
                        Turn(p, salt, n) is not { } changed) continue;
                    var hit = Mark(changed, angle);
                    // Keep the rotated tail. A later pour or deliberate
                    // counter-turn competes with continuing as-is.
                    hits.Add(hit);
                    if (next == null) continue;
                    if (_world.PourDegreesPerUnit > 0 && (hit.Tail == null || _tour._request.RotatePathOnPour))
                    {
                        var homeDistance = hit.At.DistanceTo(_home);
                        var turn = TierRules.DeltaAngle(angle, _angle);
                        var extra = Math.Max(0, Math.Abs(turn) / _world.PourDegreesPerUnit - homeDistance);
                        var move = _sim.Pour(hit.At, _home, _home, angle, _world.BaseAngle, _world.PourDegreesPerUnit,
                            hit.Health, out var final, extra);
                        if (move.Success && move.Minimum > _reserve && Math.Abs(TierRules.DeltaAngle(final, _angle)) < .0001f)
                            hits.Add(new Stop(_home, move.Health, hit, new RecipeStep("base:" + _tour._request.Snapshot.BaseId,
                                "倒基底液", 0, "加水回到原点并回正", _home, RecipeAction.Pour, final, homeDistance, false),
                                tail: hit.Tail?.Rotate(turn)));
                    }
                    foreach (var undo in _tour._salts)
                    {
                        var step = Unit(undo);
                        float correction = TierRules.DeltaAngle(angle, _angle);
                        if (step * correction <= 0) continue;
                        int back = (int)Math.Round(correction / step);
                        if (Math.Abs(TierRules.DeltaAngle(angle + back * step, _angle)) < .0001f &&
                            Turn(hit, undo, back) is { } restored) hits.Add(restored);
                    }
                }
                return hits.Count > before;
            }
        }
    }
}
