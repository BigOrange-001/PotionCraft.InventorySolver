using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Solve R(a) A(u) + R(b) B(v) = target - p, directly on the
    // two original tracks. Rotate the frame back by a. Salt can turn
    // the first, second or both. A single dose suffices in all three
    // cases, even if the centre of the effect has zero rotation.
    internal static bool DoseIntersection(Material a,Material b,Point2 axis,Point2 need,
        float first,float second,Func<float,float,bool> visit)
    {
        var local=need.Rotate(-first);
        var point=new Point2(Point2.Dot(axis,local),Point2.Cross(axis,local));
        var rotation=new Point2(1,0).Rotate(second-first);
        return a.Track.VisitPoint(b.Terminal,point,rotation,visit);
    }

    private void DosePairs()
    {
        var shared=_lane.Shared;
        var pool=shared.Pool!;
        int cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        if (cap<2 || _materials.Length==0) return;
        var choices=new TurnChoices(_request);
        if (!choices.Available) return;
        var floor=_materials[0].Price;
        var upper=Math.Min(_options.GoldLimit,pool.GoalGold(_goal,cap));
        if (upper<=2*floor+.00001 || !double.IsFinite(upper)) return;
        var clock=Stopwatch.StartNew();
        double seconds=Math.Min(.38,_options.BudgetSeconds*.072);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        var lane=_lane.Index/3;
        int round=_lane.Round;
        var rng=new Random(15331*round+97*lane);
        var brew=_request.Snapshot.Brew!;
        var held=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),held,0,brew.Health,brew.Angle);
        var candidates=new List<(Prefix p,double rank)>();
        void Add(Prefix p)
        {
            if (p.Depth+2>cap || p.Cost+floor*2>=upper) return;
            var distance=p.Position.DistanceTo(_target);
            if (distance<1 || distance>21) return;
            var rank=p.Cost+Math.Max(2*floor,1.37*distance)+choices.Due(p.Angle);
            candidates.Add((p,rank+rng.NextDouble()*4));
        }
        Add(root);
        if (shared.Samples is {} bank)
        {
            int x=Approaches.Bin(_target.X),y=Approaches.Bin(_target.Y);
            for (int i=x-32;i<=x+32;i++)
            for (int j=y-32;j<=y+32;j++)
                if (bank.At(i,j) is {} p) Add(p);
        }
        var stock=_request.Snapshot.Inventory;
        var salts=_world.Salts;
        var items=_materials.Where(m=>!m.Path.Definition.IsTeleportation && m.Price+floor<upper).ToArray();
        var spans=items.ToDictionary(m=>m,m=>m.Path.Full.Points.Max(v=>v.Length));
        var offers=new List<(InventoryEntry item,float unit)>();
        foreach (var i in stock)
        {
            var unit=i.Id==salts.SunId ? salts.SunDeltaDegrees : i.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
            if (Math.Abs(unit)>.00001f && i.Count>0) offers.Add((i,unit));
        }
        foreach (var (p,_) in candidates.OrderBy(e=>e.rank))
        {
            if (Stop()) return;
            var need=_target-p.Position;
            var required=TierRules.DeltaAngle(p.Angle,_request.Target.Rotation);
            var due=choices.Due(p.Angle);
            var stockLeft=offers.Select(e=>(e.item,e.unit,n:AvailableDose(e.item,p.Steps))).ToArray();
            foreach (var a in items)
            {
                double fee=p.Cost+a.Price;
                if (fee+floor+due>=upper) break;
                if (!CanAdd(p.Used,a,p.Cost)) continue;
                var used=p.Used.Add(a.Id);
                foreach (var b in items)
                {
                    if (Stop()) return;
                    var price=fee+b.Price;
                    if (price+due>=upper) break;
                    if (spans[a]+spans[b]+.0001f<need.Length || !CanAdd(used,b,fee) ||
                        !_order.TerminalMaterialsSatisfied(used.Add(b.Id))) continue;
                    foreach (var (item,unit,n) in stockLeft)
                    {
                        int count=Math.Min(n,Math.Min((int)Math.Ceiling(180/Math.Abs(unit)),
                            (int)Math.Min(10000,(upper-price)/Math.Max(.000001,item.BasePrice))));
                        if (count<1) continue;
                        int dense=Math.Min(count,8);
                        int stride=Math.Max(1,(count-dense)/15);
                        int start=1;
                        if (unit*required>=0 && Math.Abs(required)>15 && (lane+round)%2==0)
                            start=Math.Clamp((int)Math.Round(due/Math.Max(.00001,item.BasePrice)),1,count);
                        int shift=rng.Next(stride);
                        for (int j=0;j<=dense+17;j++)
                        {
                            int grains=j==0 ? start : j<=dense ? j : dense+1+shift+(j-dense-1)*stride;
                            if (grains>count) break;
                            if (j>0 && grains==start) continue;
                            var rotation=grains*unit;
                            float angle=p.Angle+rotation;
                            if (price+grains*item.BasePrice+choices.Due(angle)>=upper-.000001) continue;
                            for (int i=0;i<3;i++)
                            {
                                int mode=(i+lane+round)%3;
                                bool turnA=mode!=0,turnB=mode!=1;
                                int tested=0;
                                _stats.DoseTests++;
                                DoseIntersection(a,b,_axis,need,turnA ? rotation : 0,turnB ? rotation : 0,(u,v)=>
                                {
                                    if (Stop() || ++tested>5) return true;
                                    if (v<.012f) return false;
                                    var mid=p.Position+a.Path.Full.AtDistance(u).Rotate(turnA?rotation:0);
                                    var end=mid+b.Path.Full.AtDistance(v).Rotate(turnB?rotation:0);
                                    if (end.DistanceTo(_target)>.001f) return false;
                                    var trace=new List<RecipeStep>(p.Steps);
                                    var grind=a.Path.GrindAtArc(u);
                                    if (turnA) trace.Add(new RecipeStep(a.Id,a.Path.Definition.Name,grind,
                                        "先投料",p.Position,expectedAngle:p.Angle,queueOnly:true));
                                    else trace.Add(a.Step(grind));
                                    if (turnB) trace.Add(new RecipeStep(b.Id,b.Path.Definition.Name,1,
                                        "先投料",turnA ? p.Position : mid,expectedAngle:p.Angle,queueOnly:true));
                                    trace.Add(new RecipeStep(item.Id,item.Name,0,"旋转剩余路径",turnA ? p.Position : mid,
                                        RecipeAction.Salt,angle,amount:grains));
                                    if (!turnB)
                                    {
                                        trace.Add(new RecipeStep(a.Id,a.Path.Definition.Name,0,"沿转向后的路径搅到底",
                                            mid,RecipeAction.Stir,angle,u));
                                        trace.Add(new RecipeStep(b.Id,b.Path.Definition.Name,1,"搅至终点",end,
                                            expectedAngle:angle,travelDistance:v,stirToEnd:v>=b.Path.Full.Length-.0001f));
                                    }
                                    else trace.Add(new RecipeStep(b.Id,b.Path.Definition.Name,0,"搅至终点",end,
                                        RecipeAction.Stir,angle,(turnA?u:0)+v,stirToEnd:v>=b.Path.Full.Length-.0001f));
                                    _stats.DoseReplays++;
                                    if (!Finish(trace.ToArray(),end,angle)) return false;
                                    if (_hit!=null && pool.Publish(_request,_hit)) _stats.DoseWins++;
                                    _hit=null;
                                    upper=Math.Min(upper,pool.GoalGold(_goal,cap));
                                    return true;
                                });
                            }
                        }
                    }
                }
            }
        }
    }
}
