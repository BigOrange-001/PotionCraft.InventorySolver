using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Compete on full orders, resuming only their own screened prefixes.
        internal sealed class Competition
        {
            internal readonly Dictionary<int,List<Stop>> Prefixes=new();
            internal readonly Dictionary<int,int> Attempts=new();
            internal readonly Dictionary<int,string> Labels=new();
            internal readonly Dictionary<int,double> Verified=new();
            internal readonly Dictionary<int,Effort> Costs=new();

            internal sealed class Effort
            {
                internal double Best=double.PositiveInfinity;
                internal long SinceImprovement;
                internal void Record(double score,long work)
                {
                    if (score<Best-.05) { Best=score; SinceImprovement=0; }
                    else SinceImprovement+=work;
                }
            }

            // Prices observed during this search only. Different entries may have
            // incompatible end states. Never use these diagnostics as bounds or steps.
            internal readonly Dictionary<(string from, string to),double> Fares = new();

            internal void Observe(Stop end)
            {
                if (end.Step?.Action != RecipeAction.Collect) return;
                var prev = end.Parent;
                while (prev?.Step != null && prev.Step.Action != RecipeAction.Collect)
                    prev = prev.Parent;
                var key = (prev?.Step?.IngredientId ?? "", end.Step.IngredientId);
                double price = end.Cost - (prev?.Cost ?? 0);
                if (!Fares.TryGetValue(key, out var old) || price < old) Fares[key] = price;
            }

            internal void Save(EffectTour tour,int key, Stop point)
            {
                if (!Prefixes.TryGetValue(key,out var pool)) Prefixes.Add(key,pool=new List<Stop>());
                var tip=point.At+(point.Tail?.End??default);
                int supply=tour.Supply(point);
                int index=pool.FindIndex(s=>s.At.DistanceTo(point.At)<.13f &&
                    Math.Abs(TierRules.DeltaAngle(s.Angle,point.Angle))<2 &&
                    (s.At+(s.Tail?.End??default)).DistanceTo(tip)<.17f && Math.Abs(s.Health-point.Health)<.08f &&
                    SimilarBend(s,point) && tour.Supply(s)==supply);
                if (index>=0 && pool[index].Cost<=point.Cost) return;
                if (index>=0) pool.RemoveAt(index);
                KeepPrefix(pool,point,5);
            }

            internal void Report(SearchDiagnostics stats)
            {
                stats.OrderAttempts=Attempts.ToDictionary(k=>Labels[k.Key],k=>k.Value);
                stats.OrderVerified=Verified.ToDictionary(k=>Labels[k.Key],k=>k.Value);
                var costs = new Dictionary<string,double>();
                foreach (var entry in Prefixes.Values)
                {
                    var point = entry[0];
                    var effects = new Stack<string>();
                    for (; point?.Step != null; point = point.Parent)
                        if (point.Step.Action == RecipeAction.Collect)
                            effects.Push(point.Step.IngredientId);
                    costs[string.Join(">", effects)] = entry.Min(p => p.Cost);
                }
                stats.PrefixCosts = costs;
                stats.EdgeCosts = Fares.ToDictionary(k => k.Key.from + ">" + k.Key.to, k => k.Value);
            }
        }

        // One directed transition can appear in many permutations. Keep the
        // cheapest predicted completion for each, attached to its real history.
        internal Checkpoint[] Departures(List<EffectGoal[]> paths, Competition competition, double ceiling, int slots, bool focus = false)
        {
            if (competition.Prefixes.Count == 0 || slots == 0) return Array.Empty<Checkpoint>();
            var best = new Dictionary<(int mask, int last, int next), Checkpoint>();
            foreach (var path in paths)
            {
                int code = 0, mask = 0;
                for (int i = 0; i < path.Length - 1; ++i)
                {
                    int last = _bits[path[i]];
                    code = (code << 5) | last;
                    mask |= last;
                    if (!competition.Prefixes.TryGetValue(code, out var arrivals)) continue;
                    var key = (mask, last, _bits[path[i+1]]);
                    best.TryGetValue(key, out var leader);
                    foreach (var state in arrivals)
                    {
                        if (state.Cost > ceiling + .00001) continue;
                        double score = Estimate(path, state, i+1);
                        if (leader != null && leader.Score <= score) continue;
                        leader = best[key] = new Checkpoint(state, path, i+1, score);
                    }
                }
            }
            // Compare across depths by predicted total cost. Guarantee a slot
            // at every reached depth even if the terrain model is optimistic.
            var ranked = best.Values.OrderBy(p => p.Score).ToArray();
            if (focus)
            {
                // Later handoffs have more real cost and less optimistic forecast.
                // Give the leading transitions at each depth independent attempts.
                var levels = ranked.GroupBy(p => p.Next).Select(g => g.ToArray()).ToArray();
                if (levels.Length == 0) return Array.Empty<Checkpoint>();
                var work = new Checkpoint[slots];
                for (int k = 0; k < slots; k++)
                {
                    var level = levels[k % levels.Length];
                    int rank = k / levels.Length;
                    // Visit 0,0,1,0,1,2,... so the best transition gets the
                    // largest share without excluding the runners-up.
                    int row = (int)((Math.Sqrt(8 * rank + 1) - 1) / 2);
                    work[k] = level[(rank - row*(row+1)/2) % level.Length];
                }
                return work;
            }
            return ranked.GroupBy(p => p.Next).Select(g => g.First())
                .Concat(ranked).Distinct().Take(slots).ToArray();
        }

        internal int OrderKey(IEnumerable<EffectGoal> goals)
        {
            int code=0;
            foreach (var goal in goals) code=(code<<5)|_bits[goal];
            return code;
        }

        // Compare a route's own progress to the work it has received. The
        // forecast for starting over is independent of a poor first prefix.
        // Even late in the search keep fresh orders, inexpensive forecasts
        // and physically advanced continuations competing in every wave.
        internal EffectGoal[][] OrderTrials(EffectGoal[][] ranked,Competition race,int count)
        {
            if (count<=0) return Array.Empty<EffectGoal[]>();
            double unit=_ordinary.Length==0 ? 1 : _ordinary[0].Item.BasePrice;
            double Prior(EffectGoal[] path)
            {
                double price=0;
                var at=_request.Snapshot.Brew!.Position;
                // Fares recorded between pickups include arbitrary prepayment.
                // Use the map to initialize unexplored orders, never the
                // apparent cost difference between two collection events.
                foreach (var g in path)
                {
                    price+=Fare(at,g);
                    at=g.Target.Position;
                }
                return price;
            }
            var priced=ranked.Select(path=>
            {
                int key=OrderKey(path);
                var effort=race.Costs.GetValueOrDefault(key);
                double idle=unit*Math.Log(1+(effort?.SinceImprovement ?? 0)/25000d);
                double prior=Prior(path);
                double complete=race.Verified.GetValueOrDefault(key,double.PositiveInfinity);
                return (path,prior,complete,priority:complete+idle,tries:race.Attempts.GetValueOrDefault(key));
            }).ToArray();
            int share=Math.Max(1,count/3);
            var fresh=priced.OrderBy(p=>p.tries).Take(share);
            var proven=priced.Where(p=>double.IsFinite(p.complete)).OrderBy(p=>p.priority);
            var alternate=priced.OrderBy(p=>p.prior+.5*unit*Math.Log(1+p.tries))
                .GroupBy(p=>p.path[0]).Select(g=>g.First()).Take(share);
            return fresh.Concat(proven.Take(share)).Concat(alternate).Concat(proven)
                .Concat(priced.OrderBy(p=>p.tries).ThenBy(p=>p.prior))
                .Select(p=>p.path).Distinct().Take(count).ToArray();
        }

        // A general worker may have taken a prefix from another order.
        // Only the collected effects on the real, screened path count.
        internal void ShareArrival(Competition race,Stop end)
        {
            if (end.Step?.Action!=RecipeAction.Collect) return;
            int code = 0, shift = 0, seen = 0;
            for (var p = end; p?.Step != null; p = p.Parent)
            {
                if (p.Parent == null) return;
                if (p.Step.Action != RecipeAction.Collect) continue;
                var goal = _request.Compound!.Find(p.Step.IngredientId);
                if (goal == null || (seen & _bits[goal]) != 0) return;
                int bit = _bits[goal];
                code |= bit << shift;
                seen |= bit;
                shift += 5;
            }
            race.Observe(end);
            race.Save(this,code,end);
        }
    }
}
