using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using Tour = PotionCraftInventorySolver.Core.Planning.CompoundPlanner.EffectTour;

// Optional offline continuation. Pass --reuse=<CompoundSearch JSON> for the original
// bottle and repeat it for related bottles on this map. No reference prices or
// benchmark IDs are used. Saved positions and prices are never taken as proof.
internal static class RecipeReuse
{
    private static RecipeStep Read(JsonElement step)
    {
        float F(string key) => step.GetProperty(key).GetSingle();
        bool B(string key) => step.GetProperty(key).GetBoolean();
        return new RecipeStep(step.GetProperty("id").GetString()!, "", F("grind"), "",
            step.GetProperty("x").ValueKind == JsonValueKind.Null ? null : new(F("x"), F("y")),
            Enum.Parse<RecipeAction>(step.GetProperty("action").GetString()!), F("ExpectedAngle"), F("travel"),
            B("StirToEnd"), B("MinimumGrind"), B("IsTeleportation"), step.GetProperty("Amount").GetInt32(),
            F("TargetHeat"), step.GetProperty("ExpectedRemainingPathLength").Deserialize<float?>(),
            adaptiveStir:B("AdaptiveStir"), queueOnly:B("QueueOnly"));
    }

    internal static int Run(SearchRequest request, string maps, string map, string stock, string[] targets,
        string[] inputs, int seconds, int workers, int samples)
    {
        if (request.Compound == null || targets.Length > 5 ||
            request.Compound.Goals.Select(g => g.Target.EffectId).Distinct().Count() != targets.Length)
            throw new ArgumentException("Reuse requires a multi-effect target.");
        if (workers < 1 || samples < 0) throw new ArgumentException("Invalid workers or samples.");
        var ledger = new MaterialCostLedger(request.Snapshot);
        var options = new SearchOptions(seconds, beamWidth:128, maxIngredients:SharedParetoPool.MaxCount,
            workers:workers, memoryMiB:4096);
        var cache = new Tour.Cache();
        Tour Build(SearchRequest r, Tour.Cache c) => new(r, options,
            new OrderConstraints(r.Snapshot.Order, r.RespectOrder), default, c);
        var tour = Build(request, cache);
        var routes = new List<(int Source, Tour.Stop[] Stops)>();
        var history = new List<object>();
        var winners = new List<(RecipePlan Plan, object? Report)>();
        var timer = Stopwatch.StartNew();
        bool Expired() => timer.Elapsed.TotalSeconds >= seconds;
        double best = double.PositiveInfinity;

        RecipePlan? Replay(SearchRequest r, RecipeStep[] steps)
        {
            if (!r.Compound!.Matches(r, steps)) return null;
            RecipePlan Plan(RecipeStep[] ss) => new(r.Snapshot.Sequence, r.Target.Id, ss, "", r.MaxTargetTier,
                materialCost:ledger.Estimate(ss));
            var trace = new List<RecipeStep>();
            var pass = RecipeReplay.Run(r, Plan(steps), trace:trace, correctFinalPour:false);
            if (!pass.Success || pass.Tier != r.MaxTargetTier || pass.MinimumHealth <= 0 ||
                !r.Compound.Matches(r, trace)) return null;
            var replayed = Plan(trace.ToArray());
            return replayed.MaterialCost!.Complete ? replayed : null;
        }

        void Submit(RecipePlan? p, string method, int left, int right)
        {
            if (p == null || p.MaterialCost!.Added >= best - .001) return;
            object? report = null;
            if (request.SafeOnly)
            {
                report = Stress.Evaluate(request, p, request.MaxTargetTier, true, samples);
                if (!JsonSerializer.SerializeToElement(report).GetProperty("robust").GetBoolean()) return;
            }
            best = p.MaterialCost.Added;
            winners.Add((p, report));
            history.Add(new { price=best, method, left, right, elapsed=timer.Elapsed.TotalSeconds });
            cache.Refits.Note(p);
        }

        // Each input is ordinary CompoundSearch output. Re-simulate it with the
        // current map, inventory and prices, including the source's own tiers.
        for (int i = 0; i < inputs.Length && !Expired(); ++i)
        {
            using var file = JsonDocument.Parse(File.ReadAllBytes(inputs[i]));
            var data = file.RootElement;
            if (data.GetProperty("map").GetString() != map)
            {
                Console.Error.WriteLine($"Map mismatch in input {i}.");
                return 2;
            }
            var tasks = data.GetProperty("targets").EnumerateArray().Select(x => x.GetString()!).ToArray();
            if (tasks.Length < 2 || tasks.Length > 5) continue;
            var original = targets.Order().SequenceEqual(tasks.Order());
            var source = request;
            if (!original)
            {
                var goals = tasks.Select(t => {
                    var a = t.Split(':');
                    return WorldData.Load(maps, map, a[0], int.Parse(a[1]), stock,
                        OptimizationMode.CostFirst, true, safeOnly:request.SafeOnly);
                }).ToArray();
                var first = goals[0];
                source = new SearchRequest(first.World, first.Snapshot, first.Target, first.ContactRadius,
                    first.RemainingPath, true, true, "reuse", allowRotationSalts:true, allowVortex:true,
                    maxTargetTier:first.MaxTargetTier, compound:new CompoundSpec(goals.Select(g =>
                        new EffectGoal(g.Target, g.MaxTargetTier, g.ContactRadius))),
                    safeOnly:request.SafeOnly, rainbowCap:first.RainbowCap);
            }
            var reader = original ? tour : Build(source, new Tour.Cache());
            foreach (var candidate in data.GetProperty("plans").EnumerateArray().Take(4))
            {
                if (Expired()) break;
                var plan = Replay(source, candidate.GetProperty("steps").EnumerateArray().Select(Read).ToArray());
                if (plan == null) continue;
                var route = reader.Index(plan);
                if (route == null) continue;
                routes.Add((i, route));
                if (reader.DeferPurchases(route) is { } deferred) routes.Add((i, deferred));
                if (original)
                {
                    Submit(plan, "input", i, i);
                }
            }
        }
        if (winners.Count == 0)
        {
            Console.Error.WriteLine("No suitable full recipe. Include a result for the requested target and check the time budget.");
            return 3;
        }
        double start = best;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism=workers };
        var bids = RouteSplice.Propose(request, routes, best * 1.009, Expired);
        int tried = 0, hits = 0;
        // Reserve a fraction for substitutions that span multiple pickups.
        for (int j = 0; j < bids.Length && !Expired() && timer.Elapsed.TotalSeconds < .65 * seconds; j += workers * 3)
        {
            var pack = bids.Skip(j).Take(workers * 3).Where(b => b.Offer.Outside < best * 1.009 - .001).ToArray();
            var results = new Tour.ExchangeResult[pack.Length];
            Parallel.For(0, results.Length, parallel, i => {
                var clock = Stopwatch.StartNew();
                results[i] = tour.Exchange(pack[i].Offer, j+i, () => Expired() || clock.Elapsed.TotalSeconds > .09, best * 1.009);
            });
            tried += results.Length;
            foreach (int i in Enumerable.Range(0, pack.Length).Where(i => results[i].Steps != null).OrderBy(i => results[i].Price))
            {
                ++hits;
                if (results[i].Price < best - .001)
                    Submit(Replay(request, results[i].Steps!), "transfer", pack[i].Left, pack[i].Right);
            }
        }
        while (!Expired())
        {
            var spans = cache.Refits.Take(tour, workers, best, Expired);
            if (spans.Length == 0) break;
            var results = new Tour.RefitResult[spans.Length];
            Parallel.For(0, spans.Length, parallel, i => {
                var clock = Stopwatch.StartNew();
                results[i] = tour.Refit(spans[i], () => Expired() || clock.Elapsed.TotalSeconds > .38, best);
            });
            foreach (var r in results) cache.Refits.Spent(r);
            foreach (var q in results.SelectMany(r => r.Changes).OrderBy(q => q.Cost))
            {
                if (q.Cost >= best - .001) break;
                double before = best;
                Submit(Replay(request, q.Steps), "refit", -1, -1);
                if (best < before) cache.Refits.Accepted(q);
            }
        }
        timer.Stop();
        var plans = winners.AsEnumerable().Reverse().Take(4).Select(w => w.Report ??
            Stress.Evaluate(request, w.Plan, request.MaxTargetTier, true, samples)).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new {
            map, targets, fixedOrder=request.Compound.FixedOrder, stock, safeOnly=request.SafeOnly,
            vortex=request.AllowVortex, seconds, workers, samples, elapsed=timer.Elapsed.TotalSeconds,
            mode="reuse", start, best, plans, history, routes=routes.Count, bids=bids.Length, tried, hits
        }));
        return 0;
    }
}
