using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A tiny change in the length of the first queued material shifts
    // every later pivot relative to the second curve. End at the real
    // boundary instead. A new material starts unrotated, even though
    // the bottle retains its orientation. Charge the new turn in full.
    internal static RecipeStep[]? SeparateStrokes(SearchRequest request,RecipeStep[] source,
        int start,float angle,IReadOnlyList<IngredientPathProfile> chain)
    {
        if (chain.Count<2 || start<0 || start+chain.Count>=source.Length) return null;
        var salts=request.World.Salts;
        var initial=angle;
        var spin=0f;
        var used=0f;
        int item=0;
        var steps=new List<RecipeStep>(source.Take(start));
        void Add()
        {
            var herb=chain[item].Definition;
            steps.Add(new RecipeStep(herb.Id,herb.Name,1,"投料后先不搅拌",null,
                expectedAngle:angle,queueOnly:true));
            spin=0;
            used=0;
        }
        bool Rotate(float desired)
        {
            if (Math.Abs(TierRules.DeltaAngle(spin,desired))<.001f) return true;
            double best=double.PositiveInfinity;
            RecipeStep? turn=null;
            foreach (var entry in request.Snapshot.Inventory)
            {
                float unit=entry.Id==salts.SunId ? salts.SunDeltaDegrees :
                    entry.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
                if (Math.Abs(unit)<.00001f) continue;
                float delta=TierRules.DeltaAngle(spin,desired);
                if (unit*delta<0) delta+=Math.Sign(unit)*360;
                int n=(int)Math.Round(delta/unit);
                if (n<=0 || n>entry.Count || entry.BasePrice*n>=best ||
                    Math.Abs(TierRules.DeltaAngle(spin+n*unit,desired))>.004f) continue;
                best=entry.BasePrice*n;
                turn=new RecipeStep(entry.Id,entry.Name,0,"旋转剩余路径",null,RecipeAction.Salt,
                    angle+n*unit,amount:n);
            }
            if (turn==null) return false;
            spin+=turn.ExpectedAngle-angle;
            angle=turn.ExpectedAngle;
            steps.Add(turn);
            return true;
        }
        Add();
        for (int i=start+chain.Count;i<source.Length;i++)
        {
            var action=source[i];
            if (action.Action==RecipeAction.Salt)
            {
                if (action.IngredientId==salts.SunId || action.IngredientId==salts.MoonId) continue;
                if (action.IngredientId!=request.World.ExtraSalts?.LifeId) return null;
                steps.Add(action);
                continue;
            }
            if (action.Action is RecipeAction.Vortex or RecipeAction.VortexArc)
            {
                steps.Add(action);
                continue;
            }
            if (action.Action!=RecipeAction.Stir || action.StirToEnd) return null;
            var left=action.TravelDistance;
            while (left>.00001f)
            {
                if (chain[item].Full.Length-used<=.00001f)
                {
                    if (++item>=chain.Count)
                    {
                        if (left>.001f) return null;
                        break;
                    }
                    Add();
                }
                if (!Rotate(action.ExpectedAngle-initial)) return null;
                var profile=chain[item];
                var remain=profile.Full.Length-used;
                if (remain<=0 || !float.IsFinite(remain)) return null;
                bool end=left>=remain-.00001f;
                var distance=end ? remain : left;
                var herb=profile.Definition;
                steps.Add(new RecipeStep(herb.Id,herb.Name,0,end ? "搅完当前材料" : "搅至转折点",null,
                    RecipeAction.Stir,angle,distance,end));
                used+=distance;
                left-=distance;
            }
        }
        return item>0 ? steps.ToArray() : null;
    }

    private bool TryIndependent(Prefix root,List<Material> chain,RecipeStep[] source)
    {
        var rebuilt=SeparateStrokes(_request,source,root.Steps.Length,root.Angle,
            chain.Select(m=>m.Path).ToArray());
        if (rebuilt==null) return false;
        var cost=_prices.Estimate(rebuilt);
        int count=rebuilt.Count(s=>s.Action==RecipeAction.Ingredient);
        if (!cost.Complete || !WorthTrying(count,cost.Added,_lane.Shared.Pool!)) return false;
        _stats.SeparateTrials++;
        var result=Replay(rebuilt);
        if (_trace.Count!=rebuilt.Length || RayGap(result.Position)>.0556f) return false;
        if (!Finish(_trace.ToArray(),result.Position,result.Angle)) return false;
        if (_hit!=null && _lane.Shared.Pool!.Publish(_request,_hit)) _stats.SeparateWins++;
        _hit=null;
        return true;
    }
}
