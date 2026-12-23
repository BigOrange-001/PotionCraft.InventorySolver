using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// An index of locally generated action sequences. Stored stops are routing hints.
// Every lookup binds the actions to the current request and replays them.
public sealed partial class RecipeRouteLibrary
{
    private const float JoinRadius = 0.12f;
    private const int MaximumSteps = 128;
    private const int MaximumRoutesPerTarget = 1024;
    private readonly object _sync = new object();
    private readonly Dictionary<(string Base, string Effect), TargetRoutes> _targets = new();

    private sealed class TargetRoutes
    {
        public List<Route> Routes { get; } = new List<Route>();
        public Dictionary<(int X, int Y), List<Anchor>> Anchors { get; } = new();
    }

    private sealed class Route
    {
        public Route(string baseId, string effect, Point2 start, float angle, int tier, bool rotateOnPour, double cost, float minimum, RecipeStep[] steps)
        {
            BaseId = baseId; Effect = effect; Start = start; Angle = angle; Tier = tier; RotateOnPour = rotateOnPour;
            Cost = cost; Minimum = minimum; Steps = steps;
            Needs = steps.Where(Consumes).GroupBy(s => s.IngredientId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(Units), StringComparer.Ordinal);
            UsesVortex = steps.Any(IsVortex);
            UsesSalt = steps.Any(s => s.Action == RecipeAction.Salt);
            IngredientKinds = steps.Where(s => s.Action == RecipeAction.Ingredient)
                .Select(s => s.IngredientId).Distinct(StringComparer.Ordinal).Count();
            IngredientCount = steps.Count(s => s.Action == RecipeAction.Ingredient);
        }
        public string BaseId { get; }
        public string Effect { get; }
        public Point2 Start { get; }
        public float Angle { get; }
        public int Tier { get; }
        public bool RotateOnPour { get; }
        public double Cost { get; }
        public float Minimum { get; }
        public RecipeStep[] Steps { get; }
        public Dictionary<string, int> Needs { get; }
        public bool UsesVortex { get; }
        public bool UsesSalt { get; }
        public int IngredientKinds { get; }
        public int IngredientCount { get; }
    }

    private readonly struct Anchor
    {
        public Anchor(Route route, int step) { Route = route; Step = step; }
        public Route Route { get; }
        public int Step { get; }
        private RecipeStep? Previous => Step == 0 ? null : Route.Steps[Step - 1];
        public Point2 Position => Previous?.ExpectedPosition ?? Route.Start;
        public float Angle => Previous?.ExpectedAngle ?? Route.Angle;
        public float Remaining => Previous?.ExpectedRemainingPathLength ?? 0;
    }

    private readonly struct Join
    {
        public Join(Anchor anchor, RecipeStep[] connector, float pending) { Anchor = anchor; Connector = connector; Pending = pending; }
        public Anchor Anchor { get; }
        public RecipeStep[] Connector { get; }
        public float Pending { get; }
    }

    public int Count { get { lock (_sync) return _targets.Values.Sum(t => t.Routes.Count); } }

    public bool Remember(SearchRequest request, SearchCandidate candidate, Action? checkpoint = null)
    {
        var brew = request.Snapshot.Brew;
        var plan = candidate.Plan;
        if (brew == null || !IsFreshPot(request) || candidate.Plan.TargetId != request.Target.Id ||
            !plan.MeetsOrder || plan.PredictedTier < 1 || plan.PredictedTier > 3 ||
            plan.Steps.Count == 0 || plan.Steps.Count > MaximumSteps) return false;
        var trace = new List<RecipeStep>(plan.Steps.Count);
        var replay = RecipeReplay.Run(request, plan, trace: trace, checkpoint: checkpoint);
        if (!replay.Success || trace.Count != plan.Steps.Count ||
            !GrindRobustness.VerifyNativeEnvelope(candidate, request, request.World.Tiers.Distance.Evaluate,
                request.World.Tiers.Angle.Evaluate, request.World.Tiers.Middle)) return false;
        var cost = new MaterialCostLedger(request.Snapshot).Estimate(trace);
        if (!cost.Complete) return false;
        return Insert(new Route(request.Snapshot.BaseId, request.Target.EffectId, brew.Position, brew.Angle, replay.Tier,
            request.RotatePathOnPour, cost.Added, replay.MinimumHealth, trace.ToArray()));
    }

