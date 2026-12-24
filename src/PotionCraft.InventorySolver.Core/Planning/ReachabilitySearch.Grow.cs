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
    internal static float Project(IngredientPathProfile profile, Point2 aim)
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
                var added = Advance(prefix, m, g);
                var exit = added == null ? null : ThroughPortal(added, vortex);
                if (exit != null && Finish(exit.Steps, exit.Position, exit.Angle)) return true;
            }
        }
        return false;
    }

    // Compare only arrivals at the same exit. Never discard the last
    // copy of a scarce ingredient or progress on an order constraint.
    internal static bool CoversLanding(Prefix a, Prefix b, Material[] materials, int cap, OrderConstraints order) =>
        a.Position.X == b.Position.X && a.Position.Y == b.Position.Y && a.Health >= b.Health &&
        CoversResources(a, b, materials, cap, order);

    private static bool CoversResources(Prefix a, Prefix b, Material[] materials, int cap, OrderConstraints order)
    {
        if (a.Angle != b.Angle || a.Tail != b.Tail || a.Depth != b.Depth || a.Cost > b.Cost) return false;
        if (ReferenceEquals(a.Used, b.Used)) return true;
        int left = cap - a.Depth;
        foreach (var m in materials)
        {
            a.Used.TryGetValue(m.Id, out int x);
            if (m.Limit - x >= left) continue;
            b.Used.TryGetValue(m.Id, out int y);
            if (x > y) return false;
        }
        return order.StateSignature(a.Used) == order.StateSignature(b.Used);
    }

    private List<Prefix> Grow(List<Prefix> frontier, int depth)
    {
        var moves = new List<Move>();
        var local = new List<Move>();
        var cheapest = Math.Max(.01, _materials[0].Price);
        // Walk and teleport are separate decisions. Only a successful
        // simulation is allowed to compete from the far side of a gate.
        // The static field can lead back to the same portal. Rotate
        // priorities among lanes when neither field nor ray improves.
        int mode = _lane.Stagnant < 3 ? 0 : 1 + (_lane.Index + _lane.Stagnant / 3 - 1) % 3;
        var visited = mode == 0 ? null : new HashSet<(int,int)>(frontier.Select(p => Bucket(p.Position)));
        static (int,int) Bucket(Point2 p) => ((int)Math.Floor(p.X), (int)Math.Floor(p.Y));
        float Rank(Point2 end, double cost)
        {
            var gap = RayGap(end);
            var walk = mode == 1 || mode == 3 ? float.PositiveInfinity :
                _field?.DistanceAt(end, mode == 2 ? .35f : 1f) ?? float.PositiveInfinity;
            float score = mode switch
            {
                1 => .6f * end.DistanceTo(_target) + .4f * gap,
                3 => gap,
                _ => float.IsFinite(walk) ? .78f * walk + .22f * gap : gap
            };
            if (visited != null && visited.Contains(Bucket(end))) score += 6;
            return score + (float)(.025 * Math.Log(1 + cost / cheapest));
        }
        foreach (var prefix in frontier)
        {
            Check();
            local.Clear();
            var aim = mode == 1 ? _target : _field?.TurningWaypoint(prefix.Position, 4) ?? _target;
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
                    var score = Rank(end, prefix.Cost + m.Price);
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
        var landings = new Dictionary<VortexDefinition,List<Prefix>>();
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
        if (landings.Count != 0)
        {
            // Compete on actual endpoints, never on the predicted value
            // of the entrance. Keep the relative order of walks. Offer
            // each distinct portal before its other inventory variants.
            var ranked = landings.Values.SelectMany(group => group
                .Select(p => (stop:p, score:Rank(p.Position, p.Cost)))
                .OrderBy(x => x.score).ThenByDescending(x => x.stop.Health)
                .Select((x, index) => (x.stop, x.score, index)))
                .OrderBy(x => x.index).ThenBy(x => x.score);
            var scores = next.Select(p => Rank(p.Position, p.Cost)).ToList();
            int admitted = 0;
            foreach (var x in ranked)
            {
                if (next.Count == _width)
                {
                    int worst = -1;
                    for (int i = 0; i < scores.Count; ++i)
                        if (scores[i] > (worst < 0 ? x.score : scores[worst])) worst = i;
                    if (worst < 0) continue;
                    next.RemoveAt(worst);
                    scores.RemoveAt(worst);
                }
                int at = scores.FindIndex(s => x.score < s);
                if (at < 0) at = next.Count;
                next.Insert(at, x.stop);
                scores.Insert(at, x.score);
                if (++admitted >= _width / 4) break;
            }
        }
        return next;

        bool TryMove(Move move)
        {
            var cell = ((int)Math.Floor(move.End.X * 3), (int)Math.Floor(move.End.Y * 3), move.Material.Id);
            if (seen.Contains(cell)) return false;
            var result = Advance(move.Parent, move.Material, move.Grind);
            if (result == null) return false;
            next.Add(result);
            seen.Add(cell);
            if (!_request.AllowVortex ||
                _sim.TouchingVortex(result.Position, result.Angle, -.0001f) is not { } vortex) return true;

            // At the base heading, stirring and a corrective pull cannot
            // change the angle. Even a perfect crossing cannot improve on
            // an equivalent arrival with full health. Keep the walk above.
            int cap = Math.Min(_options.MaxIngredients, SharedParetoPool.MaxCount);
            landings.TryGetValue(vortex, out var group);
            if (group != null && result.Angle == _world.BaseAngle && result.Tail == null &&
                group.Any(p => p.Health >= 1 && CoversResources(p, result, _materials, cap, _order)))
            {
                _stats.SkippedLandings++;
                return true;
            }
            if (ThroughPortal(result, vortex) is not { } exit) return true;
            _stats.BeamLandings++;
            if (group == null) landings[vortex] = group = new List<Prefix>();
            else _stats.RepeatedLandings++;
            if (group.Any(p => CoversLanding(p, exit, _materials, cap, _order))) return true;
            group.RemoveAll(p => CoversLanding(exit, p, _materials, cap, _order));
            group.Add(exit);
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
