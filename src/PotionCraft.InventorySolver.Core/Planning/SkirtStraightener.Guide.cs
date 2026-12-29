using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtStraightener
{
    private readonly struct Mark
    {
        internal readonly Point2 At;
        internal readonly VortexDefinition? Jump;
        internal readonly Point2 After;
        internal readonly float Radians;
        internal Mark(Point2 at, VortexDefinition? jump = null, float radians=0, Point2 after=default)
        { At=at; Jump=jump; Radians=radians; After=jump==null ? at : after; }
    }

    // A guide is only a geometric suggestion. None of the grid samples or
    // relaxed portal costs can certify a recipe or rule out other searches.
    private sealed partial class Guide
    {
        private readonly WorldSnapshot _world;
        private readonly PhysicsSettings _physics;
        private readonly Point2 _start, _target;
        private readonly float _budget;
        private readonly Func<bool> _expired;
        private readonly BrewingSimulator _sim;
        private readonly IReadOnlyList<VortexDefinition> _gates;
        private readonly float[] _after;
        private readonly List<ZoneShape> _nearby=new();
        internal bool Mud { get; private set; }
        internal Guide(SearchRequest request, float budget, Func<bool> expired, BrewingSimulator sim)
        {
            _world=request.World;
            _physics=_world.Physics;
            foreach (var z in _world.Map.Zones)
                if (z.Kind==ZoneKind.Swamp) { Mud=true; break; }
            _start=request.Snapshot.Brew!.Position;
            _target=request.Target.Position;
            _budget=budget;
            _expired=expired;
            _sim=sim;
            _gates=request.AllowVortex ? _world.Map.Vortexes : Array.Empty<VortexDefinition>();
            // Relax entry disks backwards from the goal. A jump costs no
            // paid arc. The spiral itself still has to survive in replay.
            _after=new float[_gates.Count];
            for (int i=0;i<_after.Length;i++) _after[i]=_gates[i].ExitCenter.DistanceTo(_target);
            for (int pass=0;pass<_after.Length && !_expired();pass++)
            {
                bool changed=false;
                for (int i=0;i<_after.Length;i++)
                {
                    var distance=Left(_gates[i].ExitCenter);
                    if (distance>=_after[i]) continue;
                    _after[i]=distance;
                    changed=true;
                }
                if (!changed) break;
            }
        }

        private float Left(Point2 p)
        {
            var best=p.DistanceTo(_target);
            for (int i=0;i<_after.Length;i++)
            {
                if (_after[i]>=best) continue;
                var g=_gates[i];
                var gap=p.DistanceTo(g.ColliderCenter)-g.ColliderRadius-_physics.Radius;
                best=Math.Min(best,_after[i]+Math.Max(0,gap));
            }
            return best;
        }

        private sealed class Cell
        {
            internal readonly Point2 At;
            internal readonly bool Blocked, Swamp;
            internal readonly float Rate;
            internal float Best=float.PositiveInfinity, Health;
            internal bool Closed;
            internal Cell(Point2 at, bool blocked, bool swamp, float rate)
            { At=at; Blocked=blocked; Swamp=swamp; Rate=rate; }
        }

        private Cell Sample(Point2 at, float margin)
        {
            var r=_physics.Radius+margin;
            bool blocked=!_world.Map.Bounds.Contains(at,r), strong=false, weak=false, heal=false, swamp=false;
            _world.SpatialIndex.Query(Bounds2.Segment(at,at).Expand(r+_physics.Clearance),_nearby);
            foreach (var z in _nearby)
            {
                if (z.Kind==ZoneKind.Excluded || z.Kind==ZoneKind.ForcefieldEdge)
                    blocked|=z.IntersectsCircle(at,r+_physics.Clearance);
                else if (z.Kind==ZoneKind.Strong) strong|=z.IntersectsCircle(at,r);
                else if (z.Kind==ZoneKind.Weak) weak|=z.IntersectsCircle(at,r);
                else if (z.Kind==ZoneKind.Heal) heal|=z.IntersectsCircle(at,_physics.Radius);
                else if (z.Kind==ZoneKind.Swamp) swamp|=z.IntersectsCircle(at,r);
            }
            var rate=strong ? _physics.Strong : weak ? _physics.Weak : 0;
            if (heal) rate+=_physics.Heal;
            else if (!strong && !weak) rate=_physics.InstantRegeneration ? float.PositiveInfinity : _physics.Regeneration;
            return new Cell(at,blocked,swamp,rate);
        }

        private sealed class Node
        {
            internal readonly Cell Cell;
            internal readonly int X,Y;
            internal readonly float Cost, Health;
            internal readonly Node? Prior;
            internal readonly VortexDefinition? Jump;
            internal readonly float Radians;
            internal Node(Cell cell,int x,int y,float cost,float health,Node? prior,VortexDefinition? jump=null,float radians=0)
            { Cell=cell; X=x; Y=y; Cost=cost; Health=health; Prior=prior; Jump=jump; Radians=radians; }
        }

        // A weighted A* over positions, keeping depleted approaches
        // distinct from recovered ones. Swamps consume more of the paid
        // path, while a bone crossing needs a sequence of health samples.
        internal List<Mark>? Find(float cell, float margin, float weight, bool useJumps,bool arcs=false,bool bridges=false,bool tight=false)
        {
            if (_expired() || Left(_start)>_budget+(arcs ? 17 : .06f)) return null;
            // Allocate only rows touched by the frontier. Limit the
            // search window even on unusually large custom maps.
            var bounds=_world.Map.Bounds;
            int width=3+(int)Math.Min(2048,Math.Ceiling((bounds.MaxX-bounds.MinX)/cell));
            int height=3+(int)Math.Min(2048,Math.Ceiling((bounds.MaxY-bounds.MinY)/cell));
            int x0=Math.Min(width-2,1+(int)MathF.Ceiling((_start.X-bounds.MinX)/cell));
            int y0=Math.Min(height-2,1+(int)MathF.Ceiling((_start.Y-bounds.MinY)/cell));
            var grid=new Cell?[height][];
            var wall=new Cell(default,true,false,0);
            Cell Tile(int x,int y)
            {
                int ix=x+x0,iy=y+y0;
                if ((uint)ix>=width || (uint)iy>=height) return wall;
                var row=grid[iy]??=new Cell?[width];
                return row[ix]??=Sample(_start+new Point2(x*cell,y*cell),margin);
            }
            var open=new MinPriorityQueue<Node>();
            var crossed=new HashSet<VortexDefinition>();
            var orbits=new HashSet<VortexDefinition>();
            bool instant=_physics.InstantRegeneration;
            float Heuristic(Point2 p) => useJumps ? Left(p) : p.DistanceTo(_target);
            var first=Tile(0,0);
            if (first.Blocked) return null;
            first.Best=0;
            open.Push(new Node(first,0,0,0,1,null),Heuristic(_start));
            int seen=0;
            while (open.TryPop(out var current,out _))
            {
                if ((++seen&127)==0 && (_expired() || seen>280000)) break;
                var here=current.Cell;
                if (here.Closed || here.Best<current.Cost) continue;
                here.Closed=true;
                var p=here.At;
                if (p.DistanceTo(_target)<cell*1.2f) return Simplify(current,tight);
                if (useJumps && current.Jump==null && _gates.Count!=0 &&
                    _world.Map.ClosestVortex(p,_physics.Radius-.055f) is {} g)
                {
                    void Land(Point2 at,float health,float radians)
                    {
                        var exit=Sample(at,0);
                        if (exit.Blocked) return;
                        var to=at-_start;
                        open.Push(new Node(exit,(int)Math.Round(to.X/cell),(int)Math.Round(to.Y/cell),
                            current.Cost,health,current,g,radians),current.Cost+weight*Heuristic(at));
                    }
                    if (!crossed.Contains(g) && g.ExitCenter.DistanceTo(p)>.1f)
                    {
                        var move=_sim.SimulateVortex(g,p,0,current.Health,Heat(_physics),out _);
                        if (move.Success)
                        {
                            crossed.Add(g);
                            Land(g.ExitCenter,move.Health,0);
                        }
                    }
                    // Stopping the heat before teleporting can cut across
                    // an entire disk for free. Sample the first revolution.
                    if (arcs && orbits.Add(g))
                    {
                        var previous=p;
                        var hp=current.Health;
                        for (int k=1;k<32;k++)
                        {
                            float radians=MathF.PI*k/16;
                            if (!ReachabilitySearch.PredictArc(_physics.Vortex,p,g,radians,out var at,out _)) break;
                            var segment=_sim.Move(previous,at,0,hp);
                            if (!segment.Success) break;
                            previous=at;
                            hp=segment.Health;
                            Land(at,hp,radians);
                        }
                    }
                }
                for (int i=-1;i<=1;i++)
                for (int j=-1;j<=1;j++)
                {
                    if (i==0 && j==0) continue;
                    int x=current.X+i, y=current.Y+j;
                    var next=Tile(x,y);
                    if (bridges && instant && next.Rate<0)
                    {
                        // Search for the next clear point from this side
                        // of the wall, preserving even very small breaks
                        // between bones. Never reset HP inside a wall.
                        float limit=.98f*current.Health/-next.Rate;
                        while (next.Rate<0 && !next.Blocked && p.DistanceTo(next.At)<limit+cell)
                        {
                            x+=i; y+=j;
                            next=Tile(x,y);
                        }
                        if (next.Rate<0 || next.Closed || next.Blocked) continue;
                        if (p.DistanceTo(next.At)>limit)
                        {
                            var cross=_sim.Move(p,next.At,0,current.Health);
                            if (!cross.Success || cross.Minimum<.015f) continue;
                        }
                    }
                    if (next.Blocked) continue;
                    var d=p.DistanceTo(next.At);
                    var rate=next.Rate;
                    var hp=Math.Min(1,current.Health+rate*d);
                    if (hp<=(instant ? .026f : tight ? .031f : .085f)) continue;
                    var cost=current.Cost+d;
                    if (bridges && p.DistanceTo(_world.BasePosition)>cell)
                    {
                        var radial=p-_world.BasePosition;
                        float toward=Point2.Dot(p-next.At,radial)/radial.Length;
                        if (toward>0)
                            cost-=.8f*(d-Math.Abs(Point2.Cross(p-next.At,radial))/radial.Length);
                    }
                    if (next.Swamp) cost+=d*_physics.SwampPathDeletion/(1-_physics.SwampPathDeletion);
                    if (rate<0) cost+=d*(_physics.InstantRegeneration ? .045f : tight ? .025f : .17f);
                    if ((cost>=next.Best-.00001f || next.Closed) && hp<=next.Health+(instant ? .24f : .06f)) continue;
                    var h=Heuristic(next.At);
                    if (cost+h>_budget*(tight ? 1.28f : 1.18f)+(arcs ? 10 : 1)) continue;
                    next.Best=cost;
                    next.Health=hp;
                    next.Closed=false;
                    open.Push(new Node(next,x,y,cost,hp,current),cost+weight*h+.15f*(1-hp));
                }
            }
            return null;
        }

        // Remove stair steps by replaying straight chords. A shortcut that
        // spends the health needed by the next section is a poor guide,
        // especially on the wine map with distance-based regeneration.
        private List<Mark> Simplify(Node current,bool tight)
        {
            var nodes=new List<Node>();
            for (Node? n=current;n!=null;n=n.Prior) nodes.Add(n);
            nodes.Reverse();
            var result=new List<Mark>();
            int stop=0;
            float health=1;
            while (stop<nodes.Count && !_expired())
            {
                int start=stop;
                while (++stop<nodes.Count && nodes[stop].Jump==null) { }
                var jump=stop<nodes.Count ? nodes[stop] : null;
                Mark Last(Point2 at) => jump==null ? new Mark(at) : new Mark(at,jump.Jump,jump.Radians,jump.Cell.At);
                var from=nodes[start].Cell.At;
                if (jump!=null && start==stop-1) result.Add(Last(from));
                while (start+1<stop && !_expired())
                {
                    int end=stop-1;
                    for (;end>start;end--)
                    {
                        var to=jump==null && end==stop-1 ? _target : nodes[end].Cell.At;
                        var move=_sim.Move(from,to,0,health);
                        if (end>start+1 && (!move.Success || move.Minimum<=(tight ? .025f : .045f) ||
                            end+1<stop && move.Health<nodes[end].Health-.065f)) continue;
                        if (Mud && end>start+1)
                        {
                            // A shorter chord can erase more of the paid
                            // curve than the longer way around the swamp.
                            var along=_sim.StirSegment(from,to-from,0,health);
                            var extra=to.DistanceTo(along.EndPosition)/(1-_physics.SwampPathDeletion);
                            if (!along.Success || from.DistanceTo(to)+extra>nodes[end].Cost-nodes[start].Cost+.03f)
                                continue;
                        }
                        result.Add(end==stop-1 ? Last(to) : new Mark(to));
                        from=to;
                        health=move.Success ? move.Health : nodes[end].Health;
                        break;
                    }
                    start=end;
                }
                if (stop<nodes.Count) health=nodes[stop].Health;
            }
            if (result.Count==0 || result[^1].Jump!=null) result.Add(new Mark(_target));
            return result;
        }

        // Move an intermediate stop between lattice points. Keep enough
        // health on *both* sides. An intermediate turn in a swirl can be
        // moved along its entry rim and released at a different angle.
        internal List<Mark> Tighten(List<Mark> source)
        {
            var result=new List<Mark>(source);
            for (int pass=0;pass<2;pass++)
            for (int j=0;j+1<result.Count && !_expired();j++)
            {
                int i=pass==0 ? j : result.Count-2-j;
                var a=i==0 ? _start : result[i-1].After;
                var b=result[i+1].At;
                var m=result[i];
                var best=float.PositiveInfinity;
                void Test(Mark mark)
                {
                    float d=a.DistanceTo(mark.At)+mark.After.DistanceTo(b);
                    if (d>=best+.118f || mark.At.DistanceTo(a)<.03f || b.DistanceTo(mark.After)<.03f) return;
                    var first=_sim.Move(a,mark.At,0,1);
                    if (!first.Success || first.Minimum<.032f) return;
                    var second=_sim.Move(mark.After,b,0,mark.Jump==null ? first.Health : 1);
                    if (!second.Success || second.Minimum<.032f) return;
                    var score=d-.9f*Math.Min(.13f,Math.Min(first.Minimum,second.Minimum));
                    if (score>=best) return;
                    best=score;
                    result[i]=mark;
                }
                Test(m);
                if (m.Jump is {} g)
                {
                    var unit=m.At-g.ColliderCenter;
                    if (unit.Length<.1f) continue;
                    float reach=g.ColliderRadius+_physics.Radius-.025f;
                    unit*=reach/unit.Length;
                    for (int k=-5;k<=5;k++)
                    {
                        var at=g.ColliderCenter+unit.Rotate(k*(pass==0?5:1.5f));
                        if (m.Radians==0) Test(new Mark(at,g,0,g.ExitCenter));
                        else for (int l=-4;l<=4;l++)
                        {
                            float theta=m.Radians+l*(pass==0 ? .13f : .04f);
                            if (theta>.1f && ReachabilitySearch.PredictArc(_physics.Vortex,at,g,theta,out var exit,out _))
                                Test(new Mark(at,g,theta,exit));
                        }
                    }
                }
                else
                {
                    var d=new Point2(pass==0 ? .24f : .065f,0);
                    for (int k=0;k<16;k++) Test(new Mark(m.At+d.Rotate(k*22.5f)));
                }
            }
            return result;
        }
    }
}
