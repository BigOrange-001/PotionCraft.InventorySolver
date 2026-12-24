using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Destroy a costly stretch, including its collection order. Workers
        // use only this search's incumbent and its live prefix bank. A new
        // arrival may rejoin the old suffix or regrow it all the way to the end.
        internal void Rebuild(RecipePlan winner, int round, ParallelOptions parallel, SearchDiagnostics stats,
            Func<bool> stop, Func<bool> expired, Func<RecipeStep[], bool> submit, bool privateDraft=false)
        {
            if (winner.MaterialCost?.Complete != true || _stock.Length == 0 || stop()) return;
            var ledger = new MaterialCostLedger(_request.Snapshot);
            var steps = winner.Steps.ToArray();
            var incumbent = winner.MaterialCost.Added;
            var ends = Enumerable.Range(0, steps.Length).Where(i => steps[i].Action == RecipeAction.Collect).ToArray();
            var goals = ends.Select(i => _request.Compound!.Find(steps[i].IngredientId)).ToArray();
            if (ends.Length < 2 || goals.Any(g => g == null || !_bits.ContainsKey(g))) return;
            var order = goals.Cast<EffectGoal>().ToArray();
            var brew = _request.Snapshot.Brew!;
            var prefix = new Stop[steps.Length + 1];
            prefix[0] = new Stop(brew.Position, brew.Health, angle:brew.Angle);
            bool Clean(int n) => n == 0 || steps[n - 1].ExpectedRemainingPathLength is <= .0001f;
            // A collection can be in the middle of an already paid stroke.
            // Recover that exact rotated suffix from replay. A queued crystal
            // or a mixed queue cannot be represented by a single ordinary path.
            int collection = 0;
            if (!RecipeReplay.Run(_request, winner, correctFinalPour: false, onCollect: (_, pending) =>
            {
                int n = ends[collection++] + 1;
                if (pending.Length != 1 || pending[0].IsTeleportation || Clean(n)) return;
                var hit = prefix[n];
                prefix[n] = new Stop(hit.At, hit.Health, hit.Parent, hit.Step, tail:pending[0].Path);
            }, observe: (i, at, _, hp, _) =>
            {
                var s = steps[i];
                double price = s.Action == RecipeAction.Salt ? s.Amount * ledger.Price(s.IngredientId)
                    : s.Action == RecipeAction.Ingredient ? ledger.Price(s.IngredientId) : 0;
                prefix[i + 1] = new Stop(at, hp, prefix[i], s, price);
            }).Success) return;

            // Rank by money at stake. Allow a cut before a single expensive
            // jump as well as before either of two adjacent collections.
            var cuts = new List<(int start, int goal, double stake)>();
            for (int i = 0; i < ends.Length; ++i)
            {
                int first = i == 0 ? 0 : ends[i - 1] + 1;
                bool opening = true;
                for (int j = first; j < ends[i]; ++j)
                {
                    if (j == first && prefix[j].Tail != null)
                        cuts.Add((j, i, prefix[ends[i] + 1].Cost - prefix[j].Cost));
                    if (!Clean(j)) continue;
                    if (opening || steps[j].IsTeleportation || j + 3 < ends[i] && (j + round) % 5 == 0)
                        cuts.Add((j, i, prefix[ends[i] + 1].Cost - prefix[j].Cost));
                    opening = false;
                }
            }
            // Spread the first batch across distinct transfers. Multiple cuts
            // in the same expensive leg still get turns in later batches.
            var ranked = cuts.OrderByDescending(x => x.stake).ToArray();
            var leading = ranked.GroupBy(x => x.goal).Select(g => g.First()).ToArray();
            var priority = leading.Concat(ranked.Except(leading)).ToArray();
            if (priority.Length == 0) return;
            var workers = Math.Min(_options.Workers, Math.Max(1, _options.MemoryMiB / 8));
            // Spend the fine grid on expensive handoffs only, after a
            // complete solution is in hand. Keep it across slices. Broad
            // clearance can merge both sides of a narrow bend into a wall.
            bool detours = order.Length >= 4 && order.All(g => g.Tier == 1) && _ordinary.Length != 0 &&
                _options.MemoryMiB >= 512 && _options.BudgetSeconds >= 3;
            if (detours && !stop())
            {
                var target = priority.Select(c => order[c.goal]).FirstOrDefault(g => !_cache.Fine.ContainsKey(g));
                if (target != null)
                {
                    var grid = ObstaclePotentialCache.GetOrBuildGrid(_world);
                    var field = ObstaclePotential.Build(_world.Map, _world.Physics, brew.Position,
                        target.Target.Position, _home, _world.SpatialIndex, !_request.AllowVortex,
                        _token.ThrowIfCancellationRequested, stop, grid, discountPour:true);
                    if (field.Complete) _cache.Fine[target] = field;
                }
            }
            var best = incumbent;
            for (int batch = 0; batch < priority.Length * 2 && !stop(); batch++)
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = _token };
                var jobs = new LegSearch[workers];
                var changes = new List<(double price, RecipeStep[] steps, ChainTrace? chain)>[workers];
                Parallel.For(0, workers, options, i =>
                {
                    if (stop()) return;
                    int ticket = batch * workers + i, seed = round * 31 + ticket;
                    var cut = priority[ticket % 3 == 0 ? seed % priority.Length : ticket / 3 % Math.Min(3, priority.Length)];
                    bool bridge = detours && (ticket + round) % 3 == 0;
                    if (bridge && batch == 0)
                    {
                        // Try replacing the entire final transfer, even if
                        // an outward leg has the highest absolute cost.
                        int start = ends[^2] + 1;
                        cut = (start, ends.Length - 1, incumbent - prefix[start].Cost);
                    }
                    var search = jobs[i] = new LegSearch(this, stop, 2 + round % 5, seed, best - .0001,
                        !bridge && seed % 5 == 1, bridge || seed % 3 != 0, repair: true, bridge:bridge);
                    var layer = new List<Stop> { prefix[cut.start] };
                    if (cut.goal > 0 && seed % 3 != 1 && (!bridge || batch != 0))
                    {
                        int mask = 0;
                        for (int k = 0; k < cut.goal; ++k) mask |= _bits[order[k]];
                        var bank = search.Ordinary ? _cache.Ordinary : _cache.Bank;
                        foreach (var prior in order.Take(cut.goal))
                            if (bank.TryGetValue((mask, _bits[prior]), out var known))
                                layer.AddRange(known.Take(3));
                    }
                    var suffix = order.Skip(cut.goal).ToArray();
                    if (!_request.Compound!.FixedOrder && suffix.Length > 1 && seed % 4 >= 2)
                    {
                        int other = 1 + (seed / 4) % (suffix.Length - 1);
                        (suffix[0], suffix[other]) = (suffix[other], suffix[0]);
                    }
                    var local = changes[i] = new();
                    for (int k = 0; k < suffix.Length && !stop(); ++k)
                    {
                        var next = k + 1 < suffix.Length ? suffix[k + 1] : null;
                        layer = search.RepairLeg(layer, suffix[k], next);
                        if (layer.Count == 0) break;
                        int idx = cut.goal + k;
                        if (next != null && (!Clean(ends[idx] + 1) ||
                            !suffix.Take(k + 1).All(g => order.Take(idx + 1).Contains(g)))) continue;
                        foreach (var hit in layer.OrderBy(p => p.Cost).Take(3))
                        {
                            double cost = hit.Cost + incumbent - prefix[ends[idx] + 1].Cost;
                            if (cost >= best - .0001 || next != null && hit.Tail != null) continue;
                            if (next != null && hit.At.DistanceTo(prefix[ends[idx] + 1].At) > 1.8f) continue;
                            var candidate = hit.Steps().Concat(steps.Skip(ends[idx] + 1)).ToArray();
                            hit.Trace?.Mark(Stage.Complete);
                            local.Add((cost, candidate, hit.Trace));
                        }
                    }
                });
                foreach (var job in jobs)
                    if (job != null)
                    {
                        stats.GeometryPrefixes += job.Expanded;
                        stats.FreeMoves += job.FreeMoves;
                        stats.ExitOptions += job.ExitOptions;
                        stats.DrawTransfers += job.DrawTransfers;
                        stats.SlideTransfers += job.SlideTransfers;
                        stats.StirTransfers += job.StirTransfers;
                        stats.PairProbes += job.PairProbes;
                        stats.CorridorLegs += job.CorridorLegs;
                        stats.CorridorLinks += job.CorridorLinks;
                        stats.TailCycles += job.TailCycles;
                        stats.FragilePrefixes += job.FragilePrefixes;
                        if (_cache.Splices is { } pieces)
                            foreach (var end in job.Pieces) pieces.Record(end);
                    }
                stats.RebuildTrials += jobs.Count(j => j != null);
                foreach (var candidate in changes.Where(c => c != null).SelectMany(c => c).OrderBy(c => c.price))
                {
                    if (expired() || candidate.price >= best - .0001) break;
                    var plan = new RecipePlan(winner.SnapshotSequence, winner.TargetId, candidate.steps, "", winner.PredictedTier);
                    var trace = new List<RecipeStep>();
                    candidate.chain?.Mark(Stage.Tried);
                    if (!RecipeReplay.Run(_request, plan, trace: trace, correctFinalPour: false).Success) continue;
                    candidate.chain?.Mark(Stage.Replayed);
                    if (!submit(trace.ToArray())) continue;
                    // A private edit need not beat the verified result.
                    if (!privateDraft) candidate.chain?.Mark(Stage.Accepted);
                    stats.RebuildWins++;
                    best = candidate.price;
                }
                if (expired() || best < incumbent - .0001) break;
            }
        }

        private sealed partial class LegSearch
        {
            internal List<Stop> RepairLeg(List<Stop> from, EffectGoal goal, EffectGoal? next) =>
                Leg(from, goal, next, 0);
        }
    }
}
