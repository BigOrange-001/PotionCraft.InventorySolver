using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A stir may cross many ingredient boundaries. Trim the ingredients
    // that the bottle has not reached yet, then restore the full grind of
    // the current ingredient. The unconsumed part remains a free choice.
    // Only use plans found in this request. A prefix is never a solution.
    private Prefix? ResumeQueue(Prefix root, int phase)
    {
        if (_hasSwamp || !_request.AllowVortex || !_request.AllowRotationSalts) return null;
        var pool=_lane.Shared.Pool!;
        var best=Enumerable.Range(1,Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount))
            .Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==_goal && p.UsesVortex && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).FirstOrDefault();
        if (best==null) return null;
        var steps=best.Steps;
        int dose=0;
        while (dose<steps.Count && steps[dose].Action==RecipeAction.Ingredient &&
            steps[dose].QueueOnly && !steps[dose].IsTeleportation) dose++;
        if (dose<2 || dose+1>=steps.Count || steps[dose].Action!=RecipeAction.Salt) return null;
        var salt=steps[dose];
        if (salt.IngredientId!=_world.Salts.SunId && salt.IngredientId!=_world.Salts.MoonId) return null;
        var marks=new List<(int end,float cursor)>();
        float arc=0;
        for (int i=dose+1;i<steps.Count;i++)
        {
            var action=steps[i];
            if (action.Action==RecipeAction.Stir)
            {
                if (action.StirToEnd) break;
                arc+=action.TravelDistance;
            }
            else if (action.Action is RecipeAction.Vortex or RecipeAction.VortexArc)
            {
                if (arc>.01f && (marks.Count==0 || arc>marks[^1].cursor+.2f))
                    marks.Add((i,arc));
            }
            else if (action.Action!=RecipeAction.Pour) break;
        }
        if (marks.Count==0) return null;
        var distinct=new List<(int end,float cursor)>();
        foreach (var hit in marks)
            if (distinct.Count==0 || steps[distinct[^1].end].IngredientId!=steps[hit.end].IngredientId)
                distinct.Add(hit);
        int depth=Math.Min(distinct.Count,1+phase%3);
        var (stop,cursor)=phase%5==0 ? marks[phase%marks.Count] : distinct[^depth];
        if (phase%4!=2 && steps[stop-1].Action==RecipeAction.Stir) --stop;
        // Some refinement workers revisit the most expensive detour.
        // Its outgoing arc and all later paths become choices again.
        if (phase%4==1)
        {
            float most=.25f,run=0;
            for (int i=dose+1;i<marks[^1].end;i++)
            {
                var step=steps[i];
                if (step.Action==RecipeAction.Stir) run+=step.TravelDistance;
                if (step.Action!=RecipeAction.Pour || run<.01f || step.TravelDistance<=most) continue;
                most=step.TravelDistance;
                stop=i-1;
                if (steps[stop].Action==RecipeAction.VortexArc) --stop;
                cursor=run;
            }
        }
        var kept=root.Used;
        double cost=_prices.Price(salt.IngredientId)*salt.Amount;
        var head=new List<RecipeStep>();
        for (int i=0;i<dose;i++)
        {
            var item=steps[i];
            var m=Array.Find(_materials,x=>x.Id==item.IngredientId);
            if (m==null) return null;
            kept=kept.Add(m.Id);
            cost+=m.Price;
            var length=m.Path.PrefixAt(item.GrindFraction).Length;
            if (cursor>length+.002f)
            {
                head.Add(item);
                cursor-=length;
                continue;
            }
            if (m.Path.HasCacheDifference || cursor>=m.Path.Full.Length-.006f || cursor<.006f) return null;
            head.Add(new RecipeStep(m.Id,item.Name,1,item.Instruction,item.ExpectedPosition,
                expectedAngle:item.ExpectedAngle,queueOnly:true));
            for (int k=dose;k<=stop;k++) head.Add(steps[k]);
            float health=0,remaining=0;
            var plan=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,head,"",_goal);
            _trace.Clear();
            RecipeReplay.Run(_request,plan,simulator:_sim,checkpoint:Check,trace:_trace,followArcMarkers:false,
                observe:(_,_,_,hp,rest)=>{ health=hp; remaining=rest; });
            if (_trace.Count!=head.Count || health<=0 || Math.Abs(m.Path.Full.Length-cursor-remaining)>.003f ||
                _trace[^1].ExpectedPosition is not { } p) return null;
            var angle=_trace[^1].ExpectedAngle;
            var rotation=(_request.RotatePathOnPour ? angle : salt.ExpectedAngle)-root.Angle;
            return new Prefix(p,_trace.ToArray(),kept,cost,health,angle,i+1,
                new Remainder(m,i,m.Path.Full.Length-remaining,rotation));
        }
        return null;
    }
}
