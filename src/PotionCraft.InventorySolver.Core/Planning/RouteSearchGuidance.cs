using System;
using System.Threading;

namespace PotionCraftInventorySolver.Core.Planning;

// Target geometry shared by ingredient caps and material-family passes. It suggests
// actions only; every planner still uses its own inventory and exact state transitions.
public sealed class RouteSearchGuidance
{
    private RouteSearchGuidance(ObstaclePotential walk, ObstaclePotential? portals, OneStepCapture capture)
    { Walk = walk; Portals = portals; Capture = capture; }

    public ObstaclePotential Walk { get; }
    public ObstaclePotential? Portals { get; }
    public OneStepCapture Capture { get; }

    public static RouteSearchGuidance Prepare(SearchRequest request, CancellationToken cancellation = default)
    {
        var world = request.World;
        var grid = MapObstacleGrid.ForWorld(world);
        var start = request.Snapshot.Brew!.Position;
        var origin = world.BasePosition;
        var target = request.Target.Position;
        var spatial = world.SpatialIndex;
        var ledger = new MaterialCostLedger(request.Snapshot);
        var minimumRate = double.PositiveInfinity;
        var crystalRate = double.PositiveInfinity;
        IngredientPathProfile? crystal = null;
        var constraints = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        foreach (var item in request.Snapshot.Inventory)
        {
            if (!item.IsIngredient || item.Count <= 0 || constraints.Forbidden(item.Id)) continue;
            foreach (var definition in world.Ingredients)
            {
                if (definition.Id != item.Id) continue;
                var profile = IngredientPathProfile.For(definition, item.Count);
                var reach = 0f;
                foreach (var point in profile.Full.Points) reach = Math.Max(reach, point.Length);
                if (reach > .1f) minimumRate = Math.Min(minimumRate, item.BasePrice / reach);
                if (!definition.IsTeleportation || profile.Full.End.Length < .1f) break;
                var rate = item.BasePrice / profile.Full.End.Length;
                if (rate < crystalRate) { crystalRate = rate; crystal = profile; }
                break;
            }
        }
        var jump = crystal?.Full.End;
        var cost = crystal == null ? 0 : (float)(ledger.Price(crystal.Definition.Id) / Math.Max(.01, minimumRate));
        ObstaclePotential Build(bool avoidVortex) => ObstaclePotential.Build(world.Map, world.Physics, start, target, origin, spatial,
            avoidVortex, cancellation.ThrowIfCancellationRequested, cachedGrid: grid, crystalJump: jump, crystalCost: cost);
        var walk = Build(true);
        var portals = request.AllowVortex && world.Map.Vortexes.Count > 0 ? Build(false) : null;
        return new RouteSearchGuidance(walk, portals, new OneStepCapture(request, portals));
    }
}
