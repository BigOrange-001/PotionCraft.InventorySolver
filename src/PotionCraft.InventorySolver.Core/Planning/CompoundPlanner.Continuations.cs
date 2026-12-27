using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    // Keep both low-cost prefixes and those with useful displacement left
    // after collection. Water can discard a radial overshoot for free.
    private static List<Node> RankHandoffs(List<Node> nodes, EffectGoal next, Point2 home,
        OptimizationMode mode, int width)
    {
        var target = next.Target.Position;
        double Estimate(Node node)
        {
            var point = node.State.Brew!.Position;
            float Gap(Point2 p)
            {
                var inward = home - p;
                var t = Math.Clamp(Point2.Dot(target - p, inward) /
                    Math.Max(.000001f, Point2.Dot(inward, inward)), 0, 1);
                return (p + inward * t).DistanceTo(target);
            }
            // A crossing on the existing stroke needs no more ingredients,
            // even if its far endpoint would overshoot the effect.
            var gap = float.PositiveInfinity;
            foreach (var part in node.Pending)
            {
                if (!part.IsTeleportation)
                {
                    var nearest = part.Path.Points.Min(p => (point + p).DistanceTo(target));
                    if (nearest <= next.Radius) gap = Math.Min(gap, nearest);
                }
                point += part.Path.End;
            }
            return Math.Min(gap, Gap(point));
        }
        var estimates = nodes.Distinct().ToDictionary(n => n, Estimate);
        var cheap = estimates.Keys.OrderBy(n => mode == OptimizationMode.CountFirst
            ? n.Steps.Count(s => s.Action == RecipeAction.Ingredient) : n.Cost).ThenBy(n => estimates[n]);
        var close = estimates.Keys.OrderBy(n => estimates[n]).ThenBy(n => n.Cost);
        var ranked = cheap.Zip(close, (a, b) => new[] { a, b }).SelectMany(x => x).Distinct();
        // Reordering ingredients often yields almost the same starting
        // point for the next search. Give distinct handoffs the first
        // slots, then fill spare slots with the alternative histories.
        var cells = new HashSet<(int, int, int, int, int, int)>();
        var first = new List<Node>();
        var rest = new List<Node>();
        foreach (var node in ranked)
        {
            var brew = node.State.Brew!;
            var end = brew.Position;
            foreach (var part in node.Pending) end += part.Path.End;
            static int Bin(float x) => (int)Math.Round(x * 50);
            var cell = (Bin(brew.Position.X), Bin(brew.Position.Y), Bin(end.X), Bin(end.Y),
                Bin(brew.Angle), Bin(brew.Health));
            if (cells.Add(cell)) first.Add(node);
            else rest.Add(node);
            if (first.Count == width) return first;
        }
        return first.Concat(rest).Take(width).ToList();
    }

    // Intersect an oriented stroke with the desired grade disk, rather
    // than the much larger contact collider. The final replay checks the
    // inner boundary as well (a stronger effect can invalidate the order).
    internal static float AimRadius(WorldSnapshot world, EffectGoal goal, float angle, out float outer)
    {
        float contact = goal.Radius + world.Physics.Offset.Length;
        var delta = TierRules.DeltaAngle(angle, goal.Target.Rotation);
        float Boundary(int tier)
        {
            if (tier == 1) return contact;
            if (tier > 3) return 0;
            float lo = 0, hi = contact;
            for (int k = 0; k < 18; k++)
            {
                var mid = (lo + hi) * .5f;
                if (world.Tiers.Tier(mid, delta, float.PositiveInfinity) >= tier) lo = mid;
                else hi = mid;
            }
            return lo;
        }
        outer = Boundary(goal.Tier);
        var inner = Boundary(goal.Tier + 1);
        // When a stroke goes straight through the center, both ends of
        // the outer chord are grade boundaries. Aim inside the annulus.
        return goal.Tier == 3 ? outer : (outer + inner) * .5f;
    }

    private static void Crossings(WorldSnapshot world, EffectGoal goal, Point2 start, float angle,
        Polyline path, Func<float, bool> visit)
    {
        if (goal.Tier==1 && FirstStroke(world,goal,start,angle,path,path.Length,visit)) return;
        var radius = AimRadius(world, goal, angle, out var outer);
        if (radius < .00001f) return;
        var center = goal.Target.Position - start;
        if (!ReachabilitySearch.InsideDisk(path, center, radius, .001f, path.Length, visit) && radius < outer)
            ReachabilitySearch.InsideDisk(path, center, outer, .001f, path.Length, visit);
    }

    // At a waypoint, stirring to the effect need not consume the whole
    // ingredient. Preserve the paid suffix as a competing handoff.
    private static void ThroughStroke(SearchRequest segment, EffectGoal goal,
        Func<IReadOnlyList<RecipeStep>, bool> accept, Func<bool> expired)
    {
        var brew = segment.Snapshot.Brew!;
        var inventory = segment.Snapshot.Inventory.Where(i => i.IsIngredient && i.Count > 0)
            .ToDictionary(i => i.Id);
        foreach (var def in segment.World.Ingredients)
        {
            if (expired()) return;
            if (def.IsTeleportation || !inventory.TryGetValue(def.Id, out var item)) continue;
            var path = IngredientPathProfile.For(def, item.Count).Full;
            Crossings(segment.World, goal, brew.Position, brew.Angle, path, travel =>
            {
                if (expired()) return true;
                var at = brew.Position + path.AtDistance(travel);
                return accept(new[] {
                    new RecipeStep(item.Id, item.Name, 1, "搅到药效，保留余路", at,
                        expectedAngle: brew.Angle, travelDistance: travel, stirToEnd: travel >= path.Length),
                    new RecipeStep("effect:" + goal.Target.EffectId, goal.Target.Name, 0, "", at,
                        RecipeAction.Collect, brew.Angle, amount: goal.Tier)
                });
            });
        }
    }

    // For any pivot s, a pour translates the remaining stroke along the
    // ray back to base. Solve the continuous dose and stop u together:
    // start + path(u) + inward(s) * dose = desired point, with u > s.
    // For tilted bottles the remaining path also rotates; only use this
    // translation shortcut at the base angle. Replay checks the full pot.
    private static void PourThrough(WorldSnapshot world, EffectGoal goal, Point2 start, float angle,
        Polyline path, List<RecipeStep> bridge, Func<IReadOnlyList<RecipeStep>, bool> accept,
        Func<bool> expired)
    {
        if (Math.Abs(TierRules.DeltaAngle(angle, world.BaseAngle)) > .0001f || path.Length < .01f) return;
        var desired = goal.Target.Position - start;
        var home = world.BasePosition;
        var radius = AimRadius(world, goal, angle, out _);
        if (radius < .00001f || (start - home).Length + path.Length + goal.Radius < (goal.Target.Position - home).Length)
            return;
        var axis = new Point2(1, 0);
        var points = new PourRayTrack.Vertex[path.Points.Count];
        for (int i = 0; i < points.Length; i++) points[i] = new(path.Points[i], axis, path.ArcAt(i));
        var stroke = PourRayTrack.FromArc(points);
        for (int i = 0; i < points.Length - 1 && !expired(); i++)
        {
            float cursor = path.ArcAt(i);
            var pivot = start + path.Points[i];
            var inward = home - pivot;
            var length = inward.Length;
            if (length < .012f) continue;
            var ray = PourRayTrack.FromArc(new PourRayTrack.Vertex[] {
                new(default, axis, 0), new(inward, axis, length)
            });
            bool Try(Point2 aim)
            {
                if (!stroke.NearestPair(ray, aim, axis, cursor + .005f, length - .005f,
                    goal.Tier == 3 ? .8f * radius : .002f, out var end, out var draw) || draw < .005f) return false;
                var shift = inward * (draw / length);
                var at = start + path.AtDistance(end) + shift;
                var proposal = new List<RecipeStep>(bridge);
                if (cursor > 0) proposal.Add(new RecipeStep("", "沿余路搅拌", 0, "搅至加水点",
                    pivot, RecipeAction.Stir, angle, cursor, false));
                proposal.Add(new RecipeStep("", "倒基底液", 0, "加水调整余路",
                    pivot + shift, RecipeAction.Pour, angle, draw));
                proposal.Add(new RecipeStep("", "沿余路搅拌", 0, "搅至下一个药效",
                    at, RecipeAction.Stir, angle, end - cursor, end >= path.Length));
                proposal.Add(new RecipeStep("effect:" + goal.Target.EffectId, goal.Target.Name, 0, "", at,
                    RecipeAction.Collect, angle, amount: goal.Tier));
                return accept(proposal);
            }
            if (goal.Tier == 3 ? Try(desired) :
                Try(desired + inward * (radius / length)) || Try(desired - inward * (radius / length))) break;
        }
    }

    // The next solver starts at the physical end of the paid queue. Keep
    // every bridging input for validation against the unmodified parent.
    private static long ContinuePath(SearchRequest segment, EffectGoal goal, SearchOptions options,
        double budget, Func<double, SearchOptions> forSegment, BrewingSimulator simulator, SearchDiagnostics stats, Func<bool> expired,
        Func<IReadOnlyList<RecipeStep>, bool> accept, CancellationToken token, SearchRevision? revision, long expected, bool quick)
    {
        var clock = Stopwatch.StartNew();
        var state = segment.Snapshot;
        var brew = state.Brew!;
        var world = segment.World;
        var position = brew.Position;
        float health = brew.Health;
        var bridge = new List<RecipeStep>();
        foreach (var part in segment.PendingSegments)
        {
            if (expired()) return 0;
            var path = part.Path;
            if (part.IsTeleportation)
            {
                var flight = simulator.Teleport(position, path, brew.Angle, health);
                if (!flight.Success) return 0;
                health = flight.Health;
                position += path.End;
            }
            else
            {
                // Crossing the next effect can be sufficient on its own.
                Crossings(world, goal, position, brew.Angle, path, travel =>
                {
                    if (expired()) return true;
                    var at = position + path.AtDistance(travel);
                    return accept(bridge.Concat(new[] {
                        new RecipeStep("", "沿余路搅拌", 0, "搅至下一个药效", at,
                            RecipeAction.Stir, brew.Angle, travel, travel >= path.Length),
                        new RecipeStep("effect:" + goal.Target.EffectId, goal.Target.Name, 0, "", at,
                            RecipeAction.Collect, brew.Angle, amount: goal.Tier)
                    }).ToArray());
                });
                if (!quick && options.EnableReachability && !expired())
                    PourThrough(world, goal, position, brew.Angle, path, bridge, accept, expired);
                var move = RecipeReplay.Stir(world.Physics, simulator, position, path, brew.Angle, health, null);
                if (!move.Success) return 0;
                health = move.Health;
                position = move.EndPosition;
            }
            bridge.Add(new RecipeStep("", "继续余路", 0, "沿已有路径继续", position,
                part.IsTeleportation ? RecipeAction.Teleport : RecipeAction.Stir, brew.Angle, path.Length));
        }
        if (bridge.Count != 0)
        {
            var after = new BrewSnapshot(position, brew.Angle, health, 0, 0, "", 0, "", 0,
                brew.UsedComponents, brew.CollectedEffects);
            var snapshot = new GameSnapshot(state.Sequence, state.Availability, "", state.BaseId, state.BaseName,
                state.Order, after, state.Inventory, state.Targets);
            segment = new SearchRequest(world, snapshot, goal.Target, goal.Radius, Polyline.Empty,
                segment.RotatePathOnPour, true, segment.Revision, segment.AllowRotationSalts, segment.AllowVortex,
                optimization: segment.Optimization, maxTargetTier: goal.Tier, safeOnly: segment.SafeOnly, rainbowCap: segment.RainbowCap);
        }
        if (quick)
        {
            var limits = forSegment(budget);
            return StrokeSweep.Find(segment, goal, limits, simulator, expired, (strokes, finish, at) =>
            {
                var proposal = new List<RecipeStep>(bridge);
                proposal.AddRange(strokes);
                var distance = finish.DistanceTo(at);
                if (distance > .001f) proposal.Add(new RecipeStep("base:" + state.BaseId,
                    "倒基底液", 0, "加水至标记点", at, RecipeAction.Pour, brew.Angle, distance));
                proposal.Add(new RecipeStep("effect:" + goal.Target.EffectId, goal.Target.Name, 0,
                    "", at, RecipeAction.Collect, brew.Angle, amount: goal.Tier));
                return accept(proposal);
            });
        }
        var remaining = budget - clock.Elapsed.TotalSeconds;
        if (expired() || remaining <= .006 || (!options.EnableReachability && !options.EnableHybridAStar)) return 0;
        var result = new CooperativeSearchEngine().Search(segment,forSegment(remaining),token,revision,expected);
        if (result.Diagnostics is { } sub)
        {
            stats.GeometryLanes = Math.Max(stats.GeometryLanes, sub.GeometryLanes);
            stats.HybridLanes = Math.Max(stats.HybridLanes, sub.HybridLanes);
            stats.PeakWorkers = Math.Max(stats.PeakWorkers, sub.PeakWorkers);
            stats.AccumulateGeometry(sub);
            stats.GeometryMilliseconds += sub.GeometryMilliseconds;
            stats.FrontierBytes = Math.Max(stats.FrontierBytes, sub.FrontierBytes);
            stats.MemoryLimited |= sub.MemoryLimited;
        }
        foreach (var hit in result.Candidates)
        {
            if (expired()) break;
            if (hit.Plan.PredictedTier == goal.Tier)
                accept(bridge.Concat(hit.Plan.Steps).ToArray());
        }
        return result.Expanded;
    }
}
