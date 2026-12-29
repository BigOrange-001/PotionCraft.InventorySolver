using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

static class LibraryChecks
{
    internal static void Run(string directory)
    {
        var ids = new HashSet<string>();
        foreach (var map in new[] { "Water", "Oil", "Wine" })
        {
            var rows = SolverRoutes.BuiltIn(map);
            if (rows.Length == 0) throw new InvalidDataException("Missing library for " + map);
            var cache = new Dictionary<string, SearchRequest>();
            SearchRequest Goal(string key)
            {
                if (cache.TryGetValue(key, out var result)) return result;
                var parts = key.Split(':');
                return cache[key] = WorldData.Load(directory, map, parts[0], int.Parse(parts[1]),
                    "full", OptimizationMode.CostFirst, true, safeOnly:false);
            }
            SearchRequest Order(string[] keys, bool fixedOrder = true)
            {
                var first = Goal(keys[0]);
                var goals = keys.Select(Goal).Select(g => new EffectGoal(g.Target, g.MaxTargetTier, g.ContactRadius));
                return new SearchRequest(first.World, first.Snapshot, first.Target, first.ContactRadius,
                    first.RemainingPath, true, true, "library", allowVortex:true, maxTargetTier:first.MaxTargetTier,
                    compound:new CompoundSpec(goals, fixedOrder:fixedOrder), safeOnly:false, rainbowCap:first.RainbowCap);
            }
            foreach (var row in rows)
            {
                if (!ids.Add(row.Id)) throw new InvalidDataException("Duplicate record " + row.Id);
                var request = Order(row.Effects);
                var steps = row.Resolve(request) ?? throw new InvalidDataException("Missing binding " + row.Id);
                var trace = SolverRoutes.Replay(request, steps) ?? throw new InvalidDataException("Cannot replay " + row.Id);
                var plan = new RecipePlan(request.Snapshot.Sequence, request.Target.Id, trace, "", request.MaxTargetTier);
                if (!new MaterialCostLedger(request.Snapshot).Estimate(trace).Complete ||
                    !RecipeReplay.Run(request, plan).Success)
                    throw new InvalidDataException($"Failed {map}/{row.Id}");
            }
            Console.WriteLine($"{map} {rows.Length} live bindings and two complete replays per recipe");
            CheckStrong(map, Goal);
            if (map == "Water") CheckReuse(rows, Order);
        }
        Console.WriteLine($"PASS {ids.Count} built-in compound recipes");
        TravelBuilder.Verify(directory);
    }

