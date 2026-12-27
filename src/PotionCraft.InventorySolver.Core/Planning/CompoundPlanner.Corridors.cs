using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // A relaxed graph local to this pot. Its currency is gold. Neither
        // rasterized walls nor the optimistic transfer through a vortex are
        // proofs of reachability. They never enter a bound or a replay.
        internal sealed class Corridors
        {
            private readonly MapObstacleGrid _grid;
            private readonly FreeMotionAtlas _motion;
            private readonly Point2[] _sources;
            private readonly float[][] _forward, _back;
            private readonly int[][] _next;
            private readonly int _cells;
            private readonly VortexDefinition[] _gates;
            private static readonly (int x,int y)[] Compass =
                { (1,0),(1,1),(0,1),(-1,1),(-1,0),(-1,-1),(0,-1),(1,-1) };

            private Corridors(EffectTour tour, EffectGoal[] goals)
            {
                _motion = tour._world.Motion;
                _grid = _motion.Grid;
                _cells = _grid.CellCount;
                _gates = tour._gates;
                _sources = goals.Select(g => g.Target.Position).Append(tour._request.Snapshot.Brew!.Position).ToArray();
                _forward = new float[_sources.Length][];
                _back = new float[goals.Length][];
                _next = new int[goals.Length][];
            }

            private int Cell(Point2 p) => _motion.Cell(p);

            internal int Source(Point2 p)
            {
                int best = 0;
                for (int i = 1; i < _sources.Length; ++i)
                    if (_sources[i].DistanceTo(p) < _sources[best].DistanceTo(p)) best = i;
                return best;
            }

            internal float Price(int goal, Point2 at)
            {
                int cell = Cell(at);
                return cell < 0 ? float.PositiveInfinity : _back[goal][cell];
            }

            internal float Through(int start, int goal, int gate)
            {
                int hub = 2*_cells + gate;
                int flight=hub+_gates.Length;
                return Math.Min(_forward[start][hub] + _back[goal][hub],
                    _forward[start][flight] + _back[goal][flight]);
            }

            // Stop at a portal's entrance, never aim a stir through its jump.
            internal Point2 Aim(int goal, Point2 at, float reach) =>
                Aim(_next[goal],_sources[goal],at,reach);

            private Point2 Aim(int[] route,Point2 target,Point2 at,float reach)
            {
                int i = Cell(at);
                if (i < 0) return target;
                var p = at;
                for (int n = 0; n < 48; ++n)
                {
                    i = route[i];
                    if (i < 0) return target;
                    if (i >= 2*_cells) return _gates[(i-2*_cells)%_gates.Length].ColliderCenter;
                    p = _motion.Centre(i%_cells);
                    if (p.DistanceTo(at) >= reach) break;
                }
                return p;
            }

            // The reverse field has already discounted this draw. Its endpoints
            // can have identical prices, so comparing their prices loses the move.
            internal bool TryDraw(int goal, Point2 from, out Point2 to)
            {
                to = from;
                int start = Cell(from);
                if (start < 0) return false;
                int end = _next[goal][start] - _cells;
                if ((uint)end >= _cells || start == end) return false;
                var ray = _motion.Origin - from;
                float length = ray.Length;
                if (length < .25f) return false;
                var unit = ray / length;
                float pull = Math.Min(length, Point2.Dot(_motion.Centre(end) - from, unit));
                if (pull <= .25f) return false;
                to = from + unit * pull;
                return true;
            }

            private float[] _cost=null!;
            private FreeMotionAtlas.Rays _rays=null!;
            private bool Flood(IEnumerable<int> starts,bool reverse,Dictionary<int,List<int>> edges,
                Func<bool> stop,out float[] fare,out int[]? route)
            {
                var grid=_grid;
                int cells=_cells, w=grid.Width, transit=2*(cells+_gates.Length);
                var rays=_rays;
                var cost=_cost;
                int size=transit+rays.Cell.Length;
                var distance=fare=new float[size];
                var next=route=reverse ? new int[size] : null;
                if (next!=null) Array.Fill(next,-1);
                Array.Fill(distance,float.PositiveInfinity);
                var queue=new MinPriorityQueue<int>();
                foreach (int start in starts)
                {
                    distance[start]=0;
                    queue.Push(start,0);
                }
                int work = 0;
                while (queue.TryPop(out var i,out var d))
                {
                    if ((++work & 1023) == 0 && stop()) return false;
                    if (d > distance[i]) continue;
                    void Improve(int j, float value)
                    {
                        if (value >= distance[j]) return;
                        distance[j] = value;
                        // Store a whole inward pull as one waypoint. The
                        // predecessor of a transit node is already final
                        // when popped, so a long ray cannot use up Aim's
                        // lookahead or hide the next portal entrance.
                        if (next != null) next[j] = i>=transit ? next[i] : i;
                        queue.Push(j,value);
                    }
                    if (edges.TryGetValue(i,out var links))
                        foreach (var j in links) Improve(j,d);
                    if(i>=transit)
                    {
                        int node=i-transit;
                        Improve((reverse ? 0 : cells)+rays.Cell[node],d);
                        int other=reverse ? rays.Outward[node] : rays.Inward[node];
                        if(other>=0) Improve(transit+other,d);
                        continue;
                    }
                    if (i>=2*cells) continue;
                    if (!reverse && i<cells)
                    {
                        Improve(i+cells,d);
                        for(int k=rays.Head[i];k>=0;k=rays.Sibling[k]) Improve(transit+k,d);
                        continue;
                    }
                    if (reverse && i>=cells)
                    {
                        int a=i-cells;
                        Improve(a,d);
                        for(int k=rays.Head[a];k>=0;k=rays.Sibling[k]) Improve(transit+k,d);
                        continue;
                    }
                    int at=i%cells;
                    for (int k = 0; k < 8; ++k)
                    {
                        var (dx,dy) = Compass[k];
                        if ((uint)(at%w+dx)>=w || (uint)(at/w+dy)>=grid.Height) continue;
                        int j = at+dx+dy*w;
                        Improve(reverse ? cells+j : j,d + cost[reverse ? j*8+((k+4)%8) : at*8+k]);
                    }
                }
                return true;
            }

            // The support of displacement per gold includes interior grind
            // extrema. Combining the normals also prices complementary pairs.
            private static float[] Rates(Material[] stock)
            {
                var rates = new float[8];
                for (int n = 0; n < 24; ++n)
                {
                    var normal = new Point2(1,0).Rotate(n * 15);
                    double gain = 0;
                    foreach (var m in stock)
                    {
                        var path=m.Profile.Full;
                        if (m.Profile.Definition.IsTeleportation)
                        {
                            foreach (var t in m.Profile.Templates)
                                gain=Math.Max(gain,Point2.Dot(normal,t.Path.End)/m.Item.BasePrice);
                            continue;
                        }
                        // Best ordered portion of the entire stroke including
                        // interior extrema. The paid edge excludes free water.
                        gain=Math.Max(gain,ReachabilitySearch.PaidAdvance(path,0,normal)/m.Item.BasePrice);
                    }
                    if (gain < .01) continue;
                    for (int d = 0; d < 8; ++d)
                    {
                        var (x,y) = Compass[d];
                        rates[d] = Math.Max(rates[d], (float)(Point2.Dot(normal,new Point2(x,y)) / gain));
                    }
                }
                return rates;
            }

            internal static Corridors? Build(EffectTour tour, EffectGoal[] goals, ParallelOptions parallel, Func<bool> stop)
            {
                if (stop()) return null;
                var map = new Corridors(tour,goals);
                var grid = map._grid;
                int cells = map._cells, w = grid.Width;
                if (cells > 150000 || stop()) return null;
                var rays=map._motion.WaterEdges(stop);
                if (rays==null) return null;
                var prices = Rates(tour._stock);
                var cost = new float[cells * 8];
                Array.Fill(cost,float.PositiveInfinity);
                for (int i = 0; i < cells; ++i)
                {
                    if ((i & 1023) == 0 && stop()) return null;
                    if (!float.IsFinite(grid.Costs[i])) continue;
                    int x = i % w, y = i / w;
                    var radius = grid.Centre(x,y) - tour._home;
                    float length = radius.Length;
                    for (int k = 0; k < 8; ++k)
                    {
                        var (dx,dy) = Compass[k];
                        if ((uint)(x+dx) >= w || (uint)(y+dy) >= grid.Height) continue;
                        int j = i + dx + dy*w;
                        float terrain = Math.Max(grid.Costs[i], grid.Costs[j]);
                        if (!float.IsFinite(terrain)) continue;
                        var move = new Point2(dx,dy);
                        // Only the inward projection can be supplied by water.
                        // Reversal below must use the cost at the forward source.
                        float paid = 1;
                        if (length >= grid.CellSize && Point2.Dot(radius,move) < 0)
                            paid = Math.Abs(Point2.Cross(radius,move)) / (length * move.Length);
                        cost[i*8+k] = grid.CellSize * (Math.Max(.02f,paid) * Math.Max(.1f,prices[k]) +
                            Math.Max(0,terrain-1)*.32f*move.Length);
                    }
                }
                // Two states per cell: fresh arrival and after a possible draw.
                // Re-aiming a ray from a rounded water stop is illegal until a
                // paid move or a vortex has actually changed the position.
                var outgoing = new Dictionary<int,List<int>>();
                var incoming = new Dictionary<int,List<int>>();
                void Edge(int a, int b)
                {
                    if (!outgoing.TryGetValue(a,out var f)) outgoing[a] = f = new List<int>();
                    if (!incoming.TryGetValue(b,out var r)) incoming[b] = r = new List<int>();
                    f.Add(b); r.Add(a);
                }
                for (int g = 0; g < map._gates.Length; ++g)
                {
                    if (stop()) return null;
                    var gate = map._gates[g];
                    int hub=2*cells+g, flight=hub+map._gates.Length;
                    int exit=map.Cell(gate.ExitCenter);
                    var field=map._motion.Field(gate);
                    if (exit>=0 && float.IsFinite(grid.Costs[exit]))
                    {
                        Edge(flight,exit);
                        if (field.CanTeleport) Edge(hub,flight);
                    }
                    var contact=new HashSet<int>();
                    var depart=new HashSet<int>();
                    var jump=new HashSet<int>();
                    foreach(var patch in field.Patches())
                    {
                        int i=map.Cell(patch.point);
                        if(i<0 || !float.IsFinite(grid.Costs[i])) continue;
                        if(patch.enter) contact.Add(i);
                        if(patch.leave) depart.Add(i);
                        if(patch.teleport) jump.Add(i);
                    }
                    foreach(int i in contact) Edge(cells+i,hub);
                    foreach(int i in depart) Edge(hub,i);
                    foreach(int i in jump) if (!field.CanTeleport || !contact.Contains(i)) Edge(cells+i,flight);
                }
                map._cost=cost;
                map._rays=rays;
                Parallel.For(0,map._forward.Length+goals.Length,parallel,index =>
                {
                    if (stop()) return;
                    bool reverse = index >= map._forward.Length;
                    int id = reverse ? index-map._forward.Length : index;
                    int start = map.Cell(map._sources[id]);
                    if (start < 0) return;
                    if (reverse) start+=cells;
                    if (!map.Flood(new[]{start},reverse,reverse ? incoming : outgoing,stop,
                        out var distance,out var next)) return;
                    if (reverse) { map._back[id] = distance; map._next[id] = next!; }
                    else map._forward[id] = distance;
                });
                return map._back.Any(a => a == null) || map._forward.Any(a => a == null) ? null : map;
            }
        }
    }
}
