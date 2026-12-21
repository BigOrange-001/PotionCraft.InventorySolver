using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private readonly List<(int Material, Node State)> _queuedSeeds = new List<(int, Node)>();
    private readonly List<int> _tailPortals = new List<int>();

    private bool ExpandGrammarNow(Node node) => _enhancedActions;

    private static bool HasMotionProgress(Node from, Node to)
    {
        if (from.Position.DistanceTo(to.Position) > 0.0001f || Math.Abs(TierRules.DeltaAngle(from.Angle, to.Angle)) > 0.01f ||
            to.Health > from.Health + 0.0001f || from.Pending.Count != to.Pending.Count) return true;
        for (var i = 0; i < from.Pending.Count; i++)
            if (from.Pending[i].Path.Signature != to.Pending[i].Path.Signature) return true;
        return false;
    }

    private Node? QueueIngredient(Node source, int index, IngredientPathProfile profile, float grind)
    {
        if (source.Stock[index] <= 0 || source.Cost >= _options.MaxIngredients ||
            ExceedsGoldBound(source.RawCost + _prices.Price(profile.Definition.Id), source.Cost + 1) ||
            !_constraints.MayAdd(source.Used, profile.Definition.Id) || source.Family >= 0 && source.Family != index) return null;
        var node = source.Copy(); var path = profile.AtGrind(grind);
        node.Cost++; node.ZeroDepth = 0; node.LastMaterialSource = null;
        node.Consume(index, profile.Definition.Id, _prices.Price(profile.Definition.Id), _prices.ProtectedPrice(profile.Definition.Id));
        if (!profile.Definition.IsTeleportation && node.Pending.Count > 0 && !node.Pending[^1].IsTeleportation)
            node.Pending[^1] = new PendingSegment(node.Pending[^1].Path.Append(path), false);
        else node.Pending.Add(new PendingSegment(path, profile.Definition.IsTeleportation));
        node.Steps.Add(new RecipeStep(profile.Definition.Id, profile.Definition.Name, grind,
            "按指定研磨比例加入一份；暂不搅拌，保留整段未来路径", node.Position,
            RecipeAction.Ingredient, node.Angle, 0, false, false, profile.Definition.IsTeleportation,
            expectedRemainingPathLength: node.Pending.Sum(p => p.Path.Length), queueOnly: true));
        return node;
    }

    private void ExpandIntermediateRotations(Node node, List<Node> output)
    {
        if (!ExpandGrammarNow(node) || !CanUseRotationSalts() || node.Pending.Count == 0 || node.Steps.Count > 0 && node.Steps[^1].Action == RecipeAction.Salt) return;
        var vector = default(Point2); foreach (var p in node.Pending) vector += p.Path.End;
        if (vector.Length < 0.1f)
            foreach (var segment in node.Pending)
                foreach (var p in segment.Path.Points) if (p.Length > vector.Length) vector = p;
        if (vector.Length < 0.1f) return;
        var target = _request.Target.Position - node.Position;
        var aim = (float)((Math.Atan2(target.Y, target.X) - Math.Atan2(vector.Y, vector.X)) * 180 / Math.PI);
        var angles = new List<float>(4) { aim };
        if (_potential is { } field)
        {
            var waypoint = field.TurningWaypoint(node.Position, Math.Min(8, vector.Length));
            var approach = waypoint - node.Position;
            if (approach.Length > .2f)
                angles.Add((float)((Math.Atan2(approach.Y, approach.X) - Math.Atan2(vector.Y, vector.X)) * 180 / Math.PI));
        }
        var ray = _request.Target.Position - _request.World.BasePosition;
        var a = Point2.Cross(new Point2(-vector.Y, vector.X), ray);
        var b = Point2.Cross(vector, ray); var c = Point2.Cross(node.Position - _request.World.BasePosition, ray);
        var magnitude = (float)Math.Sqrt(a * a + b * b);
        if (magnitude > 0.0001f && Math.Abs(c) <= magnitude)
        {
            var phi = Math.Atan2(b, a); var u = Math.Asin(-c / magnitude);
            angles.Add((float)((u - phi) * 180 / Math.PI));
            angles.Add((float)((Math.PI - u - phi) * 180 / Math.PI));
        }
        SuggestPortalRotations(node, angles);
        var salts = _request.World.Salts;
        Add(salts.SunId, salts.SunName, salts.SunDeltaDegrees, _sunStock - node.SunUsed);
        Add(salts.MoonId, salts.MoonName, salts.MoonDeltaDegrees, _moonStock - node.MoonUsed);
        void Add(string id, string name, float perGrain, int stock)
        {
            stock = AffordableSaltGrains(node, id, stock);
            if (stock <= 0 || Math.Abs(perGrain) < 0.00001f) return;
            var tested = new HashSet<int>();
            foreach (var desired in angles)
            {
                var positive = ((desired % 360) + 360) % 360;
                var directional = perGrain > 0 ? positive : positive == 0 ? 0 : positive - 360;
                var center = (int)Math.Round(directional / perGrain);
                for (var offset = -2; offset <= 2; offset++)
                {
                    var amount = center + offset;
                    if (amount <= 0 || amount > stock || !tested.Add(amount)) continue;
                    CheckBudget();
                    var rotated = RotateQueued(node, id, name, amount, perGrain);
                    if (rotated != null) output.Add(rotated);
                }
            }
        }
    }

    private Node? RotateQueued(Node node, string saltId, string name, int amount, float perGrain)
    {
        if (ExceedsGoldBound(node.RawCost + amount * _prices.Price(saltId), node.Cost)) return null;
        var delta = amount * perGrain;
        var moved = _simulator.RotateInPlace(node.Position, node.Angle, delta, node.Health); _expanded++;
        if (!moved.Success) return null;
        var next = node.Copy();
        next.Angle = ((node.Angle + delta) % 360 + 360) % 360;
        next.Pending = RotatePending(node.Pending, delta);
        next.PendingBlocked = false;
        next.Health = moved.Health; next.Minimum = Math.Min(node.Minimum, moved.Minimum);
        next.SaltGrains += amount;
        if (saltId == _request.World.Salts.SunId) next.SunUsed += amount; else next.MoonUsed += amount;
        next.RawCost += amount * _prices.Price(saltId); next.ProtectedCost += amount * _prices.ProtectedPrice(saltId);
        next.SaltCost += amount * _prices.Price(saltId);
        next.LastMaterialSource = null;
        next.Steps.Add(new RecipeStep(saltId, name + " ×" + amount + " 粒", 0,
            "暂不搅拌；加入 " + amount + " 粒" + name + "，等待整段余路转至 " + next.Angle.ToString("F2", CultureInfo.InvariantCulture) + "°",
            next.Position, RecipeAction.Salt, next.Angle, 0, false, amount: amount,
            expectedRemainingPathLength: next.Pending.Sum(p => p.Path.Length)));
        return next;
    }

    // General queue/rotate/consume macro: it only proposes rotations geometrically. Every
    // complete flight and HP transition still passes the same forward simulator and replay.
    private void ProbeQueuedRotations(Node root)
    {
        if (!_enhancedActions || !CanUseRotationSalts() || _sunStock + _moonStock == 0) return;
        var savedDeadline = _passDeadlineSeconds;
        _passDeadlineSeconds = Math.Min(SearchDeadline(_sliceEnd), _watch.Elapsed.TotalSeconds + Math.Min(.12, _options.BudgetSeconds * .18));
        try
        {
            foreach (var profile in _profiles)
            {
                if (!profile.Definition.IsTeleportation && profile.Full.End.Length < 2) continue;
                var index = Array.IndexOf(_profiles, profile);
                var node = root;
                var rotations = new List<Node>();
                for (var n = 0; n < Math.Min(profile.Stock, _options.MaxIngredients - root.Cost); n++)
                {
                    CheckBudget(); var queued = QueueIngredient(node, index, profile, 1);
                    if (queued == null) break; node = queued;
                    var future = node.Position; foreach (var p in node.Pending) future += p.Path.End;
                    if ((future - node.Position).Length + _request.ContactRadius < node.Position.DistanceTo(_request.Target.Position)) continue;
                    rotations.Clear(); ExpandIntermediateRotations(node, rotations);
                    foreach (var rotated in rotations)
                    {
                        CheckBudget(); var consumed = FlushAllPending(rotated);
                        if (consumed != null)
                        {
                            Evaluate(consumed);
                            if (NearGoalGeometry(consumed.Position)) RetainQueuedSeed(index, consumed);
                        }
                    }
                    if (HasGoalCandidate()) break;
                }
            }
        }
        catch (BudgetEndedException) { }
        finally { _passDeadlineSeconds = savedDeadline; }
    }

    private void RetainQueuedSeed(int material, Node node)
    {
        for (var i = 0; i < _queuedSeeds.Count; i++)
        {
            var old = _queuedSeeds[i];
            if (old.Material != material || old.State.Cost != node.Cost) continue;
            var error = EndpointError(node.Position); var previous = EndpointError(old.State.Position);
            if (error < previous || Math.Abs(error - previous) < 0.00001f && node.Health > old.State.Health)
                _queuedSeeds[i] = (material, node);
            return;
        }
        _queuedSeeds.Add((material, node));
    }

    private List<float> GeometryStopArcs(Polyline path)
    {
        var arcs = new List<float>(10);
        if (path.Length < 0.5f) return arcs;
        // A full backpack does not justify four arbitrary stop branches on every
        // harmless curve. Keep geometric turns and collision/zone boundaries there;
        // constrained-material and existing-tail queries also retain coarse stop arcs.
        if (_lowVariety || _request.PendingSegments.Count > 0)
        {
            arcs.Add(path.Length * 0.2f); arcs.Add(path.Length * 0.4f);
            arcs.Add(path.Length * 0.6f); arcs.Add(path.Length * 0.8f);
        }
        if (_options.Lane == SearchLane.Vortex && _options.MaxIngredients <= 4)
            AddTailRealignmentStops(path, arcs);
        var previousArc = -1f;
        for (var i = 3; i + 3 < path.Points.Count; i++)
        {
            var before = path.Points[i] - path.Points[i - 3];
            var after = path.Points[i + 3] - path.Points[i];
            var turn = Point2.Dot(before, after) < before.Length * after.Length * 0.8f;
            if ((turn || before.X * after.X < 0 || before.Y * after.Y < 0) && path.ArcAt(i) - previousArc > 0.5f)
            { arcs.Add(path.ArcAt(i)); previousArc = path.ArcAt(i); if (arcs.Count >= 10) break; }
        }
        arcs.Sort(); return arcs;
    }

    private void AddTailRealignmentStops(Polyline path, List<float> arcs)
    {
        // Stir to this arc, refill to the base, then the retained tail translates
        // to base + (full endpoint - consumed endpoint). Invert that displacement
        // against the collection center and useful portal inlets.
        var anchor = _request.World.BasePosition + path.End;
        Add(anchor - _request.Target.Position);
        if (!_vortexActive) return;
        var bounds = path.Bounds;
        var projected = new Bounds2(anchor.X - bounds.MaxX, anchor.Y - bounds.MaxY, anchor.X - bounds.MinX, anchor.Y - bounds.MinY);
        var map = _request.World.Map;
        map.QueryVortexes(projected.Expand(_request.World.Physics.Radius + _request.World.Physics.Offset.Length), _tailPortals);
        foreach (var index in _tailPortals.OrderBy(i => GuidanceDistance(map.Vortexes[i].ExitCenter)).Take(3))
            Add(anchor - map.Vortexes[index].ColliderCenter);

        void Add(Point2 point)
        {
            var distance = float.PositiveInfinity;
            var arc = 0f;
            for (var i = 1; i < path.Points.Count; i++)
            {
                var start = path.Points[i - 1];
                var delta = path.Points[i] - start;
                var squared = Point2.Dot(delta, delta);
                if (squared <= 1e-10f) continue;
                var t = Math.Clamp(Point2.Dot(point - start, delta) / squared, 0, 1);
                var difference = (start + delta * t).DistanceTo(point);
                if (difference < distance)
                {
                    distance = difference;
                    arc = path.ArcAt(i - 1) + t * (path.ArcAt(i) - path.ArcAt(i - 1));
                }
            }
            if (arc > .05f && arc < path.Length - .05f && distance < _request.ContactRadius + _request.World.Physics.Radius &&
                !arcs.Any(a => Math.Abs(a - arc) < .025f)) arcs.Add(arc);
        }
    }

    // Ordinary ingredient translations commute geometrically, but their collision exposure
    // does not. Replay short same-cost reorderings before assigning grind tolerances.
    private void RefineOrdinaryOrder()
    {
        if (_root == null || _root.Pending.Count > 0 || _request.World.Physics.SwampPathDeletion > 0) return;
        var deadline = _passDeadlineSeconds;
        _passDeadlineSeconds = Math.Min(_sliceEnd - 0.04, _watch.Elapsed.TotalSeconds + 0.025);
        try
        {
            var bestTier = _candidates.Select(c => c.Plan.PredictedTier).DefaultIfEmpty(0).Max();
            foreach (var candidate in _candidates.Where(c => c.Plan.PredictedTier == bestTier && DirectExecution(c.Plan)).Take(2).ToArray())
            {
                var steps = candidate.Plan.Steps.Where(s => s.Action == RecipeAction.Ingredient).ToArray();
                if (steps.Length < 3 || steps.Any(s => s.IsTeleportation) || steps.Take(steps.Length - 1).Any(s => !s.StirToEnd)) continue;
                for (var first = 1; first < steps.Length - 1; first++)
                {
                    CheckBudget(); _diagnostics.OrderRefinements++; var node = _root;
                    for (var i = -1; i < steps.Length; i++)
                    {
                        if (i == first) continue;
                        var step = steps[i < 0 ? first : i];
                        var index = Array.FindIndex(_profiles, p => p.Definition.Id == step.IngredientId);
                        if (index < 0) break;
                        var next = ExpandNormalAt(node, index, _profiles[index], step.GrindFraction);
                        if (next == null) break;
                        node = next;
                    }
                }
            }
        }
        catch (BudgetEndedException) { }
        finally { _passDeadlineSeconds = deadline; }
    }

    private void AddMotionStop(Node source, IngredientPathProfile? added, float grind, Polyline path,
        List<PendingSegment> trailing, List<Node> output, Point2 position, float health, float minimum, float arc)
    {
        if (arc < 0.05f || arc >= path.Length - 0.02f || health <= 0) return;
        var stop = source.Copy(); stop.Position = position; stop.Health = health; stop.Minimum = Math.Min(stop.Minimum, minimum);
        stop.Distance += arc; stop.Pending = BuildTailPending(path.TailRelative(arc), trailing);
        stop.ZeroDepth = 0; stop.LastMaterialSource = null;
        stop.Steps.Add(PathStep(added, grind, stop, arc, false));
        output.Add(stop); _diagnostics.IntermediateStops++;
    }
}
