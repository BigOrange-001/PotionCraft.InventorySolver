using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A queued batch is a single curve D. The turn need not coincide with
    // the join between materials. With A the opening rotation and R the
    // rotation at the pivot, solve
    //   goal = origin + h(start-origin) + A((hI-R)D(s) + RD(t)).
    // A radial draw here requires a neutral bottle at the pivot. Replaying
    // determines survival and the final salt dose, including missed frames.
    internal static bool BatchHinges(Polyline path,Point2 start,Point2 origin,Point2 goal,
        float opening,float rotation,float h,float lastStart,Func<float,float,bool> accept)
    {
        if (h<0 || h>1 || lastStart>=path.Length) return false;
        var local=(goal-origin-(start-origin)*h).Rotate(-opening);
        return Hinges(path,local,rotation,(s,t)=>t>lastStart+.015f && accept(s,t),h);
    }

    private void TurnBatch(CancellationToken token)
    {
        if (_materials.Length==0 || _goal!=3) return;
        var pool=_lane.Shared.Pool!;
        var cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        var best=Enumerable.Range(1,cap).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).FirstOrDefault();
        if (best==null) return;
        int lane=_lane.Index/2,round=_lane.Round;
        var rng=new Random(lane*1289+round*9769);
        var brew=_request.Snapshot.Brew!;
        var used=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),used,0,brew.Health,brew.Angle);
        if (best.IngredientCount>=3 && lane%3!=0)
        {
            var starts=Anchors(best,best.IngredientCount-1,token);
            if (starts.Count>0) root=starts[starts.Count-1-(lane+round)%starts.Count];
        }
        var salts=_world.Salts;
        var need=TierRules.DeltaAngle(root.Angle,_request.Target.Rotation);
        var neutral=Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle))<.00001f;
        var source=_world.BasePosition;
        var bound=pool.GoalGold(_goal,cap);
        var items=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            m.Price+root.Cost<bound && CanAdd(root.Used,m,root.Cost)).ToArray();
        if (items.Length==0) return;
        var variants=new List<(InventoryEntry Salt,float Unit,int Minimum)>();
        foreach (var i in _request.Snapshot.Inventory)
        {
            float unit=i.Id==salts.SunId ? salts.SunDeltaDegrees : i.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
            if (i.Count<=0 || Math.Abs(unit)<1e-5f) continue;
            if (need*unit<0 && Math.Abs(need)>12 && Math.Abs(need)<179.999f) continue;
            int a=-1,b=Math.Min(i.Count,(int)Math.Round(Math.Abs(need/unit)));
            while (b>a+1)
            {
                int c=(a+b)/2;
                if (_world.Tiers.RawPower(.00065f,TierRules.DeltaAngle(root.Angle+c*unit,_request.Target.Rotation))>=1) b=c;
                else a=c;
            }
            variants.Add((i,unit,b));
        }
        if (variants.Count==0) return;
        bool singles=best.IngredientCount<=2 && Math.Abs(need)>10;
        var sequences=new List<(Material First,Material? Next,double Cost)>();
        foreach (var m in items)
        {
            Check();
            var held=root.Used.Add(m.Id);
            var price=root.Cost+m.Price;
            if (root.Depth+1<=cap && _order.TerminalMaterialsSatisfied(held))
                sequences.Add((m,null,price));
            if (root.Depth+2>cap) continue;
            foreach (var n in items)
            {
                if (price+n.Price>=bound) break;
                if (CanAdd(held,n,price) && _order.TerminalMaterialsSatisfied(held.Add(n.Id)))
                    sequences.Add((m,n,price+n.Price));
            }
        }
        sequences.Sort((x,y)=>x.Cost.CompareTo(y.Cost));
        var clock=Stopwatch.StartNew();
        var seconds=Math.Min(.21,_options.BudgetSeconds*.043);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        for (int pass=0;!Stop() && sequences.Count>0;pass++)
        {
            int begin=pass==0 && lane%3==0 ? 0 : rng.Next(sequences.Count);
            bool explored=false;
            for (int k=0;k<sequences.Count;k++)
            {
                if (Stop()) return;
                var (first,next,price)=sequences[(begin+k)%sequences.Count];
                bool single=next==null;
                int depth=root.Depth+(single ? 1 : 2);
                if (price>=pool.GoalGold(_goal,cap)-1e-6) continue;
                var g=single || (pass+lane+round)%3==0 ? 1 : (float)rng.NextDouble();
                var path=first.Path.AtGrind(g);
                var join=single ? 0 : path.Length;
                if (next!=null) path=path.Append(next.Path.Full);
                if (path.Length<root.Position.DistanceTo(_target) && !neutral) continue;
                foreach (var (salt,unit,minimum) in variants)
                {
                    if (price+minimum*salt.BasePrice>=pool.GoalGold(_goal,cap)-1e-6) continue;
                    explored=true;
                    int count=singles && single ? 12 : 2;
                    for (int j=0;j<count;j++)
                    {
                        if (Stop()) return;
                        int n=minimum==0 ? rng.Next(1,34) : minimum+(j==0 ? 0 : rng.Next(0,3));
                        if (n>salt.Count || price+n*salt.BasePrice>=pool.GoalGold(_goal,cap)-1e-6) continue;
                        int travel=j==0 || rng.Next(2)==0 ? n : rng.Next(1,n+1);
                        int early=rng.Next(travel);
                        float h=1;
                        if (neutral && !singles && (lane+pass+j)%3==1)
                        {
                            early=0;
                            h=(float)rng.NextDouble();
                        }
                        if (path.Length<(_target-source-(root.Position-source)*h).Length) continue;
                        float a=early*unit, b=(travel-early)*unit;
                        int trials=0;
                        _stats.BatchTrials++;
                        BatchHinges(path,root.Position,source,_target,a,b,h,join,(s,t)=>
                        {
                            if (Stop() || ++trials>5) return true;
                            if (!WorthTrying(depth,price+travel*salt.BasePrice,pool)) return true;
                            var at=root.Position+path.AtDistance(s).Rotate(a);
                            var pivot=source+(at-source)*h;
                            var end=pivot+(path.AtDistance(t)-path.AtDistance(s)).Rotate(a+b);
                            var steps=new List<RecipeStep>(root.Steps);
                            void Throw(Material m,float grind) => steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,
                                grind,"投料后先不搅拌",root.Position,expectedAngle:root.Angle,queueOnly:true));
                            void Pay(int amount,Point2 p,float angle) => steps.Add(new RecipeStep(salt.Id,salt.Name,
                                0,"旋转剩余路径",p,RecipeAction.Salt,angle,amount:amount));
                            Throw(first,g);
                            if (next!=null) Throw(next,1);
                            if (early>0) Pay(early,root.Position,root.Angle+a);
                            var segment=s<join || next==null ? first : next;
                            steps.Add(new RecipeStep(segment.Id,segment.Path.Definition.Name,0,"搅至转折点",at,
                                RecipeAction.Stir,root.Angle+a,s,false));
                            if (h<1)
                            {
                                var distance=at.DistanceTo(pivot);
                                if (distance<.01f) return false;
                                steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                                    "倒至标记处",pivot,RecipeAction.Pour,root.Angle,distance));
                            }
                            float angle=root.Angle+a+b;
                            Pay(travel-early,pivot,angle);
                            var last=next ?? first;
                            steps.Add(new RecipeStep(last.Id,last.Path.Definition.Name,0,"搅至目标",end,
                                RecipeAction.Stir,angle,t-s,t>=path.Length-.0001f));
                            if (!Finish(steps.ToArray(),end,angle)) return false;
                            if (_hit!=null && pool.Publish(_request,_hit)) _stats.BatchWins++;
                            _hit=null;
                            return true;
                        });
                    }
                }
            }
            if (!explored) break;
        }
    }
}
