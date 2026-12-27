using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // The suffix asks for a pose, a vortex inlet or the final effect disk.
        // An inexpensive projection only orders the search. Every step in
        // an offered path has run through the physical simulator.
        internal readonly struct Landing
        {
            internal readonly Point2 At;
            internal readonly VortexDefinition? Gate;
            internal readonly EffectGoal? Goal, Via;
            internal readonly VortexDefinition[] Hops;
            internal readonly Polyline? Carry;
            internal readonly float Radius;
            internal Landing(Point2 at, VortexDefinition? gate = null, EffectGoal? goal = null, EffectGoal? via = null,
                VortexDefinition[]? hops = null, Polyline? carry = null, float tolerance = .032f)
            {
                At = at;
                Gate = gate;
                Goal = goal;
                Via = via;
                Hops = hops ?? Array.Empty<VortexDefinition>();
                Carry = carry;
                Radius = goal?.Radius ?? gate?.ColliderRadius ?? tolerance;
            }

            // A guide in the frame before the remaining jumps. The disk
            // checks and exit coordinates themselves come from the simulator.
            internal Point2 Guide(int passed)
            {
                var adjusted=At+(Carry?.End ?? default);
                for (int i=passed;i<Hops.Length;i++)
                    adjusted+=Hops[i].ColliderCenter-Hops[i].ExitCenter;
                return adjusted;
            }
        }

        private sealed partial class LegSearch
        {
            // In a layer most alternatives have different bottle positions
            // but still consume the same prefix of the very same polyline.
            // Share only the immutable remainder. Every stir, collision and
            // health calculation still runs. A turned curve is a new key.
            private Dictionary<(Polyline path,float arc),Polyline>? _cuts;
            private Polyline Rest(Polyline path,float arc)
            {
                if (_cuts==null) return path.TailRelative(arc);
                if (_cuts.TryGetValue((path,arc),out var prior)) return prior;
                var tail=path.TailRelative(arc);
                if (_cuts.Count<24) _cuts.Add((path,arc),tail);
                return tail;
            }

            // If the net displacement of several draws lies on an interior
            // ray of the original stroke, one draw can reproduce the endpoint.
            // Check the entire replacement locally. Do not merge across a
            // pickup, portal, rotation, purchase or change of paid curve.
            private RecipeStep[]? ReduceDraws(Stop begin,Stop end)
            {
                var nodes=new List<Stop>();
                for (var p=end;p!=begin;p=p.Parent!) nodes.Add(p);
                nodes.Reverse();
                var output=new List<RecipeStep>();
                bool changed=false;
                bool Free(Stop p) => p.Step!.Action is RecipeAction.Stir or RecipeAction.Pour;
                for (int i=0;i<nodes.Count && !_expired();)
                {
                    var first=nodes[i];
                    var start=first.Parent!;
                    bool reduced=false;
                    if (Free(first) && start.Tail!=null &&
                        Math.Abs(TierRules.DeltaAngle(start.Angle,_world.BaseAngle))<.00001f)
                    {
                        int next=i+1;
                        while (next<nodes.Count && Free(nodes[next])) ++next;
                        for (int j=next-1;j>=i+3 && !_expired();--j)
                        {
                            var at=nodes[j];
                            float arc=start.Tail.Length-(at.Tail?.Length ?? 0);
                            if (arc<.07f) continue;
                            var stroke=start.Tail.Prefix(arc);
                            if (WaterEnvelope.NearestDraw(stroke,start.At,_home,at.At,out var cut,out var draw)>.001f)
                                continue;
                            var pre=cut>.012f ? Travel(start,null,stop:cut) : start;
                            if (pre==null) continue;
                            var ray=_home-pre.At;
                            if (draw>ray.Length+.0001f) continue;
                            var wet=draw>.012f ? Pour(pre,pre.At+ray*(draw/ray.Length)) : pre;
                            if (wet==null) continue;
                            var last=arc-cut>.012f && wet.Tail!=null ? Travel(wet,null,stop:arc-cut) : wet;
                            if (last==null || last.Health+.002f<at.Health || last.At.DistanceTo(at.At)>.0015f ||
                                (last.Tail==null)!=(at.Tail==null)) continue;
                            if (pre!=start) output.Add(pre.Step!);
                            if (wet!=pre) output.Add(wet.Step!);
                            if (last!=wet) output.Add(last.Step!);
                            i=j+1;
                            reduced=changed=true;
                            break;
                        }
                    }
                    if (!reduced) output.Add(nodes[i++].Step!);
                }
                return changed && !_expired() ? begin.Steps().Concat(output).ToArray() : null;
            }

            // A charge has already bought the whole stroke. Advance all rays
            // to the same arc length, keeping different radial positions and
            // health reserves. An extra draw changes the axis of every later
            // draw. In a rotating brew it also changes the unspent curve.
            private bool Drift(Stop bought, Landing sink, int width, float trim, Func<Stop,bool> accept,
                bool retain=false,Action<Stop>? preserve=null)
            {
                if (bought.Tail == null || _expired()) return false;
                var aim = sink.At;
                var radius = sink.Radius;
                float desired=sink.Carry?.Length ?? 0;
                float reserve=retain ? desired : 0;
                float length = bought.Tail.Length-reserve;
                if (length<.01f) return false;
                int divisions = Math.Clamp((int)Math.Ceiling(length / (.64f + .23f * (_seed % 6))), 1, 90);
                var front = new List<(Stop node,int passed)> { (bought,0) };
                var pool = new List<(double rank, Stop node,int passed)>(width * 12);
                var occupied = new HashSet<((int,int,int),int,bool)>();
                var pivot = new List<(Stop node,int passed)>(8);
                float cell = width <= 10 ? 1.75f : 2.9f;
                var via=sink.Via;
                var inlets=new HashSet<(VortexDefinition,int,int)>();
                bool Pending(Stop s) => via!=null && s.Collected==bought.Collected;
                // A pickup can be inside a free stroke. Recreate both
                // halves, including the water-induced rotation of the tail.
                Stop? Mark(Stop? p)
                {
                    if (p==null || !Pending(p) || !GradeOneAt(_world,via!,p.At,p.Angle)) return null;
                    var hits=new List<Stop>(1);
                    CollectAt(p,via!,null,hits,p.At.DistanceTo(via!.Target.Position),false);
                    return hits.Count==0 ? null : hits[0];
                }
                Stop? DrawTo(Stop p,Point2 to)
                {
                    if (Pending(p) && FirstPour(_world,via!,p.At,p.Angle,p.At.DistanceTo(to),out var at,out _) &&
                        Mark(Pour(p,at)) is {} hit) return at.DistanceTo(to)<.01f ? hit : Pour(hit,to);
                    return Pour(p,to);
                }
                Stop? StirTo(Stop p,float arc)
                {
                    Stop? visit=null;
                    if (Pending(p) && FirstStroke(_world,via!,p.At,p.Angle,p.Tail!,arc,
                        d=>(visit=Mark(Travel(p,null,stop:d)))!=null) && visit!=null)
                    {
                        float rest=arc-visit.Parent!.Step!.TravelDistance;
                        return rest<.015f || visit.Tail==null ? visit : Travel(visit,null,stop:rest);
                    }
                    return Travel(p,null,stop:arc);
                }
                if (Mark(bought) is {} pickup) front[0]=(pickup,0);
                bool Finish(Stop? node)
                {
                    if (node == null || Pending(node)) return false;
                    if (sink.Goal != null)
                    {
                        if (!GradeOneAt(_world,sink.Goal,node.At,node.Angle) ||
                            _sim.TouchingVortex(node.At,node.Angle) != null) return false;
                    }
                    else
                    {
                        float excess=(node.Tail?.Length ?? 0)-desired;
                        if (excess>trim || excess<(retain ? -.002f : -.25f)) return false;
                        if (sink.Gate != null)
                        {
                            if (_sim.TouchingVortex(node.At,node.Angle,0) != sink.Gate) return false;
                        }
                        else if (node.At.DistanceTo(aim) > radius) return false;
                    }
                    return accept(node);
                }

                bool FinishDraw(Stop p)
                {
                    if (Finish(p)) return true;
                    if (sink.Goal != null)
                        return FirstPour(_world,sink.Goal,p.At,p.Angle,float.MaxValue,out var touch,out _) &&
                            Finish(DrawTo(p,touch));
                    if ((p.Tail?.Length ?? 0) > trim+desired) return false;
                    var dest = _tour.ClosestPour(p.At,aim);
                    return dest.DistanceTo(aim) < radius + (sink.Gate == null ? 0 : _world.Physics.Radius) &&
                        Finish(DrawTo(p,dest));
                }

                // The extreme rays need not occur at consecutive cuts.
                // Before discretizing the water controls, try recovering
                // the exact one- and two-draw solutions on this whole
                // stroke. A draw that reorients the tail requires the
                // general simulator search below instead.
                bool Direct(Stop p)
                {
                    if (Math.Abs(TierRules.DeltaAngle(p.Angle,_world.BaseAngle))>.00001f) return false;
                    var path=p.Tail!;
                    float distance=path.Length-desired;
                    if (distance<.12f) return false;
                    var stroke=desired==0 ? path : path.Prefix(distance);
                    var target=aim;
                    if (sink.Goal!=null || sink.Gate!=null) target-=_world.Physics.Offset.Rotate(p.Angle);
                    if (sink.Goal!=null)
                    {
                        var side=p.At+stroke.End-target;
                        target+=side*(Math.Max(.02f,radius-ContactMargin)/Math.Max(.001f,side.Length));
                    }
                    Stop? Along(Stop? at,float cut) =>
                        at==null || cut<.002f ? at : at.Tail==null ? null : StirTo(at,cut);
                    Stop? Draw(Stop? at,float f) =>
                        at==null ? null : DrawTo(at,at.At+(_home-at.At)*Math.Clamp(f,0,1));
                    if (WaterEnvelope.NearestDraw(stroke,p.At,_home,target,out var arc,out var draw)<.01f &&
                        Along(p,arc) is {} pivot)
                    {
                        var ray=_home-pivot.At;
                        var wet=draw<.01f ? pivot : Draw(pivot,draw/Math.Max(.001f,ray.Length));
                        if (Along(wet,distance-arc) is {} end && FinishDraw(end)) return true;
                    }
                    if (_expired() || !new WaterEnvelope(stroke).Pair(p.At,_home,target,
                        out float a,out float u,out float b,out float v)) return false;
                    var first=Draw(Along(p,a),u);
                    var second=Draw(Along(first,b-a),v);
                    return Along(second,distance-b) is {} landed && FinishDraw(landed);
                }

                // The last grind is still free to stop earlier. Intersect the
                // true curve with the cone of rays hitting the requested disk.
                bool Clip(Stop p)
                {
                    var tail = p.Tail!;
                    if (sink.Goal != null && FirstStroke(_world,sink.Goal,p.At,p.Angle,
                        tail,tail.Length,d => Finish(StirTo(p,d)))) return true;
                    float min = sink.Goal != null ? .025f : Math.Max(.025f,tail.Length - trim - desired);
                    if (min > tail.Length) return false;
                    var r = sink.Goal != null ? Math.Max(.02f,radius - _world.Physics.Offset.Length - .06f) :
                        sink.Gate != null ? radius + _world.Physics.Radius - .18f : .70f*radius;
                    if (WaterEnvelope.PullThrough(tail,p.At,_home,aim,r,min,null,out var arc,out _) &&
                        StirTo(p,arc) is {} reached && FinishDraw(reached)) return true;
                    return false;
                }

                for (int i = 0; i < divisions && front.Count > 0 && !_expired(); ++i)
                {
                    (_cuts??=new()).Clear();
                    if (i==0 && sink.Hops.Length==0 && Direct(front[0].node)) return true;
                    pool.Clear();
                    float left = reserve + length * (divisions-i-1) / divisions;
                    foreach (var (start,cursor) in front)
                    {
                        if (_expired()) return false;
                        pivot.Clear();
                        pivot.Add((start,cursor));
                        if (_tour._request.AllowVortex &&
                            _sim.TouchingVortex(start.At,start.Angle,0) is {} gate)
                        {
                            if (Teleport(start,gate) is {} exit)
                            {
                                int passed=cursor;
                                if (passed<sink.Hops.Length && gate==sink.Hops[passed]) ++passed;
                                pivot.Add((exit,passed));
                                // Water can take the entire queue into another
                                // portal before any more path is consumed.
                                while (passed<sink.Hops.Length && !_expired())
                                {
                                    var next=sink.Hops[passed];
                                    var aimAt=next.ColliderCenter-_world.Physics.Offset.Rotate(exit.Angle);
                                    var landing=_tour.ClosestPour(exit.At,aimAt);
                                    var drawn=DrawTo(exit,landing);
                                    if (drawn==null || _sim.TouchingVortex(drawn.At,drawn.Angle,0)!=next ||
                                        Teleport(drawn,next) is not {} hop) break;
                                    exit=hop;
                                    pivot.Add((exit,++passed));
                                }
                            }
                            for (int k=1; k<=5; ++k)
                            {
                                float turn = (k + .16f*(_seed%4)) * (MathF.PI/3);
                                if (ReachabilitySearch.PredictArc(_world.Physics.Vortex,start.At,gate,turn,
                                    out _,out var travel) && Arc(start,gate,travel) is {} corner) pivot.Add((corner,cursor));
                            }
                            if (inlets.Add((gate,cursor,i/3)))
                            {
                                var focus=sink.Guide(cursor);
                                Stop? steer=null;
                                Orbit(start,gate,focus,q=>_tour.Gap(q,focus),s=>steer=s);
                                if (steer!=null) pivot.Add((steer,cursor));
                            }
                        }
                        foreach (var (p,passed) in pivot)
                        {
                            if (_expired()) return false;
                            var tail = p.Tail!;
                            if (FinishDraw(p) || !retain && Clip(p)) return true;
                            var ray = _home - p.At;
                            float range = ray.Length;
                            var u = ray / Math.Max(.001f,range);
                            var guide=sink.Guide(passed);
                            float need = Math.Clamp(Point2.Dot(guide-p.At-tail.End,u),0,range);
                            // A draw before a jump is absorbed by the exit
                            // reset. Locate the cut whose remaining curve
                            // would be useful on the far side, then aim the
                            // *prefix* at that inlet instead of overcorrecting
                            // toward the final endpoint.
                            if (passed<sink.Hops.Length && tail.Length>1)
                            {
                                var nextGate=sink.Hops[passed];
                                var after=sink.Guide(passed+1);
                                var offset=_world.Physics.Offset.Rotate(p.Angle);
                                var inlet=nextGate.ColliderCenter-offset;
                                float best=float.PositiveInfinity;
                                int samples=Math.Clamp((int)(tail.Length/1.3f),3,32);
                                for (int t=0;t<=samples;++t)
                                {
                                    var cut=tail.AtDistance(tail.Length*t/samples);
                                    var arrival=p.At+cut;
                                    float draw=Math.Clamp(Point2.Dot(inlet-arrival,u),0,range);
                                    var later=nextGate.ExitCenter+tail.End-cut;
                                    float score=(arrival+u*draw).DistanceTo(inlet)+
                                        .72f*_tour.Gap(later,after)+.06f*later.DistanceTo(after);
                                    if (score>=best) continue;
                                    best=score;
                                    need=draw;
                                }
                            }
                            // Targeted draws plus fine near-wall controls. Large
                            // pulls are proposed in proportion to the unpaid
                            // radial error, independently of arc discretization.
                            float avg = need / (divisions-i);
                            float h = .12f + .065f*((_seed + i)%5);
                            for (int k=0; k<9; ++k)
                            {
                                float water = k switch
                                {
                                    0 => 0,
                                    1 => h,
                                    2 => h*2.6f,
                                    3 => h*5.5f,
                                    4 => h*11,
                                    5 => avg,
                                    6 => .45f*need,
                                    7 => need,
                                    _ => Math.Min(6,2.2f*avg)
                                };
                                if (k>0 && (water<.015f || water>range)) continue;
                                var wet = k==0 ? p : DrawTo(p,p.At+u*water);
                                if (wet == null) continue;
                                if (!retain && k>0 && left < trim + 4 && Clip(wet)) return true;
                                var next = StirTo(wet,wet.Tail!.Length - left);
                                if (next == null) continue;
                                if (next.Tail == null || retain && i==divisions-1)
                                {
                                    if (FinishDraw(next)) return true;
                                    continue;
                                }
                                var tip = next.At + next.Tail.End;
                                var expected = next.At - _home;
                                var last = tip - _home;
                                var want = tip - guide;
                                var now = want - expected * Math.Clamp(Point2.Dot(want,expected) /
                                    Math.Max(.001f,Point2.Dot(expected,expected)),0,1);
                                var end = want - last * Math.Clamp(Point2.Dot(want,last) /
                                    Math.Max(.001f,Point2.Dot(last,last)),0,1);
                                double score = Point2.Dot(now,end) < 0 ? 0 : Math.Min(now.Length,end.Length);
                                score += .037*want.Length + .045*next.At.DistanceTo(guide) + .48*(1-next.Health);
                                if (passed<sink.Hops.Length)
                                {
                                    var inlet=sink.Hops[passed].ColliderCenter;
                                    score+=1.2+.52*_tour.Gap(next.At,inlet);
                                }
                                if (Pending(next)) score+=3+.43*_tour.Gap(next.At,via!.Target.Position);
                                pool.Add((score,next,passed));
                            }
                        }
                    }
                    pool.Sort((a,b)=>a.rank.CompareTo(b.rank));
                    front.Clear();
                    occupied.Clear();
                    foreach (var pair in pool)
                    {
                        var p = pair.node;
                        if (!occupied.Add((StateCell(p.At,cell,p.Angle),pair.passed,Pending(p)))) continue;
                        front.Add((p,pair.passed));
                        if (front.Count>=width) break;
                    }
                    // A cheaper route may miss the old seam but still have
                    // a useful paid prefix from which to plan a new suffix.
                    if (front.Count>0 && (i%3==2 || i==divisions-2)) preserve?.Invoke(front[0].node);
                }
                return false;
            }
        }
    }
}
