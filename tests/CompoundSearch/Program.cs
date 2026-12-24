using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 1) throw new ArgumentException("Expected maps directory, [seconds] [workers] [samples] [stock] [--map=Water] [--fixed-budget] [--fixed-order] [effect:tier ...]");
int seconds = int.Parse(args.ElementAtOrDefault(1) ?? "10");
if (seconds is < 1 or > 300) throw new ArgumentOutOfRangeException(nameof(seconds));
int workers = int.Parse(args.ElementAtOrDefault(2) ?? "16");
int samples = int.Parse(args.ElementAtOrDefault(3) ?? "32");
string stock = args.ElementAtOrDefault(4) ?? "paired";
var map = args.Skip(5).SingleOrDefault(s => s.StartsWith("--map="))?.Substring(6) ?? "Water";
var fixedOrder = args.Contains("--fixed-order");
var targets = args.Skip(5).Where(s => s != "--fixed-order" && s != "--fixed-budget" && !s.StartsWith("--map=")).ToArray();
if (targets.Length == 0) targets = ["Dexterity:2", "MagicalVision:3"];
var goals = targets.Select(s => {
    var parts = s.Split(':');
    return WorldData.Load(args[0], map, parts[0], int.Parse(parts[1]), stock, OptimizationMode.CostFirst, true);
}).ToArray();
var first = goals[0];
var snapshot = first.Snapshot;
if (stock == "paired")
{
    var order = new CustomerOrder("paired", ["Strength", "Dexterity", "Swiftness", "MagicalVision"], []);
    snapshot = new GameSnapshot(snapshot.Sequence, snapshot.Availability, "", snapshot.BaseId, snapshot.BaseName,
        order, snapshot.Brew, snapshot.Inventory, snapshot.Targets);
}
var request = goals.Length == 1 ? first : new SearchRequest(first.World, snapshot, first.Target, first.ContactRadius,
    first.RemainingPath, true, true, string.Join("+", targets), allowRotationSalts:true, allowVortex:true,
    maxTargetTier:first.MaxTargetTier, compound:new CompoundSpec(goals.Select(g => new EffectGoal(g.Target, g.MaxTargetTier, g.ContactRadius)), fixedOrder:fixedOrder),
    rainbowCap:first.RainbowCap);
