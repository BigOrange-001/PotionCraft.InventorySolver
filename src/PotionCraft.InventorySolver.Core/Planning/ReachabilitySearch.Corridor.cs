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
    // All windows come from the current request. The incumbent only supplies
    // the boundaries and the price to beat, never an obligatory material.
    internal sealed class Corridor
    {
        internal readonly Prefix Head;
        internal readonly bool Interior;
        internal RecipePlan? ResumePlan;
        private readonly string[] _old;
        private readonly float _bias;

        internal Corridor(Prefix head,bool interior,string[] old,float bias)
        { Head=head; Interior=interior; _old=old; _bias=bias; }

        internal float Penalty(Tide.State parent,Material? buy,int depth)
        {
            int i=depth-Head.Depth-1;
            return (uint)i<_old.Length && (buy??parent.Active)?.Id==_old[i] ? _bias : 0;
        }
    }

    private void SearchCorridors(CancellationToken token)
    {
        var pool=_lane.Shared.Pool!;
        var cap=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        if(cap<3 || _materials.Length<2)return;
        var plan=Enumerable.Range(1,cap).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).FirstOrDefault();
        if(plan==null || plan.IngredientCount<3 || plan.Steps.Any(s=>s.Action==RecipeAction.VortexPulse))return;
        // A cheaper turn can change every subsequent draw. Keep one
        // independent unrotated family per worker on this request.
        if(plan.SaltGrains==0)_lane.Unrotated=plan;
        else if((_lane.Round+_lane.Index)%3==1 && _lane.Unrotated is {} prior)
            plan=prior;
        double bound=pool.GoalGold(3,cap);
        var map=PrepareTides();
        var anchors=Anchors(plan,plan.IngredientCount-1,token);
        var brew=_request.Snapshot.Brew!;
        var used=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        anchors.Insert(0,new Prefix(brew.Position,Array.Empty<RecipeStep>(),used,0,brew.Health,brew.Angle));
        var cuts=new List<(Prefix start,Prefix? end)>();
        for(int i=0;i<anchors.Count;i++)
        {
            var a=anchors[i];
            // The remaining heading is part of the replayed prefix. Each
            // replacement begins with an empty queue, even after a turn.
            if(plan.IngredientCount-a.Depth>=2) cuts.Add((a,null));
            for(int j=i+1;j<anchors.Count;j++)
            {
                var b=anchors[j];
                if(b.Depth-a.Depth<2 || b.Position.DistanceTo(_world.BasePosition)<.1f)continue;
                cuts.Add((a,b));
            }
        }
        if(cuts.Count==0)return;
        int seed=_lane.Index+_lane.Round*_lane.Count;
        var rng=new Random(unchecked(613*seed+227));
        var timer=Stopwatch.StartNew();
        double duration=_lane.BridgeShare*.01*_options.BudgetSeconds;
        var index=_fitIndex??=_materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        // A rotated prefix changes every subsequent draw. Give ordinary
        // material substitutions the first pass over the unrotated route.
        // Once the leading route already uses salt, reduce its dose on
        // the next short plateau, without waiting for another long one.
        if((_lane.BridgeShare>=CooperativeSearchEngine.MaxCorridorShare || plan.SaltGrains>0) &&
            plan.MaterialCost!.Added<=bound+.00001 &&
            (_lane.Round+_lane.Index)%2==0 &&
            plan.Steps.All(t=>t.Action!=RecipeAction.Ingredient || index.ContainsKey(t.IngredientId)))
            MoveTransfer(plan,anchors,index,rng,()=>timer.Elapsed.TotalSeconds>=duration*.25);
        if(_lane.BridgeShare>=36 && pool.GoalGold(3)>=bound-.00001 &&
            plan.Steps.All(t=>t.Action!=RecipeAction.Ingredient || index.ContainsKey(t.IngredientId)))
            ReplaceInside(plan,anchors,index,rng,bound,()=>timer.Elapsed.TotalSeconds>=duration*.32);
        var pairs=_lane.BridgeShare>=36 ? ReversePairs(plan,anchors,bound,rng) : null;
        for(int run=0;run<32 && timer.Elapsed.TotalSeconds<duration && pool.GoalGold(3)>=bound-.00001;run++)
        {
            Check();
            var (a,b)=cuts[rng.Next(cuts.Count)];
            bool live=pairs!=null && run%2==0 && run/2<pairs.Count;
            Point2? goal=b?.Position;
            RecipeStep[] suffix;
            if(live)
            {
                var pair=pairs![run/2];
                a=pair.head;b=pair.end;goal=pair.goal;suffix=pair.tail;
            }
            else suffix=b==null ? Array.Empty<RecipeStep>() :
                plan.Steps.Skip(b.Steps.Length).Take(plan.Steps.Count-1-b.Steps.Length).ToArray();
            var price=bound-_prices.Estimate(suffix).Added;
            var reserved=a.Used;
            int limit=cap;
            foreach(var step in suffix)
                if(step.Action==RecipeAction.Ingredient) { reserved=reserved.Add(step.IngredientId);limit--; }
            if(live)limit=Math.Min(limit,a.Depth);
            if(price-a.Cost<=(live ? 0 : _materials[0].Price)+.0001 || limit<a.Depth || !live && limit==a.Depth)continue;
            var head=new Prefix(a.Position,a.Steps,reserved,a.Cost,a.Health,a.Angle,a.Depth);
            var replaced=plan.Steps.Skip(a.Steps.Length).Take((b?.Steps.Length??plan.Steps.Count)-a.Steps.Length)
                .Where(s=>s.Action==RecipeAction.Ingredient).Select(s=>s.IngredientId).ToArray();
            var job=new Corridor(head,b!=null,replaced,(float)(rng.NextDouble()*6+1));
            if(live)job.ResumePlan=plan;
            double seconds=Math.Min(duration-timer.Elapsed.TotalSeconds,live ? .22 : .15+.14*replaced.Length);
            if(seconds<.01)break;
            var options=new SearchOptions(seconds,maxIngredients:limit,goldLimit:price-.0001,
                memoryMiB:_options.MemoryMiB,workers:_options.Workers);
            var local=new ReachabilitySearch(_request,options,_stats,3,_order,_expired,token,_lane,goal)
                { _materials=_materials,_fitIndex=index,_refitting=true };
            if(b!=null && goal is {} waypoint)
            {
                int trials=0;
                local._reattach=(steps,at,angle)=>
                {
                    if(trials>=48 || !live && steps.Length<=a.Steps.Length) return null;
                    var distance=at.DistanceTo(_world.BasePosition)-waypoint.DistanceTo(_world.BasePosition);
                    if(distance>.001f)
                        steps=Append(steps,new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                            "倒到标记处",waypoint,RecipeAction.Pour,angle,distance));
                    var actions=Append(steps,suffix);
                    if(!WorthTrying(actions.Count(t=>t.Action==RecipeAction.Ingredient),_prices.Estimate(actions).Added,pool))
                        return null;
                    trials++;
                    _stats.CorridorReplays++;
                    var r=Replay(actions);
                    bool ok=_trace.Count==actions.Length && Finish(_trace.ToArray(),r.Position,r.Angle);
                    if(!ok && trials<10 && actions.All(t=>t.Action!=RecipeAction.Ingredient || index.ContainsKey(t.IngredientId)))
                        ok=RestoreJoin(actions,index,steps.Length,waypoint,rng,false);
                    if(!ok && live && trials<5)ok=AlignReturn(actions,steps.Length);
                    if(!ok)return null;
                    var result=_hit;
                    _hit=null;
                    return result;
                };
            }
            _stats.CorridorPasses++;
            new Tide(local,map,seconds,unchecked(8911+seed*113+run),job).Run();
        }
    }

    // Reverse two new purchases, then ask the existing vortex solver to
    // deliver the retained paid tail to the resulting point. The old stir
    // and arc instructions between the live gate and that point are free.
    private List<(Prefix head,Prefix end,Point2 goal,RecipeStep[] tail)> ReversePairs(
        RecipePlan plan,List<Prefix> anchors,double bound,Random rng)
    {
        var result=new List<(Prefix,Prefix,Point2,RecipeStep[],double)>();
        foreach(var a in anchors)
        {
            int i=a.Steps.Length;
            if(i<2 || a.Steps[i-1].Action!=RecipeAction.Stir ||
                !a.Steps.Reverse().TakeWhile(s=>s.Action!=RecipeAction.Ingredient)
                    .Any(s=>s.Action is RecipeAction.VortexArc or RecipeAction.Vortex))continue;
            foreach(var b in anchors)
            {
                if(b.Depth-a.Depth!=2)continue;
                var mid=plan.Steps.Skip(i).Take(b.Steps.Length-i);
                if(!mid.All(x=>x.Action==RecipeAction.Pour ||
                    x.Action==RecipeAction.Ingredient && x.StirToEnd && !x.IsTeleportation && !x.QueueOnly))continue;
                var rest=plan.Steps.Skip(b.Steps.Length).Take(plan.Steps.Count-b.Steps.Length-1).ToArray();
                double available=bound-a.Cost-_prices.Estimate(rest).Added-.0001;
                var delta=b.Position-_world.BasePosition;
                if(delta.Length<.01f)continue;
                foreach(var m in _materials)
                {
                    Check();
                    if(m.Price+_materials[0].Price>=available)break;
                    if(m.Path.Definition.IsTeleportation)continue;
                    foreach(var n in _materials)
                    {
                        if(m.Price+n.Price>=available)break;
                        if(n.Path.Definition.IsTeleportation)continue;
                        var pull=rng.Next(3)==0 ? 0 : (float)rng.NextDouble()*1.5f;
                        var from=b.Position+delta*(pull/delta.Length);
                        float g=1,h=1;
                        if(rng.Next(3)==0)g=Project(m.Path,from-a.Position-n.Path.Full.End);
                        if(rng.Next(3)==0)h=Project(n.Path,from-a.Position-m.Path.EndAtGrind(g));
                        var goal=from-m.Path.EndAtGrind(g)-n.Path.EndAtGrind(h);
                        float gap=goal.DistanceTo(a.Position);
                        if(gap>5 || goal.DistanceTo(_world.BasePosition)<.1f)continue;
                        var tail=new List<RecipeStep>{m.Step(g),n.Step(h)};
                        if(pull>.001f)tail.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                            "倒到标记处",b.Position,RecipeAction.Pour,b.Angle,pull));
                        tail.AddRange(rest);
                        var score=gap+rng.NextDouble()*1.7-.2*(available-m.Price-n.Price);
                        result.Add((a,b,goal,tail.ToArray(),score));
                    }
                }
            }
        }
        return result.OrderBy(t=>t.Item5).Take(4).Select(t=>(t.Item1,t.Item2,t.Item3,t.Item4)).ToList();
    }

    // Fit the neighborhood of an ordinary purchase, not all controls
    // between two distant portals. A small draw may replace a deflection
    // supplied by a more expensive ingredient.
    private void ReplaceInside(RecipePlan plan,List<Prefix> anchors,Dictionary<string,Material> index,
        Random rng,double bound,Func<bool> stop)
    {
        var steps=plan.Steps;
        var trials=new List<(int edit,Prefix end,Material m,float grind,double rank)>();
        foreach(var a in anchors)
        {
            int i=a.Steps.Length;
            if(i>=steps.Count)continue;
            var x=steps[i];
            if(x.Action!=RecipeAction.Ingredient || x.QueueOnly || !x.StirToEnd ||
                x.IsTeleportation || x.ExpectedPosition is not {} at)continue;
            double budget=index[x.IngredientId].Price+bound-plan.MaterialCost!.Added;
            foreach(var m in _materials)
            {
                if(m.Price>=budget-.00001)break;
                if(m.Path.Definition.IsTeleportation)continue;
                float grind=Project(m.Path,at-a.Position);
                float gap=m.Path.EndAtGrind(grind).DistanceTo(at-a.Position);
                if(gap>3)continue;
                foreach(var b in anchors)
                {
                    if(b.Steps.Length<=i || b.Depth>a.Depth+3)continue;
                    trials.Add((i,b,m,grind,gap+rng.NextDouble()*2-.15*(budget-m.Price)));
                }
            }
        }
        foreach(var t in trials.OrderBy(p=>p.rank).Take(15))
        {
            Check();
            if(stop())return;
            var route=steps.Take(steps.Count-1).ToList();
            var g=rng.Next(3)==0 ? 1 : t.grind;
            route[t.edit]=t.m.Step(g);
            int mark=t.end.Steps.Length;
            if(rng.Next(2)==0 && route[t.edit+1].Action!=RecipeAction.Pour)
            {
                route.Insert(t.edit+1,new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                    "倒到标记处",steps[t.edit].ExpectedPosition,RecipeAction.Pour,steps[t.edit].ExpectedAngle,.08f));
                mark++;
            }
            int frozen=Math.Max(0,t.edit-rng.Next(2,9));
            _stats.CorridorReplays++;
            if(!Fit(route.ToArray(),index,mark,rng,false,t.end.Position,true,frozen) || _hit==null)continue;
            bool won=PublishWaveHit(_hit);
            _hit=null;
            if(won){_stats.CorridorWins++;return;}
        }
    }

    // Intersection of a forward stroke AB and a reflected terminal contour
    // Q - C(t). Fractions interpolate arc lengths on both sampled segments.
    internal static bool CrossSegments(Point2 a,Point2 b,Point2 c,Point2 d,out float f,out float g)
    {
        var u=b-a;
        var v=d-c;
        var det=Point2.Cross(u,v);
        if(Math.Abs(det)<1e-9f){f=g=0;return false;}
        f=Point2.Cross(c-a,v)/det;
        g=Point2.Cross(c-a,u)/det;
        return f>=0 && f<=1 && g>=0 && g<=1;
    }

    internal sealed partial class Tide
    {
        private readonly Corridor? _corridor;
        private readonly struct ReturnEdge
        {
            internal readonly Material Item;
            internal readonly Point2 A,B;
            internal readonly float Start,End;
            internal ReturnEdge(Material item,Point2 a,Point2 b,float start,float end)
            { Item=item; A=a; B=b; Start=start; End=end; }
        }

        private Dictionary<(int,int),List<ReturnEdge>>? _reverse;
        private static int Bin(float x)=>(int)MathF.Floor(x*4);

        private void BuildReverse()
        {
            _reverse=new Dictionary<(int,int),List<ReturnEdge>>();
            int cells=0;
            var extra=.1f+Noise()*2.9f;
            foreach(var m in _choices)
            {
                _s.Check();
                if(m.Price+_anchor!.Cost>=_limit)break;
                var path=m.Path.Full;
                float min=_corridor!.Interior ? path.Length*m.Path.Definition.UngroundFraction : .02f;
                for(int k=0;k<2;k++)
                {
                    var exit=_target+_s._axis*(k*extra);
                    if(k>0 && !CanPour(exit,1))continue;
                    for(int i=path.FirstAfter(min,true);i<path.Points.Count;i++)
                    {
                        float start=Math.Max(min,path.ArcAt(i-1)),end=path.ArcAt(i);
                        if(end<=start)continue;
                        var a=exit-path.AtDistance(start);
                        var b=exit-path.Points[i];
                        var edge=new ReturnEdge(m,a,b,start,end);
                        for(int x=Bin(Math.Min(a.X,b.X));x<=Bin(Math.Max(a.X,b.X));x++)
                        for(int y=Bin(Math.Min(a.Y,b.Y));y<=Bin(Math.Max(a.Y,b.Y));y++)
                        {
                            if(++cells>Math.Min(120000,_capacity))return;
                            if(!_reverse.TryGetValue((x,y),out var list))_reverse[(x,y)]=list=new();
                            list.Add(edge);
                        }
                    }
                }
            }
        }
        private void CrossBack(State n,Material? forward,RecipeAction action,float turn,
            float start,float old,float end,float min,Point2 a,Point2 b,float hp,float low)
        {
            if(_matches>=96)return;
            bool buy=action==RecipeAction.Ingredient;
            double spent=n.Spent+(buy?forward!.Price:0);
            if(_choices.Length==0 || spent+_choices[0].Price>=_limit)return;
            for(int x=Bin(Math.Min(a.X,b.X));x<=Bin(Math.Max(a.X,b.X));x++)
            for(int y=Bin(Math.Min(a.Y,b.Y));y<=Bin(Math.Max(a.Y,b.Y));y++)
            {
                if(!_reverse!.TryGetValue((x,y),out var list))continue;
                foreach(var e in list)
                {
                    var m=e.Item;
                    if(spent+m.Price>=_limit)break;
                    if(!CrossSegments(a,b,e.A,e.B,out var f,out var g))continue;
                    float cursor=old+f*(end-old);
                    if(cursor<min || cursor-start<.005f)continue;
                    var join=a+(b-a)*f;
                    if(Bin(join.X)!=x || Bin(join.Y)!=y)continue;
                    _used.TryGetValue(m.Id,out int taken);
                    if(taken+Used(n,m)+(buy && forward==m?1:0)>=m.Limit)continue;
                    _stats.CorridorCrossings++;
                    var h=hp;
                    var l=low;
                    if(!Move(join,cursor-old,ref h,ref l))continue;
                    float last=e.Start+(e.End-e.Start)*g;
                    if(!Follow(join,m,last,ref h,ref l))continue;
                    var goal=join+m.Path.Full.AtDistance(last);
                    if(!CanPour(goal,h))continue;
                    _matches++;
                    var mid=new State {Parent=n,At=join,Active=forward,Action=action,Travel=cursor-start,
                        Cursor=cursor,Released=true,Heading=n.Heading,Turn=turn,Depth=n.Depth+(buy?1:0),Spent=spent};
                    var final=new State {Parent=mid,At=goal,Active=m,Action=RecipeAction.Ingredient,
                        Travel=last,Cursor=last,Released=last>=m.Path.Full.Length*m.Path.Definition.UngroundFraction,
                        Heading=n.Heading,Depth=mid.Depth+1,Spent=spent+m.Price};
                    Verify(final);
                    if(_matches>=96)return;
                }
            }
        }

        private int _matches;
        private bool Follow(Point2 at,Material m,float last,ref float hp,ref float low)
        {
            int index=1;
            for(float t=0;t<last;)
            {
                float next=Math.Min(last,t+.06f);
                if(!Move(at+m.Path.Full.Advance(next,ref index),next-t,ref hp,ref low))return false;
                t=next;
            }
            return true;
        }
    }
}
