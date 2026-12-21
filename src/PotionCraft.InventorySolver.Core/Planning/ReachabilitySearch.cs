using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Bounded first-solution pass. A miss (including a timeout) never proves
// infeasibility and never removes a branch from the general search.
internal sealed partial class ReachabilitySearch
{
    private readonly SearchRequest _request;
    private readonly WorldSnapshot _world;
    private readonly SearchOptions _options;
    private readonly SearchDiagnostics _stats;
    private readonly OrderConstraints _order;
    private readonly MaterialCostLedger _prices;
    private readonly BrewingSimulator _sim;
    private readonly Func<bool> _expired;
    private readonly Point2 _axis, _target;
    private readonly int _goal, _width;
    private readonly List<Material> _materials = new();
    private readonly List<RecipeStep> _trace = new();
    private ObstaclePotential? _field;
    private SearchCandidate? _hit;
    private sealed class EndOfProbe : Exception { }

    private sealed class Material
    {
        public readonly IngredientPathProfile Path;
        public readonly PourRayTrack Track;
        public readonly double Price;
        public readonly int Limit;
        public string Id => Path.Definition.Id;
        public Material(IngredientDefinition def, InventoryEntry stock, IngredientUsage used, Point2 axis)
        {
            Path = IngredientPathProfile.For(def, stock.Count);
            Track = PourRayTrack.Build(Path, axis);
            Price = stock.BasePrice;
            used.TryGetValue(Id, out var previous);
            Limit = stock.Count + previous;
        }
        public RecipeStep Step(float grind) => new(Id, Path.Definition.Name, grind,
            Path.Definition.IsTeleportation ? "搅拌并等待传送完成" : "冷锅搅到底", null,
            isTeleportation: Path.Definition.IsTeleportation);
    }

    private sealed class Prefix
    {
        public readonly Point2 Position;
        public readonly RecipeStep[] Steps;
        public readonly IngredientUsage Used;
        public readonly double Cost;
        public Prefix(Point2 position, RecipeStep[] steps, IngredientUsage used, double cost)
        { Position = position; Steps = steps; Used = used; Cost = cost; }
    }

    private ReachabilitySearch(SearchRequest request, SearchOptions options, SearchDiagnostics stats, int goal,
        OrderConstraints order, Func<bool> expired, CancellationToken cancellation)
    {
        _request = request; _world = request.World; _options = options; _stats = stats;
        _order = order; _goal = goal; _expired = expired;
        _prices = new MaterialCostLedger(request.Snapshot);
        _target = request.Target.Position;
        var vector = _target - _world.BasePosition;
        _axis = vector / vector.Length;
        _sim = new BrewingSimulator(_world.Map, _world.Physics, cancellation, request.AllowVortex, useAtlas: false);
        _width = Math.Clamp(options.BeamWidth, 8, Math.Min(96, options.MemoryMiB * 8));
    }

    public static SearchCandidate? Find(SearchRequest request, SearchOptions options, SearchDiagnostics stats, int goal,
        OrderConstraints order, Func<bool> expired, CancellationToken cancellation)
    {
        var brew = request.Snapshot.Brew;
        if (brew == null || request.Compound != null || request.PendingSegments.Count != 0 ||
            request.Target.Discovery == EffectDiscovery.Collected || !HybridAStarSearch.IsSupportedBase(request.Snapshot.BaseId) ||
            brew.Heat > .001f || brew.MortarIngredientId.Length > 0 || brew.CollectedEffects.Contains(request.Target.EffectId) ||
            brew.CollectedEffects.Count + goal > 5 || request.Target.Position.DistanceTo(request.World.BasePosition) < .0001f ||
            order.UnsupportedReason != null || order.RequiresExtra || !order.TierSatisfiesMandatory(goal) ||
            order.InitialViolation(request.Snapshot, request.Target, request.RespectOrder) != null || expired()) return null;
        var probe = new ReachabilitySearch(request, options, stats, goal, order, expired, cancellation);
        try { probe.Run(brew); }
        catch (EndOfProbe) { stats.GeometryTimedOut = true; }
        return probe._hit;
    }

    private void Check()
    {
        if (_expired()) throw new EndOfProbe();
    }