CooperativeSearchEngine.PreferredWorkers = workers;
ThreadPool.GetMinThreads(out var min, out var io);
ThreadPool.SetMinThreads(Math.Max(min, workers), io);
var budget = new SearchBudget(seconds, true, 4096, adaptiveStop:!args.Contains("--fixed-budget"));
var progress = new SearchConvergence();
var engine = new BonusAwareSearch();
SearchCandidate? preview = null;
double? firstSolutionSeconds = null;
var watch = new Stopwatch();
engine.FirstSolution = (_, candidate) => {
    if (Interlocked.CompareExchange(ref preview, candidate, null) == null)
        firstSolutionSeconds = watch.Elapsed.TotalSeconds;
};
using var process = Process.GetCurrentProcess();
var cpuStart = process.TotalProcessorTime;
watch.Start();
var slices = new List<object>();
var liveTrace = Environment.GetEnvironmentVariable("POTION_CHAIN_TRACE");
var outcome = engine.Search(request, budget.Options(0, 0, request));
for (int n=1;;n++)
{
    var d = outcome.Diagnostics;
    var elapsed = watch.Elapsed.TotalSeconds;
    var best = PlanAlternative.Select(outcome.Candidates,request.SafeOnly).FirstOrDefault()?.Plan;
    var more = budget.ShouldAdvance(elapsed, outcome.Status, false, d?.DeferredEdges ?? 0, d?.GeometryTimedOut == true);
    var stop = more && progress.Observe(budget,request,best,elapsed);
    slices.Add(new { elapsed, reason=stop ? progress.Reason : null, outcome.Detail, d?.PeakWorkers, d?.GeometryLanes, d?.GeometryPrefixes, d?.FrontierBytes,
        d?.FirstGoalSeconds, d?.DeferredEdges, d?.GeometryReplays, d?.RejectedIntervals, d?.TourDepths, d?.RefitTrials, d?.RefitWins, d?.GateRefitWins, d?.GateRefitSavings,
        d?.OrdinaryTours, d?.FreeMoves, d?.RebuildTrials, d?.RebuildWins, d?.StitchWins, d?.ExitOptions, d?.DrawTransfers, d?.SlideTransfers, d?.StirTransfers,
        d?.ExploreSeconds, d?.RebuildSeconds, d?.PolishSeconds, d?.PairProbes, d?.CorridorLegs, d?.CorridorLinks, d?.TailCycles, d?.FragilePrefixes,
        d?.SpliceOptions, d?.SpliceTrials, d?.SplicePortals, d?.SpliceTails, d?.SpliceReplays, d?.SpliceChecks, d?.SpliceWins, d?.SpliceSeconds,
        d?.SpliceTripleTrials, d?.SpliceTripleWins, d?.SpliceSavings,
        d?.OrderAttempts,d?.OrderFinishes,d?.OrderVerified,d?.TransferAttempts,d?.TransferPrices,d?.BorrowedLegs,d?.SpliceBridgeTrials,d?.SpliceBridgeWins,
        d?.ChainTotals, d?.QueueReviews, count=outcome.Candidates.Count, cost=best?.MaterialCost?.Added, best?.IngredientCount });
    if (!string.IsNullOrEmpty(liveTrace) && d?.ChainTotals != null)
        File.AppendAllText(liveTrace,JsonSerializer.Serialize(new { elapsed, cost=best?.MaterialCost?.Added, d.ChainTotals, d.QueueReviews,
            d.SpliceOptions,d.SpliceTrials,d.SplicePortals,d.SpliceTails,d.SpliceReplays,d.SpliceChecks,d.SpliceWins,d.SpliceSeconds,
            d.SpliceTripleTrials,d.SpliceTripleWins,d.SpliceSavings,d.BorrowedLegs,d.SpliceBridgeTrials,d.SpliceBridgeWins,
            orders=d.OrderAttempts?.Count,finishes=d.OrderFinishes?.Count,verified=d.OrderVerified?.Count,
            probes=d.TransferAttempts?.Count,legs=d.TransferPrices?.Count }) + "\n");
    if (!more || stop) break;
    outcome = engine.Continue(budget.Options(n, elapsed, request));
}
watch.Stop();
var cpu = (process.TotalProcessorTime - cpuStart).TotalSeconds;
var winner = outcome.Candidates.FirstOrDefault()?.Plan;
var chain = winner?.Steps.SkipWhile(s => s.Action != RecipeAction.Collect).Skip(1)
    .TakeWhile(s => s.Action != RecipeAction.Collect).ToArray();
bool reset = chain?.Any(s => s.Action == RecipeAction.Pour &&
    s.ExpectedPosition?.DistanceTo(first.World.BasePosition) < .001f) == true;
var plans = outcome.Candidates.Take(3).Select(c => Stress.Evaluate(request, c.Plan, first.MaxTargetTier, true, samples)).ToArray();
// Measure preview quality separately: the first executable solution
// might have been superseded before the end of its slice.
var firstPlan = preview == null ? null : Stress.Evaluate(request, preview.Plan, first.MaxTargetTier, true, samples);
Console.WriteLine(JsonSerializer.Serialize(new {
    map, targets, fixedOrder, stock, safeOnly=request.SafeOnly, vortex=request.AllowVortex, seconds, workers, samples, cpu, reset, firstSolutionSeconds, elapsed=watch.Elapsed.TotalSeconds,
    overrun=watch.Elapsed.TotalSeconds>seconds, status=outcome.Status.ToString(), slices, firstPlan, plans
}));
