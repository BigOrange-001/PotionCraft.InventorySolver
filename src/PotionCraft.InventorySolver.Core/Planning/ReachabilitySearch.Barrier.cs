using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A queued chain cannot simply be interrupted by a crystal. Shorten
    // the last paid herb at the pivot and omit everything still queued.
    // A full replay must reach the pivot with an empty pot path.
    internal static RecipeStep[]? TrimQueue(RecipeStep[] steps,int start,
        IReadOnlyList<IngredientPathProfile> chain,float cursor,out int count)
    {
        count=0;
        if (start<0 || start+chain.Count>=steps.Length || !float.IsFinite(cursor) ||
            cursor<=0 || steps[^1].Action!=RecipeAction.Stir) return null;
        foreach (var herb in chain)
        {
            if (steps[start+count].IngredientId!=herb.Definition.Id ||
                !steps[start+count].QueueOnly || herb.Definition.IsTeleportation) return null;
            count++;
            if (cursor>herb.Full.Length+.00001f)
            {
                cursor-=herb.Full.Length;
                continue;
            }
            if (cursor<herb.Full.Length*herb.Definition.UngroundFraction) return null;
            int last=start+count-1;
            var cut=new RecipeStep[steps.Length-chain.Count+count];
            Array.Copy(steps,cut,last);
            var add=steps[last];
            cut[last]=new RecipeStep(add.IngredientId,add.Name,herb.GrindAtArc(cursor),
                "投料后先不搅拌",null,expectedAngle:add.ExpectedAngle,queueOnly:true);
            Array.Copy(steps,start+chain.Count,cut,last+1,steps.Length-start-chain.Count);
            var move=cut[^1];
            cut[^1]=new RecipeStep(move.IngredientId,move.Name,0,"搅完剩余路径",null,
                RecipeAction.Stir,move.ExpectedAngle,move.TravelDistance,stirToEnd:true);
            return cut;
        }
        return null;
    }

    private Prefix? CrossBarrier(Prefix root,List<Material> chain,IEnumerable<Joint> ledges,int index)
    {
        var turns=new TurnChoices(_request);
        var profiles=chain.Select(m=>m.Path).ToArray();
        var crystals=_materials.Where(m=>m.Path.Definition.IsTeleportation).ToArray();
        var best=float.PositiveInfinity;
        Prefix? after=null;
        var pool=_lane.Shared.Pool!;
        foreach (var ledge in ledges.OrderBy(j=>j.P.DistanceTo(_target)+.03f*j.Cursor).Take(20))
        {
            Check();
            var steps=TrimQueue(ledge.Steps,root.Steps.Length,profiles,ledge.Cursor,out int count);
            if (steps==null || root.Depth+count+2>_options.MaxIngredients) continue;
            var cost=_prices.Estimate(steps);
            if (!cost.Complete || !WorthTrying(root.Depth+count+2,cost.Added,pool)) continue;
            var used=root.Used;
            for (int i=0;i<count;i++) used=used.Add(chain[i].Id);
            var route=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,steps,"",_goal);
            _trace.Clear();
            float hp=-1;
            _stats.GeometryReplays++;
            RecipeReplay.Run(_request,route,simulator:_sim,trace:_trace,checkpoint:Check,followArcMarkers:false,
                observe:(i,p,a,h,left)=>{ if (i==steps.Length-1 && left<.0001f) hp=h; });
            if (hp<.05f || _trace.Count!=steps.Length) continue;
            var stop=_trace[^1];
            if (stop.ExpectedPosition is not { } at || at.DistanceTo(ledge.P)>.025f) continue;
            var source=new Prefix(at,_trace.ToArray(),used,cost.Added,hp,stop.ExpectedAngle,root.Depth+count);
            var risk=index%2==0 ? .55f : .13f;
            foreach (var m in crystals)
            {
                if (!CanAdd(used,m,source.Cost)) continue;
                void Try(float grind,Point2 end,Turn spin)
                {
                    if (end.DistanceTo(_target)>at.DistanceTo(_target)-1.5f) return;
                    var estimate=source.Cost+m.Price+spin.Price;
                    float score=_field!.DistanceAt(end,risk)+end.DistanceTo(_target)*.35f+count*2+
                        (float)estimate*.0005f;
                    if (!(score<best) || !WorthTrying(source.Depth+2,estimate,pool)) return;
                    var jump=spin.Salt==null ? Advance(source,m,grind) :
                        TurnAndAdvance(new Edge(source,m,grind,end,null,0,0,false,spin));
                    if (jump==null || jump.Health<.25f) return;
                    after=jump;
                    best=score;
                }
                Try(1,at+m.Path.Full.End,default);
                turns.Suggest(source,m,_target,true,Try,true);
            }
        }
        return after;
    }
}
