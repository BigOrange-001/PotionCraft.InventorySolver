using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Split one long ingredient into chords. Salt turns the unconsumed tail,
    // so subsequent chords need only the change relative to the current turn.
    // Chord count is determined by shape/length, independently of the piece cap.
    private void SteerSingle(Prefix root, Material m, bool guided = false)
    {
        var pool = _lane.Shared.Pool!;
        var path = m.Path.Full;
        if (_options.MaxIngredients < 1 || m.Path.Definition.IsTeleportation ||
            !CanAdd(root.Used,m,root.Cost) || !_order.TerminalMaterialsSatisfied(root.Used.Add(m.Id)) ||
            !WorthTrying(1,m.Price,pool) || path.Length < _target.DistanceTo(root.Position)-.05f) return;
        var salts = _world.Salts;
        var sun = _request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.SunId && i.Count > 0);
        var moon = _request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.MoonId && i.Count > 0);
        if (sun == null && moon == null) return;
        var towards = _target - root.Position;
        var normal = new Point2(-towards.Y,towards.X)/Math.Max(.01f,towards.Length);
        var middle = root.Position + towards*.5f;
        var excess = path.Length - towards.Length;
        var lateral = Math.Min(6f,MathF.Sqrt(Math.Max(0,path.Length*path.Length-towards.Length*towards.Length))*.4f);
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

        void Attempt(float size, Point2 via, bool corner, float deviation)
        {
            var cursor = 0f;
            var p = root.Position;
            var spin = 0f;
            var cost = m.Price;
            var steps = new List<RecipeStep> { new(m.Id,m.Path.Definition.Name,1,"投料后先不搅拌",p,
                expectedAngle:root.Angle,queueOnly:true) };
            while (cursor < path.Length - .005f)
            {
                Check();
                if (path.Length - cursor < _target.DistanceTo(p)-.05f) return;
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
                var arc = Math.Min(path.Length,cursor+size);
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
                    if (salt == null || salt.Count < grains) return;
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
                if (!last && p.DistanceTo(_target) > .04f) continue;
                if (Finish(steps.ToArray(),p,root.Angle+spin)) Publish();
                return;
            }
        }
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
