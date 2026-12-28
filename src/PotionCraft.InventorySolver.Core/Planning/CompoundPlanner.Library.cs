using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    // The library gets part of the same slice as the ordinary search. Even a
    // perfect match is just an incumbent, never a reason to stop exploring.
    private static long TryLibrary(SearchRequest request, SearchOptions options, OrderConstraints rules,
        CancellationToken token, Frontier frontier, SearchDiagnostics stats, int round,
        Func<bool> expired, Func<RecipeStep[], bool> submit)
    {
        var spec = request.Compound!;
        var goals = new HashSet<string>(spec.Goals.Select(g => g.Target.EffectId + ":" + g.Tier));
        var extras = new HashSet<string>(spec.Compatible.Where(g => g.Tier == 1).Select(g => g.Target.EffectId + ":1"));
        var ledger = new MaterialCostLedger(request.Snapshot);
        // Freeze sources across continuations so that a slice never competes
        // against a newly remembered copy of its own incumbent.
        var sources = frontier.LibraryEntries ??= frontier.Library!.Entries(request).ToArray();
        var entries = sources.Select(r =>
            (Row:r, Shared:r.Effects.Count(goals.Contains))).Where(x => x.Shared > 0).ToArray();
        RecipeStep[]? Resolve(SolverRoutes.Entry row)
        {
            var keys = new HashSet<string>(row.Effects.Where(goals.Contains));
            if (spec.Auto && row.Effects.FirstOrDefault(k => !goals.Contains(k) && extras.Contains(k)) is { } side)
                keys.Add(side);
            return row.Resolve(request, keys.Count == row.Effects.Length ? null :
                new HashSet<string>(keys.Select(k => "effect:" + k)));
        }
        if (entries.Length == 0 || expired()) return 0;
        var sequence = request.Snapshot.Sequence;
        var exact = entries.Where(x => x.Shared == goals.Count && (!spec.Auto || x.Row.Effects.Any(extras.Contains)))
            .Select(x => x.Row).Where(r => !frontier.TriedRoutes.Contains(r))
            .OrderByDescending(r => request.SafeOnly && r.Safe).ThenBy(r => r.Effects.Length);
        var candidates = new List<(SolverRoutes.Entry Row, RecipeStep[] Steps, double Price)>();
        foreach (var row in exact)
        {
            if (expired()) break;
            var steps = Resolve(row);
            if (steps == null || !spec.Matches(request, steps)) continue;
            var cost = ledger.Estimate(steps);
            if (!cost.Complete || cost.Added > options.GoldLimit ||
                steps.Count(s => s.Action == RecipeAction.Ingredient) > options.MaxIngredients) continue;
            candidates.Add((row, steps, cost.Added));
        }
        foreach (var candidate in candidates.OrderByDescending(c => request.SafeOnly && c.Row.Safe)
                     .ThenBy(c => request.Optimization == OptimizationMode.CountFirst ?
                         c.Steps.Count(s => s.Action == RecipeAction.Ingredient) : c.Price).ThenBy(c => c.Price).Take(12))
        {
            if (expired()) break;
            frontier.TriedRoutes.Add(candidate.Row);
            ++stats.LibraryAttempts;
            // Bind markers to the live world before showing a preview. The regular
            // Submit path replays the result, checks drift, applies bonuses and
            // compares the complete cost with every other candidate.
            if (SolverRoutes.Replay(request, candidate.Steps) is { } trace && submit(trace)) ++stats.LibraryAccepted;
        }

        if (spec.Auto || request.Optimization != OptimizationMode.CostFirst || expired() ||
            options.MemoryMiB < 128 || options.BudgetSeconds < 1) return 0;
        var donors = entries.Where(x => x.Shared < goals.Count)
            .OrderByDescending(x => x.Shared).ThenByDescending(x => request.SafeOnly && x.Row.Safe)
            .GroupBy(x => string.Join("|", x.Row.Effects.OrderBy(k => k, StringComparer.Ordinal)))
            .Select(group => group.Select(x => x.Row).ToArray()).ToList();
        if (donors.Count == 0) return 0;

        var tour = new EffectTour(request, options, rules, token, frontier.Tour ?? new EffectTour.Cache());
        var routes = new List<(int Source, EffectTour.Stop[] Stops)>();
        void AddPath(int id, EffectTour.Stop[] path, SearchRequest from)
        {
            routes.Add((id, path));
            if (!expired() && tour.DeferPurchases(path, from) is { } split)
                routes.Add((id, split));
        }
        double Limit() => frontier.Results.Count == 0 ? options.GoldLimit :
            Math.Min(options.GoldLimit, frontier.Results.Min(r => r.Plan.MaterialCost!.Added));
        foreach (var candidate in frontier.Results.Take(3))
        {
            if (expired()) return 0;
            if (tour.Index(candidate.Plan) is { } full) AddPath(0, full, request);
        }
        int source = 0;
        var missing = new HashSet<string>(goals);
        while (donors.Count > 0 && source < 12)
        {
            if (expired()) return 0;
            // Always leave room for a rare destination, even when a dozen
            // cheap recipes cover the same four of five effects.
            var group = missing.Count > 0 ?
                donors.OrderByDescending(g => g[0].Effects.Count(missing.Contains)).First() :
                donors[Math.Min(round * 2, donors.Count - 1)];
            donors.Remove(group);
            for (int i = 0; i < group.Length && !expired(); ++i)
            {
                var row = group[(i + round) % group.Length];
                var steps = Resolve(row);
                if (steps == null) continue;
                // Reconstruct stock, angles and paid tails for the shared
                // pickups. The destination's order is checked on the join.
                var subset = steps.Where(s => s.Action == RecipeAction.Collect).Select(s => spec.Find(s.IngredientId)!).ToArray();
                var first = subset[0];
                var projected = new SearchRequest(request.World, request.Snapshot, first.Target, first.Radius,
                    request.RemainingPath, request.RotatePathOnPour, false, request.Revision, request.AllowRotationSalts,
                    request.AllowVortex, request.PendingSegments, request.Optimization, maxTargetTier:first.Tier,
                    compound:new CompoundSpec(subset), safeOnly:request.SafeOnly, rainbowCap:request.RainbowCap);
                var plan = new RecipePlan(sequence, first.Target.Id, steps, "", first.Tier);
                if (tour.Index(plan, projected) is not { } path) continue;
                AddPath(++source, path, projected);
                missing.ExceptWith(row.Effects);
                ++stats.LibraryDonors;
                break;
            }
        }
        if (routes.Count < 2 || expired()) return 0;
        var jobs = RouteSplice.Propose(request, routes, Limit(), expired, 64, maxOffers:16384);
        long expanded = 0;
        foreach (var job in jobs)
        {
            if (expired()) break;
            if (job.Offer.Outside >= Limit() - .001) continue;
            var timer = Stopwatch.StartNew();
            var result = tour.Exchange(job.Offer, ++stats.LibraryJoins,
                () => expired() || timer.Elapsed.TotalSeconds >= .09, Limit());
            expanded += result.Expanded;
            if (result.Steps != null && submit(result.Steps)) ++stats.LibraryWins;
        }
        return expanded;
    }
}
