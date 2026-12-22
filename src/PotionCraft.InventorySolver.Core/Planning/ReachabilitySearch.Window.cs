using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Temporary destination for an interior search. Even on a geometrical
    // hit the ONLY result it can return is a verified, full-length recipe.
    private Func<RecipeStep[],Point2,float,SearchCandidate?>? _reattach;

    private void ReplanWindow(CancellationToken token)
    {
        if (_options.BudgetSeconds<1 || _materials.Length==0) return;
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        if (cap<2) return;
        var plans=Enumerable.Range(2,cap-1).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).ToArray();
        if (plans.Length==0) return;
        var lane=_lane.Index;
        var round=_lane.Round;
        var rng=new Random(419*lane+5011*round);
        var plan=plans[lane%5==0 ? rng.Next(plans.Length) : 0];
        var anchors=Anchors(plan,plan.IngredientCount-1,token);
        var brew=_request.Snapshot.Brew!;
        var initial=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        anchors.Insert(0,new Prefix(brew.Position,Array.Empty<RecipeStep>(),initial,0,brew.Health,brew.Angle));
        if (anchors.Count<2) return;
        var windows=new List<(Prefix from,Prefix to,double weight)>();
        for (int j=1;j<anchors.Count;j++)
        {
            var to=anchors[j];
            if (to.Position.DistanceTo(_world.BasePosition)<.01f ||
                Math.Abs(TierRules.DeltaAngle(to.Angle,_world.BaseAngle))>.001f) continue;
            for (int i=j-1;i>=0;i--)
            {
                var from=anchors[i];
                int count=to.Depth-from.Depth;
                if (count>6) break;
                if (count<1 || to.Cost-from.Cost<_materials[0].Price+.0001 ||
                    Math.Abs(TierRules.DeltaAngle(from.Angle,to.Angle))>.001f) continue;
                var distance=from.Position.DistanceTo(to.Position);
                var waste=(to.Cost-from.Cost-.95*distance)/(1+.54*count);
                windows.Add((from,to,waste+rng.NextDouble()*10));
            }
        }
        if (windows.Count==0) return;
        var chosen=windows.OrderByDescending(w=>w.weight).First();
        var left=chosen.from;
        var right=chosen.to;
        int last=plan.Steps.Count-1;
        if (last>0 && plan.Steps[last-1].Action==RecipeAction.Salt) last--;
        var suffix=plan.Steps.Skip(right.Steps.Length).Take(last-right.Steps.Length).ToArray();
        var reserved=left.Used;
        foreach (var step in suffix)
            if (step.Action==RecipeAction.Ingredient) reserved=reserved.Add(step.IngredientId);
        var source=new Prefix(left.Position,left.Steps,reserved,left.Cost,left.Health,left.Angle,left.Depth);
        int after=plan.IngredientCount-right.Depth;
        int limit=cap-after;
        if (limit<=left.Depth) return;
        double fixedCost=_prices.Estimate(suffix).Added;
        double ceiling=right.Cost-.0001;
        var items=_materials.Where(m=>m.Price+left.Cost<=ceiling).ToArray();
        if (items.Length==0) return;
        double duration=Math.Min(.32,.062*_options.BudgetSeconds);
        var timer=Stopwatch.StartNew();
        var profile=_fitIndex??=_materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var stats=new SearchDiagnostics();
        bool hit=false;
        bool Done() => hit || _expired() || timer.Elapsed.TotalSeconds>=duration;
        var options=new SearchOptions(duration,maxIngredients:limit,goldLimit:ceiling,
            memoryMiB:Math.Min(96,_options.MemoryMiB),enableHybridAStar:false);
        int phase=(lane+round)%4;
        int index=phase switch {0=>1,1=>4,2=>7,_=>13};
        var frontier=new Frontier(new Inputs{Pool=pool},index,16){Work=new Wave{Variant=round%3==0 ? 0 : round+lane+1}};
        var local=new ReachabilitySearch(_request,options,stats,3,_order,Done,token,frontier,right.Position);
        local._materials=local._openings=items.Select(m=>new Material(m,local._axis)).ToArray();
        // The fixed prefix can already contain an item dearer than the
        // whole replacement budget. Keep its profile for any replay.
        local._fitIndex=profile;
        bool exact=phase==0 || phase==2;
        int trials=0;
        local._reattach=(steps,from,angle)=>
        {
            var gap=local.RayGap(from);
            if (gap>(exact ? .045f : .68f) || steps.Length<=left.Steps.Length || Done()) return null;
            var price=_prices.Estimate(steps).Added;
            int depth=steps.Count(s=>s.Action==RecipeAction.Ingredient);
            if (depth>limit || price>ceiling || !WorthTrying(depth+after,price+fixedCost,pool)) return null;
            var dir=_world.BasePosition-from;
            var d=dir.Length;
            if (d>.0001f)
            {
                var portion=Math.Clamp(Point2.Dot(right.Position-from,dir)/(d*d),0,1);
                if (portion*d>.003f)
                {
                    var end=from+dir*portion;
                    var turn=BrewingSimulator.PourRotation(from,end,_world.BasePosition,angle,
                        _world.BaseAngle,_world.PourDegreesPerUnit);
                    steps=Append(steps,new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                        "倒到标记处",end,RecipeAction.Pour,angle+turn,d*portion));
                }
            }
            _stats.WindowTrials++;
            var actions=Append(steps,suffix);
            if (gap<=.05f)
            {
                var moved=Replay(actions);
                hit=_trace.Count==actions.Length && Finish(_trace.ToArray(),moved.Position,moved.Angle);
            }
            if (!hit && !exact && ++trials<=28)
                hit=RestoreJoin(actions,profile,steps.Length,right.Position,rng,false);
            if (!hit || _hit==null) return null;
            var answer=_hit;
            _hit=null;
            _stats.WindowFinishes++;
            return answer;
        };
        _stats.WindowSearches++;
        try { local.SearchWave(source); }
        catch (EndOfProbe) { Check(); }
        finally
        {
            _stats.WindowStates+=stats.GeometryPrefixes;
            if (local._hit!=null) local.Publish();
        }
    }
}
