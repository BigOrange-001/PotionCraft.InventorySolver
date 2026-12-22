using System;
using PotionCraftInventorySolver.Core.Simulation;
using System.Collections.Generic;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Planning;

public static class PlanShrinkPass
{
    public static SearchCandidate? Optimize(SearchRequest request,SearchCandidate seed,Func<bool> timeUp)
    {
        var best=seed;var grinds=new float[seed.Plan.Steps.Count];
        for(var i=0;i<grinds.Length;i++)grinds[i]=seed.Plan.Steps[i].GrindFraction;
        // Coordinate descent modifies the whole chain, not just its final ingredient.
        for(var round=0;round<2&&!timeUp();round++)for(var i=0;i<grinds.Length&&!timeUp();i++)
        {
            var step=best.Plan.Steps[i];if(step.Action!=RecipeAction.Ingredient)continue;
            var original=grinds[i];
            foreach(var delta in new[]{-.02f,.02f,-.005f,.005f})
            {
                if(timeUp())break;grinds[i]=Math.Max(0,Math.Min(1,original+delta));
                var trace=new List<RecipeStep>();var replay=RecipeReplay.Run(request,best.Plan,grinds,trace:trace);
                if(replay.Success&&replay.Tier==best.Plan.PredictedTier)
                {
                    var candidate=Make(best,request,trace,replay);if(CandidateVerification.Compare(candidate,best)<=0){best=candidate;original=grinds[i];}
                }
                grinds[i]=original;
            }
        }
        // Remove the dearest addition first, replaying all subsequent operations.
        var ordered=new List<(int Index,double Price)>();
        for(var i=0;i<best.Plan.Steps.Count;i++)if(best.Plan.Steps[i].Action==RecipeAction.Ingredient)
        {var price=0.0;foreach(var item in request.Snapshot.Inventory)if(item.Id==best.Plan.Steps[i].IngredientId)price=item.BasePrice;ordered.Add((i,price));}
        ordered.Sort((a,b)=>b.Price.CompareTo(a.Price));
        foreach(var item in ordered)
        {
            if(timeUp())break;var steps=new List<RecipeStep>();
            for(var i=0;i<best.Plan.Steps.Count;i++)if(i!=item.Index)steps.Add(best.Plan.Steps[i]);
            var provisional=Clone(best.Plan,steps,null);var trace=new List<RecipeStep>();
            var replay=RecipeReplay.Run(request,provisional,trace:trace);
            if(replay.Success&&replay.Tier==best.Plan.PredictedTier)
            {var candidate=Make(best,request,trace,replay);if(CandidateVerification.Compare(candidate,best)<0){best=candidate;break;}}
        }
        return ReferenceEquals(best,seed)?null:best;
    }
    private static RecipePlan Clone(RecipePlan p,IEnumerable<RecipeStep> steps,MaterialCost? cost)=>new RecipePlan(p.SnapshotSequence,p.TargetId,steps,p.Consumption,p.PredictedTier,p.MinimumHealth,p.MeetsOrder,p.SaltGrains,p.UsesVortex,p.GoalTier,p.MandatoryTier,null,cost,p.Optimization);
    private static SearchCandidate Make(SearchCandidate source,SearchRequest request,List<RecipeStep> steps,RecipeReplayResult replay)
    {
        var p = source.Plan;
        var prices = new MaterialCostLedger(request.Snapshot);
        var plan = new RecipePlan(p.SnapshotSequence, p.TargetId, steps, PlanSummary.Consumption(steps), replay.Tier, replay.MinimumHealth,
            p.MeetsOrder, steps.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
            steps.Any(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexPulse or RecipeAction.VortexArc), p.GoalTier, p.MandatoryTier,
            materialCost: prices.Estimate(steps), optimization: p.Optimization);
        var power = request.World.Tiers.RawPower(replay.Position.DistanceTo(request.Target.Position),
            Math.Abs(TierRules.DeltaAngle(replay.Angle, request.Target.Rotation)));
        return GrindRobustness.Exact(new SearchCandidate(plan, replay.Position, replay.Angle, power), request);
    }
}
