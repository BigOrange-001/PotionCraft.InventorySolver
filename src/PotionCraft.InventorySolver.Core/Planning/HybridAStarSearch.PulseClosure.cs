using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private static readonly float[] PulseLevels = { .12f, .25f, .4f, .6f, .8f, 1f };
    private readonly List<int> _rotationPortals = new List<int>();

    private void SuggestPortalRotations(Node node, List<float> output)
    {
        if (_options.Lane != SearchLane.Vortex || !_vortexActive || node.Pending.Count != 1 || node.Pending[0].IsTeleportation) return;
        var world = _request.World;
        var path = node.Pending[0].Path;
        var reach = 0f;
        foreach (var point in path.Points) reach = Math.Max(reach, point.Length);
        if (reach < .05f) return;
        world.Map.QueryVortexes(new Bounds2(node.Position.X - reach, node.Position.Y - reach,
            node.Position.X + reach, node.Position.Y + reach), _rotationPortals);
        Span<float> quality = stackalloc float[3];
        Span<float> rotations = stackalloc float[3];
        quality.Fill(float.PositiveInfinity);
        foreach (var index in _rotationPortals)
        {
            CheckBudget();
            var vortex = world.Map.Vortexes[index];
            var desired = vortex.ColliderCenter - node.Position;
            var distance = desired.Length;
            if (distance < .01f || distance > reach) continue;
            var angle = 0f;
            var best = float.PositiveInfinity;
            for (var i = 1; i < path.Points.Count; i++)
            {
                var start = path.Points[i - 1];
                var delta = path.Points[i] - start;
                var square = Point2.Dot(delta, delta);
                if (square < 1e-10f) continue;
                var center = -Point2.Dot(start, delta) / square;
                var nearest = start + delta * center;
                var root2 = (distance * distance - Point2.Dot(nearest, nearest)) / square;
                if (root2 < 0) continue;
                var root = MathF.Sqrt(root2);
                Test(center - root);
                Test(center + root);

                void Test(float t)
                {
                    if (t < 0 || t > 1) return;
                    var contact = start + delta * t;
                    var turn = (float)(Math.Atan2(Point2.Cross(contact, desired), Point2.Dot(contact, desired)) * 180 / Math.PI);
                    var shiftedTail = vortex.ExitCenter + (path.End - contact).Rotate(turn);
                    var rank = Math.Min(EndpointError(shiftedTail), GuidanceDistance(shiftedTail)) + Math.Abs(turn) * .015f;
                    if (rank < best) { best = rank; angle = turn; }
                }
            }
            for (var i = 0; i < quality.Length; i++)
            {
                if (best >= quality[i]) continue;
                for (var j = quality.Length - 1; j > i; j--) { quality[j] = quality[j - 1]; rotations[j] = rotations[j - 1]; }
                quality[i] = best; rotations[i] = angle;
                break;
            }
        }
        for (var i = 0; i < quality.Length; i++)
            if (float.IsFinite(quality[i]) && Math.Abs(rotations[i]) >= .25f) output.Add(rotations[i]);
    }

    // Optimize the local heat control against the retained tail's geometry, then
    // validate every accepted trial using full swept movement and genuine HP.
    private void ExpandHeatPulses(Node node, List<Node> output)
    {
        if (_options.Lane != SearchLane.Vortex || !_vortexActive ||
            _simulator.TouchingVortex(node.Position, node.Angle, extraClearance: 0) == null) return;
        var from = node.Position;
        var tail = default(Point2);
        foreach (var segment in node.Pending) tail += segment.Path.End;
        var previousHeat = 0f;
        var bestHeat = 0f;
        var lower = 0f;
        var upper = 1f;
        var best = ClosureError(from);
        for (var index = 0; index < PulseLevels.Length; index++)
        {
            var heat = PulseLevels[index];
            var error = TryHeat(heat);
            if (error < best)
            {
                best = error; bestHeat = heat; lower = previousHeat;
                upper = index + 1 < PulseLevels.Length ? PulseLevels[index + 1] : heat;
            }
            previousHeat = heat;
        }
        // Refine only a local bracket that moves the bottle or its saved tail into
        // range of a collection attempt. Long-route discovery stays on the frontier.
        if (bestHeat == 0 || best > _request.ContactRadius + 0.35f) return;
        for (var i = 0; i < 6 && upper - lower > .002f; i++)
        {
            var middle = (lower + upper) * .5f;
            var left = MathF.Round((lower + middle) * 500) / 1000;
            var right = MathF.Round((middle + upper) * 500) / 1000;
            var leftScore = TryHeat(left);
            var rightScore = TryHeat(right);
            if (leftScore < rightScore) upper = right;
            else lower = left;
        }

        float TryHeat(float heat)
        {
            CheckBudget();
            if (!(heat > 0)) return float.PositiveInfinity;
            var trial = _simulator.SimulateHeatPulse(from, node.Angle, node.Health, heat);
            if (!trial.Travel.Success) return float.PositiveInfinity;
            var child = node.Copy();
            child.Position = trial.Position; child.Health = trial.Travel.Health;
            child.Minimum = Math.Min(child.Minimum, trial.Travel.Minimum);
            child.Distance += trial.Distance; child.LastMaterialSource = null;
            if (!HasMotionProgress(node, child)) return float.PositiveInfinity;
            child.Steps.Add(new RecipeStep("pulse", "有限加热后等待冷却", 0,
                "加热至 " + heat.ToString("P1", System.Globalization.CultureInfo.InvariantCulture) + " 后停火；等待热度归零，保留余路",
                child.Position, RecipeAction.VortexPulse, child.Angle, trial.Distance, false, targetHeat: heat,
                expectedRemainingPathLength: PendingLength(child)));
            Evaluate(child);
            output.Add(child);
            var error = ClosureError(child.Position);
            if (error <= _request.ContactRadius * .3f && child.Pending.Count > 0)
                FlushAllPending(child);
            return error;
        }

        float ClosureError(Point2 position)
        {
            var result = Math.Min(EndpointError(position), EndpointError(position + tail));
            // A pulse translates the as-yet unconsumed hints. The best collection
            // point may be inside a bent remaining path, before its endpoint.
            foreach (var segment in node.Pending)
            {
                var path = segment.Path;
                if (!segment.IsTeleportation)
                    for (var i = 1; i <= 3; i++) result = Math.Min(result, EndpointError(position + path.AtDistance(path.Length * i * .25f)));
                position += path.End;
            }
            return result;
        }
    }
}
