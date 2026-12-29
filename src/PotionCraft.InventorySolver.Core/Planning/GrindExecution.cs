using System;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Planning;

// A published plan and its consumer must execute the same representative of the
// certified interval. In particular a full-prefix stop is not the old nominal endpoint.
public static class GrindExecution
{
    public static float Target(RecipeStep step)
    {
        var range = step.GrindInterval;
        if (range == null) return step.GrindFraction;
        if (range.Maximum == 1) return 1;
        if (range.Minimum == 0) return 0;
        return (range.Minimum + range.Maximum) * 0.5f;
    }

    public static SearchCandidate Normalize(SearchCandidate candidate, SearchRequest request,
        IReadOnlyDictionary<string, IngredientPathProfile>? profiles = null)
    {
        var plan = candidate.Plan; var grinds = new float[plan.Steps.Count];
        for (var i = 0; i < grinds.Length; i++) grinds[i] = Target(plan.Steps[i]);
        var trace = new List<RecipeStep>();
        var replay = RecipeReplay.Run(request, plan, grinds, profiles, trace: trace);
        if (!replay.Success) throw new InvalidOperationException("Certified grinding representative failed forward replay.");
        return new SearchCandidate(new RecipePlan(plan.SnapshotSequence, plan.TargetId, trace, plan.Consumption,
            plan.PredictedTier, Math.Min(plan.MinimumHealth, replay.MinimumHealth), plan.MeetsOrder, plan.SaltGrains,
            plan.UsesVortex, plan.GoalTier, plan.MandatoryTier, plan.GrindCertificate, plan.MaterialCost, plan.Optimization, plan.RankBySalt),
            replay.Position, replay.Angle, candidate.Power);
    }
}
