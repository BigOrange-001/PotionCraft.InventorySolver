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
            var moved = RecipeReplay.Stir(_world.Physics, _sim, parent.Position, path, angle, parent.Health, Check);
            if (!moved.Success) return null;
            end = moved.EndPosition;
            health = moved.Health;
        }
        if (!_sim.InitialPositionAllowed(end)) return null;
        return new Prefix(end, Append(parent.Steps, m.Step(grind)), parent.Used.Add(m.Id),
            parent.Cost + m.Price, health, angle, parent.Depth + 1);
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
            parent.Cost, travel.Health, parent.Angle, parent.Depth);
    }
}
