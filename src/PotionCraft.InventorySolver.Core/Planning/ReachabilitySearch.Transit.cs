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
    // A jump moves the bottle, but consumes none of the queued curve.
    // Solve A(s) - B(t) = shift - R(-angle)(goal-exit), where shift is
    // the displacement to the beginning of B before any salt was applied.
    internal static bool TransitCuts(Material a,Material b,Point2 axis,Point2 shift,
        Point2 delta,float degrees,Func<float,float,bool> visit)
    {
        var offset=shift-delta.Rotate(-degrees);
        var need=new Point2(Point2.Dot(axis,offset),Point2.Cross(axis,offset));
        return a.Terminal.VisitPoint(b.Terminal,need,new(-1,0),visit);
    }

    // For an opening turn at u the position at the cut s is
    // R A(s) + (I - R) A(u). Invert the similarity transform to
    // obtain a disk on the original curve. The continuous range of
    // eligible preparations depends on the cut, not on the exit.
    internal static bool TransitPivots(Polyline path,float cut,float degrees,Point2 center,
        float radius,Func<float,bool> visit)
    {
        if (radius<=0 || cut<=.01f) return false;
        var v=center-path.AtDistance(cut).Rotate(degrees);
        if (v.Length<=radius && visit(0)) return true;
        var scale=new Point2(1,0)-new Point2(1,0).Rotate(degrees);
        float d=Point2.Dot(scale,scale);
        if (d<1e-9f || cut<.04f) return false;
        var local=new Point2(Point2.Dot(scale,v),Point2.Cross(scale,v))/d;
        return InsideDisk(path,local,radius/MathF.Sqrt(d),.015f,cut-.015f,visit);
    }

    private void TransitQueue(CancellationToken token)
    {
        var pool=_lane.Shared.Pool!;
        var turns=new TurnChoices(_request);
        int cap=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        if (_materials.Length==0 || cap<2 || !turns.Available) return;
        var best=Enumerable.Range(1,cap).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).FirstOrDefault();
        if (best==null || best.MaterialCost!.Added<2*_materials[0].Price) return;
        var clock=Stopwatch.StartNew();
        double seconds=Math.Min(.34,_options.BudgetSeconds*.066);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        int lane=_lane.Index/3;
        int pass=_lane.TransitPass++;
        var rng=new Random(30011*lane+pass*751+13);
        var brew=_request.Snapshot.Brew!;
        var initial=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var start=new Prefix(brew.Position,Array.Empty<RecipeStep>(),initial,0,brew.Health,brew.Angle);
        if (best.IngredientCount>=4 && (lane+pass)%3!=0)
        {
            var anchors=Anchors(best,best.IngredientCount-2,token);
            if (anchors.Count>0) start=anchors[anchors.Count-1-(lane+pass)%Math.Min(4,anchors.Count)];
        }
        var due=turns.Due(start.Angle);
        var limit=Math.Min(_options.GoldLimit,pool.GoalGold(_goal,cap));
        var destination=_target-start.Position;
        float range=destination.Length;
        var gates=_world.Map.Vortexes.Select(v=>(v,entry:v.ColliderCenter-start.Position,delta:_target-v.ExitCenter))
            .Where(g=>g.entry.Length<16 && g.delta.Length<26 && g.entry.Length+g.delta.Length<range+10)
            .OrderBy(g=>g.entry.Length+g.delta.Length).Take(4).ToArray();
        if (gates.Length==0) return;
        var items=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            CanAdd(start.Used,m,start.Cost) && start.Cost+m.Price+due<=limit+.00001)
            .Take(28).ToArray();
        if (items.Length==0) return;
        var spans=items.ToDictionary(m=>m,m=>m.Path.Full.Points.Max(p=>p.Length));
        var salts=_world.Salts;
        var inventory=_request.Snapshot.Inventory.Where(i=>i.Id==salts.SunId || i.Id==salts.MoonId)
            .Select(i=>(item:i,step:i.Id==salts.SunId ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees,
                left:AvailableDose(i,start.Steps))).Where(i=>i.left>0 && Math.Abs(i.step)>1e-5f).ToArray();
        var required=TierRules.DeltaAngle(start.Angle,_request.Target.Rotation);
        var index=_fitIndex??=_materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        foreach (var (v,entry,delta) in gates)
        {
            float radius=v.ColliderRadius+_world.Physics.Radius-.018f;
            var sets=new List<(double rank,Material a,Material? middle,Material b)>();
            foreach (var a in items)
            {
                if (Stop()) return;
                if (spans[a]+radius+_world.Physics.Offset.Length<entry.Length || !CanAdd(start.Used,a,start.Cost)) continue;
                var after=start.Used.Add(a.Id);
                double cost=start.Cost+a.Price;
                void Series(Material? middle,IngredientUsage held,double paid)
                {
                    int count=start.Depth+(middle==null ? 2 : 3);
                    if (count>cap) return;
                    var span=spans[a]*2+(middle==null ? 0 : spans[middle]);
                    foreach (var b in items)
                    {
                        if (paid+b.Price+due>=limit-1e-6) break;
                        if (span+spans[b]<delta.Length || !CanAdd(held,b,paid) ||
                            !_order.TerminalMaterialsSatisfied(held.Add(b.Id))) continue;
                        var vEnd=a.Path.Full.End+(middle?.Path.Full.End ?? default)+b.Path.Full.End;
                        float angle=required*(float)(.7+.4*rng.NextDouble());
                        var miss=(vEnd-entry.Rotate(-angle)-delta.Rotate(-angle)).Length;
                        sets.Add((paid+b.Price+miss*(lane%2==0 ? .8 : 2)+rng.NextDouble()*2,a,middle,b));
                    }
                }
                Series(null,after,cost);
                foreach (var middle in items)
                {
                    if (middle.Price+cost+due+_materials[0].Price>=limit) break;
                    if (CanAdd(after,middle,cost)) Series(middle,after.Add(middle.Id),cost+middle.Price);
                }
            }
            foreach (var (_,a,middle,b) in sets.OrderBy(z=>z.rank).Take(480))
            {
                if (Stop()) return;
                var price=start.Cost+a.Price+(middle?.Price ?? 0)+b.Price;
                limit=Math.Min(limit,pool.GoalGold(_goal,cap));
                if (price+due>=limit-1e-6) continue;
                var shape=a.Path.Full;
                float grind=(lane+pass)%3!=2 ? 1 : (float)rng.NextDouble();
                var (opening,length)=a.Path.PrefixAt(grind);
                var shift=opening.AtDistance(length)+(middle?.Path.Full.End ?? default);
                float join=length+(middle?.Path.Full.Length ?? 0);
                foreach (var (salt,unit,left) in inventory)
                {
                    int maximum=Math.Min(left,(int)Math.Min(520,(limit-price)/Math.Max(.000001,salt.BasePrice)));
                    if (maximum<1) continue;
                    if (required*unit<0 && Math.Abs(required)>45 && Math.Abs(required)<175) continue;
                    var near=(int)MathF.Round(Math.Abs(required/unit));
                    for (int j=0;j<12;j++)
                    {
                        if (Stop()) return;
                        int n=j switch {0=>maximum,1=>near,2=>1,3=>2,4=>Math.Max(1,near-25),
                            _=>rng.Next(1,maximum+1)};
                        if (n<=0 || n>maximum || price+salt.BasePrice*n+turns.Due(start.Angle+n*unit)>=limit-1e-6)
                            continue;
                        int first=((pass+lane+j)%3) switch {0=>n,1=>0,_=>rng.Next(n+1)};
                        var relative=first*unit;
                        float angle=start.Angle+relative;
                        var gate=entry-_world.Physics.Offset.Rotate(angle);
                        int attempted=0;
                        _stats.TransitPairs++;
                        TransitCuts(a,b,_axis,shift,delta,n*unit,(cut,end)=>
                        {
                            if (Stop() || attempted>=5) return true;
                            if (cut>length-.004f || end<.01f) return false;
                            return TransitPivots(shape,cut,relative,gate,radius,u=>
                            {
                                if (Stop() || ++attempted>5) return true;
                                var steps=new List<RecipeStep>(start.Steps);
                                void Add(Material m,float g) => steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,g,
                                    "先投料",start.Position,expectedAngle:start.Angle,queueOnly:true));
                                Add(a,grind);
                                if (middle!=null) Add(middle,1);
                                Add(b,1);
                                var pivot=start.Position+shape.AtDistance(u);
                                var inlet=pivot+(shape.AtDistance(cut)-shape.AtDistance(u)).Rotate(relative);
                                if (u>0) steps.Add(new RecipeStep(a.Id,a.Path.Definition.Name,0,"搅至转折点",
                                    pivot,RecipeAction.Stir,start.Angle,u,false));
                                if (first>0) steps.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",pivot,
                                    RecipeAction.Salt,angle,amount:first));
                                steps.Add(new RecipeStep(a.Id,a.Path.Definition.Name,0,"搅至漩涡入口",inlet,
                                    RecipeAction.Stir,angle,cut-u,false));
                                steps.Add(PortalStep(v,angle));
                                var final=start.Angle+n*unit;
                                if (n>first) steps.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",v.ExitCenter,
                                    RecipeAction.Salt,final,amount:n-first));
                                steps.Add(new RecipeStep(b.Id,b.Path.Definition.Name,0,"搅至目标",_target,
                                    RecipeAction.Stir,final,join+end-cut,end>=b.Path.Full.Length-.0001f));
                                _stats.TransitStarts++;
                                var actions=steps.ToArray();
                                if (!Finish(actions,_target,final) &&
                                    !(_hasSwamp && attempted==1 && Fit(actions,index,actions.Length,rng,false))) return false;
                                if (_hit!=null && pool.Publish(_request,_hit)) _stats.TransitWins++;
                                _hit=null;
                                return true;
                            });
                        });
                    }
                }
            }
        }
    }
}
