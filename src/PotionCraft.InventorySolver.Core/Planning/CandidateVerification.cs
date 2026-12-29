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
        (a.RankBySalt && b.RankBySalt ? a.SaltGrains <= b.SaltGrains :
            a.MaterialCost?.Complete == true && b.MaterialCost?.Complete == true && a.MaterialCost.Added <= b.MaterialCost.Added);

    internal static readonly IComparer<SearchCandidate> ByCount =
        Comparer<SearchCandidate>.Create((a, b) => CompareForMode(a, b, OptimizationMode.CountFirst));
    internal static readonly IComparer<SearchCandidate> ByCost =
        Comparer<SearchCandidate>.Create((a, b) => CompareForMode(a, b, OptimizationMode.CostFirst));

    public static int Compare(SearchCandidate a, SearchCandidate b) =>
        CompareForMode(a, b, a.Plan.Optimization == OptimizationMode.CountFirst && b.Plan.Optimization == OptimizationMode.CountFirst
            ? OptimizationMode.CountFirst : OptimizationMode.CostFirst);

    private static int CompareForMode(SearchCandidate a, SearchCandidate b, OptimizationMode mode)
    {
        var order = b.Plan.MeetsOrder.CompareTo(a.Plan.MeetsOrder);
        if (order != 0) return order;
        order = b.Plan.PredictedTier.CompareTo(a.Plan.PredictedTier);
        if (order != 0) return order;
        if (a.Plan.RankBySalt && b.Plan.RankBySalt) return a.Plan.SaltGrains.CompareTo(b.Plan.SaltGrains);
        // Use the same ordering before native verification and when selecting
        // alternatives. Incomplete prices cannot win on a partial sum.
        var count = a.Plan.IngredientCount.CompareTo(b.Plan.IngredientCount);
        var cost = a.Plan.RankedCost.CompareTo(b.Plan.RankedCost);
        if (mode == OptimizationMode.CountFirst && count != 0) return count;
        if (cost != 0) return cost;
        if (count != 0) return count;
        order = a.Plan.IngredientKinds.CompareTo(b.Plan.IngredientKinds);
        if (order != 0) return order;
        // Automation does not pay for manual difficulty. Break residual ties
        // on resources and physical results, never steps or grind precision.
        if (mode == OptimizationMode.CostFirst && a.Plan.MaterialCost?.Complete == true && b.Plan.MaterialCost?.Complete == true)
        {
            order = a.Plan.MaterialCost.ProtectionAdded.CompareTo(b.Plan.MaterialCost.ProtectionAdded);
            if (order != 0) return order;
        }
        order = a.Plan.SaltGrains.CompareTo(b.Plan.SaltGrains);
        if (order != 0) return order;
        order = b.Power.CompareTo(a.Power);
        if (order != 0) return order;
        var healthA = a.Plan.GrindCertificate?.ConservativeHealth ?? a.Plan.MinimumHealth;
        var healthB = b.Plan.GrindCertificate?.ConservativeHealth ?? b.Plan.MinimumHealth;
        return healthB.CompareTo(healthA);
    }
    public static double PrimaryCost(RecipePlan plan) => plan.RankBySalt ? plan.SaltGrains :
        plan.Optimization == OptimizationMode.CostFirst && plan.MaterialCost != null ?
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