    public IReadOnlyList<SearchCandidate> Find(SearchRequest request, int maxIngredients, Func<bool>? timeExpired = null,
        CancellationToken cancellation = default)
    {
        request = CustomerBonuses.Apply(request);
        var brew = request.Snapshot.Brew;
        var constraints = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        if (!request.Snapshot.IsReady || brew == null || brew.Health <= 0 || brew.Heat > 0.001f ||
            brew.MortarIngredientId.Length != 0 || request.Target.Discovery == EffectDiscovery.Collected ||
            brew.CollectedEffects.Contains(request.Target.EffectId) || constraints.UnsupportedReason != null ||
            constraints.InitialViolation(request.Snapshot, request.Target, request.RespectOrder) != null)
            return Array.Empty<SearchCandidate>();

        var goal = TargetTierPolicy.GoalTier(constraints.RequiredTier, request.MaxTargetTier);
        var maxTier = Math.Min(Math.Min(goal, request.MaxTargetTier), TargetTierPolicy.RemainingSlots(brew.CollectedEffects.Count));
        var pending = TotalPending(request);
        var routes = new List<Join>();
        AddAnchors(brew.Position, Array.Empty<RecipeStep>(), pending);
        var position = brew.Position;
        var connector = new List<RecipeStep>(3);
        for (var i = 0; i < Math.Min(3, request.PendingSegments.Count); i++)
        {
            var segment = request.PendingSegments[i];
            position += segment.Path.End;
            pending = Math.Max(0, pending - segment.Path.Length);
            connector.Add(new RecipeStep("", segment.IsTeleportation ? "传送已有路径" : "搅拌已有路径", 0,
                segment.IsTeleportation ? "搅拌并等待已有传送完成" : "冷锅搅到当前路径段的终点",
                position, segment.IsTeleportation ? RecipeAction.Teleport : RecipeAction.Stir, brew.Angle,
                segment.Path.Length, expectedRemainingPathLength: pending));
            AddAnchors(position, connector.ToArray(), pending);
        }
        if (routes.Count == 0) return Array.Empty<SearchCandidate>();
        var inventory = request.Snapshot.Inventory.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var prices = new MaterialCostLedger(request.Snapshot);
        var results = new List<SearchCandidate>();
        var simulator = new BrewingSimulator(request.World.Map, request.World.Physics, cancellation,
            allowVortex: request.AllowVortex, useAtlas: false);
        if (!simulator.InitialPositionAllowed(brew.Position)) return results;

        foreach (var join in routes)
        {
            cancellation.ThrowIfCancellationRequested();
            if (timeExpired?.Invoke() == true) break;
            var anchor = join.Anchor;
            var route = anchor.Route;
            // The stored mode is a generation hint. Both replays below use
            // the live rotateFixedHints flag, even for an imported library.
            if (route.Tier > maxTier ||
                Math.Abs(TierRules.DeltaAngle(anchor.Angle, brew.Angle)) > 0.5f ||
                Math.Abs(anchor.Remaining - join.Pending) > 0.02f ||
                !constraints.TierSatisfiesMandatory(route.Tier)) continue;
            var steps = join.Connector.Concat(route.Steps.Skip(anchor.Step)).ToArray();
            if (steps.Count(s => s.Action == RecipeAction.Ingredient) > maxIngredients ||
                !request.AllowVortex && steps.Any(IsVortex) ||
                (!request.AllowRotationSalts || constraints.ForbidsSalts) && steps.Any(s => s.Action == RecipeAction.Salt)) continue;
            if (!constraints.Accepts(request, steps, route.Tier)) continue;
            if (!EnoughStock(steps, inventory, constraints)) continue;
            var cost = prices.Estimate(steps);
            var proposed = Plan(request, steps, route.Tier, goal, route.Minimum, cost, constraints);
            if (results.Count(c => c.Plan.IngredientCount == proposed.IngredientCount &&
                CandidateVerification.Covers(c.Plan, proposed)) >= 2) continue;

            var trace = new List<RecipeStep>(steps.Length);
            void Check()
            {
                cancellation.ThrowIfCancellationRequested();
                if (timeExpired?.Invoke() == true) throw new LookupDeadlineException();
            }
            try
            {
                var replay = RecipeReplay.Run(request, proposed, simulator: simulator, trace: trace,
                    checkpoint: Check, nominalStart: join.Connector.Length == 0 ? anchor.Position : brew.Position);
                if (!replay.Success) continue;
                var executed = Plan(request, trace.Select(s => Localize(s, inventory)), replay.Tier, goal, replay.MinimumHealth, cost, constraints);
                // Rebinding a pour or adaptive stop must preserve the independently verified suffix.
                var checkedReplay = RecipeReplay.Run(request, executed, simulator: simulator, checkpoint: Check);
                bool Matches(RecipeReplayResult r) => r.Success && r.Position.DistanceTo(replay.Position)<=.0001f &&
                    Math.Abs(TierRules.DeltaAngle(r.Angle,replay.Angle))<=.0001f;
                if (!Matches(checkedReplay))
                {
                    // Markers control the end of an arc. Replacing each one by
                    // the output of a discrete tick compounds rounding errors.
                    // Retry only from the original start with the original
                    // arc commands. Both replays must still agree.
                    if (anchor.Step!=0 || join.Connector.Length!=0 || trace.Count!=steps.Length ||
                        brew.Position.DistanceTo(anchor.Position)>.00001f ||
                        Math.Abs(TierRules.DeltaAngle(anchor.Angle,brew.Angle))>.00001f) continue;
                    bool changed=false;
                    for (int i=0;i<trace.Count;i++)
                    {
                        var s=trace[i];
                        if (s.Action!=RecipeAction.VortexArc || steps[i].ExpectedPosition is not { } marker ||
                            s.ExpectedPosition is not { } measured || marker.DistanceTo(measured)>.002f) continue;
                        trace[i]=new RecipeStep(s.IngredientId,s.Name,s.GrindFraction,s.Instruction,marker,s.Action,
                            s.ExpectedAngle,s.TravelDistance,s.StirToEnd,s.MinimumGrind,s.IsTeleportation,s.Amount,s.TargetHeat,
                            s.ExpectedRemainingPathLength,s.GrindInterval,s.PositionTolerance,s.AdaptiveStir,s.QueueOnly);
                        changed=true;
                    }
                    if (!changed) continue;
                    executed=Plan(request,trace.Select(s=>Localize(s,inventory)),replay.Tier,goal,replay.MinimumHealth,cost,constraints);
                    checkedReplay=RecipeReplay.Run(request,executed,simulator:simulator,checkpoint:Check);
                    if (!Matches(checkedReplay)) continue;
                }
                if (!ReachabilitySearch.ToleratesDrift(request, executed, () => timeExpired?.Invoke() == true, simulator, Check)) continue;
                var power = request.World.Tiers.RawPower(checkedReplay.Position.DistanceTo(request.Target.Position),
                    Math.Abs(TierRules.DeltaAngle(checkedReplay.Angle, request.Target.Rotation)));
                results.Add(GrindRobustness.Exact(new SearchCandidate(executed, checkedReplay.Position, checkedReplay.Angle, power), request));
            }
            catch (LookupDeadlineException) { break; }
        }
        return results;

        void AddAnchors(Point2 from, RecipeStep[] prefix, float remaining)
        {
            foreach (var anchor in Nearby(request.Snapshot.BaseId, request.Target.EffectId, from))
                routes.Add(new Join(anchor, prefix, remaining));
        }
    }

