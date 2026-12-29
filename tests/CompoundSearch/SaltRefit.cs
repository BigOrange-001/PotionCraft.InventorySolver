using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

// Offline only. Try cheaper doses on one of our own routes. A failed dose can
// move a later stroke off an arc, so refit the controls before discarding it.
internal static class SaltRefit
{
    internal static void Run(string directory, string map, string id, int attempts)
    {
        if (attempts < 1) throw new ArgumentOutOfRangeException(nameof(attempts));
        var source = SolverRoutes.StrongEntries(map).Single(r => r.Id == id);
        var effect = source.Effects.Single().Split(':')[0];
        var request = WorldData.Load(directory, map, effect, 3, "full", OptimizationMode.CostFirst, true, false);
        var target = request.Target;
        var ledger = new MaterialCostLedger(request.Snapshot);
        var simulator = new BrewingSimulator(request.World.Map, request.World.Physics, allowVortex:true, useAtlas:false);
        var profiles = request.World.Ingredients.ToDictionary(i => i.Id, i => IngredientPathProfile.For(i, 100));
        var initial = SolverRoutes.Replay(request, source.Resolve(request) ?? throw new InvalidDataException(id))
            ?? throw new InvalidDataException("Cannot replay " + id);
        var best = initial;
        var bestCost = ledger.Estimate(best).Added;
        int evaluated = 0;
        var rng = new Random(91273);
        RecipePlan Plan(RecipeStep[] steps, float health = 1) =>
            new(request.Snapshot.Sequence, target.Id, steps, "", 3, health,
                saltGrains:steps.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
                usesVortex:steps.Any(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexArc),
                materialCost:ledger.Estimate(steps));

        // Exact tier-III geometry in this fixture. Rank misses by the actual
        // power curve and keep the native replay as the acceptance test.
        float Probe(RecipeStep[] steps)
        {
            evaluated++;
            var plan = new RecipePlan(request.Snapshot.Sequence, target.Id, steps, "", 3);
            var result = RecipeReplay.Run(request, plan, simulator:simulator, correctFinalPour:false);
            if (!result.Success && result.Failure != "Collect")
                return 2 + (steps.Length - result.FailedAt);
            var power = request.World.Tiers.RawPower(result.Position.DistanceTo(target.Position),
                TierRules.DeltaAngle(result.Angle, target.Rotation));
            if (!result.Success || result.MinimumHealth <= 0) return Math.Max(0, 1 - power);
            return -1 - Math.Min(.1f, result.MinimumHealth);
        }

        bool TryDose(int index, int grains, int end)
        {
            var trial = grains == 0 ? best.Where((_, j) => j != index).ToArray() : best.ToArray();
            if (grains != 0) trial[index] = Change(best[index], amount:grains);
            var score = Probe(trial);
            var controls = new List<(int index, bool grind)>();
            for (var i = 0; i < trial.Length; i++)
            {
                var step = trial[i];
                if (step.Action == RecipeAction.Ingredient && !step.MinimumGrind && !step.IsTeleportation)
                    controls.Add((i, true));
                if (step.Action is RecipeAction.VortexArc or RecipeAction.Pour ||
                    (step.Action is RecipeAction.Stir or RecipeAction.Ingredient &&
                     !step.StirToEnd && !step.QueueOnly && !step.AdaptiveStir && !step.IsTeleportation))
                    controls.Add((i, false));
            }
            var order = controls.ToArray();
            for (float scale = .32f; scale >= .00015f && score >= 0 && evaluated < end; scale *= .6f)
            {
                rng.Shuffle(order);
                foreach (var (i, grind) in order)
                {
                    if (evaluated >= end || score < 0) break;
                    var step = trial[i];
                    var pick = step;
                    foreach (var delta in new[] { -scale, scale })
                    {
                        if (evaluated >= end) break;
                        if (grind)
                        {
                            var path = profiles[step.IngredientId];
                            var arc = path.PrefixAt(step.GrindFraction).Length + delta;
                            if (arc <= 0 || arc > path.Full.Length) continue;
                            trial[i] = Change(step, grind:path.GrindAtArc(arc));
                        }
                        else
                        {
                            if (step.TravelDistance + delta <= .0001f) continue;
                            trial[i] = Change(step, travel:step.TravelDistance + delta);
                        }
                        var value = Probe(trial);
                        if (value < score) { score = value; pick = trial[i]; }
                    }
                    trial[i] = pick;
                }
            }
            if (score >= 0 || SolverRoutes.Replay(request, trial) is not { } rebound) return false;
            var cost = ledger.Estimate(rebound);
            if (!cost.Complete || cost.Added >= bestCost) return false;
            var replay = RecipeReplay.Run(request, Plan(rebound));
            if (!replay.Success || replay.Tier != 3 || replay.MinimumHealth <= 0) return false;
            var candidate = new SearchCandidate(Plan(rebound, replay.MinimumHealth), replay.Position, replay.Angle, 1);
            if (!new SharedParetoPool().Publish(request, GrindRobustness.Exact(candidate, request))) return false;
            best = rebound;
            bestCost = cost.Added;
            return true;
        }

        // Round-robin over doses. Always try a one-grain change as well as
        // larger steps, because success is not monotonic in the salt amount.
        for (int pass = 0; evaluated < attempts; pass++)
        {
            var salts = Enumerable.Range(0, best.Length).Where(i => best[i].Action == RecipeAction.Salt).ToArray();
            if (salts.Length == 0) break;
            var index = salts[pass % salts.Length];
            int count = best[index].Amount;
            int phase = pass / salts.Length % 5;
            int cut = phase switch { 0 => 1, 1 => count, 2 => Math.Min(4, count), 3 => Math.Min(12, count), _ => rng.Next(1, count + 1) };
            TryDose(index, count - cut, evaluated + Math.Min(512, attempts - evaluated));
        }

        var plans = ReferenceEquals(best, initial) ? Array.Empty<object>() :
            new[] { Stress.Evaluate(request, Plan(best), 3, true, 64) };
        Console.WriteLine(JsonSerializer.Serialize(new { map, targets = source.Effects, source = id,
            originalCost = ledger.Estimate(initial).Added, evaluated, plans }));
    }

    private static RecipeStep Change(RecipeStep s, float? grind = null, float? travel = null, int? amount = null) =>
        new(s.IngredientId, s.Name, grind ?? s.GrindFraction, s.Instruction, s.ExpectedPosition, s.Action,
            s.ExpectedAngle, travel ?? s.TravelDistance, s.StirToEnd, s.MinimumGrind, s.IsTeleportation,
            amount ?? s.Amount, s.TargetHeat, s.ExpectedRemainingPathLength, positionTolerance:s.PositionTolerance,
            adaptiveStir:s.AdaptiveStir, queueOnly:s.QueueOnly);
}
