using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class SolverRoutes
{
    // A single-effect Collect used to default to Amount=1 in the offline
    // exporter. Strong resources store the tier verified by the simulator.
    private static readonly Dictionary<string, Lazy<Entry[]>> StrongMaps =
        new[] { "Water", "Oil", "Wine" }.ToDictionary(m => m, m => new Lazy<Entry[]>(() => Load(m, "StrongRoutes")));

    internal static Entry[] StrongEntries(string map) =>
        StrongMaps.TryGetValue(map, out var rows) ? rows.Value : Array.Empty<Entry>();

    internal static SearchCandidate? Strong(SearchRequest request, OrderConstraints rules, SearchOptions options,
        SearchDiagnostics stats, CancellationToken token, Action checkpoint, Func<bool> expired)
    {
        var target = request.Target;
        var key = target.EffectId + ":3";
        var ledger = new MaterialCostLedger(request.Snapshot);
        var mode = rules.PrefersCount ? OptimizationMode.CountFirst : request.Optimization;
        var candidates = new List<(RecipeStep[] Steps, int Count, MaterialCost Cost, bool Safe)>();
        foreach (var row in StrongEntries(request.Snapshot.BaseId))
        {
            if (row.Effects.Length != 1 || row.Effects[0] != key) continue;
            checkpoint();
            if (expired()) return null;
            var steps = row.Resolve(request);
            if (steps == null || steps.Length == 0 || steps[^1].Action != RecipeAction.Collect ||
                steps[^1].IngredientId != "effect:" + target.EffectId || steps[^1].Amount != 3 ||
                !rules.Accepts(request, steps, 3)) continue;
            var count = steps.Count(s => s.Action == RecipeAction.Ingredient);
            var cost = ledger.Estimate(steps);
            if (count <= options.MaxIngredients && cost.Complete && cost.Added <= options.GoldLimit)
                candidates.Add((steps, count, cost, row.Safe));
        }
        foreach (var candidate in candidates.OrderByDescending(x => request.SafeOnly && x.Safe)
                     .ThenBy(x => mode == OptimizationMode.CountFirst ? x.Count : x.Cost.Added)
                     .ThenBy(x => x.Cost.Added).ThenBy(x => x.Count).ThenByDescending(x => x.Safe))
        {
            checkpoint();
            if (expired()) break;
            stats.LibraryAttempts++;
            if (Replay(request, candidate.Steps) is not { } steps) continue;
            RecipePlan Plan(float hp) => new RecipePlan(request.Snapshot.Sequence, target.Id, steps,
                PlanSummary.Consumption(steps), 3, hp, saltGrains:steps.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
                usesVortex:steps.Any(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexArc or RecipeAction.VortexPulse),
                goalTier:3, mandatoryTier:rules.MandatoryTier, materialCost:candidate.Cost, optimization:mode);
            var result = RecipeReplay.Run(request, Plan(1), checkpoint:checkpoint);
            if (!result.Success || result.Tier != 3) continue;
            var minimum = result.MinimumHealth;
            if (!ReachabilitySearch.ToleratesDrift(request, Plan(minimum), expired, checkpoint:checkpoint,
                parallel:new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = options.Workers },
                minimum:hp => minimum = Math.Min(minimum, hp))) continue;
            checkpoint();
            var power = request.World.Tiers.RawPower(result.Position.DistanceTo(target.Position),
                TierRules.DeltaAngle(result.Angle, target.Rotation));
            var verified = GrindRobustness.Exact(new SearchCandidate(Plan(minimum), result.Position, result.Angle, power), request);
            // Use the normal acceptance check for rebound markers and paid
            // tails. A failed native preview must not cap a later cold run.
            if (!new SharedParetoPool().Publish(request, verified)) continue;
            stats.LibraryAccepted++;
            return verified;
        }
        return null;
    }
}