    private sealed class LookupDeadlineException : Exception { }

    private List<Anchor> Nearby(string baseId, string effect, Point2 position)
    {
        lock (_sync)
        {
            var results = new List<Anchor>();
            if (!_targets.TryGetValue((baseId, effect), out var target)) return results;
            var (x, y) = Cell(position);
            for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                    if (target.Anchors.TryGetValue((x + dx, y + dy), out var anchors))
                        foreach (var anchor in anchors)
                            if (anchor.Position.DistanceTo(position) <= JoinRadius) results.Add(anchor);
            results.Sort((a, b) => CompareRoutes(a.Route, b.Route));
            return results;
        }
    }

    public static bool IsFreshPot(SearchRequest request)
    {
        var brew = request.Snapshot.Brew;
        return brew != null && brew.Health >= .9999f && brew.Heat <= .001f && request.PendingSegments.Count == 0 &&
            brew.UsedComponents.Count == 0 && brew.CollectedEffects.Count == 0 && brew.MortarIngredientId.Length == 0 &&
            brew.Position.DistanceTo(request.World.BasePosition) < .001f &&
            Math.Abs(TierRules.DeltaAngle(brew.Angle, request.World.BaseAngle)) < .001f;
    }

    private bool Insert(Route route)
    {
        lock (_sync)
        {
            var key = (route.BaseId, route.Effect);
            if (!_targets.TryGetValue(key, out var target)) _targets[key] = target = new TargetRoutes();
            var matching = target.Routes.Where(r => r.Tier == route.Tier && r.RotateOnPour == route.RotateOnPour &&
                r.UsesVortex == route.UsesVortex && r.Needs.Count == route.Needs.Count &&
                r.Needs.All(n => route.Needs.TryGetValue(n.Key, out var count) && count == n.Value)).ToArray();
            if (matching.Any(r => SameStops(r, route))) return false;
            if (matching.Length >= 2)
            {
                var worst = matching.OrderBy(r => r, Comparer<Route>.Create(CompareRoutes)).Last();
                if (CompareRoutes(route, worst) >= 0) return false;
                Remove(worst);
            }
            // A full bucket must still admit a better point on the count/cost
            // frontier. Preserve at least two alternatives in each grade,
            // ingredient count, single-kind and permission group.
            if (target.Routes.Count >= MaximumRoutesPerTarget)
            {
                var victim = target.Routes
                    .Where(r => r.Tier == route.Tier && r.RotateOnPour == route.RotateOnPour &&
                        r.IngredientCount >= route.IngredientCount && r.Cost >= route.Cost &&
                        (r.IngredientCount > route.IngredientCount || r.Cost > route.Cost))
                    .GroupBy(r => (r.IngredientCount, r.IngredientKinds == 1, r.UsesVortex, r.UsesSalt))
                    .Where(g => g.Count() > 2).SelectMany(g => g)
                    .OrderByDescending(r => r.Cost).ThenByDescending(r => r.IngredientCount).FirstOrDefault();
                if (victim == null) return false;
                Remove(victim);
            }
            void Remove(Route old)
            {
                target.Routes.Remove(old);
                foreach (var anchors in target.Anchors.Values) anchors.RemoveAll(a => ReferenceEquals(a.Route, old));
            }
            target.Routes.Add(route);
            for (var step = 0; step < route.Steps.Length; step++)
            {
                var anchor = new Anchor(route, step);
                var cell = Cell(anchor.Position);
                if (!target.Anchors.TryGetValue(cell, out var anchors)) target.Anchors[cell] = anchors = new List<Anchor>();
                anchors.Add(anchor);
            }
            return true;
        }
    }

