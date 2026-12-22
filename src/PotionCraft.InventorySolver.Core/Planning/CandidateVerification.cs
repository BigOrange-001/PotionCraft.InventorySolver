using System;
using System.Collections.Generic;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Planning;

public static class CandidateVerification
{
    // Delegate execution belongs to the caller (the plugin calls this on Unity's main thread).
    // Every published tier, including a fallback, must pass the same native checks.
    public static SearchCandidate? Select(IEnumerable<SearchCandidate> candidates, Func<SearchCandidate, int> nativeTier,
        Func<SearchCandidate, bool> nativeOrder) => candidates.OrderBy(c => c, Comparer<SearchCandidate>.Create(Compare))
        .FirstOrDefault(c => nativeTier(c) == c.Plan.PredictedTier && nativeOrder(c));

    public static IReadOnlyList<SearchCandidate> Frontier(IEnumerable<SearchCandidate> candidates, Func<SearchCandidate, int> nativeTier,
        Func<SearchCandidate, bool> nativeOrder, Func<bool>? timeExpired = null)
    {
        var verified = new List<SearchCandidate>();
        foreach (var candidate in candidates.OrderBy(c => c, Comparer<SearchCandidate>.Create(Compare)))
        {
            if (timeExpired?.Invoke() == true) break;
            var plan = candidate.Plan;
            if (verified.Any(other => Covers(other.Plan, plan)) || nativeTier(candidate) != plan.PredictedTier || !nativeOrder(candidate)) continue;
            verified.RemoveAll(other => Covers(plan, other.Plan));
            verified.Add(candidate);
        }
        return verified;
    }

    internal static bool Covers(RecipePlan a, RecipePlan b) => a.PredictedTier == b.PredictedTier &&
        (a.MeetsOrder || !b.MeetsOrder) && a.IngredientCount <= b.IngredientCount &&
        a.MaterialCost?.Complete == true && b.MaterialCost?.Complete == true && a.MaterialCost.Added <= b.MaterialCost.Added;

    public static int Compare(SearchCandidate a, SearchCandidate b)
    {
        var order = b.Plan.MeetsOrder.CompareTo(a.Plan.MeetsOrder);
        if (order != 0) return order;
        order = b.Plan.PredictedTier.CompareTo(a.Plan.PredictedTier);
        if (order != 0) return order;
        // A known currency budget is a hard objective. Operability remains the next
        // criterion at the same price; missing-price fixtures keep their old count policy.
        if (a.Plan.Optimization == OptimizationMode.CostFirst && b.Plan.Optimization == OptimizationMode.CostFirst &&
            a.Plan.MaterialCost?.Complete == true && b.Plan.MaterialCost?.Complete == true)
        { order = a.Plan.MaterialCost.Added.CompareTo(b.Plan.MaterialCost.Added); if (order != 0) return order; }
        if (a.Plan.Optimization == OptimizationMode.CountFirst && b.Plan.Optimization == OptimizationMode.CountFirst)
        {
            // An exact certificate and a missing certificate can describe
            // the same action. Neither should outrank the requested count.
            order = a.Plan.IngredientCount.CompareTo(b.Plan.IngredientCount);
            if (order != 0) return order;
            if (a.Plan.MaterialCost?.Complete == true && b.Plan.MaterialCost?.Complete == true)
            { order = a.Plan.MaterialCost.Added.CompareTo(b.Plan.MaterialCost.Added); if (order != 0) return order; }
        }
        order = (a.Plan.GrindCertificate?.HasNarrowStep ?? false).CompareTo(b.Plan.GrindCertificate?.HasNarrowStep ?? false);
        if (order != 0) return order;
        order = PrimaryCost(a.Plan).CompareTo(PrimaryCost(b.Plan));
        if (order != 0) return order;
        if (a.Plan.Optimization == OptimizationMode.CountFirst && b.Plan.Optimization == OptimizationMode.CountFirst &&
            a.Plan.MaterialCost != null && b.Plan.MaterialCost != null)
        { order = a.Plan.MaterialCost.Added.CompareTo(b.Plan.MaterialCost.Added); if (order != 0) return order; }
        if (a.Plan.Optimization == OptimizationMode.CostFirst && b.Plan.Optimization == OptimizationMode.CostFirst &&
            a.Plan.MaterialCost != null && b.Plan.MaterialCost != null)
        {
            order = a.Plan.MaterialCost.ProtectionAdded.CompareTo(b.Plan.MaterialCost.ProtectionAdded);
            if (order != 0) return order;
        }
        if (a.Plan.GrindCertificate != null && b.Plan.GrindCertificate != null)
        {
            order = b.Plan.GrindCertificate.OperationalWidth.CompareTo(a.Plan.GrindCertificate.OperationalWidth);
            if (order != 0) return order;
            order = b.Plan.GrindCertificate.ConservativeHealth.CompareTo(a.Plan.GrindCertificate.ConservativeHealth);
            if (order != 0) return order;
        }
        order = a.Plan.IngredientCount.CompareTo(b.Plan.IngredientCount);
        if (order != 0) return order;
        order = a.Plan.SaltGrains.CompareTo(b.Plan.SaltGrains);
        if (order != 0) return order;
        if (a.Plan.PredictedTier == 3)
        {
            order = b.Power.CompareTo(a.Power);
            if (order != 0) return order;
        }
        order = a.Plan.TravelDistance.CompareTo(b.Plan.TravelDistance);
        if (order != 0) return order;
        order = a.Plan.UsesVortex.CompareTo(b.Plan.UsesVortex);
        if (order != 0) return order;
        order = a.Plan.Steps.Count.CompareTo(b.Plan.Steps.Count);
        if (order != 0) return order;
        order = b.Power.CompareTo(a.Power);
        return order != 0 ? order : b.Plan.MinimumHealth.CompareTo(a.Plan.MinimumHealth);
    }
    public static double PrimaryCost(RecipePlan plan) => plan.Optimization == OptimizationMode.CostFirst && plan.MaterialCost != null ?
        plan.MaterialCost.Added : plan.IngredientCount;
}

