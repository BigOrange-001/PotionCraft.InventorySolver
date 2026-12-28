using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        private readonly Lazy<Dictionary<string, Material>> _travelStock;
        private sealed partial class LegSearch
        {
            internal int TravelTrials, TravelArrivals;

            // Add at most two end states, without removing any of the original
            // handoffs. Don't skip the unconsumed part of a purchase.
            private void TryTravel(List<Stop> fringe, EffectGoal goal, double ceiling, Action<Stop> contact)
            {
                var target = goal.Target.Position;
                var start = fringe.Where(s => s.Tail == null && s.Count + 2 <= _tour._options.MaxIngredients &&
                        s.Cost < ceiling && s.At.DistanceTo(target) >= 10)
                    .OrderBy(s => s.Cost + 2 * s.At.DistanceTo(target)).FirstOrDefault();
                if (start == null || _expired()) return;
                var stock = _tour._travelStock.Value;
                var offset = target - start.At;
                int arrived = 0;
                double Price(string id) => stock.TryGetValue(id, out var m) ? m.Item.BasePrice : double.PositiveInfinity;
                var turn = TierRules.DeltaAngle(start.Angle, goal.Target.Rotation);
                var rotate = goal.Tier > 1 && Math.Abs(turn) > 1 && _tour._salts.Length > 0 && _seed % 2 != 0;
                var delta = rotate ? offset.Rotate(-turn) : offset;
                foreach (var program in TravelPrograms.Shared.Value.Near(delta, _tour._options.MaxIngredients - start.Count,
                             ceiling - start.Cost, _seed, Price))
                {
                    if (_expired()) break;
                    TravelTrials++;
                    var steps = program.Steps;
                    Stop? node = start;
                    if (rotate)
                    {
                        // Rotate the whole queued path with a real, integral
                        // salt purchase, then consume the transformed curve.
                        var turns = new float[steps.Length];
                        turns[^1] = turn;
                        var queued = Queue(start, steps.Select(s => stock[s.Id]).ToArray(),
                            steps.Select(s => s.Grind).ToArray(), turns);
                        if (queued?.Tail == null || queued.Cost > ceiling) continue;
                        node = Travel(queued, null);
                    }
                    else
                    {
                        for (int j = 0; j < steps.Length && node != null; ++j)
                        {
                            if (_expired()) return;
                            var step = steps[_seed % 2 == 0 ? j : steps.Length - 1 - j];
                            var material = stock[step.Id];
                            node = node.Available(material) ? Travel(node, material, step.Grind) : null;
                        }
                    }
                    if (node == null || node.At.DistanceTo(target) >= offset.Length - 1 || node.Cost > ceiling) continue;
                    TravelArrivals++;
                    contact(node);
                    fringe.Add(node);
                    if (++arrived >= 2) break;
                }
            }
        }
    }
}
