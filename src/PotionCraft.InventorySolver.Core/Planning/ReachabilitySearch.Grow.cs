using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    private readonly struct Move
    {
        public readonly Prefix Parent;
        public readonly Material Material;
        public readonly float Grind, Score;
        public readonly Point2 End;
        public Move(Prefix parent, Material material, float grind, Point2 end, float score)
        { Parent = parent; Material = material; Grind = grind; End = end; Score = score; }
    }

    // Use the nearest point along the whole usable curve to approach the
    // next turn. An endpoint beyond that turn can be much worse.
    private static float Project(IngredientPathProfile profile, Point2 aim)
    {
        var path = profile.Full;
        var min = profile.Definition.UngroundFraction * path.Length;
        var best = float.PositiveInfinity; var arc = min;
        for (var i = 1; i < path.Points.Count; i++)
        {
            if (path.ArcAt(i) < min) continue;
            var start = path.Points[i - 1];
            var d = path.Points[i] - start;
            var length = path.ArcAt(i) - path.ArcAt(i - 1);
            if (length < .000001f) continue;
            var offset = Math.Clamp(Point2.Dot(aim - start, d) / length,
                Math.Clamp(min - path.ArcAt(i - 1), 0, length), length);
            var diff = aim - start - d * (offset / length);
            var loss = Point2.Dot(diff, diff);
            if (loss < best) { best = loss; arc = path.ArcAt(i - 1) + offset; }
        }
        return profile.GrindAtArc(arc);
    }

    private RecipeStep PortalStep(VortexDefinition vortex, float angle)
    {
        var heat = _world.Physics.Vortex.HeatDependence.Evaluate(.45f) > .05f ? .45f : .8f;
        return new RecipeStep("vortex:" + vortex.Id, "漩涡传送", 0, $"加热至 {heat:P0}，传送后等待冷却",
            vortex.ExitCenter, RecipeAction.Vortex, angle, isTeleportation: true, targetHeat: heat);
    }

    // Invert the exit first. A direct portal finish needs neither a global
    // obstacle field nor a search through all possible heating positions.
    private bool DirectPortal(List<Prefix> frontier)
    {
        foreach (var vortex in _world.Map.Vortexes)
        {
            Check();
            if (RayGap(vortex.ExitCenter) > _request.ContactRadius + _world.Physics.Offset.Length ||
                !_sim.InitialPositionAllowed(vortex.ExitCenter)) continue;
            foreach (var prefix in frontier)
            foreach (var m in prefix.Steps.Length == 0 ? _openings : _materials)
            {
                Check();
                var radius = _world.Physics.Radius + _world.Physics.Offset.Length;
                if (!m.Path.Full.Bounds.Translate(prefix.Position).Overlaps(vortex.ColliderBounds.Expand(radius)) ||
                    !CanAdd(prefix.Used, m, prefix.Cost) || !_order.TerminalMaterialsSatisfied(prefix.Used.Add(m.Id))) continue;
                var g = Project(m.Path, vortex.EntryCenter - prefix.Position);
                var angle = _request.Snapshot.Brew!.Angle;
                var end = prefix.Position + m.Path.EndAtGrind(g);
                if (_sim.TouchingVortex(end, angle, -.0001f) != vortex) continue;
                var proposed = new List<RecipeStep>(prefix.Steps) { m.Step(g), PortalStep(vortex, angle) };
                _stats.VortexSimulations++;
                var arrival = Replay(proposed);
                if (_trace.Count == proposed.Count && Finish(_trace.ToArray(), arrival.Position, arrival.Angle)) return true;
            }
        }
        return false;
    }

    private List<Prefix> Grow(List<Prefix> frontier, int depth)
    {
        var moves = new List<Move>();
        var local = new List<Move>();
        var cheapest = Math.Max(.01, _materials[0].Price);
        foreach (var prefix in frontier)
        {
            Check();
            local.Clear();
            var aim = _field?.TurningWaypoint(prefix.Position, 4) ?? _target;
            foreach (var m in depth == 0 ? _openings : _materials)
            {
                Check();
                if (!CanAdd(prefix.Used, m, prefix.Cost)) continue;
                var start = local.Count;
                void Offer(float grind)
                {
                    for (var j = start; j < local.Count; j++)
                        if (Math.Abs(local[j].Grind - grind) < .0001f) return;
                    var end = prefix.Position + m.Path.EndAtGrind(grind);
                    var gap = RayGap(end);
                    var distance = _field?.DistanceAt(end) ?? float.PositiveInfinity;
                    var score = float.IsInfinity(distance) ? gap : .78f * distance + .22f * gap;
                    if (_request.AllowVortex && _sim.TouchingVortex(end, _request.Snapshot.Brew!.Angle, 0) is { } vortex)
                        score = Math.Min(score, RayGap(vortex.ExitCenter));
                    // Price is a weak preference until we have a first solution.
                    score += (float)(.025 * Math.Log(1 + (prefix.Cost + m.Price) / cheapest));
                    local.Add(new Move(prefix, m, grind, end, score));
                }
                Offer(Project(m.Path, aim - prefix.Position));
                if (_request.AllowVortex)
                {
                    var bounds = m.Path.Full.Bounds.Translate(prefix.Position);
                    foreach (var vortex in _world.Map.Vortexes)
                        if (bounds.Overlaps(vortex.ColliderBounds.Expand(_world.Physics.Radius + _world.Physics.Offset.Length)))
                            Offer(Project(m.Path, vortex.EntryCenter - prefix.Position));
                }
                foreach (var t in m.Path.Templates) Offer(t.Grind);
            }
            local.Sort(Compare);
            moves.AddRange(local.Take(Math.Max(24, _width)));
        }
        moves.Sort(Compare);

        // Give different openings several moves to prove themselves. A coarse
        // bucket is for scheduling only: a failed trajectory never claims it.
        var next = new List<Prefix>(_width);
        var seen = new HashSet<(int, int, string)>();
        var openings = new HashSet<(string, string)>();
        var deferred = new List<Move>();
        var limit = depth < 2 ? _width / 2 : _width / 5;
        foreach (var move in moves)
        {
            if (next.Count == _width) break;
            Check();
            var opening = (depth == 0 ? move.Material.Id : move.Parent.Steps[0].IngredientId, move.Material.Id);
            if (next.Count >= limit || openings.Contains(opening)) { deferred.Add(move); continue; }
            if (TryMove(move)) openings.Add(opening);
        }
        foreach (var move in deferred)
        {
            if (next.Count == _width) break;
            Check();
            TryMove(move);
        }
        return next;

        bool TryMove(Move move)
        {
            var cell = ((int)Math.Floor(move.End.X * 3), (int)Math.Floor(move.End.Y * 3), move.Material.Id);
            if (seen.Contains(cell)) return false;
            var proposed = new List<RecipeStep>(move.Parent.Steps) { move.Material.Step(move.Grind) };
            var result = Replay(proposed);
            // RecipeReplay only reports Success for a terminal collect. For
            // prefixes the completed action count is the replay witness.
            if (_trace.Count != proposed.Count || !_sim.InitialPositionAllowed(result.Position)) return false;
            var used = move.Parent.Used.Add(move.Material.Id);
            var cost = move.Parent.Cost + move.Material.Price;
            var steps = _trace.ToArray();
            next.Add(new Prefix(result.Position, steps, used, cost));
            seen.Add(cell);
            if (_request.AllowVortex && next.Count < _width &&
                _sim.TouchingVortex(result.Position, result.Angle, -.0001f) is { } vortex &&
                _sim.InitialPositionAllowed(vortex.ExitCenter))
            {
                proposed = new List<RecipeStep>(steps) { PortalStep(vortex, result.Angle) };
                _stats.VortexSimulations++;
                var portal = Replay(proposed);
                if (_trace.Count == proposed.Count)
                    next.Add(new Prefix(portal.Position, _trace.ToArray(), used, cost));
            }
            return true;
        }
    }

    private static int Compare(Move a, Move b)
    {
        var s = a.Score.CompareTo(b.Score);
        if (s != 0) return s;
        var id = string.CompareOrdinal(a.Material.Id, b.Material.Id);
        return id != 0 ? id : b.Grind.CompareTo(a.Grind);
    }
}
