using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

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

    // A useful approach to a wall need not depend on the remaining time
    // of the worker that found it. Save only short, settled prefixes from
    // this request. Store before and after the jump independently.
    internal static void RecordTransfer(Prefix?[] slots,Prefix p,bool jumped)
    {
        if (p.Tail!=null || p.Depth<1 || p.Steps.Length>192) return;
        int x=(int)MathF.Floor(p.Position.X*.5f),y=(int)MathF.Floor(p.Position.Y*.5f);
        int slot=unchecked((x*23^y*31^p.Depth*7)&15)+(jumped ? 16 : 0);
        var old=Volatile.Read(ref slots[slot]);
        if (old!=null && old.Position.DistanceTo(p.Position)<.25f && old.Depth<=p.Depth &&
            old.Cost<=p.Cost && old.Health>=p.Health-.0001f &&
            Math.Abs(TierRules.DeltaAngle(old.Angle,p.Angle))<2) return;
        Interlocked.CompareExchange(ref slots[slot],p,old);
    }

    private void ResumeTransfer()
    {
        var shared=_lane.Shared;
        var slots=shared.Transfers;
        if (shared.Field==null || _materials.Length==0 ||
            double.IsFinite(shared.Pool!.GoalGold(_goal,2))) return;
        _field=shared.Field;
        var best=float.PositiveInfinity;
        Prefix? choice=null;
        int seed=_lane.Index/3+_lane.Round;
        float weight=seed%3==1 ? .001f : .006f;
        int half=(seed%2)*16;
        for (int i=0;i<slots.Length;i++)
        {
            int slot=(i+half)%slots.Length;
            var p=Volatile.Read(ref slots[slot]);
            if (p==null || p.Depth>=_options.MaxIngredients ||
                !WorthTrying(p.Depth+1,p.Cost+_materials[0].Price,shared.Pool)) continue;
            float score=_field.DistanceAt(p.Position,seed%3==2 ? .55f : .13f)+
                p.Position.DistanceTo(_target)*.21f+weight*(float)p.Cost+p.Depth*1.3f+
                (i>=16 ? 6 : 0)+((slot*13+seed*7)%17)*.26f;
            if (!(score<best)) continue;
            choice=p;
            best=score;
        }
        if (choice==null) return;
        _stats.RelayStarts++;
        SearchChords(choice,true,1+_lane.Round,Math.Min(.45,.086*_options.BudgetSeconds),relay:true);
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
            RecordTransfer(_lane.Shared.Transfers,source,false);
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
                    if (jump==null || _request.SafeOnly && jump.Health<.25f) return;
                    after=jump;
                    best=score;
                }
                Try(1,at+m.Path.Full.End,default);
                turns.Suggest(source,m,_target,true,Try,true);
            }
        }
        if (after!=null) RecordTransfer(_lane.Shared.Transfers,after,true);
        return after;
    }
}