    private void Run(BrewSnapshot brew)
    {
        if (!_sim.InitialPositionAllowed(brew.Position)) return;
        var stock = _request.Snapshot.Inventory.Where(i => i.IsIngredient && i.Count > 0)
            .ToDictionary(i => i.Id, StringComparer.Ordinal);
        var used = new IngredientUsage(brew.UsedComponents.Where(i => i.IsIngredient).ToDictionary(i => i.Id, i => i.Count),
            stock.Keys.ToArray());
        var root = new Prefix(brew.Position, Array.Empty<RecipeStep>(), used, 0);
        if (_order.TerminalMaterialsSatisfied(used) && Finish(root.Steps, root.Position, brew.Angle)) return;

        foreach (var def in _world.Ingredients)
        {
            Check();
            if (stock.TryGetValue(def.Id, out var item) && !_order.Forbidden(def.Id) &&
                (_options.IngredientFamily == null || _options.IngredientFamily == def.Id))
                _materials.Add(new Material(def, item, used, _axis));
        }
        _materials.Sort((a, b) => a.Price != b.Price ? a.Price.CompareTo(b.Price) : string.CompareOrdinal(a.Id, b.Id));
        if (_materials.Count == 0) return;
        var frontier = new List<Prefix> { root };
        var cap = Math.Min(_options.MaxIngredients, SharedParetoPool.MaxCount);
        for (var depth = 0; depth < cap && frontier.Count > 0; depth++)
        {
            Check();
            _stats.GeometryDepth = depth;
            foreach (var prefix in frontier)
                if (Close(prefix, false)) return;
            if (_request.AllowVortex && DirectPortal(frontier)) return;
            if (depth + 2 <= cap)
                foreach (var prefix in frontier)
                    if (Close(prefix, true)) return;
            if (depth + 1 >= cap) break;
            if (depth == 0) PrepareField(brew);
            frontier = Grow(frontier, depth);
            foreach (var child in frontier)
                if (child.Steps[^1].Action == RecipeAction.Vortex && _order.TerminalMaterialsSatisfied(child.Used) &&
                    Finish(child.Steps, child.Position, child.Steps[^1].ExpectedAngle)) return;
        }
    }

    private void PrepareField(BrewSnapshot brew)
    {
        if (_world.Map.Zones.Count == 0 && _world.Map.Vortexes.Count == 0) return;
        var portals = _request.AllowVortex && _world.Map.Vortexes.Count > 0;
        _field = (portals ? _options.Guidance?.Portals : _options.Guidance?.Walk)
            ?? ObstaclePotentialCache.Find(_request, portals);
        if (_field != null) return;
        var grid = ObstaclePotentialCache.GetOrBuildGrid(_world);
        Check();
        _field = ObstaclePotential.Build(_world.Map, _world.Physics, brew.Position, _target, _world.BasePosition,
            _world.SpatialIndex, !portals, Check, _expired, grid);
        if (!_field.Complete) _field = null;
    }

    private bool CanAdd(IngredientUsage used, Material m, double cost)
    {
        used.TryGetValue(m.Id, out var count);
        return count < m.Limit && cost + m.Price <= _options.GoldLimit && _order.MayAdd(used, m.Id);
    }

    private bool Close(Prefix prefix, bool pair)
    {
        Check();
        var delta = _target - prefix.Position;
        var x = Point2.Dot(_axis, delta); var y = Point2.Cross(_axis, delta);
        foreach (var first in _materials)
        {
            Check();
            if (!CanAdd(prefix.Used, first, prefix.Cost)) continue;
            var after = prefix.Used.Add(first.Id);
            if (!pair)
            {
                if (_order.TerminalMaterialsSatisfied(after) && Join(prefix, first, null, x, y)) return true;
                continue;
            }
            foreach (var second in _materials)
            {
                if (!first.Track.Overlaps(second.Track, x, y, _request.ContactRadius + .0001f)) continue;
                if (!CanAdd(after, second, prefix.Cost + first.Price) ||
                    !_order.TerminalMaterialsSatisfied(after.Add(second.Id))) continue;
                if (Join(prefix, first, second, x, y)) return true;
            }
        }
        return false;
    }

    private bool Join(Prefix prefix, Material first, Material? second, float x, float y)
    {
        var track = second?.Track ?? PourRayTrack.Zero;
        var trials = 0;
        bool Stop() { Check(); return trials >= 12; }
        bool Try(float a, float b)
        {
            if (Stop()) return true;
            var g = first.Path.GrindAtArc(a);
            var h = second?.Path.GrindAtArc(b) ?? 0;
            var predicted = prefix.Position + first.Path.EndAtGrind(g);
            if (second != null) predicted += second.Path.EndAtGrind(h);
            if (RayGap(predicted) > _request.ContactRadius + .0001f) return false;
            trials++; _stats.GeometryIntersections++;
            var steps = new List<RecipeStep>(prefix.Steps) { first.Step(g) };
            if (second != null) steps.Add(second.Step(h));
            var arrival = Replay(steps);
            if (_trace.Count != steps.Count) return false;
            return Finish(_trace.ToArray(), arrival.Position, arrival.Angle);
        }
        if (first.Track.Overlaps(track, x, y, .00001f))
            first.Track.Visit(track, x, y, 0, Try, Stop);
        // A contact can be valid off-centre too. Always replay to check actual grade.
        if (_hit == null && trials == 0)
            first.Track.Visit(track, x, y, _request.ContactRadius, Try, Stop);
        return _hit != null;
    }

    private RecipeReplayResult Replay(IReadOnlyList<RecipeStep> steps)
    {
        _stats.GeometryReplays++;
        _trace.Clear();
        var plan = new RecipePlan(_request.Snapshot.Sequence, _request.Target.Id, steps, "", _goal);
        return RecipeReplay.Run(_request, plan, simulator: _sim, trace: _trace, checkpoint: Check);
    }

    // Distance from the target to the *segment* available by pouring back.
    private float RayGap(Point2 position)
    {
        var delta = _world.BasePosition - position;
        var t = Math.Clamp(Point2.Dot(_target - position, delta) / Math.Max(1e-10f, Point2.Dot(delta, delta)), 0, 1);
        return (position + delta * t).DistanceTo(_target);
    }
}
