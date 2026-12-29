using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A lower tier may be reached on the near side of the contact disk.
    // This is a bound for generating moves only. Finish checks the exact tier.
    private float SteeringSlack(float strongLimit) =>
        _goal < 3 ? _request.ContactRadius + _world.Physics.Offset.Length : strongLimit;

    // Follow the local tangent of the remaining path along a low-risk walk.
    // A stir only ends for an actual salt correction, a material boundary
    // or the target. Adding another item starts a fresh, unrotated path.
    private void FollowTangents(Prefix root)
    {
        var salts=_world.Salts;
        var sun=_request.Snapshot.Inventory.FirstOrDefault(s=>s.Id==salts.SunId && s.Count>0);
        var moon=_request.Snapshot.Inventory.FirstOrDefault(s=>s.Id==salts.MoonId && s.Count>0);
        if (sun==null && moon==null) return;
        var choices=_materials.Where(m=>!m.Path.Definition.IsTeleportation && m.Path.Full.Length>.1f)
            .OrderByDescending(m=>m.Path.Full.Length).ToArray();
        if (choices.Length==0) return;
        // This pass needs a continuous walk, with no implicit jumps.
        var walk=_options.Guidance?.Walk ?? ObstaclePotentialCache.Find(_request,false);
        if (walk==null && _world.Map.Zones.Count>0)
            walk=ObstaclePotential.Build(_world.Map,_world.Physics,root.Position,_target,_world.BasePosition,
                _world.SpatialIndex,true,Check,_expired,ObstaclePotentialCache.GetOrBuildGrid(_world));
        var used=root.Used;
        var at=root.Position;
        float angle=root.Angle;
        double cost=root.Cost;
        var steps=new List<RecipeStep>(root.Steps);
        int leftSun=sun?.Count??0, leftMoon=moon?.Count??0;
        for (int n=root.Depth;n<_options.MaxIngredients;n++)
        {
            Check();
            var item=choices.FirstOrDefault(m=>CanAdd(used,m,cost));
            if (item==null) return;
            cost+=item.Price;
            used=used.Add(item.Id);
            var path=item.Path.Full;
            steps.Add(new RecipeStep(item.Id,item.Path.Definition.Name,1,"投料后先不搅拌",at,
                expectedAngle:angle,queueOnly:true));
            float spin=0, travel=0;
            void Stir(bool end)
            {
                if (travel<=0) return;
                steps.Add(new RecipeStep(item.Id,item.Path.Definition.Name,0,"沿路线搅至转向点",at,
                    RecipeAction.Stir,angle,travel,stirToEnd:end));
                travel=0;
            }
            for (int i=1;i<path.Points.Count;i++)
            {
                Check();
                var tangent=path.Points[i]-path.Points[i-1];
                if (tangent.Length<=1e-6f) continue;
                float offset=0;
                while (offset<tangent.Length-1e-6f)
                {
                    Check();
                    var range=_target.DistanceTo(at);
                    // A walk field is also seeded along the final pouring ray.
                    // Leave it as soon as the unobstructed approach is reached.
                    var guide=walk!=null && range>.6f && walk.DistanceAt(at)>.4f ?
                        walk.TurningWaypoint(at,.55f) : _target;
                    var aim=guide.DistanceTo(at)>.025f ? guide-at : _target-at;
                    var heading=tangent.Rotate(spin);
                    var diff=MathF.Atan2(Point2.Cross(heading,aim),Point2.Dot(heading,aim))*180f/MathF.PI;
                    bool useSun=diff*salts.SunDeltaDegrees>0;
                    var unit=useSun ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees;
                    if (Math.Abs(unit)<.00001f) return;
                    var grains=(int)Math.Round(diff/unit);
                    if (grains>0)
                    {
                        var dose=useSun ? sun : moon;
                        if (dose==null || (useSun ? leftSun : leftMoon)<grains) return;
                        if (useSun) leftSun-=grains; else leftMoon-=grains;
                        Stir(false);
                        angle+=unit*grains;
                        spin+=unit*grains;
                        cost+=dose.BasePrice*grains;
                        if (cost>_options.GoldLimit) return;
                        steps.Add(new RecipeStep(dose.Id,dose.Name,0,"对齐路线切线",at,RecipeAction.Salt,angle,amount:grains));
                    }
                    float advance=Math.Min(Math.Min(.2f,tangent.Length-offset),range);
                    if (advance<=0 || offset+advance<=offset) return;
                    at+=tangent.Rotate(spin)*(advance/tangent.Length);
                    travel+=advance;
                    offset+=advance;
                    if (_target.DistanceTo(at)<.004f)
                    {
                        Stir(i==path.Points.Count-1 && tangent.Length-offset<.0001f);
                        // Thousands of little turns can accumulate more
                        // rounding error than a boundary-grade final angle.
                        if (TryStop(steps.ToArray(),at,angle,at,preferCenter:true))
                        {
                            _stats.TangentPlans++;
                            Publish();
                        }
                        return;
                    }
                }
            }
            Stir(true);
        }
    }

    // Split one long ingredient into chords. Salt turns the unconsumed tail,
    // so subsequent chords need only the change relative to the current turn.
    // Chord count is determined by shape/length, independently of the piece cap.
    private void SteerSingle(Prefix root, Material m, bool guided = false)
    {
        var pool = _lane.Shared.Pool!;
        var path = m.Path.Full;
        if (_options.MaxIngredients < 1 || m.Path.Definition.IsTeleportation ||
            !CanAdd(root.Used,m,root.Cost) || !_order.TerminalMaterialsSatisfied(root.Used.Add(m.Id)) ||
            !WorthTrying(1,m.Price,pool) || path.Length < _target.DistanceTo(root.Position)-SteeringSlack(.05f)) return;
        var salts = _world.Salts;
        var sun = _request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.SunId && i.Count > 0);
        var moon = _request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.MoonId && i.Count > 0);
        if (sun == null && moon == null) return;
        var towards = _target - root.Position;
        var normal = new Point2(-towards.Y,towards.X)/Math.Max(.01f,towards.Length);
        var middle = root.Position + towards*.5f;
        var excess = path.Length - towards.Length;
        var lateral = Math.Min(6f,MathF.Sqrt(Math.Max(0,path.Length*path.Length-towards.Length*towards.Length))*.4f);
        bool adaptive = _request.Optimization == OptimizationMode.CountFirst || _order.PrefersCount ||
            _lane.Shared.LimitedSteering && excess < path.Length*.25f;
        if (adaptive)
        {
            // Preserve reach on tight curves; avoid spending turns on long
            // straight sections. Salt still comes from real inventory.
            Attempt(3,middle,false,0,true);
        }
        foreach (var offset in guided ? new[]{ 0f, .4f, -.4f, .9f, -.9f } : new[] {0f, .5f, -.5f})
        {
            if (offset != 0 && excess < .3f) break;
            foreach (var length in new[] {6f,4.25f,3.5f,2.7f,2.15f,1.65f,1.3f,.95f,.72f})
            {
                Check();
                if (!WorthTrying(1,m.Price,pool)) return;
                Attempt(length,middle + normal*(offset*lateral),offset != 0 && !guided,offset);
            }
        }

        void Attempt(float size, Point2 via, bool corner, float deviation, bool tangent = false)
        {
            var cursor = 0f;
            var p = root.Position;
            var spin = 0f;
            var cost = m.Price;
            int leftSun = sun?.Count ?? 0, leftMoon = moon?.Count ?? 0;
            var steps = new List<RecipeStep> { new(m.Id,m.Path.Definition.Name,1,"投料后先不搅拌",p,
                expectedAngle:root.Angle,queueOnly:true) };
            while (cursor < path.Length - .005f)
            {
                Check();
                if (path.Length - cursor < _target.DistanceTo(p)-SteeringSlack(.05f)) return;
                if (corner && p.DistanceTo(via) < size*.65f) corner = false;
                var goal = corner ? via : _target;
                if (guided && _target.DistanceTo(p) > size * 1.3f)
                {
                    var look = _field!.TurningWaypoint(p,Math.Max(1.5f, size * (1.6f+deviation)));
                    if (look.DistanceTo(p) > .3f)
                    {
                        goal = look;
                        if (Math.Abs(deviation) > .6f)
                            goal += normal*deviation*.35f;
                    }
                }
                var direction = goal-p;
                var arc = tangent ? TangentCut(path,cursor,_target.DistanceTo(p)) : Math.Min(path.Length,cursor+size);
                if (arc<=cursor+.002f) return;
                var first = path.AtDistance(cursor);
                var chord = path.AtDistance(arc) - first;
                var last = !corner && goal.DistanceTo(_target)<.001f && direction.Length <= chord.Length + .02f;
                // When the remaining contour crosses the circle, solve the
                // intersection on its actual line segment before quantizing salt.
                if (!corner && goal.DistanceTo(_target)<.001f && (last || direction.Length < Math.Max(3,size*1.5f)))
                {
                    var stop = CircleCrossing(path,cursor,first,direction.Length);
                    if (stop > cursor+.002f)
                    {
                        arc = stop;
                        chord = path.AtDistance(arc)-first;
                        last = true;
                    }
                }
                if (chord.Length < .001f) return;
                var angle = MathF.Atan2(Point2.Cross(chord,direction),Point2.Dot(chord,direction))*180f/MathF.PI;
                var correction = TierRules.DeltaAngle(spin,angle);
                var useSun = correction * salts.SunDeltaDegrees > 0;
                var unit = useSun ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees;
                if (Math.Abs(unit) < .00001f) return;
                var salt = useSun ? sun : moon;
                var grains = (int)Math.Round(correction / unit);
                if (grains > 0)
                {
                    if (salt == null || grains > (useSun ? leftSun : leftMoon)) return;
                    if (useSun) leftSun-=grains; else leftMoon-=grains;
                    cost += salt.BasePrice * grains;
                    if (!WorthTrying(1, cost, pool)) return;
                    spin += unit * grains;
                    steps.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",p,RecipeAction.Salt,
                        root.Angle + spin,amount:grains));
                }
                p += chord.Rotate(spin);
                steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅至转折点",p,RecipeAction.Stir,
                    root.Angle+spin,arc-cursor,stirToEnd:arc >= path.Length-.0001f));
                cursor = arc;
                if (!last && p.DistanceTo(_target) > SteeringSlack(.04f)) continue;
                if (Finish(steps.ToArray(),p,root.Angle+spin)) { Publish(); return; }
                if (last || _goal==3) return;
            }
        }
    }

    // Grow a chord along the actual tangent until curvature consumes
    // its share of the spare length. The cursor can stop inside a segment.
    internal static float TangentCut(Polyline path,float cursor,float distance)
    {
        float left=path.Length-cursor;
        if (left<=.02f) return path.Length;
        float floor=Math.Clamp(distance/left+.025f,.955f,.9975f);
        var start=path.AtDistance(cursor);
        float lo=cursor;
        int first=1,last=path.Points.Count-1;
        while (first<last)
        {
            var mid=(first+last)/2;
            if (path.ArcAt(mid)<=cursor) first=mid+1; else last=mid;
        }
        for (int i=first;i<path.Points.Count;i++)
        {
            float hi=path.ArcAt(i);
            if (hi<=cursor) continue;
            if (path.Points[i].DistanceTo(start)>=(hi-cursor)*floor) { lo=hi; continue; }
            for (int n=0;n<12;n++)
            {
                float mid=(lo+hi)*.5f;
                if (path.AtDistance(mid).DistanceTo(start)>=(mid-cursor)*floor) lo=mid; else hi=mid;
            }
            return Math.Min(path.Length,Math.Max(cursor+.02f,lo));
        }
        return path.Length;
    }

    private static float CircleCrossing(Polyline path, float cursor, Point2 center, float radius)
    {
        var rr = radius*radius;
        for (int i=1; i<path.Points.Count; i++)
        {
            if (path.ArcAt(i) <= cursor) continue;
            var end = path.Points[i]-center;
            if (Point2.Dot(end,end) < rr) continue;
            var a = path.Points[i-1]-center;
            var d = end-a;
            var aa = Point2.Dot(d,d);
            var b = Point2.Dot(a,d);
            if (aa < 1e-12f) continue;
            var det = b*b - aa*(Point2.Dot(a,a)-rr);
            if (det < 0) continue;
            var t = (MathF.Sqrt(det)-b)/aa;
            if (t < 0 || t > 1) continue;
            var arc = path.ArcAt(i-1) + t*(path.ArcAt(i)-path.ArcAt(i-1));
            if (arc > cursor) return arc;
        }
        return -1;
    }
}
