using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A path is usable before its unground endpoint. At an intermediate stop
    // the unused tail remains attached and can be translated by water or a portal.
    private bool ControlFinish(Prefix node, Material material, bool thorough)
    {
        var def = material.Path.Definition;
        var path = material.Path.Full;
        var basePoint = _world.BasePosition;
        var p = node.Position;
        var needed = (_target - basePoint).Length;
        var offset = p - basePoint;
        var stockCost = node.Cost + material.Price;
        var depth = node.Depth + 1;
        var pool = _lane.Shared.Pool!;
        if (!WorthTrying(depth, stockCost, pool)) return false;
        var min = def.UngroundFraction * path.Length;
        var direction = _axis;
        var straight = Math.Abs(TierRules.DeltaAngle(node.Angle, _world.BaseAngle)) < .0001f;
        var radius = _world.Physics.Radius;
        var delta = _target - p;
        var reach = path.Length;
        var near = RayGap(p) <= reach + .08f;
        var trials = 0;
        if (near && straight && !def.IsTeleportation)
        {
            // E = P + path(s) - f * (P + path(t) - origin), t <= s.
            // Zero transverse error determines f exactly. Each segment in s
            // then has a linear interval of feasible solutions, including f=0.
            int stride = thorough ? 1 : Math.Max(1, path.Points.Count / 7);
            int first = offset.Length < .01f ? 1 : 0;
            // Several neighbouring cuts usually translate the next stroke
            // onto the very same wall. Keep distinct translations before
            // spending the replay budget, including late cuts on the bend.
            var draws=thorough && node.Depth==0
                ? new Dictionary<(int,int,int),(float cut,float arc,Point2 shift)>() : null;
            for (var k = first; k < path.Points.Count - 1; k += stride)
            {
                if ((k & 15) == 0) Check();
                var cut = path.ArcAt(k);
                var v = offset + path.Points[k];
                var yv = Point2.Cross(direction, v);
                if (Math.Abs(yv) < .00001f) continue;
                for (var j = path.Points.Count - 1; j > k; j--)
                {
                    var end = offset + path.Points[j];
                    var f = Point2.Cross(direction, end) / yv;
                    var b = path.Points[j-1] - path.Points[j];
                    var df = Point2.Cross(direction, b) / yv;
                    var lo = 0f; var hi = 1f;
                    if (!ClipPositive(f, df, ref lo, ref hi) ||
                        !ClipPositive(1-f, -df, ref lo, ref hi) ||
                        !ClipPositive(Point2.Dot(direction,end-v*f)-needed,
                            Point2.Dot(direction,b-v*df), ref lo,ref hi)) continue;
                    var t = (lo+hi) * .5f;
                    var amount = Math.Clamp(f + t * df, 0, 1) * v.Length;
                    var arc = path.ArcAt(j) + t * (path.ArcAt(j-1) - path.ArcAt(j));
                    if (amount < .003f || arc < cut+.005f) continue;
                    if (draws!=null)
                    {
                        var shift=v*(amount/v.Length);
                        var cell=((int)MathF.Round(shift.X*10),(int)MathF.Round(shift.Y*10),(int)MathF.Floor(cut));
                        if (!draws.TryGetValue(cell,out var prev) ||
                            (end+b*t-shift-(_target-basePoint)).Length<(offset+path.AtDistance(prev.arc)-prev.shift-(_target-basePoint)).Length)
                            draws[cell]=(cut,arc,shift);
                        continue;
                    }
                    var from = basePoint + v;
                    var pulled = from - v * (amount/v.Length);
                    var pull = new RecipeStep("base:" + _request.Snapshot.BaseId,"倒基底",0,"倒到标记处停手",
                        pulled,RecipeAction.Pour,node.Angle,amount);
                    if (Submit(arc,cut,pull,pulled + path.AtDistance(arc) - path.Points[k])) return true;
                    if (trials >= (thorough ? 12 : 2)) break;
                }
                if (trials >= (thorough ? 12 : 2)) break;
            }
            if (draws!=null && draws.Count>0)
            {
                var candidates=new List<(float cut,float arc,Point2 shift)>(draws.Values);
                var separation=new float[candidates.Count];
                for (int i=0;i<separation.Length;i++) separation[i]=float.PositiveInfinity;
                int index=0;
                for (int n=0;n<Math.Min(72,candidates.Count);n++)
                {
                    var sample=candidates[index];
                    var pulled=p+path.AtDistance(sample.cut)-sample.shift;
                    var pull=new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒到标记处停手",
                        pulled,RecipeAction.Pour,node.Angle,sample.shift.Length);
                    if (Submit(sample.arc,sample.cut,pull,p+path.AtDistance(sample.arc)-sample.shift)) return true;
                    float farthest=0;
                    for (int i=0;i<candidates.Count;i++)
                    {
                        var d=candidates[i];
                        var v=d.shift-sample.shift;
                        var dist=Point2.Dot(v,v)+.025f*Math.Abs(d.cut-sample.cut)+.01f*Math.Abs(d.arc-sample.arc);
                        separation[i]=Math.Min(separation[i],dist);
                        if (separation[i]>farthest) { farthest=separation[i]; index=i; }
                    }
                    if (farthest<.00001f) break;
                }
            }
        }
        if (thorough && near && straight && !def.IsTeleportation && node.Depth<2 &&
            (DrawToGoal(node,material) || TwoPulls(node,material))) return true;
        if (!def.IsTeleportation && _request.AllowVortex && (thorough || node.Depth < 4))
        {
            var region = path.Bounds.Translate(p);
            foreach (var portal in _world.Map.Vortexes)
            {
                if (!region.Overlaps(portal.ColliderBounds.Expand(radius)) || RayGap(portal.ExitCenter) > reach+.1f) continue;
                var reach2 = portal.ColliderRadius + radius - .015f;
                var heat = PortalStep(portal, node.Angle);
                trials = 0;
                for (int i=1; i<path.Points.Count-1; i+=thorough ? 1 : 4)
                {
                    if ((i&15)==1) Check();
                    if ((p + path.Points[i] - portal.ColliderCenter).Length > reach2) continue;
                    var cut = path.ArcAt(i);
                    var shift = portal.ExitCenter - path.Points[i];
                    if (VisitRay(shift, path, i, (arc,end) => Submit(arc,cut,heat,end))) return true;
                    if (trials >= 5) break;
                }
            }
        }
        if (!near) return false;
        if (!def.IsTeleportation && VisitRay(p,path,0,(arc,end) =>
            arc < min-.002f && Submit(arc,0,null,end))) return true;
        if (!_request.AllowRotationSalts || _order.ForbidsSalts || (!thorough && node.Depth > 2)) return false;
        var turn = TierRules.DeltaAngle(node.Angle, _request.Target.Rotation);
        var aim = MathF.Atan2(delta.Y,delta.X);
        var salts = _world.Salts;
        var last = 0;
        var tries = 0;
        foreach (var salt in _request.Snapshot.Inventory)
        {
            float unit = salt.Id == salts.SunId ? salts.SunDeltaDegrees : salt.Id == salts.MoonId ? salts.MoonDeltaDegrees : 0;
            if (Math.Abs(unit) < .00001f || salt.Count <= 0) continue;
            int sign = Math.Sign(unit);
            int wanted = (int)Math.Round(turn/unit);
            if (wanted > 0 && Spin(wanted)) return true;
            // Match the length of the required displacement, then solve the
            // rotation analytically. An additional pour is allowed at the end.
            for (int i=path.Points.Count-1; i>0; i--)
            {
                var r = path.Points[i];
                if (r.Length < delta.Length - .075f && r.Length < RayGap(p)-.075f) continue;
                if ((i & 31) == 0) Check();
                var deg = TierRules.DeltaAngle(0,(aim - MathF.Atan2(r.Y,r.X))*(180f/MathF.PI));
                if (Math.Sign(deg) != sign || !thorough && Math.Abs(deg) > Math.Abs(turn)+15) continue;
                var grains = (int)Math.Round(deg/unit);
                if (Math.Abs(last - grains) < (thorough ? 1 : 6)) continue;
                if (Spin(grains)) return true;
                if (tries >= (thorough ? 80 : 5)) break;
            }

            bool Spin(int grains)
            {
                if (grains <= 0 || grains > salt.Count || !WorthTrying(depth, stockCost+salt.BasePrice*grains,pool)) return false;
                last = grains; tries++;
                var rotation = grains*unit;
                var rotated = path.Rotate(rotation);
                var angle = node.Angle + rotation;
                return VisitRay(p, rotated, 0, (arc,end) =>
                {
                    if (arc < min && def.IsTeleportation) return false;
                    var grind = material.Path.GrindAtArc(arc);
                    var add = new RecipeStep(def.Id,def.Name,grind,"投料后先不搅拌",p,
                        expectedAngle:node.Angle, isTeleportation:def.IsTeleportation, queueOnly:true);
                    var spin = new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",p,RecipeAction.Salt,angle,amount:grains);
                    var stir = new RecipeStep(def.Id, def.Name,0,def.IsTeleportation ? "等待晶体传送" : "沿旋转后的路径搅拌",
                        end,def.IsTeleportation ? RecipeAction.Teleport : RecipeAction.Stir,angle,arc,
                        arc >= min, isTeleportation:def.IsTeleportation);
                    return Finish(Append(node.Steps, add, spin, stir),end,angle);
                });
            }
        }
        return false;

        bool Submit(float arc, float cut, RecipeStep? action, Point2 end)
        {
            Check();
            trials++;
            var grind = material.Path.GrindAtArc(arc);
            var partial = arc < path.Length - .01f;
            if (partial) grind = 1;
            var stop = action == null ? arc : cut;
            var add = new RecipeStep(def.Id,def.Name,grind,stop <= .0001f ? "投料后先不搅拌" : "搅至标记处",
                null,expectedAngle:node.Angle,travelDistance:stop,stirToEnd:action == null && !partial && arc >= min,
                queueOnly:stop <= .0001f);
            if (action == null) return Finish(Append(node.Steps,add),end,node.Angle);
            var stir = new RecipeStep(def.Id,def.Name,0,"继续搅拌剩余路径",end,RecipeAction.Stir,node.Angle,
                arc-cut,!partial && arc>=min);
            return Finish(Append(node.Steps,add,action,stir),end,node.Angle);
        }
    }

    private bool VisitRay(Point2 origin, Polyline path, int first, Func<float,Point2,bool> visit)
    {
        for (int i = path.Points.Count-1; i>first; --i)
        {
            var a = origin + path.Points[i-1];
            var b = origin + path.Points[i];
            var side = Point2.Cross(_axis,a-_target);
            var change = Point2.Cross(_axis,b-a);
            if (Math.Abs(change) < 1e-6f && Math.Abs(side) > .0001f) continue;
            // For an overlapping segment, prefer the exact target itself.
            // Overshooting and pouring back would undo part of a rotation.
            var t = Math.Abs(change) < 1e-6f
                ? Math.Clamp(Point2.Dot(_target-a,b-a) / Math.Max(1e-10f, Point2.Dot(b-a,b-a)), 0, 1)
                : -side/change;
            if (t < 0 || t > 1) continue;
            var end = a + (b-a)*t;
            if (Point2.Dot(_axis,end-_target) < -.05f) continue;
            if (visit(path.ArcAt(i-1)+(path.ArcAt(i)-path.ArcAt(i-1))*t,end)) return true;
        }
        return false;
    }

    private static bool ClipPositive(float start, float rate, ref float lo, ref float hi)
    {
        if (Math.Abs(rate) < 1e-7f) return start >= 0;
        if (rate < 0) hi = Math.Min(hi, -start/rate);
        else lo = Math.Max(lo, -start/rate);
        return lo <= hi;
    }
}
