using System;
using System.Collections.Generic;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private sealed class FamilyFrontier
    {
        public int Index;
        public int LastRound;
        public Node Root = null!;
        public Frontier Search = new Frontier { FeasibleProbed = true, LandmarkProbed = true, Weight = 2.2f };
    }

    // Each legal material family owns a resumable queue. One blocked family cannot consume
    // all other families' first expansion; the remainder returns to the global anytime A*.
    private void ProbeMaterialFamilies(Node root, double deadline)
    {
        if (_options.Lane==SearchLane.SingleKind || _constraints.MaxIngredientTypes != 1 || _profiles.Length <= 1) return;
        var saved = _frontier; var savedWeight = _weight;
        saved.FamilyProbed = true;
        if (saved.Families == null)
        {
            saved.Families = new List<FamilyFrontier>();
            var order = RankActions(root).Select(a => a.Index).Distinct().ToArray();
            foreach (var index in order)
            {
                if (!_constraints.MayAdd(root.Used, _profiles[index].Definition.Id)) continue;
                var scoped = root.Copy(); scoped.Family = index;
                saved.Families.Add(new FamilyFrontier { Index = index, Root = scoped });
            }
        }
        var end = Math.Min(deadline, _watch.Elapsed.TotalSeconds + (deadline - _watch.Elapsed.TotalSeconds) * 0.55);
        try
        {
            var round = saved.FamilyRounds;
            while (!_memory.Full && _watch.Elapsed.TotalSeconds < end && saved.Families.Count > 0)
            {
                FamilyFrontier family;
                if (round < saved.Families.Count) family = saved.Families[saved.FamilyCursor++ % saved.Families.Count];
                else
                {
                    FamilyFrontier? selected = null; var best = float.PositiveInfinity;
                    foreach (var candidate in saved.Families)
                    {
                        var state = candidate.Search.Suspended;
                        var priority = state != null ? ContinuationPriority(state) : float.PositiveInfinity;
                        if(candidate.Search.Open.TryPeek(out _,out var open)) priority=Math.Min(priority,open);
                        if(candidate.Search.Adjustments.TryPeek(out _,out var adjust)) priority=Math.Min(priority,adjust);
                        if(candidate.Search.Overflow.TryPeek(out _,out var overflow)) priority=Math.Min(priority,overflow);
                        // Compare progress in each material's own units. A cheap but
                        // wrong-direction family must not starve every costlier family.
                        // Inside each queue and at every bound, actual gold is unchanged.
                        if(_optimization==OptimizationMode.CostFirst)
                            priority/=(float)Math.Max(1,_prices.Price(_profiles[candidate.Index].Definition.Id)/_priceScale);
                        priority -= (round - candidate.LastRound) * 0.12f;
                        if (priority < best) { best = priority; selected = candidate; }
                    }
                    if (selected == null) break;
                    family = selected;
                }
                family.LastRound = round;
                _frontier = family.Search; _open = _frontier.Open; _buckets = _frontier.Buckets; _weight = 2.2f;
                if (!_frontier.Initialized)
                {
                    _frontier.Initialized = true; Offer(family.Root.Copy()); _diagnostics.MaterialFamilies++;
                    foreach (var seed in _queuedSeeds) if (seed.Material == family.Index)
                    { var scoped = seed.State.Copy(); scoped.Family = family.Index; Offer(scoped); }
                }
                var slice = Math.Min(end, _watch.Elapsed.TotalSeconds + (round < saved.Families.Count ? 0.002 : 0.018));
                RunFrontierLoop(slice, allowWeightDrop: false, stopOnFirstGoal: false);
                round++; saved.FamilyRounds=round;
                // A first unsuccessful pass over every legal kind is a genuine reason
                // to unlock heavy actions early; later calls resume these same queues.
                if (!_enhancedActions && !_heavy.Initialized && round >= saved.Families.Count && !HasGoalCandidate()) break;
            }
        }
        finally
        {
            _frontier = saved; _open = saved.Open; _buckets = saved.Buckets; _weight = savedWeight;
            _passDeadlineSeconds = deadline; _timedOut = false;
        }
    }
}
