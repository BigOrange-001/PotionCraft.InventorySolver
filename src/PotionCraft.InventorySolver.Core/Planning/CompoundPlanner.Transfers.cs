using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        private sealed partial class LegSearch
        {
            // Consider every edge of the paid stroke. Starting a return
            // anywhere on AB sweeps triangle (home,A,B). Its intersection
            // with a radial line through the gate gives a continuous stir
            // cut followed by a pull. For a near miss try the nearest edge
            // of the angular fan. The simulator checks all three movements.
            private void StirIntoGate(Stop p, Material? item, VortexDefinition[] gates,
                Func<Point2,double> distance, Point2 target, Action<Stop> offer)
            {
                if (gates.Length == 0 || item?.Profile.Definition.IsTeleportation == true) return;
                var path = item == null ? p.Tail! : item.Profile.Full;
                var offset = _world.Physics.Offset.Rotate(p.Angle);
                double before = distance(p.At);
                int tried = 0;
                foreach (var gate in gates)
                {
                    var radius = gate.ColliderRadius + _world.Physics.Radius - .18f;
                    var dest = gate.ColliderCenter - offset;
                    if (radius <= 0 || _tour.Gap(p.At, dest) > path.Length + radius ||
                        distance(gate.ExitCenter) + .35 >= before) continue;
                    var ray = dest - _home;
                    var start = p.At - _home;
                    float cut = 0, best = radius;
                    for (int j = 1; j < path.Points.Count; j++)
                    {
                        var a = start + path.Points[j-1];
                        var v = path.Points[j] - path.Points[j-1];
                        var cross = Point2.Cross(v, ray);
                        var u = Math.Abs(cross) < 1e-6f ? .5f : Math.Clamp(-Point2.Cross(a,ray) / cross, 0, 1);
                        var at = a + v*u;
                        if (Point2.Dot(at - ray, at) <= .06f * at.Length) continue;
                        var miss = Math.Abs(Point2.Cross(at, ray)) / Math.Max(.0001f, at.Length);
                        if (miss >= best) continue;
                        var arc = path.ArcAt(j-1) + u * (path.ArcAt(j) - path.ArcAt(j-1));
                        if (arc < .06f) continue;
                        cut = arc;
                        best = miss;
                        if (best < .001f) break;
                    }
                    if (cut <= 0) continue;
                    if (_expired() || ++tried > 2) break;
                    if (Travel(p, item, stop:cut) is not { } startPull) continue;
                    var end = _tour.ClosestPour(startPull.At, dest);
                    for (int k = 0; k < 2; ++k)
                    {
                        var point = end;
                        if (k != 0)
                        {
                            var v = startPull.At-end;
                            point += v * Math.Min(.8f, .65f * (radius-best) / Math.Max(.001f,v.Length));
                        }
                        if (Pour(startPull, point) is not { } pivot ||
                            _sim.TouchingVortex(pivot.At, pivot.Angle, 0) != gate) continue;
                        if (Teleport(pivot, gate) is { } exit)
                        {
                            StirTransfers++;
                            offer(exit);
                        }
                        else Steer(pivot, gate, target, true, offer);
                        break;
                    }
                }
            }

            // Estimate the best point along an already paid stroke, including
            // inward pulls and possible portal exits with the same remainder.
            // This affects ranking only. Every option must still be simulated.
            private double TailDistance(Stop p, Point2 target, ObstaclePotential? field)
            {
                double Score(Point2 at)
                {
                    var gap = _tour.Gap(at, target);
                    var walk = field?.DistanceAt(at, .45f) ?? float.PositiveInfinity;
                    return float.IsFinite(walk) ? .75 * walk + .25 * gap : gap;
                }
                var path = p.Tail;
                if (path == null) return Score(p.At);
                double best = Score(p.At + path.End);
                for (float u = 0; u < path.Length; u += .65f)
                {
                    var at = p.At + path.AtDistance(u);
                    best = Math.Min(best, Score(at) + .22 * (path.Length-u));
                }
                var offset = _world.Physics.Offset.Rotate(p.Angle);
                foreach (var gate in _tour._gates)
                {
                    var center = gate.ColliderCenter - offset - p.At;
                    float reach = gate.ColliderRadius + _world.Physics.Radius - .16f;
                    if (reach <= 0 || !path.Bounds.Expand(reach).Contains(center)) continue;
                    ReachabilitySearch.InsideDisk(path, center, reach, .02f, path.Length, arc =>
                    {
                        best = Math.Min(best, Score(gate.ExitCenter + path.End - path.AtDistance(arc)));
                        return true;
                    });
                }
                return best;
            }

            // A queued stroke can spend the salt for a later collection
            // before stirring. Rotation preserves radius, so intersect the
            // stroke with a circle first and solve the signed turn there.
            // For a gate the bottle collider rotates with the stroke.
            private bool AimStroke(Stop p, Material? item, Point2 goal, float wantedAngle,
                VortexDefinition? gate, Func<Stop,bool> accept)
            {
                if (_tour._salts.Length == 0 || item?.Profile.Definition.IsTeleportation == true) return false;
                var target = goal - p.At;
                float range = target.Length;
                if (range < .4f) return false;
                var path = item == null ? p.Tail! : item.Profile.Full;
                var offset = gate == null ? default : _world.Physics.Offset.Rotate(p.Angle);
                if (range > path.Length + offset.Length + .001f) return false;
                float needed = TierRules.DeltaAngle(p.Angle, wantedAngle);
                var points = path.Points;
                int attempts = 0;
                for (int i = 1; i < points.Count && attempts < 3; ++i)
                {
                    var a = points[i-1] + offset;
                    var edge = points[i] - points[i-1];
                    float length = path.ArcAt(i) - path.ArcAt(i-1);
                    if (length < .00001f || path.ArcAt(i) + offset.Length < range - .001f) continue;
                    var unit = edge / length;
                    float side = Point2.Cross(a, unit);
                    float disc = range * range - side * side;
                    if (disc < 0) continue;
                    float span = MathF.Sqrt(disc), mid = -Point2.Dot(a, unit);
                    if (Try(mid - span) || span > .001f && Try(mid + span)) return true;

                    bool Try(float along)
                    {
                        if (along < -.0001f || along > length + .0001f) return false;
                        var ray = a + unit * along;
                        float delta = MathF.Atan2(Point2.Cross(ray, target), Point2.Dot(ray, target)) * (180/MathF.PI);
                        // Prefer sharing a dose with the effect. Only short
                        // detours are economical at an intermediate portal.
                        if (gate == null ? Math.Abs(delta) + Math.Abs(TierRules.DeltaAngle(delta, needed)) >
                            Math.Abs(needed) + 16 : Math.Abs(delta) > 22) return false;
                        float arc = Math.Clamp(path.ArcAt(i-1) + along, 0, path.Length);
                        if (arc < .03f) return false;
                        foreach (var salt in _tour._salts)
                        {
                            float step = Unit(salt);
                            if (Math.Abs(step) < .00001f || step * delta <= 0) continue;
                            int grains = (int)Math.Round(delta / step);
                            if (grains < 1 || grains > salt.Count || _expired()) continue;
                            if (gate != null && (grains * salt.BasePrice > 5 ||
                                (ray-target).Length < gate.ColliderRadius + _world.Physics.Radius - .15f)) continue;
                            ++attempts;
                            var queued = p;
                            if (item != null)
                                queued = new Stop(p.At, p.Health, p, new RecipeStep(item.Item.Id, item.Item.Name, 1,
                                    "投料后先不搅拌", p.At, expectedAngle:p.Angle, queueOnly:true), item.Item.BasePrice, path);
                            if (Turn(queued, salt, grains) is not { } turned ||
                                Travel(turned, null, stop:arc) is not { } hit) continue;
                            if (gate != null)
                            {
                                if (_sim.TouchingVortex(hit.At, hit.Angle, 0) != gate ||
                                    Teleport(hit, gate) is not { } exit) continue;
                                hit = exit;
                            }
                            if (accept(hit)) return true;
                        }
                        return false;
                    }
                }
                return false;
            }

            // Choose the grind *after* projecting the unspent stroke through
            // the portal. The ingredient still has to be added at that grind
            // before stirring to the entry. Already paid tails are immutable.
            private void ExitCuts(Stop p, Material item, VortexDefinition gate, float entry,
                Point2 target, Func<Point2,double> distance, Action<Stop> offer)
            {
                var profile = item.Profile;
                var path = profile.Full;
                float start = Math.Max(entry, path.Length * profile.Definition.UngroundFraction);
                if (path.Length - start < .04f) return;
                var origin = gate.ExitCenter - path.AtDistance(entry);
                var desired = target - origin;
                float nearest = start, gap = (path.AtDistance(start)-desired).Length;
                for (int i=1; i<path.Points.Count; ++i)
                {
                    var right=path.ArcAt(i);
                    if (right<=start) continue;
                    var left=path.ArcAt(i-1);
                    var span=right-left;
                    if (span < 1e-5f) continue;
                    var a=path.Points[i-1];
                    var v=path.Points[i]-a;
                    float t=Math.Clamp(Point2.Dot(desired-a,v)/(span*span),Math.Max(0,(start-left)/span),1);
                    var error=(a+v*t-desired).Length;
                    if (error<gap) { gap=error; nearest=left+t*span; }
                }
                double best = distance(origin+path.End);
                float bend = path.Length;
                for (float u=start; u<path.Length; u+=.65f)
                {
                    if (_expired()) return;
                    double score=distance(origin+path.AtDistance(u));
                    if (score+.1<best) { best=score; bend=u; }
                }
                void Cut(float arc)
                {
                    if (_expired() || arc>path.Length-.025f) return;
                    float grind=profile.GrindAtArc(arc);
                    var pivot=Travel(p,item,grind,entry);
                    if (pivot==null || _sim.TouchingVortex(pivot.At,pivot.Angle,0)!=gate) return;
                    if (Teleport(pivot,gate) is not { } exit) return;
                    ExitOptions++;
                    offer(exit);
                }
                Cut(start);
                if (nearest-start>.08f) Cut(nearest);
                if (bend-start>.08f && Math.Abs(bend-nearest)>.08f) Cut(bend);
            }

            // A free pour before stirring translates the whole stroke along
            // the return ray. Solve for both the pull and the distance to
            // stir, including gate entries before the minimum grind.
            private void SlideEntry(Stop p, VortexDefinition[] gates, Func<Point2,double> distance,
                Action<Stop> offer)
            {
                var ray = _home - p.At;
                float length = ray.Length;
                if (length < .5f || gates.Length == 0) return;
                var unit = ray / length;
                var offset = _world.Physics.Offset.Rotate(p.Angle);
                double before = distance(p.At);
                int trials = 0, accepted = 0;
                foreach (var gate in gates)
                {
                    var center = gate.ColliderCenter - p.At - offset;
                    float width = gate.ColliderRadius + _world.Physics.Radius - .18f;
                    float along = Math.Clamp(Point2.Dot(center, unit), 0, length);
                    float gap = (center - unit * along).Length;
                    if (width <= 0 || gap <= width || gap > (p.Tail?.Length ?? _tour._reach) + width ||
                        distance(gate.ExitCenter) + .5 >= before) continue;
                    if (p.Tail != null) Try(null);
                    else if (p.Count < _tour._options.MaxIngredients)
                    {
                        foreach (var m in _tour._ordinary)
                        {
                            if (accepted >= 2 || trials >= 6 || p.Cost + m.Item.BasePrice > _limit || _expired()) return;
                            if (gap <= m.Reach + width && p.Available(m)) Try(m);
                        }
                    }
                    if (accepted >= 2 || trials >= 6 || _expired()) return;

                    void Try(Material? m)
                    {
                        var path = m == null ? p.Tail! : m.Profile.Full;
                        float best = width, draw = 0, arc = 0;
                        for (int i = 1; i < path.Points.Count; i++)
                        {
                            var v = center - path.Points[i-1];
                            var edge = path.Points[i] - path.Points[i-1];
                            float cross = Point2.Cross(edge, unit);
                            float t = Math.Abs(cross) < .000001f ? .5f :
                                Math.Clamp(Point2.Cross(v, unit) / cross, 0, 1);
                            var rest = v - edge * t;
                            float pull = Point2.Dot(rest, unit);
                            if (pull < .08f || pull > length - .08f) continue;
                            float miss = Math.Abs(Point2.Cross(rest, unit));
                            if (miss >= best) continue;
                            draw = pull;
                            arc = path.ArcAt(i-1) + t * (path.ArcAt(i) - path.ArcAt(i-1));
                            best = miss;
                            if (best < .001f) break;
                        }
                        if (arc < .03f || draw < .08f) return;
                        trials++;
                        if (Pour(p, p.At + unit * draw) is not { } bent ||
                            Travel(bent, m, stop:arc) is not { } pivot ||
                            _sim.TouchingVortex(pivot.At, pivot.Angle, 0) != gate ||
                            Teleport(pivot, gate) is not { } exit) return;
                        accepted++;
                        SlideTransfers++;
                        offer(exit);
                    }
                }
            }

            // Traverse free transitions on the current purchase before consuming the tail.
            // Each traversal starts with the same inventory and collected effects.
            private void FollowExits(Stop first, Func<Point2,double> distance, Action<Stop> visit)
            {
                var queue = new Queue<Stop>();
                var seen = new Dictionary<(Point2, float, ulong), float>();
                void Enqueue(Stop hit)
                {
                    var key = (hit.At, hit.Angle, hit.Tail?.Signature ?? 0UL);
                    if (seen.TryGetValue(key, out var hp) && hp >= hit.Health) return;
                    seen[key] = hit.Health;
                    queue.Enqueue(hit);
                }

                Enqueue(first);
                while (queue.Count > 0 && !_expired())
                {
                    var p = queue.Dequeue();
                    visit(p);
                    PourPortals(p, _tour._gates, distance, Enqueue, relay:true);
                    if (p.Tail is not { Length: > .02f } path) continue;
                    foreach (var gate in _tour._gates)
                    {
                        var center = gate.ColliderCenter - p.At - _world.Physics.Offset.Rotate(p.Angle);
                        float radius = gate.ColliderRadius + _world.Physics.Radius - .16f;
                        if (radius <= 0 || !path.Bounds.Expand(radius).Contains(center)) continue;
                        ReachabilitySearch.InsideDisk(path, center, radius, .02f, path.Length, arc =>
                        {
                            if (_expired()) return true;
                            if (arc < .01f || Travel(p, null, stop:arc) is not {} pivot ||
                                _sim.TouchingVortex(pivot.At, pivot.Angle, 0) != gate ||
                                Teleport(pivot, gate) is not {} exit) return false;
                            Enqueue(exit);
                            return true;
                        });
                    }
                }
            }

            // A return ray may cross a vortex even when the straight path to
            // the destination would not. Enter at the projected centre or on
            // the near side of the chord, then keep any paid remainder.
            private void PourPortals(Stop from, VortexDefinition[] gates, Func<Point2,double> distance,
                Action<Stop> offer,bool relay=false)
            {
                var v=_home-from.At;
                float length=v.Length;
                if (length<.08f) return;
                var unit=v/length;
                var centerOffset=_world.Physics.Offset.Rotate(from.Angle);
                double before=relay ? 0 : distance(from.At);
                int attempts=0;
                foreach (var gate in gates)
                {
                    var diff=gate.ColliderCenter-centerOffset-from.At;
                    float along=Point2.Dot(unit,diff);
                    if (along<=.02f || along>=length) continue;
                    float r=gate.ColliderRadius+_world.Physics.Radius-.18f;
                    float normal=Point2.Cross(unit,diff);
                    // Intermediate exits need not move closer on their own. The
                    // caller tracks identical landings across water-only hops.
                    if (r<=0 || Math.Abs(normal)>=r || !relay && distance(gate.ExitCenter)+.5>=before) continue;
                    if (_expired() || !relay && ++attempts>3) break;
                    float half=MathF.Sqrt(r*r-normal*normal);
                    for (int k=0;k<2;k++)
                    {
                        float pull=k==0 ? along : along-half*.8f;
                        if (pull<=.02f || Pour(from,from.At+unit*pull) is not { } pivot ||
                            _sim.TouchingVortex(pivot.At,pivot.Angle,0)!=gate ||
                            Teleport(pivot,gate) is not { } exit) continue;
                        DrawTransfers++;
                        offer(exit);
                        break;
                    }
                }
            }
        }
    }
}
