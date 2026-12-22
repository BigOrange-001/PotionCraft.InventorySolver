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
    // A portal erases the entry position but preserves the remaining path.
    // On the far side, the reachable part of another vortex is the
    // intersection of its disk with L - D(s) + D(t). Intersect this before
    // simulating an expensive flight. The following spiral and last stir
    // are then solved together. No speculative prefix enters the frontier.
    private void LinkSpirals(CancellationToken token)
    {
        var portals=_world.Map.Vortexes;
        if (portals.Count==0 || _hasSwamp || _materials.Length==0) return;
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        var best=Enumerable.Range(1,cap).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).FirstOrDefault();
        if (best==null) return;
        var timer=Stopwatch.StartNew();
        var seconds=Math.Min(.27,_options.BudgetSeconds*.054);
        bool Stop() { Check(); return timer.Elapsed.TotalSeconds>=seconds; }
        int lane=_lane.Index/3,round=_lane.Round;
        var rng=new Random(8779*round+11*lane);
        var brew=_request.Snapshot.Brew!;
        var used=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),used,0,brew.Health,brew.Angle);
        if (best.IngredientCount>3 && lane%3!=0)
        {
            var anchors=Anchors(best,best.IngredientCount-1,token);
            if (anchors.Count>0) root=anchors[anchors.Count-1-(round+lane)%anchors.Count];
        }
        var offset=_world.Physics.Offset.Rotate(root.Angle);
        float Margin(VortexDefinition v)=>v.ColliderRadius+_world.Physics.Radius-.035f;
        var nextGates=portals.OrderBy(v=>RayGap(v.EntryCenter)).ToArray();
        var firstGates=portals.OrderBy(v=>v.EntryCenter.DistanceTo(root.Position)).ToArray();
        var shortOnly=lane%3==0;
        var bound=pool.GoalGold(_goal,cap);
        var items=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            m.Price+root.Cost<bound && CanAdd(root.Used,m,root.Cost)).ToArray();
        if (items.Length==0) return;
        var start=(round*7+lane/3)%items.Length;
        for (int i=0;i<items.Length;i++)
        {
            var m=items[(i+start)%items.Length];
            if (Stop()) return;
            if (!WorthTrying(root.Depth+1,m.Price+root.Cost,pool)) continue;
            var path=m.Path.Full;
            float spacing=Math.Max(.055f,path.Length/(54+round%5*21));
            var skip=(float)rng.NextDouble();
            for (float s=Math.Max(.012f,spacing*skip);s<path.Length-.12f;s+=spacing)
            {
                if (Stop()) return;
                var head=path.AtDistance(s);
                foreach (var first in firstGates)
                {
                    var center=first.ColliderCenter-offset-root.Position-head;
                    var radius=Margin(first);
                    var left=path.Length-s;
                    var landing=first.ExitCenter;
                    if (center.Length>radius+(shortOnly ? 10 : 16)) continue;
                    if (nextGates.Length==0 || RayGap(nextGates[0].EntryCenter)>left+4) continue;
                    var parent=root;
                    if (center.Length>radius || !_order.TerminalMaterialsSatisfied(root.Used.Add(m.Id)))
                    {
                        if (root.Depth+2>cap) continue;
                        parent=null;
                        foreach (var prior in _materials)
                        {
                            if (root.Cost+m.Price+prior.Price>=bound) break;
                            if (!prior.Path.Full.Bounds.Expand(radius).Contains(center) ||
                                !CanAdd(root.Used,prior,root.Cost)) continue;
                            var held=root.Used.Add(prior.Id);
                            if (!CanAdd(held,m,root.Cost+prior.Price) || !_order.TerminalMaterialsSatisfied(held.Add(m.Id))) continue;
                            var contour=prior.Path.Full;
                            if (InsideDisk(contour,center,radius,contour.Length*prior.Path.Definition.UngroundFraction,
                                contour.Length,a=>
                                {
                                    parent=Advance(root,prior,prior.Path.GrindAtArc(a));
                                    return parent!=null;
                                })) break;
                        }
                        if (parent==null) continue;
                    }
                    var cost=parent.Cost+m.Price;
                    int depth=parent.Depth+1;
                    if (!WorthTrying(depth,cost,pool)) continue;
                    var origin=landing-head;
                    var cut=new RecipeStep(m.Id,m.Path.Definition.Name,1,"搅至漩涡入口",
                        parent.Position+head,expectedAngle:parent.Angle,travelDistance:s,stirToEnd:false);
                    var entry=Append(parent.Steps,cut,PortalStep(first,parent.Angle));
                    foreach (var second in nextGates)
                    {
                        var reach=Margin(second);
                        var needed=RayGap(second.EntryCenter)-reach;
                        if (needed>left+.05f || second==first) continue;
                        var aim=second.ColliderCenter-origin-offset;
                        if (!path.Bounds.Expand(reach).Contains(aim)) continue;
                        if (Stop()) return;
                        InsideDisk(path,aim,reach,s+.02f,path.Length-Math.Max(.02f,needed-.05f),t=>
                        {
                            if (Stop()) return true;
                            var at=origin+path.AtDistance(t);
                            if (at.DistanceTo(second.EntryCenter)<.2f) return false;
                            var stir=new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅至下一处漩涡",at,
                                RecipeAction.Stir,parent.Angle,t-s,false);
                            var pivot=new Prefix(at,Append(entry,stir),parent.Used.Add(m.Id),cost,1,
                                parent.Angle,depth,new Remainder(m,parent.Steps.Length,t));
                            _stats.LinkPairs++;
                            if (SweepFinish(pivot,second))
                            {
                                _stats.LinkFinishes++;
                                return true;
                            }
                            return false;
                        });
                        if (!WorthTrying(depth,cost,pool)) break;
                    }
                }
            }
        }
    }
}
