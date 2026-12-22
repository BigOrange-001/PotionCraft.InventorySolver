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
    // At cursor s only the remaining curve rotates. Its end may be
    // anywhere on the last ingredient, even before the minimum grind.
    // Intersect it with a circle around the pivot before rounding the
    // required angle. Both roots matter on a path that doubles back.
    internal static bool FanAngles(Polyline last,Point2 shift,float minimum,Point2 target,
        Func<float,float,bool> visit)
    {
        double rr=(double)target.X*target.X+(double)target.Y*target.Y;
        if (rr<1e-8) return false;
        var p=last.Points;
        for (int i=p.Count-1;i>0 && last.ArcAt(i)>minimum;i--)
        {
            var a=p[i-1]+shift;
            var d=p[i]-p[i-1];
            double dd=(double)d.X*d.X+(double)d.Y*d.Y;
            if (dd<1e-14) continue;
            double b=(double)a.X*d.X+(double)a.Y*d.Y;
            double c=(double)a.X*a.X+(double)a.Y*a.Y-rr;
            var det=b*b-dd*c;
            if (det<0) continue;
            double root=Math.Sqrt(det);
            bool Try(double t)
            {
                if (t<-.000001 || t>1.000001) return false;
                float f=Math.Clamp((float)t,0,1);
                float cursor=last.ArcAt(i-1)+f*(last.ArcAt(i)-last.ArcAt(i-1));
                if (cursor<=minimum) return false;
                var v=a+d*f;
                float angle=MathF.Atan2(Point2.Cross(v,target),Point2.Dot(v,target))*(180f/MathF.PI);
                return visit(cursor,angle);
            }
            if (Try((-b+root)/dd) || root>1e-12 && Try((-b-root)/dd)) return true;
        }
        return false;
    }

    // After steering a neutral bottle to p, pour back to any h*p,
    // then rotate the unconsumed part. Work in the inverse-rotated
    // frame so a line intersection solves h and the last cursor together.
    internal static bool FanPull(Polyline last,Point2 shift,float minimum,Point2 goal,
        Point2 p,float angle,Func<float,float,bool> visit)
    {
        float len=p.Length;
        if (len<.015f) return false;
        var origin=goal.Rotate(-angle)-shift;
        var ray=p.Rotate(-angle)/len;
        var prev=last.End-origin;
        var y=Point2.Cross(ray,prev);
        for (int i=last.Points.Count-1;i>0 && last.ArcAt(i)>minimum;i--)
        {
            var a=last.Points[i-1]-origin;
            float x=Point2.Cross(ray,a);
            if (x*y<=0 && Math.Abs(y-x)>1e-7f)
            {
                float f=x/(x-y);
                float cursor=last.ArcAt(i-1)+(last.ArcAt(i)-last.ArcAt(i-1))*f;
                float amount=len+Point2.Dot(ray,a+(prev-a)*f);
                if (cursor>minimum && amount>=.006f && amount<=len &&
                    visit(cursor,amount)) return true;
            }
            y=x;
            prev=a;
        }
        return false;
    }

    // Search a short rotating suffix at once. Early support extrema,
    // exact circle intersections and continuous refitting are proposals.
    // Only replay from the original pot can add an entry to the pool.
    private void FanQueue(CancellationToken token)
    {
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        var turns=new TurnChoices(_request);
        if (_materials.Length==0 || cap<2) return;
        var best=Enumerable.Range(1,cap).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).FirstOrDefault();
        if (best==null || best.MaterialCost!.Added<=2*_materials[0].Price+.0001) return;
        int lane=_lane.Index/3, round=_lane.FanPass++;
        var clock=Stopwatch.StartNew();
        double seconds=Math.Min(.31,.059*_options.BudgetSeconds);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        var rng=new Random(lane*7369+round*383+127);
        var brew=_request.Snapshot.Brew!;
        var initial=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var start=new Prefix(brew.Position,Array.Empty<RecipeStep>(),initial,0,brew.Health,brew.Angle);
        if (best.IngredientCount>2)
        {
            var anchors=Anchors(best,best.IngredientCount-2,token);
            if (anchors.Count>0)
            {
                int sel=(round+lane)%Math.Min(5,anchors.Count+1);
                if (sel<anchors.Count) start=anchors[anchors.Count-1-sel];
            }
        }
        int depth=Math.Min(4,cap-start.Depth);
        var goal=_target-start.Position;
        if (depth<2 || goal.Length<1 || goal.Length>40) return;
        var aim=goal/goal.Length;
        var index=_fitIndex??=_materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var salts=_world.Salts;
        var stock=_request.Snapshot.Inventory.Where(i=>i.Id==salts.SunId || i.Id==salts.MoonId)
            .Select(i=>(entry:i,unit:i.Id==salts.SunId ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees,
                available:AvailableDose(i,start.Steps))).Where(i=>i.available>0 && Math.Abs(i.unit)>1e-5f).ToArray();
        bool canTurn=turns.Available && _request.AllowRotationSalts && !_order.ForbidsSalts && stock.Length>0;
        bool neutral=Math.Abs(TierRules.DeltaAngle(start.Angle,_world.BaseAngle))<1e-5f;
        var due=canTurn ? turns.Due(start.Angle) : 0;
        if (!canTurn && !neutral) return;
        var max=Math.Min(pool.GoalGold(_goal,cap),_options.GoldLimit);
        var axis=aim.Rotate(-((lane+round)%3)*TierRules.DeltaAngle(start.Angle,_request.Target.Rotation)*.5f);
        int k=Enumerable.Range(0,Support.Last+1).OrderByDescending(j=>Point2.Dot(axis,Support.Normal(_axis,j))).First();
        var herbs=_materials.Where(m=>!m.Path.Definition.IsTeleportation && CanAdd(start.Used,m,start.Cost) &&
            start.Cost+m.Price+due+_materials[0].Price<max)
            .OrderByDescending(m=>(m.Envelope.Value.Max[k]+.2)/Math.Max(.01,m.Price))
            .Take(12).ToArray();
        if (herbs.Length==0) return;
        var options=new List<(double rank,Material[] chain,float[] grind)>();
        var parts=new Material[depth];
        var grinds=new float[depth];
        float extra=_hasSwamp ? 1.4f : .12f;
        void Grow(int n,double spent,Point2 sum,IngredientUsage used)
        {
            if (Stop()) return;
            foreach (var item in herbs)
            {
                double price=spent+item.Price;
                if (price+due>=max-.00001 || !CanAdd(used,item,spent)) continue;
                var added=used.Add(item.Id);
                parts[n]=item;
                grinds[n]=1;
                var shift=sum+item.Path.Full.End;
                if (n>=1 && _order.TerminalMaterialsSatisfied(added))
                {
                    float slack=shift.Length-goal.Length;
                    var forward=Point2.Dot(shift,aim);
                    var gap=goal.DistanceTo(shift);
                    if (slack>=-extra-2 && (forward>goal.Length*.58f || due>3))
                    {
                        double rank=price+due+Math.Abs(slack)*.86+gap*.4+rng.NextDouble()*1.2;
                        if (options.Count<4096)
                            options.Add((rank,parts.Take(n+1).ToArray(),grinds.Take(n+1).ToArray()));
                    }
                }
                if (n+1>=depth || price+due+_materials[0].Price>=max) continue;
                int variant=(lane+round+n)%4;
                var g=variant==0 ? (float)rng.NextDouble() :
                    variant==1 ? item.Path.GrindAtArc(item.Envelope.Value.Arc[k]) : 1;
                grinds[n]=g;
                Grow(n+1,price,sum+item.Path.EndAtGrind(g),added);
            }
        }
        Grow(0,start.Cost,default,start.Used);
        foreach (var (_,chain,grind) in options.OrderBy(o=>o.rank).Take(300))
        {
            if (Stop()) return;
            double price=start.Cost+chain.Sum(m=>m.Price);
            max=Math.Min(max,pool.GoalGold(_goal,cap));
            if (price+due>=max-1e-5) continue;
            _stats.FanFamilies++;
            var batch=chain.Select((m,i)=>m.Path.PrefixAt(grind[i])).ToArray();
            var last=chain[^1].Path.Full;
            float join=batch.Sum(x=>x.Length)-last.Length;
            var shift=QueuePosition(batch,batch.Length-1,join);
            float total=join+last.Length;
            for (int pivot=0;pivot<9;pivot++)
            {
                if (Stop()) return;
                float s=pivot==0 ? 0 : .025f+(float)rng.NextDouble()*(total-.05f);
                var at=QueuePosition(batch,batch.Length,s);
                var delta=goal-at;
                if (delta.Length<.05f) continue;
                int probes=0;
                float minimum=Math.Max(.01f,s-join+.01f);
                bool Test(float end,float pour,Turn spin)
                {
                    if (++probes>5 || Stop()) return true;
                    float orientation=start.Angle+spin.Degrees;
                    var bill=price+spin.Price;
                    if (bill+(canTurn ? turns.Due(orientation) : 0)>=max-1e-5) return false;
                    var steps=new List<RecipeStep>(start.Steps);
                    for (int i=0;i<chain.Length;i++)
                        steps.Add(new RecipeStep(chain[i].Id,chain[i].Path.Definition.Name,grind[i],
                            "先投料",start.Position,expectedAngle:start.Angle,queueOnly:true));
                    var point=start.Position+at;
                    if (s>0) steps.Add(new RecipeStep(chain[0].Id,chain[0].Path.Definition.Name,0,
                        "搅至转折点",point,RecipeAction.Stir,start.Angle,s,false));
                    if (pour>0)
                    {
                        var v=point-_world.BasePosition;
                        point-=v*(pour/v.Length);
                        steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                            "倒至标记处",point,RecipeAction.Pour,start.Angle,pour));
                        _stats.FanPullHits++;
                    }
                    if (spin.Salt is {} salt)
                        steps.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",point,
                            RecipeAction.Salt,orientation,amount:spin.Grains));
                    var stop=point+(shift-at+last.AtDistance(end)).Rotate(spin.Degrees);
                    var tail=chain[^1];
                    steps.Add(new RecipeStep(tail.Id,tail.Path.Definition.Name,0,"搅至终点",stop,
                        RecipeAction.Stir,orientation,join+end-s,end>=last.Length-.0001f));
                    _stats.FanHits++;
                    var actions=steps.ToArray();
                    if (!Finish(actions,stop,orientation) && !Fit(actions,index,actions.Length,rng,false)) return false;
                    if (_hit!=null && pool.Publish(_request,_hit))
                    {
                        _stats.FanWins++;
                        if (pour>0) _stats.FanPullWins++;
                    }
                    _hit=null;
                    return true;
                }
                var radial=start.Position+at-_world.BasePosition;
                bool Draw(Turn turn) => FanPull(last,shift-at,minimum,_target-_world.BasePosition,radial,
                    turn.Degrees,(end,pour)=>Test(end,pour,turn));
                if (neutral && Draw(default)) break;
                if (!canTurn) continue;
                if (neutral && radial.Length>.015f)
                {
                    var (entry,step,left)=stock[rng.Next(stock.Length)];
                    int budget=(int)Math.Min(500,(max-price)/Math.Max(.00001,entry.BasePrice));
                    int grain=Math.Min(left,rng.Next(1,Math.Max(2,budget+1)));
                    var spin=new Turn(entry,grain,step*grain);
                    if (price+spin.Price+turns.Due(start.Angle+spin.Degrees)<max-1e-5 && Draw(spin)) break;
                }
                probes=0;
                bool found=FanAngles(last,shift-at,minimum,delta,(end,angle)=>
                {
                    foreach (var (salt,unit,left) in stock)
                    {
                        if (angle*unit<0) continue;
                        int n=(int)Math.Round(angle/unit);
                        if (n>=1 && n<=left && Test(end,0,new Turn(salt,n,n*unit))) return true;
                    }
                    return false;
                });
                if (found) break;
            }
        }
    }
}
