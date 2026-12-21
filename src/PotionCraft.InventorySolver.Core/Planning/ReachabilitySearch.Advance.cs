using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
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
    {
        var radial = start - vortex.EntryCenter;
        var settings = _world.Physics.Vortex;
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
        var step = PortalStep(vortex, parent.Angle);
        _stats.VortexSimulations++;
        var travel = _sim.SimulateVortex(vortex, parent.Position, parent.Angle, parent.Health, step.TargetHeat, out _);
        if (!travel.Success) return null;
        return new Prefix(vortex.ExitCenter, Append(parent.Steps, step), parent.Used,
            parent.Cost, travel.Health, parent.Angle, parent.Depth,parent.Tail);
    }
}
