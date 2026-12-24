using System;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        private sealed partial class LegSearch
        {
            // After stirring to s, a pull translates every remaining point
            // P(t) by -u*(P(s)-home), 0 <= u <= 1. Solve for u by projection.
            // Repeat on the actual remainder. Each iteration consumes arc
            // length and strictly improves the projected endpoint.
            private void DrawStroke(Stop p, Material? item, Point2 target, float radius, Action<Stop> offer)
            {
                if (item?.Profile.Definition.IsTeleportation == true) return;
                var path = item == null ? p.Tail! : item.Profile.Full;
                while (path.Length > .2f && !_expired())
                {
                    var delta = p.At + path.End - target;
                    var score = delta.Length;
                    float cut = 0, draw = 0;
                    if (score < radius) return;
                    var origin = p.At - _home;
                    void Try(float arc, Point2 v)
                    {
                        if (arc < .025f || arc > path.Length - .025f) return;
                        var length = v.Length;
                        if (length < .08f) return;
                        var t = Math.Clamp(Point2.Dot(delta, v) / length, 0, length);
                        if (t < .06f) return;
                        var miss = (delta - v * (t / length)).Length;
                        if (miss >= score - .0001f) return;
                        if (miss < radius && t < length)
                            t -= MathF.Sqrt(radius * radius - miss * miss);
                        if (t < .04f) return;
                        score = miss; cut = arc; draw = t;
                    }
                    // All possible pulls along a segment sweep a triangle
                    // with vertices 0, A and B. Test the radial edges, the
                    // base AB, and an exact interior ray crossing.
                    for (int j = 1; j < path.Points.Count && score > .001f; j++)
                    {
                        var a = origin + path.Points[j-1];
                        var edge = path.Points[j] - path.Points[j-1];
                        float left = path.ArcAt(j-1), length = path.ArcAt(j) - left;
                        if (length < .00001f) continue;
                        var lo = Math.Max(0, (.03f-left)/length);
                        var hi = Math.Min(1, (path.Length-.03f-left)/length);
                        if (lo > hi) continue;
                        void At(float t) => Try(left + length*t, a + edge*t);
                        // Test the middle before near-zero cuts on radial
                        // segments where an interval of controls is optimal.
                        At((lo + hi) * .5f);
                        At(lo); At(hi);
                        At(Math.Clamp(Point2.Dot(delta-a,edge)/Point2.Dot(edge,edge),lo,hi));
                        var cross = Point2.Cross(delta,edge);
                        if (Math.Abs(cross) < 1e-7f) continue;
                        var u = Point2.Cross(a,delta)/cross;
                        if (u >= lo && u <= hi) At(u);
                    }
                    if (cut <= 0 || Travel(p, item, stop:cut) is not { Tail: not null } pivot) return;
                    var offset = _home - pivot.At;
                    if (offset.Length < .04f || Pour(pivot, pivot.At + offset * Math.Min(1,draw / offset.Length))
                        is not { Tail: { } rest } moved) return;
                    if ((moved.At + rest.End).DistanceTo(target) >= delta.Length - .015f) return;
                    FreeMoves++;
                    offer(moved);
                    path = rest;
                    p = moved;
                    item = null;
                }
            }

            private Stop? Arc(Stop start, VortexDefinition gate, float travel)
            {
                var arc = _sim.FollowArc(gate, start.At, start.Angle, start.Health, travel, coolBeforeMotion:true);
                if (!arc.Success || arc.Minimum <= _reserve) return null;
                FreeMoves++;
                var step = new RecipeStep("vortex:" + gate.Id, "漩涡转向", 0, "沿漩涡转至标记处",
                    arc.EndPosition, RecipeAction.VortexArc, start.Angle, travel);
                return new Stop(arc.EndPosition, arc.Health, start, step, tail:start.Tail);
            }

            // Search in the space of suffixes first. For a desired cut s,
            // the paid displacement after a jump would be D(end)-D(s).
            // Only construct the intervening controls for a promising cut.
            private void SpendTail(Stop start, VortexDefinition gate, Point2 target, Func<Point2,double> distance,
                Action<Stop> offer)
            {
                var tail=start.Tail;
                if (tail==null || tail.Length<.7f || _expired()) return;
                var center=gate.ColliderCenter;
                float radius=gate.ColliderRadius+_world.Physics.Radius-.12f;
                if (radius<=.25f) return;
                double best=Math.Min(distance(start.At+tail.End),distance(gate.ExitCenter+tail.End));
                float cursor=0;
                bool jump=false;
                float stride=Math.Max(.25f,tail.Length/96);
                // An exact intersection can lie between the scoring samples.
                var desired=gate.ExitCenter+tail.End-target;
                ReachabilitySearch.InsideDisk(tail,desired,.01f,.025f,tail.Length-.05f,arc =>
                {
                    cursor=arc;
                    jump=true;
                    return true;
                });
                bool exact=jump;
                var area=_world.Motion.Field(gate);
                if (!exact && area.CanEnter(start.At) &&
                    area.TrySuffix(tail,0,0,target,out float low,out float high))
                {
                    // Recovered without assuming the discarded portion must
                    // fit inside the vortex in a single stir. Try the interior
                    // of the continuous interval before dry distance samples.
                    float chosen=(low+high)*.5f;
                    if (chosen>.025f && chosen<tail.Length-.05f)
                    {
                        cursor=chosen;
                        exact=true;
                    }
                }
                for (float arc=stride; !exact && arc<tail.Length-.05f; arc+=stride)
                {
                    var rest=tail.End-tail.AtDistance(arc);
                    double exit=distance(gate.ExitCenter+rest), turn=distance(center+rest);
                    double value=Math.Min(exit,turn);
                    if (value+.18>=best) continue;
                    best=value;
                    cursor=arc;
                    jump=exit<=turn;
                }
                if (cursor<=0) return;
                var current=start;
                var settings=_world.Physics.Vortex;
                // A successful cycle spends a strictly positive arc of the
                // original paid path. No fixed limit on the number of cycles.
                while (cursor>.025f && current.Tail is { } path && !_expired())
                {
                    float travel=Math.Min(cursor,radius*.63f);
                    var displacement=path.AtDistance(travel);
                    float merit=float.PositiveInfinity, stir=0, spin=0, draw=0;
                    for (int k=0; k<20; k++)
                    {
                        var at=current.At;
                        float arc=0;
                        if (k>0 && !ReachabilitySearch.PredictArc(settings,current.At,gate,
                            k*MathF.PI/10,out at,out arc)) continue;
                        var ray=_home-at;
                        var unit=ray/Math.Max(.0001f,ray.Length);
                        var offset=_world.Physics.Offset.Rotate(current.Angle);
                        float inward=Math.Clamp(Point2.Dot(center-offset-at-displacement,unit),0,
                            Math.Min(ray.Length,radius));
                        for (int pull=0; pull<2; ++pull)
                        {
                            float water=pull==0 ? 0 : inward;
                            if (pull>0 && water<.04f) continue;
                            var pivot=at+unit*water;
                            var rotation=water>0 ? BrewingSimulator.PourRotation(at,pivot,_home,current.Angle,
                                _world.BaseAngle,_world.PourDegreesPerUnit) : 0;
                            var step=_tour._request.RotatePathOnPour ? displacement.Rotate(rotation) : displacement;
                            float gap=(pivot+step+offset.Rotate(rotation)).DistanceTo(center);
                            if (gap>radius) continue;
                            float score=gap+.06f*arc+.03f*water;
                            if (!jump && exact && cursor-travel<=.025f)
                            {
                                var remaining=path.End-displacement;
                                if (_tour._request.RotatePathOnPour) remaining=remaining.Rotate(rotation);
                                score=(pivot+step+remaining).DistanceTo(target);
                            }
                            if (score>=merit) continue;
                            merit=score; spin=arc; draw=water; stir=travel;
                        }
                    }
                    if (stir<=0) break;
                    var next=spin>0 ? Arc(current,gate,spin) : current;
                    if (next==null) break;
                    if (draw>0)
                    {
                        var ray=_home-next.At;
                        next=Pour(next,next.At+ray*Math.Min(1,draw/Math.Max(.0001f,ray.Length)));
                    }
                    if (next==null || Travel(next,null,stop:stir) is not { } moved ||
                        _sim.TouchingVortex(moved.At,moved.Angle,0)!=gate) break;
                    current=moved;
                    cursor-=stir;
                    TailCycles++;
                }
                if (current==start) return;
                if (jump && Teleport(current,gate) is { } landing) offer(landing);
                offer(current);
            }

            // The best exit for the remaining stroke can be partway round
            // the spiral. For a blocked portal, turn and pull toward home
            // on the inward side, then try again from the measured state.
            // Radius must shrink, so there is no zero-cost cycle.
            private void Steer(Stop start, VortexDefinition gate, Point2 target, bool portal, Action<Stop> offer,
                bool retain = false)
            {
                var center = gate.EntryCenter;
                var settings = _world.Physics.Vortex;
                while (!_expired())
                {
                    var r = start.At.DistanceTo(center);
                    if (r < .17f) return;
                    float turn = 0, bend = 0;
                    var aim = target - (start.Tail?.End ?? default);
                    float best = start.At.DistanceTo(aim) - .08f;
                    float nearest = r - (retain ? .01f : .10f);
                    for (int i = 1; i <= 32; i++)
                    {
                        if (!ReachabilitySearch.PredictArc(settings, start.At, gate, i * (MathF.PI / 16),
                            out var at, out var distance)) continue;
                        var gap = at.DistanceTo(aim);
                        if (gap < best) { best = gap; bend = distance; }
                        if (!portal) continue;
                        var inward = _tour.ClosestPour(at, center);
                        var remaining = inward.DistanceTo(center);
                        if (remaining < nearest && at.DistanceTo(inward) > (retain ? .02f : .10f))
                        {
                            nearest = remaining;
                            turn = distance;
                        }
                    }
                    if (bend > 0 && Arc(start, gate, bend) is { } corner) offer(corner);
                    // A wall may cut off the preferred arc. Back off to
                    // the open part and recompute the pull on its own ray.
                    Stop? pivot = null;
                    for (; turn > .045f && !_expired(); turn *= .58f)
                    {
                        if (Arc(start, gate, turn) is not { } spin) continue;
                        var pull = _tour.ClosestPour(spin.At,center) - spin.At;
                        if (Pour(spin, spin.At + pull * .78f) is not { } step ||
                            step.At.DistanceTo(center) >= r - (retain ? .008f : .05f) ||
                            _sim.TouchingVortex(step.At, step.Angle, 0) != gate) continue;
                        pivot = step;
                        break;
                    }
                    if (pivot == null) return;
                    offer(pivot);
                    if (retain) pivot.Trace?.Mark(Stage.Cycled);
                    else if (Teleport(pivot, gate) is { } exit) { offer(exit); return; }
                    start = pivot;
                }
            }

            private Stop? Teleport(Stop start, VortexDefinition gate)
            {
                var result = _sim.SimulateVortex(gate, start.At, start.Angle, start.Health, .45f, out _);
                if (!result.Success || result.Minimum <= _reserve) return null;
                var landing=new Stop(gate.ExitCenter, result.Health, start, new RecipeStep("vortex:" + gate.Id,
                    "漩涡传送", 0, "加热至传送，冷却后继续", gate.ExitCenter, RecipeAction.Vortex,
                    start.Angle, targetHeat:.45f), tail:start.Tail);
                if (_exits!=null)
                {
                    var key=(gate.Id,landing.Tail!=null);
                    if (!_exits.TryGetValue(key,out var old) || old.Cost>landing.Cost)
                        _exits[key]=landing;
                }
                return landing;
            }
        }
    }
}
