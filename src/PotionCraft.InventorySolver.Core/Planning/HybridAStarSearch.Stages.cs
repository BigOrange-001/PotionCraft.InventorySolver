using System;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private void SelectFrontier(Frontier frontier, bool enhanced)
    {
        _enhancedActions = enhanced;
        _vortexActive = _request.AllowVortex;
        _potential = _request.AllowVortex ? _vortexPotential ?? _regularPotential : _regularPotential;
        _frontier = frontier; _open = frontier.Open; _buckets = frontier.Buckets; _weight = frontier.Weight;
    }

    private static bool HasWork(Frontier frontier)
    {
        if (frontier.Suspended != null || frontier.Open.Count > 0 || frontier.Overflow.Count > 0 || frontier.Adjustments.Count > 0) return true;
        if (frontier.Families != null) foreach (var family in frontier.Families) if (HasWork(family.Search)) return true;
        return false;
    }

    // Both stages allow the same normal full vortex action and share the geometry and
    // candidate bound. Only the enhanced grammar gets a separate, resumable frontier.
    private void RunStagedSearch(Node root)
    {
        if (_options.Lane != SearchLane.General && _options.Lane != SearchLane.Clearance) { RunLaneSearch(root); return; }
        _simulator = new Simulation.BrewingSimulator(_request.World.Map, _request.World.Physics,
            _cancellation, _request.AllowVortex, _spatial);
        var end = SearchDeadline(_sliceEnd);
        var remaining = Math.Max(0, end - _watch.Elapsed.TotalSeconds);
        var constrained = _profiles.Length <= 2 || _request.PendingSegments.Count > 0;
        var lightEnd = _watch.Elapsed.TotalSeconds + (constrained ? Math.Min(0.05, remaining * 0.1) : remaining * SearchPolicy.LightweightBudgetFraction);
        var priceSeed = _planOptimization == OptimizationMode.CountFirst && !constrained &&
            (!_request.AllowVortex || _request.World.Map.Vortexes.Count == 0) &&
            _constraints.MaxIngredientTypes != 1 && !HasGoalCandidate() && !_light.Initialized;
        if (priceSeed)
        {
            _diagnostics.CountPriceSeeds++;
            // Share the cheap first-route grammar between modes. Once feasible, reprice
            // the SAME queues in count units; keep every physical state and action tail.
            _optimization = OptimizationMode.CostFirst; _costPerDistance = _goldPerDistance;
            try { RunSearchPass(root, _light, false, lightEnd, stopOnFirstGoal: true); }
            finally
            {
                _optimization = OptimizationMode.CountFirst; _costPerDistance = 1f / _distancePerIngredient;
                RepriceFrontier(_light);
            }
        }
        if (_watch.Elapsed.TotalSeconds < lightEnd) RunSearchPass(root, _light, false, lightEnd);
        _diagnostics.StageOneBestGold = BestGoalGold();
        if (!_options.EnableEnhancedActions || _watch.Elapsed.TotalSeconds >= end)
        {
            if (_watch.Elapsed.TotalSeconds < end) RunSearchPass(root, _light, false, end);
            return;
        }

        SelectFrontier(_heavy, true);
        if (!_diagnostics.EnhancedStartSeconds.HasValue) _diagnostics.EnhancedStartSeconds = _watch.Elapsed.TotalSeconds;
        if (!_heavy.Initialized)
        {
            _passDeadlineSeconds = end;
            ProbeQueuedRotations(root);
            _heavy.Initialized = true; Offer(root.Copy());
            foreach (var seed in _queuedSeeds) Offer(seed.State.Copy());
            // Reprice real physical states; no curve, inventory or salt balance is reset.
            foreach (var bucket in _light.Buckets.Values)
                foreach (var node in bucket)
                    if (!node.Retired && node.Cost > 0) Offer(node.Copy());
        }
        var round = 0;
        while (!_memory.Full && _watch.Elapsed.TotalSeconds < end)
        {
            var lightReady = HasWork(_light); var heavyReady = HasWork(_heavy);
            if (!lightReady && !heavyReady) break;
            // With a cheap bound, keep advancing its ordinary alternatives. Without a
            // solution, give the enhanced grammar equal service; exhausted lanes yield.
            var enhanced = !lightReady || heavyReady && (HasGoalCandidate() ? ++round % 4 == 0 : ++round % 2 == 0);
            RunSearchPass(root, enhanced ? _heavy : _light, enhanced,
                Math.Min(end, _watch.Elapsed.TotalSeconds + 0.04));
        }
    }

    private void RepriceFrontier(Frontier frontier)
    {
        SelectFrontier(frontier, false);
        foreach (var bucket in frontier.Buckets.Values)
            foreach (var node in bucket)
            {
                if (node.Retired) continue;
                _diagnostics.RepricedSeedStates++;
                node.G = Objective(node) + (node.Distance + PendingLength(node)) * 0.003f +
                    node.Pending.Count * 0.02f + node.VortexCount * 0.08f +
                    SearchPolicy.SafetyPreference(node.Minimum, _request.World.Physics.PreferredSafeHealth);
                node.H = Rank(node);
                RepriceRemainingActions(node);
            }
        frontier.Open.Rebuild(ContinuationPriority, n => !n.Retired && !n.Expanded);
        frontier.Adjustments.Rebuild(ContinuationPriority, n => !n.Retired && !n.Expanded);
        frontier.Overflow.Rebuild(ContinuationPriority, n => !n.Retired && !n.Expanded);
    }

    private Node CopyForResume(Node source)
    {
        var copy = source.Copy();
        copy.Stage = source.Stage; copy.Counted = source.Counted;copy.PourStops=source.PourStops;copy.PourCursor=source.PourCursor;
        copy.Actions = source.Actions; copy.ActionCursor = source.ActionCursor;
        RepriceRemainingActions(copy);
        return copy;
    }

    private void RepriceRemainingActions(Node node)
    {
        if (node.Actions == null) return;
        var tried = new System.Collections.Generic.HashSet<(int Index, int Kind, float Grind)>();
        for (var i = 0; i < node.ActionCursor; i++)
        { var action = node.Actions[i]; tried.Add((action.Index, action.Kind, action.Grind)); }
        var remaining = new System.Collections.Generic.List<ActionChoice>();
        foreach (var action in RankActions(node))
            if (!tried.Contains((action.Index, action.Kind, action.Grind))) remaining.Add(action);
        node.Actions = remaining.ToArray(); node.ActionCursor = 0;
    }

    private static float PendingLength(Node node)
    {
        var length = 0f; foreach (var part in node.Pending) length += part.Path.Length; return length;
    }

    private double BestGoalGold()
    {
        var best = double.PositiveInfinity;
        foreach (var c in _candidates)
            if (c.Plan.MeetsOrder && c.Plan.PredictedTier == _goalTier && c.Plan.MaterialCost != null)
            {
                var extra = !c.Plan.MaterialCost.Complete && _certified.TryGetValue(c, out var proof) &&
                    proof.Plan.GrindCertificate?.HasNarrowStep == true ? Math.Max(_minimumAddedCost, _priceScale) : 0;
                best = Math.Min(best, c.Plan.MaterialCost.Added + extra);
            }
        return Math.Min(best,_options.SharedPool?.GoalGold(_goalTier,_options.MaxIngredients,_request.AllowVortex)??double.PositiveInfinity);
    }

    private bool ExceedsGoldBound(double rawCost, int ingredientCount)
    {
        if (rawCost > _options.GoldLimit + .000001)
        { _diagnostics.GoldBoundPrunes++; return true; }
        double limit;
        if (_planOptimization == OptimizationMode.CostFirst) limit = BestGoalGold();
        else
        {
            if (_options.SharedPool?.HasShorterGoal(_goalTier, ingredientCount, _request.AllowVortex) == true) return true;
            var bestCount = int.MaxValue; limit = double.PositiveInfinity;
            foreach (var c in _candidates)
                if (c.Plan.MeetsOrder && c.Plan.PredictedTier == _goalTier)
                {
                    if (c.Plan.IngredientCount < bestCount) { bestCount = c.Plan.IngredientCount; limit = double.PositiveInfinity; }
                    if (c.Plan.IngredientCount == bestCount) limit = Math.Min(limit, c.Plan.MaterialCost?.Added ?? double.PositiveInfinity);
                }
            if (ingredientCount < bestCount) return false;
        }
        if (rawCost <= limit + 0.000001) return false;
        _diagnostics.GoldBoundPrunes++; return true;
    }

    private int AffordableSaltGrains(Node node, string saltId, int available)
    {
        var price = _prices.Price(saltId);
        if (price <= 0) return available;
        var limit = _planOptimization == OptimizationMode.CostFirst ? BestGoalGold() : double.PositiveInfinity;
        if (_planOptimization == OptimizationMode.CountFirst)
            foreach (var c in _candidates)
                if (c.Plan.MeetsOrder && c.Plan.PredictedTier == _goalTier && c.Plan.IngredientCount == node.Cost)
                    limit = Math.Min(limit, c.Plan.MaterialCost?.Added ?? double.PositiveInfinity);
        limit = Math.Min(limit, _options.GoldLimit);
        if (double.IsPositiveInfinity(limit)) return available;
        var affordable = Math.Max(0, (limit - node.RawCost) / price);
        if (affordable >= available) return available;
        _diagnostics.SaltBoundPrunes++;
        return (int)Math.Floor(affordable + 0.000001);
    }

    private double PlanSaltCost(RecipePlan plan)
    {
        double cost = 0;
        foreach (var step in plan.Steps) if (step.Action == RecipeAction.Salt) cost += step.Amount * _prices.Price(step.IngredientId);
        return cost;
    }
}
