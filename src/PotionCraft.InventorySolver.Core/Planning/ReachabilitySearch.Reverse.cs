using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Diagnostics;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // For a landing at L followed by a retained contour D, every endpoint
    // is L-D(entry)+D(stop). A blind cut at a sampled entry can miss a
    // narrow crossing. Invert this equality first, then intersect earlier
    // contours with the moving entry disk. Only a full forward replay wins.
    internal sealed class Crossing
    {
        internal readonly VortexDefinition Portal;
        internal readonly float Arc;
        internal readonly Crossing? Next;
        internal Crossing(VortexDefinition portal,float arc,Crossing? next=null)
        { Portal=portal; Arc=arc; Next=next; }
    }

    internal static bool InsideDisk(Polyline path,Point2 center,float radius,float min,float max,
        Func<float,bool> visit)
    {
        if (min>max || radius<=0 || !path.Bounds.Expand(radius).Contains(center)) return false;
        float left=-1,right=-1;
        bool Emit()
        {
            if (left<0) return false;
            float mid=(left+right)*.5f;
            return visit(mid) || right-left>.04f && (visit(left) || visit(right)) ||
                right-left>.6f && (visit((left+mid)*.5f) || visit((mid+right)*.5f));
        }
        for (int i=1;i<path.Points.Count;i++)
        {
            var start=path.ArcAt(i-1);
            if (start>max) break;
            if (path.ArcAt(i)<min) continue;
            var length=path.ArcAt(i)-start;
            if (length<1e-6f) continue;
            var unit=(path.Points[i]-path.Points[i-1])/length;
            var v=center-path.Points[i-1];
            var side=Point2.Cross(unit,v);
            var disc=radius*radius-side*side;
            if (disc<0) continue;
            var half=MathF.Sqrt(disc);
            var middle=start+Point2.Dot(v,unit);
            var a=Math.Max(Math.Max(min,start),middle-half);
            var b=Math.Min(Math.Min(max,path.ArcAt(i)),middle+half);
            if (b<a) continue;
            if (a>right+.0001f)
            {
                if (Emit()) return true;
                left=a;
            }
            right=b;
        }
        return Emit();
    }

    private void ReversePortals(Prefix root,Material m,double seconds)
    {
        if (m.Path.Definition.IsTeleportation || !CanAdd(root.Used,m,root.Cost) ||
            _world.Map.Vortexes.Count==0) return;
        var stopwatch=Stopwatch.StartNew();
        var pool=_lane.Shared.Pool!;
        var path=m.Path.Full;
        var reverse=PourRayTrack.Build(m.Path,_axis*(-1),partial:true);
        var cost=root.Cost+m.Price;
        var solos=_order.TerminalMaterialsSatisfied(root.Used.Add(m.Id));
        var allowPair=root.Depth+2<=_options.MaxIngredients;
        var probes=new HashSet<(VortexDefinition,int,int)>();
        bool Stop()
        {
            Check();
            return stopwatch.Elapsed.TotalSeconds>=seconds ||
                !WorthTrying(root.Depth+1,cost,pool);
        }
        foreach (var v in _world.Map.Vortexes)
        {
            if (Stop()) return;
            var delta=_target-v.ExitCenter;
            var x=Point2.Dot(_axis,delta);
            var y=Point2.Cross(_axis,delta);
            if (!reverse.Overlaps(m.Terminal,x,y,.0001f)) continue;
            reverse.Visit(m.Terminal,x,y,0,(s,t)=>
            {
                if (s<=.01f || t<s+.02f || !probes.Add((v,(int)(s*10),(int)(t*3)))) return false;
                _stats.GeometryIntersections++;
                var end=v.ExitCenter+path.AtDistance(t)-path.AtDistance(s);
                if (RayGap(end)>.001f) return false;
                var seen=new HashSet<(VortexDefinition,int)>();
                return Enter(new Crossing(v,s),t,end,seen);
            },Stop);
        }

        bool Enter(Crossing link,float last,Point2 end,HashSet<(VortexDefinition,int)> seen)
        {
            if (Stop()) return true;
            if (!seen.Add((link.Portal,(int)(link.Arc*6)))) return false;
            var center=link.Portal.ColliderCenter-path.AtDistance(link.Arc);
            var radius=link.Portal.ColliderRadius+_world.Physics.Radius-.035f;
            _stats.ReverseWindows++;
            _lane.Shared.Windows.Add(new Arrivals.Window(m,link,center,radius,last,end));
            var need=center-root.Position-_world.Physics.Offset.Rotate(root.Angle);
            if (solos && need.Length<=radius && Attempt(root,link,last,end)) return true;
            if (allowPair)
            foreach (var a in _materials)
            {
                if (!WorthTrying(root.Depth+2,cost+a.Price,pool)) break;
                if (!a.Path.Full.Bounds.Expand(radius).Contains(need) ||
                    !CanAdd(root.Used,a,root.Cost)) continue;
                var used=root.Used.Add(a.Id);
                if (!CanAdd(used,m,root.Cost+a.Price) || !_order.TerminalMaterialsSatisfied(used.Add(m.Id))) continue;
                var contour=a.Path.Full;
                bool won=false;
                InsideDisk(contour,need,radius,contour.Length*a.Path.Definition.UngroundFraction,contour.Length,
                    arc=>
                    {
                        if (Stop()) return true;
                        var pivot=Advance(root,a,a.Path.GrindAtArc(arc));
                        if (pivot!=null) won=Attempt(pivot,link,last,end);
                        return won;
                    });
                if (won && !WorthTrying(root.Depth+1,cost,pool)) return true;
            }
            // Every predecessor uses a strictly earlier arclength. No fixed
            // cap on the number of portal transitions, no zero-length loops.
            foreach (var earlier in _world.Map.Vortexes)
            {
                if (earlier==link.Portal || link.Arc<.08f) continue;
                var wanted=earlier.ExitCenter-center;
                if (!path.Bounds.Expand(radius).Contains(wanted)) continue;
                if (InsideDisk(path,wanted,radius,.01f,link.Arc-.06f,arc=>
                    Enter(new Crossing(earlier,arc,link),last,end,seen))) return true;
            }
            return false;
        }

        bool Attempt(Prefix node,Crossing first,float stop,Point2 end) =>
            CompleteCrossing(node,m,first,stop,end);
    }

    private bool CompleteCrossing(Prefix node,Material m,Crossing first,float stop,Point2 end,Backward? tail=null)
    {
        var path=m.Path.Full;
        var steps=new List<RecipeStep>(node.Steps);
        var position=node.Position;
        float cursor=0;
        var angle=node.Angle;
        for (Crossing? link=first;link!=null;link=link.Next)
        {
            var add=cursor==0;
            position+=path.AtDistance(link.Arc)-path.AtDistance(cursor);
            var grind=tail==null ? 1 : m.Path.GrindAtArc(stop);
            steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,add?grind:0,"搅至漩涡入口",position,
                add?RecipeAction.Ingredient:RecipeAction.Stir,angle,link.Arc-cursor,stirToEnd:false));
            steps.Add(PortalStep(link.Portal,angle));
            position=link.Portal.ExitCenter;
            cursor=link.Arc;
        }
        steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,0,tail==null ? "搅至药效延长线" : "搅完剩余路径",end,
            RecipeAction.Stir,angle,stop-cursor,tail!=null || stop>=path.Length-.002f));
        if (tail!=null)
        {
            end+=_target-tail.Start;
            for (var part=tail;part?.Item!=null;part=part.Next) steps.Add(part.Item.Step(part.Grind));
        }
        _stats.ReverseAttempts++;
        if (!Finish(steps.ToArray(),end,angle)) return false;
        if (_hit!=null && PublishWaveHit(_hit))
        {
            _stats.ReverseWins++;
            if (tail!=null) _stats.BridgeWins++;
        }
        _hit=null;
        _stats.GeometrySolved=true;
        return true;
    }

    // This index is allocated for one request. Each cell stores a small
    // immutable snapshot so the forward workers can probe without locking.
    internal sealed class Arrivals
    {
        internal sealed class Window
        {
            internal readonly Material M;
            internal readonly Crossing Link;
            internal readonly Point2 Center,End;
            internal readonly float Radius,Stop;
            internal readonly Backward? Tail;
            internal double Price => M.Price+(Tail?.Price ?? 0);
            internal Window(Material m,Crossing link,Point2 center,float radius,float stop,Point2 end,Backward? tail=null)
            { M=m; Link=link; Center=center; Radius=radius; Stop=stop; End=end; Tail=tail; }
        }
        private sealed class Cell { internal Window[] Entries=Array.Empty<Window>(); }
        private readonly ConcurrentDictionary<(int,int),Cell> _cells=new();
        private static int Bin(float v) => (int)MathF.Floor(v/3);
        internal Window[] At(Point2 p) => _cells.TryGetValue((Bin(p.X),Bin(p.Y)),out var cell) ?
            Volatile.Read(ref cell.Entries) : Array.Empty<Window>();
        internal void Add(Window item)
        {
            var p=item.Center;
            var r=item.Radius;
            for (int x=Bin(p.X-r);x<=Bin(p.X+r);x++)
            for (int y=Bin(p.Y-r);y<=Bin(p.Y+r);y++)
            {
                var cell=_cells.GetOrAdd((x,y),_=>new Cell());
                lock (cell)
                {
                    var list=cell.Entries;
                    int at=0;
                    bool duplicate=false;
                    foreach (var old in list)
                    {
                        if (old.Price<=item.Price) at++;
                        if (old.M==item.M && old.Price<=item.Price && old.Link.Portal==item.Link.Portal &&
                            Math.Abs(item.Link.Arc-old.Link.Arc)<.48f &&
                            old.Link.Next?.Portal==item.Link.Next?.Portal)
                        { duplicate=true; break; }
                    }
                    if (duplicate || at>=32) continue;
                    var fresh=new Window[Math.Min(32,list.Length+1)];
                    Array.Copy(list,fresh,at);
                    fresh[at]=item;
                    Array.Copy(list,at,fresh,at+1,fresh.Length-at-1);
                    Volatile.Write(ref cell.Entries,fresh);
                }
            }
        }
    }

    private void Arrive(Prefix node)
    {
        if (node.Tail!=null || node.Depth>=_options.MaxIngredients) return;
        var position=node.Position+_world.Physics.Offset.Rotate(node.Angle);
        Connect(_lane.Shared.Windows.At(position));
        Connect(_lane.Shared.Links.At(position));

        void Connect(Arrivals.Window[] options)
        {
            int trials=0;
            foreach (var ticket in options)
            {
                var m=ticket.M;
                int depth=node.Depth+1+(ticket.Tail?.Depth ?? 0);
                if (depth>_options.MaxIngredients) continue;
                var lower = _lane.Shared.Floor?.RotationCost(node.Angle) ?? 0;
                if (!WorthTrying(depth,node.Cost+ticket.Price+lower,_lane.Shared.Pool!)) continue;
                if (position.DistanceTo(ticket.Center)>ticket.Radius || !CanAdd(node.Used,m,node.Cost) ||
                    ticket.Tail==null && !_order.TerminalMaterialsSatisfied(node.Used.Add(m.Id))) continue;
                Check();
                if (ticket.Tail!=null) _stats.BridgeAttempts++;
                if (CompleteCrossing(node,m,ticket.Link,ticket.Stop,ticket.End,ticket.Tail) || ++trials>=3) return;
            }
        }
    }
}