    private static void CheckStrong(string map, Func<string, SearchRequest> goal)
    {
        var rows = SolverRoutes.StrongEntries(map);
        var keys = rows.Select(r => r.Effects.Single()).Distinct().ToArray();
        if (keys.Length == 0 || !goal(keys[0]).Snapshot.Targets.Select(t => t.EffectId + ":3").ToHashSet().SetEquals(keys))
            throw new InvalidDataException("Missing strong effect in " + map);
        var failures = new List<string>();
        foreach (var row in rows)
        {
            var request = goal(row.Effects[0]);
            var steps = row.Resolve(request) ?? throw new InvalidDataException(row.Id);
            var trace = SolverRoutes.Replay(request, steps);
            if (trace == null || trace.Count(s => s.Action == RecipeAction.Collect) != 1 ||
                trace[^1].IngredientId != "effect:" + request.Target.EffectId || trace[^1].Amount != 3)
            {
                failures.Add(row.Id);
                continue;
            }
            // Reject old arc markers even when the actual endpoint still collects.
            var cost = new MaterialCostLedger(request.Snapshot).Estimate(trace);
            var plan = new RecipePlan(request.Snapshot.Sequence, request.Target.Id, trace, "", 3, materialCost:cost);
            var replay = RecipeReplay.Run(request, plan);
            if (!cost.Complete || !replay.Success || replay.MinimumHealth <= 0 || !new SharedParetoPool().Publish(request,
                    new SearchCandidate(plan, replay.Position, replay.Angle, 1)))
                failures.Add(row.Id);
        }
        if (failures.Count != 0) throw new InvalidDataException("Strong " + string.Join(" ", failures));
        var direct = new List<double>();
        var order = new OrderConstraints(null, false);
        foreach (var key in keys)
        {
            var request = goal(key);
            if (!rows.Any(r => r.Effects[0] == key && r.Safe))
                throw new InvalidDataException($"No tested strong alternative for {map}/{key}");
            var engine = new BonusAwareSearch { Routes = new SolverRoutes() };
            var hit = engine.Search(request, new SearchOptions(3, maxIngredients:64, workers:2));
            if (hit.Status != SolverStatus.Tier3PlanReady || hit.Expanded != 0 || hit.Diagnostics?.LibraryAccepted != 1 ||
                !RecipeReplay.Run(request, hit.Candidates[0].Plan).Success)
                throw new InvalidDataException($"No direct strong solution for {map}/{key}");
            var ledger = new MaterialCostLedger(request.Snapshot);
            var cheapest = rows.Where(r => r.Effects[0] == key)
                .Min(r => ledger.Estimate(r.Resolve(request)!).Added);
            if (Math.Abs(ledger.Estimate(hit.Candidates[0].Plan.Steps).Added - cheapest) > .0001)
                throw new InvalidDataException($"Cost-first lookup missed the cheapest replay for {map}/{key}");
            direct.Add(1000 * hit.Seconds);
            var snapshot = request.Snapshot;
            var plain = new GameSnapshot(snapshot.Sequence, snapshot.Availability, "", map, map, null, snapshot.Brew,
                snapshot.Inventory.Where(i => i.Category != "Crystal" && i.Id != SearchPolicy.RainbowCapId), snapshot.Targets);
            SearchRequest With(GameSnapshot state, bool safe) => new(request.World, state, request.Target,
                request.ContactRadius, request.RemainingPath, true, false, key, allowVortex:true,
                maxTargetTier:3, safeOnly:safe, rainbowCap:request.RainbowCap);
            foreach (var r in new[] { With(plain, false), With(snapshot, true), With(plain, true) })
            {
                var result = SolverRoutes.Strong(r, order, new SearchOptions(maxIngredients:64, workers:4),
                    new SearchDiagnostics(), default, () => { }, () => false);
                if (result == null || !RecipeReplay.Run(r, result.Plan).Success)
                    throw new InvalidDataException($"No strong solution for {map}/{key}, safe={r.SafeOnly}, stock={r.Snapshot.Inventory.Count}");
            }
        }
        var sample = goal("Healing:3");
        var solver = new BonusAwareSearch { Routes = new SolverRoutes() };
        var opts = new SearchOptions(.35, maxIngredients:64, workers:2);
        if (solver.Search(sample, opts).Diagnostics?.LibraryAccepted != 1 ||
            solver.Continue(opts).Diagnostics?.LibraryAttempts != 0)
            throw new InvalidDataException("The user must be able to resume ordinary search after a lookup.");
        if (SolverRoutes.Strong(sample, order, new SearchOptions(goldLimit:0), new SearchDiagnostics(),
                default, () => { }, () => false) != null)
            throw new InvalidDataException("Stored single ignored price ceiling.");
        if (map == "Water") CheckNecromancy(goal("Necromancy:3"));
        Console.WriteLine($"PASS {map} {rows.Length} strong recipes, {keys.Length} tier III goals, full/safe/plain, median {direct.Order().ElementAt(keys.Length / 2):F2} ms (full)");
    }

