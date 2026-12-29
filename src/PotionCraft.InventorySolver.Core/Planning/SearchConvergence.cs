using System;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Planning;

// One owner and one instance per click. Only observe the choice that passed
// native verification, never a speculative worker hit or a rejected result.
public sealed class SearchConvergence
{
    private RecipePlan? _best;
    private int _idle;
    private double _lastChange;
    private (int Pieces, double Gold)? _floor;
    public string Reason { get; private set; } = "";

    internal static (int Pieces, double Gold) LowerBound(SearchRequest request)
    {
        if (request.Compound != null || !SearchRequest.IsFreshPot(request)) return default;
        var offers = new System.Collections.Generic.List<(double, float)>();
        foreach (var item in request.Snapshot.Inventory)
        {
            if (!item.IsIngredient || item.Count <= 0) continue;
            if (!item.PriceKnown) return default;
            var definition = request.World.Ingredients.FirstOrDefault(m => m.Id == item.Id);
            if (definition == null) return default;
            offers.Add((item.BasePrice, IngredientPathProfile.For(definition, item.Count).MaxTravel));
        }
        return new ReachabilityFloor(request, offers).From(request.World.BasePosition);
    }

    public bool Observe(SearchBudget budget, SearchRequest request, RecipePlan? plan, double elapsedSeconds)
    {
        Reason = "";
        if (request.ExactSkirts > 0)
        {
            if (plan is not { IsFallback: false, MeetsOrder: true, PredictedTier: > 0 } ||
                !request.AcceptsSkirts(plan.Steps)) return false;
            if (plan.SaltGrains!=request.SkirtFloor(plan.PredictedTier).Grains) return false;
            Reason = plan.SaltGrains==0 ? "已找到无需新增盐的方案" : "已达到路径与瓶身转角所需的盐量下界";
            return true;
        }
        if (!budget.AdaptiveStop || !budget.Segmented || plan == null || plan.IsFallback ||
            !plan.MeetsOrder || plan.PredictedTier <= 0 || plan.MaterialCost?.Complete != true)
        {
            _best = null;
            _idle = 0;
            return false;
        }
        var floor = _floor ??= LowerBound(request);
        var gold = plan.MaterialCost.Added;
        var count = plan.IngredientCount;
        if (floor.Gold > 0 && gold >= floor.Gold - .000001 && count >= floor.Pieces &&
            (plan.Optimization == OptimizationMode.CostFirst || count == floor.Pieces))
        {
            if (gold <= floor.Gold + .000001) Reason = "已达到成本下界";
            else if (budget.GapPercent > 0 && gold <= floor.Gold * (1 + budget.GapPercent * .01))
                Reason = $"距成本下界不超过 {budget.GapPercent}%";
            if (Reason.Length != 0) return true;
        }

        // An improvement of ANY size buys more time. Observe the secondary
        // objective too. Do not let a worse replacement claim convergence.
        if (_best == null || Changed(plan, _best))
        {
            _best = plan;
            _lastChange = elapsedSeconds;
            _idle = 0;
            return false;
        }
        _idle++;
        // A long route can improve after several flat slices. Count elapsed
        // time across this click, not the duration of the most recent worker.
        var distance = SearchBudget.DistanceToGoal(request);
        bool outer = distance >= 48 || count >= 10 && (plan.UsesVortex || plan.SaltGrains > 0);
        bool complex = outer || distance >= 28 || count >= 7 || request.Compound != null;
        var patience = complex || plan.UsesVortex ? 3 : count <= 3 ? 1 : 2;
        if (_idle < patience) return false;
        if (complex)
        {
            var minimum = Math.Min(budget.Seconds * .75, outer ? 120 : 40);
            var quiet = Math.Min(budget.Seconds * .4, outer ? 45 : 20);
            if (elapsedSeconds < minimum || elapsedSeconds - _lastChange < quiet) return false;
        }
        Reason = $"已搜索 {elapsedSeconds:F1} 秒，连续 {_idle} 段方案未改善，可继续搜索";
        return true;
    }

    private static bool Changed(RecipePlan plan, RecipePlan prior) =>
        plan.Optimization != prior.Optimization || plan.PredictedTier != prior.PredictedTier ||
        plan.IngredientCount != prior.IngredientCount ||
        Math.Abs(plan.MaterialCost!.Added - prior.MaterialCost!.Added) > .000001 ||
        plan.IngredientKinds < prior.IngredientKinds || plan.SaltGrains < prior.SaltGrains ||
        plan.MinimumHealth > prior.MinimumHealth + .01f;
}
