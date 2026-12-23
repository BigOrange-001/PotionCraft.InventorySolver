using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    private static RecipeStep[] Append(RecipeStep[] steps, RecipeStep step)
    {
        var result = new RecipeStep[steps.Length + 1];
        Array.Copy(steps, result, steps.Length);
        result[steps.Length] = step;
        return result;
    }

    private static RecipeStep[] Append(RecipeStep[] steps, params RecipeStep[] suffix)
    {
        var result = new RecipeStep[steps.Length + suffix.Length];
        Array.Copy(steps, result, steps.Length);
        Array.Copy(suffix, 0, result, steps.Length, suffix.Length);
        return result;
    }

    // Only a settled end of a path is a checkpoint. Keep actual health (especially
    // on wine) and the displaced endpoint in a swamp. Finish still replays from scratch.
    private Prefix? Advance(Prefix parent, Material m, float grind)
    {
        var path = m.Path.AtGrind(grind);
        var angle = parent.Angle;
        Point2 end;
        float health;
        if (m.Path.Definition.IsTeleportation)
        {
            var flight = _sim.Teleport(parent.Position, path, angle, parent.Health);
            if (!flight.Success) return null;
            end = parent.Position + path.End;
            health = flight.Health;
        }
        else
        {
            var moved = RecipeReplay.Stir(_world.Physics, _routing, parent.Position, path, angle, parent.Health, Check);
            if (!moved.Success) return null;
            end = moved.EndPosition;
            health = moved.Health;
        }
        if (!_sim.InitialPositionAllowed(end)) return null;
        return new Prefix(end, Append(parent.Steps, m.Step(grind)), parent.Used.Add(m.Id),
            parent.Cost + m.Price, health, angle, parent.Depth + 1);
    }

    private static readonly float[] BendAngles = { .42f, .95f, 1.54f, 2.18f, 2.85f, 3.56f, 4.3f, 5.15f };

    // Arc length of an Archimedean spiral. This ranks moves; only replay
    // with the actual update, collision and heat kernels accepts one.
    private bool PredictArc(Point2 start, VortexDefinition vortex, float theta, out Point2 end, out float distance)
        => PredictArc(_world.Physics.Vortex, start, vortex, theta, out end, out distance);

    internal static bool PredictArc(VortexSettings settings, Point2 start, VortexDefinition vortex, float theta,
        out Point2 end, out float distance)
    {
        var radial = start - vortex.EntryCenter;
        var k = settings.SpiralStep / (2*MathF.PI);
        var a = radial.Length;
        var b = a - theta*k;
        end = start;
        distance = 0;
        if (settings.SpiralThetaPower != 1 || k <= 0 || b < .12f) return false;
        static float Integral(float r, float k)
        {
            var u = MathF.Sqrt(r*r+k*k);
            return .5f * (r*u + k*k*MathF.Log(r+u));
        }
        distance = (Integral(a,k)-Integral(b,k))/k;
        end = vortex.EntryCenter + radial.Rotate(-theta*180f/MathF.PI) * (b/a);
        return distance > .04f;
    }

    private Prefix? Bend(Edge edge, VortexDefinition vortex)
    {
        var parent = edge.Source;
        var m = edge.Ingredient;
        var angle = parent.Angle;
        var health = parent.Health;
        var start = parent.Position;
        var steps = parent.Steps;
        Polyline? tail = null;
        if (m != null)
        {
            var path = m.Path.AtGrind(edge.Grind);
            if (edge.Cut <= 0 || edge.Cut >= path.Length) return null;
            var first = RecipeReplay.Stir(_world.Physics, _routing, start, path.Prefix(edge.Cut), angle, health, Check);
            if (!first.Success) return null;
            start = first.EndPosition;
            health = first.Health;
            if (!edge.KeepTail) tail = path.TailRelative(edge.Cut);
            steps = Append(steps,new RecipeStep(m.Id,m.Path.Definition.Name,edge.Grind,"搅至漩涡入口",
                start,expectedAngle:angle,travelDistance:edge.Cut,stirToEnd:false));
        }
        var pivot = new Prefix(start,steps,m == null ? parent.Used : parent.Used.Add(m.Id),
            parent.Cost + (m?.Price ?? 0),health,angle,parent.Depth + (m == null ? 0 : 1),
            edge.KeepTail && m!=null ? new Remainder(m,parent.Steps.Length,edge.Cut) : parent.Tail);
        if (edge.Sweep <= 0)
        {
            var exit = ThroughPortal(pivot,vortex);
            if (exit == null) return null;
            pivot = exit;
        }
        else
        {
            _stats.VortexSimulations++;
            var arc = _sim.FollowArc(vortex,start,angle,health,edge.Sweep,check:Check,coolBeforeMotion:true);
            if (!arc.Success) return null;
            var step = new RecipeStep("vortex:"+vortex.Id, "漩涡转向",0,"沿漩涡转至标记处",
                arc.EndPosition,RecipeAction.VortexArc,angle,edge.Sweep);
            pivot = new Prefix(arc.EndPosition,Append(steps,step),pivot.Used,pivot.Cost,
                arc.Health,angle,pivot.Depth,pivot.Tail);
        }
        if (tail == null) return pivot;
        if (_request.RotatePathOnPour && Math.Abs(pivot.Angle-angle)>1e-6f)
            tail=tail.Rotate(pivot.Angle-angle);
        angle=pivot.Angle;
        var last = RecipeReplay.Stir(_world.Physics,_routing,pivot.Position,tail,angle,pivot.Health,Check);
        if (!last.Success || !_sim.InitialPositionAllowed(last.EndPosition)) return null;
        var stir = new RecipeStep(m!.Id,m.Path.Definition.Name,0,"继续搅拌剩余路径",
            last.EndPosition,RecipeAction.Stir,angle,tail.Length);
        return new Prefix(last.EndPosition,Append(pivot.Steps,stir),pivot.Used,pivot.Cost,
            last.Health,angle,pivot.Depth);
    }

    private Prefix? ThroughPortal(Prefix parent, VortexDefinition vortex)
    {
        if (!_sim.InitialPositionAllowed(vortex.ExitCenter) ||
            _sim.TouchingVortex(parent.Position, parent.Angle, -.0001f) != vortex) return null;
        for (;;)
        {
            Check();
            var step = PortalStep(vortex, parent.Angle);
            _stats.VortexSimulations++;
            var travel = _sim.SimulateVortex(vortex, parent.Position, parent.Angle, parent.Health,
                step.TargetHeat, out var flown,checkpoint:Check);
            if (travel.Success)
                return new Prefix(vortex.ExitCenter, Append(parent.Steps, step), parent.Used,
                    parent.Cost, travel.Health, parent.Angle, parent.Depth,parent.Tail);
            if (!_joining && _lane.Count>1 && _lane.Index%3==2) return null;
            var next=ContractSpiral(parent,vortex,flown);
            if (next==null) return null;
            parent=next;
        }
    }

    // A failed spiral gives a bound on safe travel. Rotate towards the far
    // side of the entry disk, then project the centre onto the water ray.
    // Every accepted cycle strictly contracts the radius. The length of the
    // recipe follows from physical progress, independent of ingredient count.
    private Prefix? ContractSpiral(Prefix parent,VortexDefinition vortex,float flown)
    {
        var center=vortex.EntryCenter;
        var at=parent.Position;
        var radial=at-center;
        var radius=radial.Length;
        if (radius<.14f || _world.Physics.Vortex.SpiralThetaPower!=1) return null;
        var away=center-_world.BasePosition;
        if (away.Length<.01f) return null;
        var theta=MathF.Atan2(Point2.Cross(away,radial),Point2.Dot(away,radial));
        if (theta<0) theta+=MathF.PI*2;
        var limit=Math.Max(0,flown-.09f);
        if (PredictArc(at,vortex,theta,out _,out var alignment))
            limit=Math.Min(limit,alignment);
        var direct=Point2.Dot(radial,away)/away.Length;
        if (direct>radius*.96f) limit=0;
        // Try a stop on the safe side of the last contact. Earlier stops
        // are useful when the predicted chord is itself blocked by bones.
        for (float arc=limit; ;arc*=.63f)
        {
            Check();
            bool skip=arc<.055f;
            var pivot=skip ? parent : Bend(new Edge(parent,null,0,default,vortex,0,arc,false),vortex);
            if (pivot!=null)
            {
                var ray=_world.BasePosition-pivot.Position;
                if (ray.Length<.001f) return null;
                ray/=ray.Length;
                var pull=Point2.Dot(center-pivot.Position,ray);
                if (pull>.035f)
                {
                    var end=pivot.Position+ray*(pull-.012f);
                    if (end.DistanceTo(center)<radius-.03f &&
                        Pull(pivot,end) is { } next && _sim.TouchingVortex(end,next.Angle,-.012f)==vortex)
                        return next;
                }
            }
            if (skip) return null;
        }
    }
}
