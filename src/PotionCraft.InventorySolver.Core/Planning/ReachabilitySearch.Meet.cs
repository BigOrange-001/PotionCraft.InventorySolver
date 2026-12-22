using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A suffix translated along the goal ray can be reached by an entire
    // family of prefixes. The reverse side keeps only the shape and price.
    // It cannot prove health, stock, collisions or rotations after translation.
    internal sealed class Backward
    {
        internal readonly Point2 Start;
        internal readonly Material? Item;
        internal readonly float Grind;
        internal readonly Backward? Next;
        internal readonly int Depth;
        internal readonly double Price;
        internal Backward(Point2 start,Material? item=null,float grind=0,Backward? next=null)
        {
            Start=start; Item=item; Grind=grind; Next=next;
            Depth=next==null ? 0 : next.Depth+1;
            Price=(next?.Price ?? 0)+(item?.Price ?? 0);
        }
    }

    internal sealed class SuffixField
    {
        private readonly Dictionary<(int,int),List<Backward>> _cells=new();
        private static int Bin(float value)=>(int)MathF.Floor(value/4);
        internal IReadOnlyList<Backward>? At(Point2 p) =>
            _cells.TryGetValue((Bin(p.X),Bin(p.Y)),out var list) ? list : null;

        internal readonly List<Backward> Ends=new();
        internal (Material item,PourRayTrack reverse)[] Reversed;
        internal int Current;

        internal SuffixField(ReachabilitySearch q)
        {
            var target=q._target;
            var source=q._request.Snapshot.Brew!.Position;
            var items=q._materials.Take(22).ToArray();
            Reversed=items.Where(m=>!m.Path.Definition.IsTeleportation)
                .Select(m=>(m,PourRayTrack.Build(m.Path,q._axis*(-1),partial:true))).ToArray();
            var open=new MinPriorityQueue<Backward>();
            var visited=new HashSet<(int,int)>();
            var range=target.DistanceTo(source);
            int quota=Math.Min(2300,q._options.MemoryMiB*3);
            int count=0;
            void Grow(Backward node)
            {
                if (node.Depth>=q._options.MaxIngredients-1) return;
                var d=node.Start-source;
                foreach (var m in items)
                {
                    var path=m.Path;
                    var aim=Project(path,d);
                    var before=1e9f;
                    foreach (var g in new[]{1,aim,0,.5f})
                    {
                        if (Math.Abs(g-before)<.01f) continue;
                        before=g;
                        var v=path.EndAtGrind(g);
                        var p=node.Start-v;
                        if (v.Length<.8f || p.DistanceTo(source)>range+4 ||
                            Point2.Dot(target-p,q._axis)<-3) continue;
                        var state=new Backward(p,m,g,node);
                        if (open.Count>quota*24) open.KeepBest(quota*12);
                        var cost=state.Price;
                        var score=(float)cost+1.32f*p.DistanceTo(source);
                        open.Push(state,score,cost);
                    }
                }
            }
            Grow(new Backward(target));
            while (count<quota && open.TryPop(out var next,out _))
            {
                q.Check();
                var p=next.Start;
                var key=((int)MathF.Floor(p.X*1.65f),(int)MathF.Floor(p.Y*1.65f));
                if (visited.Contains(key) || !q._sim.InitialPositionAllowed(p)) continue;
                var m=next.Item!;
                var path=m.Path.AtGrind(next.Grind);
                if (!m.Path.Definition.IsTeleportation &&
                    !RecipeReplay.Stir(q._world.Physics,q._sim,p,path,q._world.BaseAngle,1,q.Check).Success) continue;
                visited.Add(key);
                Ends.Add(next);
                count++;
                for (int x=Bin(p.X-10);x<=Bin(p.X+10);x++)
                for (int y=Bin(p.Y-10);y<=Bin(p.Y+10);y++)
                {
                    if (!_cells.TryGetValue((x,y),out var list)) _cells.Add((x,y),list=new List<Backward>());
                    list.Add(next);
                }
                Grow(next);
            }
            foreach (var list in _cells.Values)
                list.Sort((a,b)=>a.Price.CompareTo(b.Price));
        }
    }

    private SuffixField? ReverseField()
    {
        if (_materials.Length<2 || _options.MaxIngredients<3 || _options.BudgetSeconds<1 ||
            _lane.Count>1 && _lane.Index%6!=4 && _lane.Index%7!=2) return null;
        var shared=_lane.Shared;
        lock (shared.ReverseGate)
        {
            Check();
            return shared.Reverse ??= new SuffixField(this);
        }
    }

    // Solve an unknown pair of cuts around a jump, including fixed
    // downstream ingredients. At the jump, the whole prefix becomes a
    // disk of eligible positions, independent of the exact landing ray.
    private void InvertSuffixes(SuffixField table)
    {
        if (!_request.AllowVortex || _world.Map.Vortexes.Count==0) return;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var budget=Math.Min(.19,_options.BudgetSeconds*.055);
        var pool=_lane.Shared.Pool!;
        while (clock.Elapsed.TotalSeconds<budget)
        {
            Check();
            int slot=System.Threading.Interlocked.Increment(ref table.Current)-1;
            if (slot>=table.Ends.Count) break;
            var tail=table.Ends[slot];
            foreach (var v in _world.Map.Vortexes)
            {
                var delta=tail.Start-v.ExitCenter;
                var x=Point2.Dot(_axis,delta);
                var y=Point2.Cross(_axis,delta);
                if (x>14 || Math.Abs(y)>14 || x< -14) continue;
                foreach (var (item,reverse) in table.Reversed)
                {
                    if (!WorthTrying(tail.Depth+1,tail.Price+item.Price,pool)) break;
                    if (!reverse.Overlaps(item.Track,x,y,.0001f)) continue;
                    var path=item.Path.Full;
                    var radius=v.ColliderRadius+_world.Physics.Radius-.04f;
                    int found=0;
                    int visits=0;
                    float prior=-1;
                    bool Stop() => found>=5 || visits++>900;
                    reverse.Visit(item.Track,x,y,0,(s,t)=>
                    {
                        if (s<.02f || t<s+.025f || Math.Abs(prior-s)<.4f) return false;
                        var end=v.ExitCenter+path.AtDistance(t)-path.AtDistance(s);
                        if (RayGap(end+(_target-tail.Start))>.001f) return false;
                        var center=v.ColliderCenter-path.AtDistance(s);
                        _lane.Shared.Links.Add(new Arrivals.Window(item,new Crossing(v,s),center,radius,t,end,tail));
                        _stats.ReverseWindows++;
                        prior=s;
                        return ++found>=5;
                    },Stop);
                }
            }
        }
    }

    private void Bridge(Prefix node,SuffixField reverse,Material[] choices)
    {
        var remainder=node.Tail;
        if (remainder!=null && Math.Abs(remainder.Rotation)>.00001f) return;
        var start=node.Position;
        if (remainder!=null)
        {
            start-=remainder.Oriented.AtDistance(remainder.Cursor);
            choices=new[]{remainder.Material};
        }
        var list=reverse.At(node.Position);
        if (list==null || list.Count==0) return;
        var pool=_lane.Shared.Pool!;
        var cap=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        var bound=pool.GoalGold(_goal,cap);
        var tries=0;
        int offset=(_lane.Index*13+_lane.Work!.Expanded*19)%Math.Min(160,list.Count);
        for (int k=0;k<Math.Min(list.Count,56);k++)
        {
            Check();
            var tail=list[(offset+k)%list.Count];
            int count=node.Depth+tail.Depth+(remainder==null ? 1 : 0);
            var spent=node.Cost+tail.Price;
            if (count>cap || spent+(remainder==null ? choices[0].Price : 0)>=bound) continue;
            var delta=tail.Start-start;
            if (delta.Length>11) continue;
            var x=Point2.Dot(_axis,delta);
            var y=Point2.Cross(_axis,delta);
            foreach (var item in choices)
            {
                if (spent+(remainder==null ? item.Price : 0)+1e-6>=bound) break;
                if (!item.Track.Overlaps(PourRayTrack.Zero,x,y,.0001f) ||
                    remainder==null && !CanAdd(node.Used,item,node.Cost)) continue;
                var hits=0;
                bool Stop() { Check(); return hits>=3 || tries>=14; }
                item.Track.Visit(PourRayTrack.Zero,x,y,0,(arc,_) =>
                {
                    if (Stop()) return true;
                    if (remainder!=null && arc<remainder.Cursor+.01f) return false;
                    var grind=item.Path.GrindAtArc(arc);
                    var end=start+item.Path.EndAtGrind(grind)+(_target-tail.Start);
                    if (RayGap(end)>.056f) return false;
                    hits++; tries++;
                    _stats.BridgeAttempts++;
                    var prefix=node.Steps;
                    var steps=new RecipeStep[tail.Depth+(remainder==null ? 1 : 0)];
                    int i=0;
                    if (remainder==null) steps[i++]=item.Step(grind);
                    else
                    {
                        var reached=AdvanceTail(new Edge(node,null,0,default,null,arc,0,false));
                        if (reached==null) return false;
                        prefix=reached.Steps;
                        end=reached.Position+(_target-tail.Start);
                    }
                    for (var part=tail;part?.Item!=null;part=part.Next)
                        steps[i++]=part.Item.Step(part.Grind);
                    if (!Finish(Append(prefix,steps),end,node.Angle)) return false;
                    Publish();
                    _stats.BridgeWins++;
                    bound=pool.GoalGold(_goal,cap);
                    return true;
                },Stop);
                if (tries>=14) return;
            }
        }
    }
}