public static class PlanSummary
{
    public static string Consumption(IReadOnlyList<RecipeStep> steps)
    {
        var ingredients = steps.Where(s => s.Action == RecipeAction.Ingredient).ToArray();
        var additions = ingredients.GroupBy(s => s.IngredientId, StringComparer.Ordinal)
            .Select(group => group.First().Name + " ×" + group.Count());
        var salts = steps.Where(s => s.Action == RecipeAction.Salt).GroupBy(s => s.IngredientId, StringComparer.Ordinal)
            .Select(group => group.First().Name.Split('×')[0].Trim() + " ×" + group.Sum(s => s.Amount) + " 粒").ToArray();
        var summary = ingredients.Length == 0 ? "0 件新增材料" : ingredients.Length + " 件 · " + string.Join("、", additions);
        return salts.Length == 0 ? summary : summary + " | 旋转盐：" + string.Join("、", salts);
    }

    public static SolverStatus Status(RecipePlan plan) => plan.IsFallback ? SolverStatus.BudgetExhaustedFallback :
        plan.PredictedTier == 3 ? SolverStatus.Tier3PlanReady : SolverStatus.OrderPlanReady;
    public static bool CanContinue(SolverStatus status) => status == SolverStatus.BudgetExhaustedFallback ||
        status == SolverStatus.BudgetExhausted || status == SolverStatus.Tier3PlanReady ||
        status == SolverStatus.OrderPlanReady || status == SolverStatus.Cancelled;
    public static string Grade(int tier) => tier switch { 3 => "III", 2 => "II", 1 => "I", _ => "—" };
    public static string Describe(RecipePlan plan)
    {
        var actual = Grade(plan.PredictedTier); var goal = Grade(plan.GoalTier);
        if (!plan.MeetsOrder) return "仅找到 " + actual + " 级方案（不满足强制 " + Grade(plan.MandatoryTier ?? plan.GoalTier) + " 级）";
        if (plan.IsFallback) return "未达 " + goal + " 级 · 已生成 " + actual + " 级保底方案（满足必选条件）";
        return actual + " 级方案已就绪";
    }
}