    private static int CompareRoutes(Route a, Route b)
    {
        var result = b.Tier.CompareTo(a.Tier);
        if (result != 0) return result;
        result = a.Cost.CompareTo(b.Cost);
        if (result != 0) return result;
        result = a.IngredientCount.CompareTo(b.IngredientCount);
        if (result != 0) return result;
        result = b.Minimum.CompareTo(a.Minimum);
        return result != 0 ? result : a.Steps.Length.CompareTo(b.Steps.Length);
    }

    private static bool SameStops(Route a, Route b) => a.Steps.Length == b.Steps.Length &&
        a.Steps.Zip(b.Steps, (x, y) => x.Action == y.Action && x.IngredientId == y.IngredientId &&
            x.GrindFraction == y.GrindFraction && x.TravelDistance == y.TravelDistance &&
            x.TargetHeat == y.TargetHeat && x.ExpectedPosition!.Value.DistanceTo(y.ExpectedPosition!.Value) < .0001f).All(x => x);

    private static (int, int) Cell(Point2 p) => ((int)Math.Floor(p.X / JoinRadius), (int)Math.Floor(p.Y / JoinRadius));
    private static bool Consumes(RecipeStep s) => s.Action == RecipeAction.Ingredient || s.Action == RecipeAction.Salt;
    private static int Units(RecipeStep s) => s.Action == RecipeAction.Salt ? s.Amount : 1;
    private static bool IsVortex(RecipeStep s) => s.Action is RecipeAction.Vortex or RecipeAction.VortexPulse or RecipeAction.VortexArc;
    private static float TotalPending(SearchRequest request) => request.PendingSegments.Sum(p => p.Path.Length);

    private static bool EnoughStock(RecipeStep[] steps, Dictionary<string, InventoryEntry> inventory, OrderConstraints constraints)
    {
        foreach (var group in steps.Where(Consumes).GroupBy(s => s.IngredientId, StringComparer.Ordinal))
            if (!inventory.TryGetValue(group.Key, out var entry) || entry.Count < group.Sum(Units) ||
                group.Any(s => s.Action == RecipeAction.Ingredient) && constraints.Forbidden(group.Key)) return false;
        return true;
    }

    private static RecipePlan Plan(SearchRequest request, IEnumerable<RecipeStep> path, int tier, int goal, float minimum,
        MaterialCost cost, OrderConstraints constraints)
    {
        var steps = path.ToArray();
        return new RecipePlan(request.Snapshot.Sequence, request.Target.Id, steps, PlanSummary.Consumption(steps), tier, minimum, true,
            steps.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount), steps.Any(IsVortex), goal, constraints.MandatoryTier,
            materialCost: cost, optimization: constraints.PrefersCount ? OptimizationMode.CountFirst : request.Optimization);
    }

    private static RecipeStep Localize(RecipeStep s, Dictionary<string, InventoryEntry> inventory)
    {
        if (!Consumes(s) || !inventory.TryGetValue(s.IngredientId, out var entry) ||
            string.IsNullOrWhiteSpace(entry.Name) || entry.Name == s.Name) return s;
        return new RecipeStep(s.IngredientId, entry.Name, s.GrindFraction, s.Instruction, s.ExpectedPosition, s.Action,
            s.ExpectedAngle, s.TravelDistance, s.StirToEnd, s.MinimumGrind, s.IsTeleportation, s.Amount, s.TargetHeat,
            s.ExpectedRemainingPathLength, s.GrindInterval, s.PositionTolerance, s.AdaptiveStir, s.QueueOnly);
    }
}
