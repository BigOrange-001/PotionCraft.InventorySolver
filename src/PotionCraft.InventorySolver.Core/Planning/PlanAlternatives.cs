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
    private double Cost => Plan.RankedCost;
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
        if (effects.Length>=4 && effects.All(e=>e.Amount==1) && Plan.Optimization==OptimizationMode.CostFirst)
            Signature=CompoundPlanner.EffectTour.Routes.Key(Plan.Steps)+"#";
        else Signature="";
        Signature += (effects.Length > 1 ? string.Join("/", effects.Select(s => s.IngredientId + ":" + s.Amount)) : "") +
            (Salt ? "S" : "-") + (Vortex ? "V" : "-") +
            string.Concat(groups.Select(g => $"{g.Key.Length}:{g.Key}={g.Sum(s => s.Amount)};"));
    }

    public static IReadOnlyList<PlanAlternative> Select(IReadOnlyList<SearchCandidate> verified, bool safeOnly = SearchPolicy.SafeOnlyByDefault) =>
        Select(verified, safeOnly, null);

    public static IReadOnlyList<PlanAlternative> Select(IReadOnlyList<SearchCandidate> verified, SearchRequest request) =>
        Select(verified, request.SafeOnly, request);

    private static IReadOnlyList<PlanAlternative> Select(IReadOnlyList<SearchCandidate> verified, bool safeOnly, SearchRequest? request)
    {
        var valid = verified.Where(c => c.Plan.MeetsOrder && c.Plan.PredictedTier > 0).ToArray();
        if (valid.Length == 0) return Array.Empty<PlanAlternative>();
        var grade = valid.Max(c => c.Plan.PredictedTier);
        var pool = valid.Where(c => c.Plan.PredictedTier == grade).Select(c => new PlanAlternative(c)).ToArray();
        var cost = pool.OrderBy(x => x.Candidate, CandidateVerification.ByCost);
        if (pool[0].Plan.RankBySalt)
        {
            // A previously verified preview can reappear after the worker
            // returns its final shortlist. Apply the same two-grain window
            // to the combined list and keep the unpadded record selectable.
            if (request is { ExactSkirts: > 0, SafeOnly: false })
            {
                var minimum = cost.First();
                var buffered = cost.FirstOrDefault(x => SkirtClearance.Prefer(request, x.Candidate, minimum.Candidate));
                if (buffered != null)
                {
                    buffered.Label = "留余量";
                    minimum.Label = "省盐";
                    var picks = new List<PlanAlternative> { buffered, minimum };
                    foreach (var other in cost)
                    {
                        if (picks.Any(p => p.Signature == other.Signature)) continue;
                        other.Label = "备选";
                        picks.Add(other);
                        if (picks.Count == 4) break;
                    }
                    return picks;
                }
            }
            var ranked = cost.GroupBy(x => x.Signature).Select(g => g.First()).Take(4).ToArray();
            foreach (var choice in ranked) choice.Label = choice == ranked[0] ? "省盐" : "备选";
            return ranked;
        }
        var fewest = pool.OrderBy(x => x.Candidate, CandidateVerification.ByCount).First();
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
        if (pool[0].Plan.Optimization == OptimizationMode.CountFirst) Add(fewest, "少料");
        if (!double.IsInfinity(cheapest.Cost)) Add(cheapest, "省钱");
        Add(fewest, "少料");
        if (CompoundPlanner.EffectTour.Routes.Different(cheapest.Candidate,pool.Select(p=>p.Candidate)) is {} route)
            Add(pool.First(p=>p.Candidate==route),"换路线");
        else if (cheapest.Plan.Optimization==OptimizationMode.CostFirst &&
            cheapest.Plan.Steps.Count(s=>s.Action==RecipeAction.Collect && s.Amount==1)>=4)
            foreach (var option in cost)
            {
                if (option.Cost>cheapest.Cost*1.15+.00001) break;
                if (seen.Contains(option.Signature) ||
                    !CompoundPlanner.EffectTour.Routes.DifferentMix(cheapest.Plan.Steps,option.Plan.Steps)) continue;
                Add(option,"换用料");
                break;
            }
        Add(steps.First(), "少步");
        foreach (var option in safe)
            if (!seen.Contains(option.Signature)) { Add(option, safeOnly ? "稳妥" : "备选"); break; }
        foreach (var option in cost) Add(option, "备选");
        return output;
    }
}
