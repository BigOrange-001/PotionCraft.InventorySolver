using System;
using System.Collections.Generic;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Planning;

// Navigation compares verified plans at the same grade, before a two-objective
// cost/count frontier can discard a simpler or salt-free execution.
public sealed class PlanAlternative
{
    public SearchCandidate Candidate { get; }
    public RecipePlan Plan => Candidate.Plan;
    public int Kinds { get; }
    public bool Salt { get; }
    public bool Vortex { get; }
    public string Label { get; private set; } = "";
    private string Signature { get; }
    private double Cost => Plan.MaterialCost?.Complete == true ? Plan.MaterialCost.Added : double.PositiveInfinity;
    private float Safety => Plan.GrindCertificate?.ConservativeHealth ?? Plan.MinimumHealth;

    private PlanAlternative(SearchCandidate candidate)
    {
        Candidate = candidate;
        var groups = Plan.Steps.Where(s => s.Action == RecipeAction.Ingredient)
            .GroupBy(s => s.IngredientId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
        Kinds = groups.Length;
        Salt = Plan.SaltGrains > 0 || Plan.Steps.Any(s => s.Action == RecipeAction.Salt);
        Vortex = Plan.UsesVortex || Plan.Steps.Any(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexPulse or RecipeAction.VortexArc);
        var effects = Plan.Steps.Where(s => s.Action == RecipeAction.Collect).ToArray();
        Signature = (effects.Length > 1 ? string.Join("/", effects.Select(s => s.IngredientId + ":" + s.Amount)) : "") +
            (Salt ? "S" : "-") + (Vortex ? "V" : "-") +
            string.Concat(groups.Select(g => $"{g.Key.Length}:{g.Key}={g.Sum(s => s.Amount)};"));
    }

    public static IReadOnlyList<PlanAlternative> Select(IReadOnlyList<SearchCandidate> verified, bool safeOnly = SearchPolicy.SafeOnlyByDefault)
    {
        var valid = verified.Where(c => c.Plan.MeetsOrder && c.Plan.PredictedTier > 0).ToArray();
        if (valid.Length == 0) return Array.Empty<PlanAlternative>();
        var grade = valid.Max(c => c.Plan.PredictedTier);
        var pool = valid.Where(c => c.Plan.PredictedTier == grade).Select(c => new PlanAlternative(c)).ToArray();
        var cost = pool.OrderBy(x => x.Cost).ThenBy(x => x.Plan.IngredientCount).ThenBy(x => x.Plan.Steps.Count);
        var count = pool.OrderBy(x => x.Plan.IngredientCount).ThenBy(x => x.Kinds).ThenBy(x => x.Cost);
        var steps = pool.OrderBy(x => x.Plan.Steps.Count).ThenBy(x => x.Cost);
        var safe = pool.OrderBy(x => x.Plan.GrindCertificate?.HasNarrowStep == true)
            .ThenBy(x => x.Salt).ThenBy(x => x.Vortex).ThenByDescending(x => x.Safety)
            .ThenByDescending(x => x.Plan.GrindCertificate?.OperationalWidth ?? 0).ThenBy(x => x.Cost);
        var output = new List<PlanAlternative>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(PlanAlternative option, string label)
        {
            if (output.Count == 4 || !seen.Add(option.Signature)) return;
            option.Label = label;
            output.Add(option);
        }
        var cheapest = cost.First();
        if (pool[0].Plan.Optimization == OptimizationMode.CountFirst) Add(count.First(), "少料");
        if (!double.IsInfinity(cheapest.Cost)) Add(cheapest, "省钱");
        Add(count.First(), "少料");
        Add(steps.First(), "少步");
        foreach (var option in safe)
            if (!seen.Contains(option.Signature)) { Add(option, safeOnly ? "稳妥" : "备选"); break; }
        foreach (var option in cost) Add(option, "备选");
        return output;
    }
}
