using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;
using Tour = PotionCraftInventorySolver.Core.Planning.CompoundPlanner.EffectTour;

namespace PotionCraftInventorySolver.Core.Planning;

// Both the offline continuation tool and the in-game search propose joins here.
// Only a complete forward replay under the destination request can confirm one.
internal static class RouteSplice
{
    // Propose joins by remaining effect set, then by the price and geometry of the
    // unpaid connector. A paid tail can be consumed or pulled toward the base.
    private static double? Merit(Tour.Stop from, Tour.Stop to, Tour.Stop end, Point2 origin, double limit)
    {
        double room = limit - (end.Cost - to.Cost) - from.Cost;
        if (room < .01 || from.Count + end.Count - to.Count > SharedParetoPool.MaxCount) return null;
        float drift = Math.Abs(TierRules.DeltaAngle(from.Angle, to.Angle));
        if (drift > 15) return null;
        float gap = from.At.DistanceTo(to.At);
        var paid = from.Tail?.End ?? default;
        if (to.Tail != null && (gap > .39f || paid.DistanceTo(to.Tail.End) > .64f)) return null;
        var tip = from.At + paid;
        var inward = origin - tip;
        float miss = tip.DistanceTo(to.At), length = inward.Length;
        if (length > .02f)
        {
            var v = to.At - tip;
            var u = Math.Clamp((v.X * inward.X + v.Y * inward.Y) / (length * length), 0, 1);
            miss = Math.Min(miss, (tip + inward * u).DistanceTo(to.At) + .13f);
        }
        if (miss > 15 && gap >= 15 || miss > .05 && gap > .12 && room < 4) return null;
        return Math.Min(19, room - 2.28 * miss) - 1.7 * miss - .35 * drift +
            (gap < .13 ? 8 : 0) + (miss < .09 ? 6 : 0) - (to.Tail != null ? 4 : 0);
    }

    internal static (int Left, int Right, Tour.RecipeExchange.Offer Offer)[] Propose(SearchRequest request,
        List<(int Source, Tour.Stop[] Stops)> routes, double limit, Func<bool> expired, int capacity = 2800,
        int maxOffers = int.MaxValue)
    {
        var bits = request.Compound!.Goals.Select((g, i) => (g, i)).ToDictionary(
            t => ("effect:" + t.g.Target.EffectId, t.g.Tier), t => 1 << t.i);
        int all = (1 << bits.Count) - 1;
        int Bit(RecipeStep? s) => s?.Action == RecipeAction.Collect ?
            bits.GetValueOrDefault((s.IngredientId, s.Amount)) : 0;
        int Stamp(int code, RecipeStep s) => HashCode.Combine(code, s.Action, s.IngredientId, s.Amount,
            Math.Round(s.GrindFraction, 3), Math.Round(s.TravelDistance, 3), s.QueueOnly, s.StirToEnd);

        var heads = new Dictionary<int, List<(int Source, Tour.Stop End, int Key)>>();
        foreach (var (source, path) in routes)
        {
            var prev = path[0];
            int got = 0, key = 0;
            for (int i = 1; i < path.Length; ++i)
            {
                var p = path[i];
                var s = p.Step!;
                int bit = Bit(s);
                if (s.Action == RecipeAction.Collect && bit == 0) continue;
                got |= bit;
                if (got == all || p.Cost >= limit) break;
                key = Stamp(key, s);
                prev = new Tour.Stop(p.At, p.Health, prev, s, p.Cost - path[i-1].Cost, p.Tail);
                if ((i+1 == path.Length || path[i+1].Step!.Action is not (RecipeAction.Ingredient or RecipeAction.Salt or RecipeAction.Pour)) &&
                    s.Action is not (RecipeAction.Vortex or RecipeAction.Collect or RecipeAction.VortexArc)) continue;
                if (!heads.TryGetValue(all ^ got, out var list)) heads[all ^ got] = list = new();
                list.Add((source, prev, key));
            }
        }

        // Limit each pair of sources independently. Otherwise many variations of
        // one near-identical route can crowd out all the other families.
        var queues = new Dictionary<(int, int, int), List<Tour.RecipeExchange.Offer>>();
        var seen = new HashSet<(int, int)>();
        int keep = Math.Min(240, capacity);
        int probes = 0;
        foreach (var (source, path) in routes)
        {
            int potential = 0;
            foreach (var stop in path) potential |= Bit(stop.Step);
            foreach (var (mask, list) in heads)
            {
                if (expired()) break;
                if ((potential & mask) != mask) continue;
                int end = Array.FindLastIndex(path, p => (Bit(p.Step) & mask) != 0);
                var suffix = path.Take(end+1).Where(p => p.Step?.Action != RecipeAction.Collect ||
                    (Bit(p.Step) & mask) != 0).ToArray();
                int first = Array.FindIndex(suffix, p => p.Step?.Action == RecipeAction.Collect);
                int key = 0;
                for (int j = suffix.Length - 2; j > 0 && !expired(); --j)
                {
                    var next = suffix[j+1].Step!;
                    key = Stamp(key, next);
                    if (j >= first || next.Action is not (RecipeAction.Ingredient or RecipeAction.Collect or RecipeAction.Vortex)) continue;
                    foreach (var h in list)
                    {
                        if ((++probes & 255) == 0 && expired()) goto Complete;
                        if (h.Source == source) continue;
                        var merit = Merit(h.End, suffix[j], suffix[^1], request.World.BasePosition, limit);
                        if (merit is not double score || score < -8 || !seen.Add((h.Key, key))) continue;
                        var bucket = (h.Source, source, mask);
                        if (!queues.TryGetValue(bucket, out var queue)) queues[bucket] = queue = new();
                        var offer = new Tour.RecipeExchange.Offer(h.End, suffix, j, limit, score, key, true);
                        queue.Add(offer);
                        if (seen.Count >= maxOffers) goto Complete;
                        if (queue.Count == 2 * keep)
                        {
                            queue.Sort((a, b) => b.Merit.CompareTo(a.Merit));
                            queue.RemoveRange(keep, keep);
                        }
                    }
                }
            }
        }
    Complete:
        return queues.SelectMany(q => q.Value.OrderByDescending(o => o.Merit).Take(keep)
                .Select((o, i) => (q.Key.Item1, q.Key.Item2, Offer:o, Rank:o.Merit - .27 * i)))
            .OrderByDescending(x => x.Rank).Take(capacity).Select(x => (x.Item1, x.Item2, x.Offer)).ToArray();
    }
}