    // Computing a minimum from the current resource alone cannot detect a
    // missing route. Exercise both historical loadouts against independent
    // price caps, including the no-salt fallback on a fresh water map.
    private static void CheckNecromancy(SearchRequest source)
    {
        var snapshot = source.Snapshot;
        foreach (var allowSalt in new[] { true, false })
        {
            var inventory = snapshot.Inventory.Where(i => i.Category != "Crystal" &&
                i.Id != SearchPolicy.RainbowCapId && (i.IsIngredient || allowSalt && i.Id == "Sun Salt"));
            var state = new GameSnapshot(snapshot.Sequence, snapshot.Availability, "", snapshot.BaseId,
                snapshot.BaseName, null, snapshot.Brew, inventory, snapshot.Targets);
            var request = new SearchRequest(source.World, state, source.Target, source.ContactRadius,
                source.RemainingPath, true, false, "water-necromancy", allowRotationSalts:allowSalt,
                allowVortex:true, maxTargetTier:3, safeOnly:true, rainbowCap:RainbowCapMode.Avoid);
            var result = SolverRoutes.Strong(request, new OrderConstraints(null, false),
                new SearchOptions(3, maxIngredients:64, workers:2), new SearchDiagnostics(), default,
                () => { }, () => false);
            var cap = allowSalt ? 75.30 : 76.70;
            if (result == null || !RecipeReplay.Run(request, result.Plan).Success ||
                result.Plan.PredictedTier != 3 || (!allowSalt && result.Plan.SaltGrains != 0) ||
                result.Plan.MaterialCost is not { Complete: true } cost || cost.Added > cap + .0001)
                throw new InvalidDataException($"Water/Necromancy III exceeds {cap:F2} gold, salt={allowSalt}.");
        }
    }

    private static void CheckReuse(SolverRoutes.Entry[] rows, Func<string[], bool, SearchRequest> order)
    {
        // Hide every source that can cover the requested bottle by itself,
        // including larger recipes. Only a real cross-recipe join can win.
        string[] goals = ["Healing:1", "Poison:1"];
        var request = order(goals, false);
        var library = new SolverRoutes();
        var frontier = new CompoundPlanner.Frontier
        {
            Library = library,
            LibraryEntries = rows.Where(r => !goals.All(g => r.Effects.Contains(g))).ToArray()
        };
        var options = new SearchOptions(3, maxIngredients:SharedParetoPool.MaxCount, workers:4);
        var outcome = CompoundPlanner.Run(request, options, default, null, 0, frontier);
        if (outcome.Diagnostics is not { LibraryAttempts: 0, LibraryDonors: >= 2, LibraryWins: > 0 } stats ||
            !outcome.Candidates.Any(c => RecipeReplay.Run(request, c.Plan).Success))
            throw new InvalidDataException("Expected a replayable join from two partial sources.");
        var learned = library.Entries(request).First();
        var recipe = learned.Resolve(request) ?? throw new InvalidDataException("Missing session recipe");
        if (rows.Contains(learned) || SolverRoutes.Replay(request, recipe) == null ||
            library.Entries(order(goals.Reverse().ToArray(), false)).Contains(learned) ||
            new SolverRoutes().Entries(request).Contains(learned))
            throw new InvalidDataException("Session recipe missing or shared across worlds or sessions.");

        var s = request.Snapshot;
        var empty = new GameSnapshot(s.Sequence, s.Availability, "", s.BaseId, s.BaseName, null, s.Brew, [], s.Targets);
        var noStock = new SearchRequest(request.World, empty, request.Target, request.ContactRadius,
            request.RemainingPath, true, true, "no stock", allowVortex:true, maxTargetTier:1,
            compound:request.Compound, safeOnly:false, rainbowCap:request.RainbowCap);
        if (SolverRoutes.Replay(noStock, recipe) != null)
            throw new InvalidDataException("Stored controls bypassed live stock.");

        var many = rows.First(r => r.Effects.Length == 5);
        var pair = many.Effects.Take(2).ToArray();
        var shorter = order(pair, true);
        var keys = pair.Select(g => "effect:" + g).ToHashSet();
        var prefix = many.Resolve(shorter, keys) ?? throw new InvalidDataException("Missing prefix");
        if (SolverRoutes.Replay(shorter, prefix) == null || SolverRoutes.Replay(order([pair[1], pair[0]], true), prefix) != null)
            throw new InvalidDataException("Projected route did not respect the requested order.");
        Console.WriteLine($"PASS {stats.LibraryWins} accepted joins without a complete source, session isolation, stock and order");
    }
}
