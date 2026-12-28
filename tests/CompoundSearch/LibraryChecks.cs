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
            if (map == "Water") CheckReuse(rows, Order);
        }
        Console.WriteLine($"PASS {ids.Count} built-in solver recipes");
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
