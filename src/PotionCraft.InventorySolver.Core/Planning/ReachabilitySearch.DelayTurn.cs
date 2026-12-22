using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A full pour at t need not be followed immediately by the salt.
    // Continue the same queue to s, rotate its tail, then finish at u.
    // For each s, solve the reset and final cursor *together*, accepting
    // an interior disk contact even if there is no exact intersection.
    private void DelayTurn()
    {
        if (_hasSwamp || _materials.Length==0 || _options.MaxIngredients<2) return;
        var origin=_world.BasePosition;
        var brew=_request.Snapshot.Brew!;
        if (brew.Position.DistanceTo(origin)>.00001f ||
            Math.Abs(TierRules.DeltaAngle(brew.Angle,_world.BaseAngle))>.0001f) return;
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        var price=Math.Min(pool.GoalGold(_goal,cap),_options.GoldLimit);
        if (!double.IsFinite(price) || price<=2*_materials[0].Price) return;
        var watch=Stopwatch.StartNew();
        double seconds=Math.Min(.295,.058*_options.BudgetSeconds);
        bool Stop() { Check(); return watch.Elapsed.TotalSeconds>=seconds; }
        var index=_fitIndex??=_materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var turns=new TurnChoices(_request);
        var salts=_world.Salts;
        var stock=_request.Snapshot.Inventory.Where(p=>p.Count>0 && (p.Id==salts.MoonId || p.Id==salts.SunId))
            .Select(p=>(item:p,step:p.Id==salts.MoonId ? salts.MoonDeltaDegrees : salts.SunDeltaDegrees))
            .Where(p=>Math.Abs(p.step)>.0001f).ToArray();
        if (stock.Length==0) return;
        var initial=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var rng=new Random(7907*_lane.Round+619*_lane.Index+5783);
        var goal=_target-origin;
        var minBill=turns.Due(brew.Angle);
        var seen=new HashSet<string>();
        var options=new List<(double rank,Material[] items,double fee,int preferred)>();
        void Include(Material[] items,double rank,int preferred=0)
        {
            if (items.Length<2 || items.Length>cap) return;
            var used=initial;
            double fee=0;
            float reach=0;
            foreach (var m in items)
            {
                if (m.Path.Definition.IsTeleportation || !CanAdd(used,m,fee)) return;
                used=used.Add(m.Id);
                fee+=m.Price;
                reach+=m.Path.Full.Length;
            }
            if (fee+minBill>=price-.00001 || reach<goal.Length-.06f ||
                !_order.TerminalMaterialsSatisfied(used) ||
                !seen.Add(string.Join("\0",items.Select(m=>m.Id)))) return;
            options.Add((rank,items,fee,preferred));
        }
        foreach (var plan in Enumerable.Range(2,cap-1).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.SaltGrains>0 && !p.UsesVortex && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added))
        {
            var names=plan.Steps.Where(s=>s.Action==RecipeAction.Ingredient).Select(s=>s.IngredientId).ToArray();
            if (names.Any(n=>!index.ContainsKey(n))) continue;
            var chain=names.Select(n=>index[n]).ToArray();
            Include(chain,-1000+plan.MaterialCost!.Added,plan.SaltGrains-1);
        }
        // A reset can discard only an earlier point. A stroke running
        // backwards can have a large diameter and still contribute nothing
        // in the desired direction. Rank each queue position separately.
        var supply=_materials.Where(m=>m.Price+_materials[0].Price+minBill<price &&
            !m.Path.Definition.IsTeleportation && CanAdd(initial,m,0)).ToArray();
        float Projection(Material m) => Point2.Dot(_axis,m.Path.Full.End);
        var firsts=supply.OrderByDescending(m=>(Projection(m)-m.Terminal.Rear)/Math.Max(.001,m.Price)).Take(14).ToArray();
        var lasts=supply.OrderByDescending(m=>m.Terminal.Forward/Math.Max(.001,m.Price)).Take(14).ToArray();
        var centers=supply.OrderByDescending(m=>Projection(m)/Math.Max(.001,m.Price)).Take(12).ToArray();
        var maxTurn=stock.Max(p=>Math.Abs(p.step))*14;
        var reachScale=2*MathF.Sin(Math.Min(MathF.PI,maxTurn*MathF.PI/180)*.5f);
        float gapLimit=_tierInterior/.66f+.0001f;
        foreach (var a in firsts)
        foreach (var c in lasts)
        {
            if (Stop()) return;
            void Join(Material? mid)
            {
                double fee=a.Price+c.Price+(mid?.Price??0);
                if (fee+minBill>=price-.00001) return;
                float lead=Projection(a)+(mid==null ? 0 : Projection(mid));
                float slack=lead+c.Terminal.Forward-a.Terminal.Rear-goal.Length;
                float span=a.Path.Full.Length+c.Path.Full.Length+(mid?.Path.Full.Length??0);
                if (slack<-gapLimit-reachScale*span) return;
                double rank=fee+Math.Max(0,-slack)*6+rng.NextDouble()*3;
                Include(mid==null ? new[]{a,c} : new[]{a,mid,c},rank);
            }
            Join(null);
            if (cap>=3) foreach (var b in centers) Join(b);
        }
        foreach (var (_,items,fee,preferred) in options.OrderBy(x=>x.rank))
        {
            if (Stop()) return;
            price=Math.Min(price,pool.GoalGold(_goal,cap));
            if (fee+minBill>=price-.00001) continue;
            var head=items[0];
            var tail=items[^1];
            var batch=items.Select(m=>m.Path.PrefixAt(1)).ToArray();
            var prefix=QueuePosition(batch,items.Length-1,float.PositiveInfinity);
            float join=batch.Take(items.Length-1).Sum(v=>v.Length);
            float size=join+tail.Path.Full.Length;
            _stats.DelayChains++;
            foreach (var (salt,unit) in stock)
            {
                int max=Math.Min(salt.Count,(int)Math.Min(500,Math.Floor((price-fee-.00001)/Math.Max(1e-6,salt.BasePrice))));
                if (max<=0) continue;
                int top=Math.Min(max,14);
                var start=rng.Next(top);
                for (int j=-1;j<top;j++)
                {
                    int grains=j<0 ? preferred : (j+start)%top+1;
                    if (grains<=0 || grains>max || j>=0 && grains==preferred) continue;
                    var spin=unit*grains;
                    float angle=brew.Angle+spin;
                    if (fee+grains*salt.BasePrice+turns.Due(angle)>=price-.00001) continue;
                    var rot=new Point2(-1,0).Rotate(-spin);
                    float stride=Math.Max(.145f,size/100);
                    float phase=(float)rng.NextDouble()*stride;
                    float targetShift=j<0 || _lane.Round%3!=1 ? 0 : (float)rng.NextDouble()*.8f;
                    var aim=goal+_axis*targetShift;
                    var initialAim=aim.Rotate(-spin);
                    // Bound the translated term by the maximum displacement
                    // any queue pivot could have after a rotation.
                    float radius=2*Math.Abs(MathF.Sin(spin*MathF.PI/360))*size+gapLimit;
                    var delta=initialAim-prefix;
                    var frame=new Point2(Point2.Dot(_axis,delta),Point2.Cross(_axis,delta));
                    if (!tail.Terminal.NearestPair(head.Terminal,frame,rot,0,head.Path.Full.Length,radius,
                        out _,out _)) continue;
                    _stats.DelayAngles++;
                    int trials=0;
                    for (float s=.01f+phase;s<size-.01f;s+=stride)
                    {
                        if (Stop()) return;
                        var pivot=QueuePosition(batch,batch.Length,s);
                        var need=(aim-pivot).Rotate(-spin)+pivot-prefix;
                        var local=new Point2(Point2.Dot(_axis,need),Point2.Cross(_axis,need));
                        if (!tail.Terminal.NearestPair(head.Terminal,local,rot,Math.Max(.007f,s-join+.008f),
                            Math.Min(head.Path.Full.Length,s-.007f),gapLimit,out float u,out float t)) continue;
                        var cut=head.Path.Full.AtDistance(t);
                        if (t>.0001f && cut.Length<.01f) continue;
                        var at=pivot-cut;
                        var stop=origin+at+(prefix+tail.Path.Full.AtDistance(u)-pivot).Rotate(spin);
                        if (RayGap(stop)>gapLimit) continue;
                        var steps=new List<RecipeStep>(items.Length+5);
                        foreach (var m in items) steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,1,
                            "先投料",origin,expectedAngle:brew.Angle,queueOnly:true));
                        if (t>.0001f)
                        {
                            steps.Add(new RecipeStep(head.Id,head.Path.Definition.Name,0,"搅至加水点",
                                origin+cut,RecipeAction.Stir,brew.Angle,t,false));
                            steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                                "倒回起点",origin,RecipeAction.Pour,brew.Angle,cut.Length));
                        }
                        steps.Add(new RecipeStep(head.Id,head.Path.Definition.Name,0,"搅至转向点",
                            origin+at,RecipeAction.Stir,brew.Angle,s-t,false));
                        steps.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",
                            origin+at,RecipeAction.Salt,angle,amount:grains));
                        steps.Add(new RecipeStep(tail.Id,tail.Path.Definition.Name,0,"搅至药效附近",
                            stop,RecipeAction.Stir,angle,join+u-s,u>=tail.Path.Full.Length-.0001f));
                        _stats.DelayTrials++;
                        if (Finish(steps.ToArray(),stop,angle))
                        {
                            if (_hit!=null && pool.Publish(_request,_hit))
                            {
                                _stats.DelayWins++;
                                price=Math.Min(price,pool.GoalGold(_goal,cap));
                            }
                            _hit=null;
                            break;
                        }
                        if (++trials>=3) break;
                    }
                }
            }
        }
    }
}
