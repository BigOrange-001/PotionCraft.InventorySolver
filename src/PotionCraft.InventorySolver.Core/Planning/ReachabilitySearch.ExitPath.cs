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
    private sealed class ExitPath
    {
        internal readonly Point2 Position;
        internal readonly float Demand;
        internal readonly Material? Item;
        internal readonly int Depth;
        internal readonly float Arc;
        internal readonly ExitPath? Next;
        internal readonly double Price;
        internal ExitPath(Point2 p,float hp,Material? item=null,float arc=0,ExitPath? next=null)
        {
            Position=p;
            Demand=hp;
            Item=item;
            Arc=arc;
            Next=next;
            Price=(next?.Price ?? 0)+(item?.Price ?? 0);
            Depth=(next?.Depth ?? 0)+(item==null ? 0 : 1);
        }
    }

    // Walk away from the effect. For each suffix, keep its required
    // starting health rather than assuming full health after every stir.
    // Two continuous grinds join these suffixes to independent openings.
    private void ReverseWine()
    {
        if (_hasSwamp || _world.Physics.InstantRegeneration || _materials.Length==0 ||
            _options.MemoryMiB<384 || _options.MaxIngredients<3) return;
        var brew=_request.Snapshot.Brew!;
        if (Math.Abs(TierRules.DeltaAngle(brew.Angle,_world.BaseAngle))>.0001f ||
            Math.Abs(TierRules.DeltaAngle(brew.Angle,_request.Target.Rotation))>.001f) return;
        var shared=_lane.Shared;
        var pool=shared.Pool!;
        int cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        double limit=Math.Min(_options.GoldLimit,pool.GoalGold(3,cap));
        double minimum=_materials[0].Price;
        if (!double.IsFinite(limit) || limit<=minimum*3) return;
        Exposure field;
        lock (shared.HealthGate) field=shared.Damage ??= new Exposure(_world);
        int lane=_lane.Index/3;
        var rng=new Random(41+lane*3571+_lane.Round*11777);
        var clock=Stopwatch.StartNew();
        double duration=Math.Min(.64,_options.BudgetSeconds*.118);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=duration; }
        var inventory=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),inventory,0,brew.Health,brew.Angle);
        var choices=_materials.Where(m=>!m.Path.Definition.IsTeleportation && m.Price+2*minimum<limit)
            .Take(12+rng.Next(13)).ToArray();
        var span=choices.ToDictionary(m=>m,m=>m.Path.Full.Points.Max(p=>p.Length));
        if (choices.Length==0) return;
        var pricePerUnit=1.25f+(float)rng.NextDouble()*.85f;
        var quant=2.1f+(float)rng.NextDouble()*2.8f;
        var reserve=.012f+(float)rng.NextDouble()*.048f;
        var closed=new Dictionary<(int,int,int),double>();
        var open=new MinPriorityQueue<ExitPath>();
        var bank=shared.Samples;
        float Estimate(Point2 p)=>p.DistanceTo(root.Position)*pricePerUnit;
        int max=Math.Min(19000,Math.Max(1000,_options.MemoryMiB*270/_lane.Count));
        void Add(ExitPath tail)
        {
            if (tail.Demand>1.032f || tail.Price+2*minimum>=limit || tail.Depth+2>cap) return;
            var k=((int)MathF.Floor(tail.Position.X*quant),(int)MathF.Floor(tail.Position.Y*quant),
                (int)MathF.Floor(tail.Demand*5));
            double key=tail.Price+tail.Demand*2;
            if (closed.TryGetValue(k,out double old) && old<=key+.001) return;
            if (closed.Count>=max*2) return;
            closed[k]=key;
            var score=(float)tail.Price+Estimate(tail.Position)+tail.Demand*(2+lane)+.23f*tail.Depth;
            if (open.Count>=max) open.KeepBest(max*2/3);
            open.Push(tail,score);
        }
        Add(new ExitPath(_target,reserve));
        while (open.TryPop(out var tail,out _) && !Stop())
        {
            if (tail.Price+2*minimum>=limit) continue;
            _stats.ExitStates++;
            if (tail.Depth>0)
            {
                if (Connect(root,tail)) return;
                if (bank!=null && tail.Depth+3<=cap && tail.Price+3*minimum<limit)
                {
                    var center=tail.Position-_axis*(6f+(float)rng.NextDouble()*4);
                    int x=Approaches.Bin(center.X),y=Approaches.Bin(center.Y);
                    Prefix? best=null;
                    double least=double.PositiveInfinity;
                    for (int j=0;j<58;j++)
                    {
                        var p=bank.At(x+rng.Next(-8,9),y+rng.Next(-8,9));
                        if (p==null || p.Tail!=null || p.Depth+tail.Depth+2>cap || p.Cost+tail.Price+2*minimum>=limit ||
                            Math.Abs(TierRules.DeltaAngle(p.Angle,root.Angle))>.00001f) continue;
                        var rank=p.Cost+1.5*p.Position.DistanceTo(tail.Position)-3*p.Health;
                        if (rank<least) { best=p; least=rank; }
                    }
                    if (best!=null && Connect(best,tail)) return;
                }
            }
            var at=tail.Position;
            if (tail.Item!=null || tail.Next==null)
            {
                var ray=at-_world.BasePosition;
                if (ray.Length>.05f)
                {
                    var axis=ray/ray.Length;
                    int amount=tail.Depth==0 ? 12 : 2;
                    for (int j=0;j<amount;j++)
                    {
                        float d=(j+.05f+(float)rng.NextDouble())*(tail.Depth==0 ? .47f : 1.7f);
                        var pos=at+axis*d;
                        var control=new Polyline(new[]{default(Point2),axis*(-d)});
                        var hp=field.Demand(pos,control,d,tail.Demand,reserve);
                        Add(new ExitPath(pos,hp,null,d,tail));
                    }
                }
            }
            if (tail.Depth+3>cap) continue;
            foreach (var m in choices)
            {
                if (m.Price+tail.Price+2*minimum>=limit || Stop()) break;
                var path=m.Path.Full;
                float min=tail.Depth==0 ? .04f : path.Length*m.Path.Definition.UngroundFraction;
                int count=tail.Depth==0 ? 9 : 4;
                for (int j=0;j<count;j++)
                {
                    var arc=j==0 ? path.Length : j==1 ? min :
                        min+((float)rng.NextDouble()+j-2)*(path.Length-min)/(count-2);
                    var p=at-path.AtDistance(arc);
                    if (p.DistanceTo(root.Position)>_target.DistanceTo(root.Position)+5) continue;
                    var hp=field.Demand(p,path,arc,tail.Demand,reserve);
                    Add(new ExitPath(p,hp,m,arc,tail));
                }
            }
        }

        bool Connect(Prefix parent,ExitPath suffix)
        {
            double price=parent.Cost+suffix.Price;
            var goal=suffix.Position-parent.Position;
            if (goal.Length>19 || price+2*minimum>=limit) return false;
            int tested=0;
            foreach (var a in choices)
            {
                if (a.Price+minimum+price>=limit) break;
                if (Stop()) return false;
                if (!CanAdd(parent.Used,a,parent.Cost)) continue;
                foreach (var b in choices)
                {
                    if (a.Price+b.Price+price>=limit) break;
                    if (span[a]+span[b]+.001f<goal.Length) continue;
                    bool hit=false;
                    int tries=0;
                    DoseIntersection(a,b,_axis,goal,0,0,(u,v)=>
                    {
                        if (v<b.Path.Full.Length*b.Path.Definition.UngroundFraction || ++tries>5) return tries>5;
                        if (Stop() || ++tested>20) return true;
                        var mid=parent.Position+a.Path.Full.AtDistance(u);
                        var need=field.Demand(mid,b.Path.Full,v,suffix.Demand,reserve);
                        if (need>1.032f || field.Demand(parent.Position,a.Path.Full,u,need,reserve)>parent.Health+.04f)
                            return false;
                        var steps=new List<RecipeStep>(parent.Steps)
                        {
                            a.Step(a.Path.GrindAtArc(u)),b.Step(b.Path.GrindAtArc(v))
                        };
                        for (var p=suffix;p.Next!=null;p=p.Next)
                        {
                            if (p.Item is not {} item)
                                steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒到标记处",
                                    p.Next.Position,RecipeAction.Pour,parent.Angle,p.Arc));
                            else if (p.Arc<item.Path.Full.Length*item.Path.Definition.UngroundFraction)
                                steps.Add(new RecipeStep(item.Id,item.Path.Definition.Name,1,"搅至预定停点",p.Next.Position,
                                    expectedAngle:parent.Angle,travelDistance:p.Arc,stirToEnd:false));
                            else steps.Add(item.Step(item.Path.GrindAtArc(p.Arc)));
                        }
                        _stats.ExitReplays++;
                        if (!Finish(steps.ToArray(),_target,parent.Angle)) return false;
                        if (_hit!=null && pool.Publish(_request,_hit))
                        {
                            hit=true;
                            _stats.ExitWins++;
                        }
                        _hit=null;
                        return hit;
                    });
                    if (hit || tested>20) return hit;
                }
            }
            return false;
        }
    }
}
