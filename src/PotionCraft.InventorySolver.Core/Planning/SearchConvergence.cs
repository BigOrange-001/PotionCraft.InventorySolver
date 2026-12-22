using System;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Planning;

// One owner and one instance per click. Only observe the choice that passed
// native verification, never a speculative worker hit or a rejected result.
public sealed class SearchConvergence
{
    private RecipePlan? _best;
    private int _idle;
    private (int Pieces, double Gold)? _floor;
    public string Reason { get; private set; } = "";

    // Relax all walls, stock limits and angles. Before the first possible
    // portal the radial displacement cannot exceed paid path length: water
    // contracts it and rotation preserves the length of the remaining path.
    // Grant FREE completion from any portal contact, even an unhelpful one.
    // This bound may be very loose. It is never used to exclude a route.
    internal static (int Pieces, double Gold) LowerBound(SearchRequest request)
    {
        if (request.Compound != null || !RecipeRouteLibrary.IsFreshPot(request)) return default;
        var world = request.World;
        var origin = world.BasePosition;
        double distance = request.Target.Position.DistanceTo(origin) - request.ContactRadius;
        if (request.AllowVortex)
            foreach (var gate in world.Map.Vortexes)
                distance = Math.Min(distance, gate.ColliderCenter.DistanceTo(origin)
                    - gate.ColliderRadius - world.Physics.Radius);
        distance -= world.Physics.Offset.Length + .02;
        if (!(distance > 0)) return default;
        double cheapest = double.PositiveInfinity, rate = double.PositiveInfinity, reach = 0;
        foreach (var item in request.Snapshot.Inventory)
        {
            if (!item.IsIngredient || item.Count <= 0) continue;
            if (!item.PriceKnown || !(item.BasePrice > 0)) return default;
            var definition = world.Ingredients.FirstOrDefault(m => m.Id == item.Id);
            if (definition == null) return default;
            double length = IngredientPathProfile.For(definition, item.Count).MaxTravel * 1.001 + .02;
            reach = Math.Max(reach, length);
            cheapest = Math.Min(cheapest, item.BasePrice);
            rate = Math.Min(rate, item.BasePrice / length);
        }
        if (!(reach > 0) || distance > reach * SharedParetoPool.MaxCount) return default;
        int count = (int)Math.Ceiling(distance / reach);
        return (count, Math.Max(count * cheapest, rate * distance));
    }

    public bool Observe(SearchBudget budget, SearchRequest request, RecipePlan? plan)
    {
        Reason = "";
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
            _idle = 0;
            return false;
        }
        _idle++;
        bool complex = request.Compound != null || count >= 7 || plan.UsesVortex ||
            request.Target.Position.DistanceTo(request.World.BasePosition) >= 28;
        int patience = complex ? 3 : count <= 3 ? 1 : 2;
        if (_idle < patience) return false;
        Reason = $"连续 {_idle} 段方案未改善，可继续搜索";
        return true;
    }

    private static bool Changed(RecipePlan plan, RecipePlan prior) =>
        plan.Optimization != prior.Optimization || plan.PredictedTier != prior.PredictedTier ||
        plan.IngredientCount != prior.IngredientCount ||
        Math.Abs(plan.MaterialCost!.Added - prior.MaterialCost!.Added) > .000001 ||
        plan.SaltGrains < prior.SaltGrains || plan.Steps.Count < prior.Steps.Count ||
        plan.MinimumHealth > prior.MinimumHealth + .01f ||
        (plan.GrindCertificate?.OperationalWidth ?? 0) > (prior.GrindCertificate?.OperationalWidth ?? 0) + .001f;
}
