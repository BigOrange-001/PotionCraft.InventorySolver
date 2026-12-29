using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is [var fixtures, "--trim-salt", var baseId, var routeId, var attempts])
{
    SaltRefit.Run(fixtures, baseId, routeId, int.Parse(attempts));
    return;
}
if (args is [var maps, "--build-travel", var output])
{
    TravelBuilder.Run(maps, output);
    return;
}
if (args.Length < 1) throw new ArgumentException("Expected maps directory, [seconds] [workers] [samples] [stock] [--map=Water] [--fixed-budget] [--fixed-order] [--allow-risk] [--ceiling=gold] [--library [--refine-strong] | --travel-only | --reuse=result.json ...] [effect:tier ...] or maps directory --check-library or maps directory --build-travel output.tsv");
if (args.Length == 2 && args[1] == "--check-library")
{
    LibraryChecks.Run(args[0]);
    return;
}
int seconds = int.Parse(args.ElementAtOrDefault(1) ?? "10");
if (seconds is < 1 or > 300) throw new ArgumentOutOfRangeException(nameof(seconds));
int workers = int.Parse(args.ElementAtOrDefault(2) ?? "16");
int samples = int.Parse(args.ElementAtOrDefault(3) ?? "32");
string stock = args.ElementAtOrDefault(4) ?? "paired";
var map = args.Skip(5).SingleOrDefault(s => s.StartsWith("--map="))?.Substring(6) ?? "Water";
var fixedOrder = args.Contains("--fixed-order");
// Permit a successful full replay even if an adjacent grind or frame cadence fails.
// Continue reporting all sampled failures separately from the nominal result.
var safeOnly = SearchPolicy.SafeOnlyByDefault && !args.Skip(5).Contains("--allow-risk");
var inputs = args.Skip(5).Where(s => s.StartsWith("--reuse=", StringComparison.Ordinal)).Select(s => s[8..]).ToArray();
var library = args.Skip(5).Contains("--library");
var travel = args.Skip(5).Contains("--travel-only");
var refine = args.Skip(5).Contains("--refine-strong");
var ceiling = args.Skip(5).SingleOrDefault(s => s.StartsWith("--ceiling="));
var limit = ceiling == null ? double.PositiveInfinity : double.Parse(ceiling.Substring(10));
var targets = args.Skip(5).Where(s => s != "--fixed-order" && s != "--fixed-budget" && s != "--allow-risk" && s != "--library" &&
    s != "--travel-only" && s != "--refine-strong" && s != ceiling &&
    !s.StartsWith("--reuse=", StringComparison.Ordinal) && !s.StartsWith("--map=")).ToArray();
if (refine && (!library || targets.Length != 1)) throw new ArgumentException("--refine-strong requires --library and one target.");
if (travel && (library || targets.Length != 1 || inputs.Length > 0) || inputs.Length > 0 && ceiling != null)
    throw new ArgumentException("--travel-only requires a single unseeded goal. --ceiling cannot be combined with --reuse.");
if (targets.Length == 0) targets = ["Dexterity:2", "MagicalVision:3"];
var goals = targets.Select(s => {
    var parts = s.Split(':');
    return WorldData.Load(args[0], map, parts[0], int.Parse(parts[1]), stock, OptimizationMode.CostFirst, true, safeOnly:safeOnly);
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
    safeOnly:safeOnly, rainbowCap:first.RainbowCap);
CooperativeSearchEngine.PreferredWorkers = workers;
ThreadPool.GetMinThreads(out var min, out var io);
ThreadPool.SetMinThreads(Math.Max(min, workers), io);
if (inputs.Length > 0)
{
    if (library) throw new ArgumentException("Use --library for automatic search or --reuse for explicit input files.");
    Environment.ExitCode = RecipeReuse.Run(request, args[0], map, stock, targets, inputs, seconds, workers, samples);
    return;
}
var budget = new SearchBudget(seconds, true, 4096, adaptiveStop:!args.Contains("--fixed-budget"));
var progress = new SearchConvergence();
var engine = new BonusAwareSearch { Routes = library ? new SolverRoutes() : null, UseTravelOnly = travel, RefineStrong = refine };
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
SearchOptions Slice(int n, double elapsed)
{
    var opt = budget.Options(n, elapsed, request);
    return ceiling == null ? opt : new SearchOptions(opt.BudgetSeconds, opt.BeamWidth, opt.MaxIngredients,
        goldLimit:limit, memoryMiB:opt.MemoryMiB, checkpoint:opt.Checkpoint, workers:opt.Workers);
}
var outcome = engine.Search(request, Slice(0, 0));
for (int n=1;;n++)
{
    var d = outcome.Diagnostics;
    var elapsed = watch.Elapsed.TotalSeconds;
    var best = PlanAlternative.Select(outcome.Candidates,request.SafeOnly).FirstOrDefault()?.Plan;
    var more = budget.ShouldAdvance(elapsed, outcome.Status, false, d?.DeferredEdges ?? 0, d?.GeometryTimedOut == true);
    var stop = more && progress.Observe(budget,request,best,elapsed);
    slices.Add(new { elapsed, reason=stop ? progress.Reason : null, outcome.Detail, d?.PeakWorkers, d?.GeometryLanes, d?.GeometryPrefixes, d?.FrontierBytes,
        d?.FirstGoalSeconds, d?.DeferredEdges, d?.GeometryReplays, d?.RejectedIntervals, d?.TourDepths,
        d?.LibraryAttempts, d?.LibraryAccepted, d?.LibraryDonors, d?.LibraryJoins, d?.LibraryWins,
        d?.TravelTrials, d?.TravelArrivals,
        d?.SkippedReviews, d?.BlockedPrefixes, d?.FailedStrokes, d?.MotionChecks, d?.MotionHits,
        d?.ExploreSeconds, d?.PairProbes, d?.CorridorLegs, d?.CorridorLinks, d?.TailCycles, d?.FragilePrefixes,
        d?.IngredientFields, d?.EdgeCosts, d?.PrefixCosts, d?.ChordChecks, d?.ChordHits, d?.OrderAttempts, d?.OrderVerified,
        d?.ExcludedDepartures, d?.VerifiedShapes, d?.FreshTrials, d?.ReturnTrials, d?.PaidCrossings, d?.TrialFinishes, d?.TrialWins,
        d?.CoupledFits, d?.EntryMisses, d?.TipMisses, d?.BlockedShots, d?.ShotLandings, d?.ShotContacts, d?.TurnedShots, d?.DrawnShots,
        d?.PricePops,d?.PriceAdds,d?.PriceHits,d?.FrontWins,d?.RadialProbes,d?.RadialMoves,
        d?.SeamPairs,d?.SeamProbes,d?.SeamMatches,d?.SeamWins,
        d?.WaterJoinPairs,d?.WaterJoinWins,d?.ReusedJoins,
        d?.GuardFits,d?.GuardLandings,
        d?.PurchaseForks,d?.PurchaseWins,
        d?.ExchangeAttempts,d?.ExchangeReplays,d?.ExchangeMatches,d?.ExchangeAccepted,d?.ExchangeCrossWins,d?.ExchangeRecords,
        d?.TuneAttempts,d?.TuneFitted,d?.TuneReplayed,d?.TuneAccepted,d?.TuneRecords,
        d?.TuneProtected,d?.TuneRecovered,
        d?.CoursePops,d?.CoursePurchases,d?.CourseFree,d?.CourseContacts,d?.CourseFinishes,d?.CourseAccepted,
        d?.OrderActive,d?.OrderExplored,d?.OrderWidenings,
        d?.DeferredBatches,d?.DeferredScreens,d?.FullRollouts,d?.FullFinishes,d?.FullAccepted,
        d?.DriftWarnings,d?.SettledSkips,
        d?.RimFits,d?.RimContacts,
        d?.PaymentBids,d?.PaymentProbes,d?.PaymentWins,
        d?.DriftSearches,d?.DriftLandings,d?.IntervalProbes,d?.IntervalWins,d?.WideIntervalWins,d?.LongestReplacement,
        d?.ChallengerWins,d?.ViaWins,d?.JumpWins,d?.TraverseWins,d?.DrawStepsSaved,d?.IntervalRestarts,d?.IntervalFinishes,
        d?.IntervalAttempts,d?.IntervalSeconds,d?.CrossRouteAttempts,d?.CrossRouteWins,d?.IntervalAdvances,
        d?.PickupAttempts,d?.PickupWins,
        d?.ChainTotals, d?.QueueReviews, count=outcome.Candidates.Count, cost=best?.MaterialCost?.Added, best?.IngredientCount });
    if (!string.IsNullOrEmpty(liveTrace) && d?.ChainTotals != null)
        File.AppendAllText(liveTrace,JsonSerializer.Serialize(new { elapsed, cost=best?.MaterialCost?.Added,
            d.ChainTotals, d.QueueReviews, d.SkippedReviews, d.BlockedPrefixes, d.FailedStrokes,
            allocated=GC.GetTotalAllocatedBytes(false), pause=GC.GetTotalPauseDuration().TotalSeconds,
            d.IngredientFields, d.EdgeCosts, d.PrefixCosts, d.TourDepths, d.GeometryReplays, d.RejectedIntervals, cpu=(process.TotalProcessorTime-cpuStart).TotalSeconds,
            d.ExploreSeconds, d.MotionChecks, d.MotionHits, d.PairProbes, d.CorridorLegs, d.CorridorLinks,
            d.ExcludedDepartures, d.VerifiedShapes, d.FreshTrials, d.ReturnTrials, d.PaidCrossings, d.TrialFinishes, d.TrialWins,
            d.CoupledFits, d.EntryMisses, d.TipMisses, d.BlockedShots, d.ShotLandings, d.ShotContacts, d.TurnedShots, d.DrawnShots,
            d.PricePops,d.PriceAdds,d.PriceHits,d.FrontWins,d.RadialProbes,d.RadialMoves,
            d.SeamPairs,d.SeamProbes,d.SeamMatches,d.SeamWins,
            d.WaterJoinPairs,d.WaterJoinWins,d.ReusedJoins,
            d.GuardFits,d.GuardLandings,
            d.PurchaseForks,d.PurchaseWins,
            d.ExchangeAttempts,d.ExchangeReplays,d.ExchangeMatches,d.ExchangeAccepted,d.ExchangeCrossWins,d.ExchangeRecords,
        d.TuneAttempts,d.TuneFitted,d.TuneReplayed,d.TuneAccepted,d.TuneRecords,
        d.TuneProtected,d.TuneRecovered,
        d.CoursePops,d.CoursePurchases,d.CourseFree,d.CourseContacts,d.CourseFinishes,d.CourseAccepted,
        d.OrderActive,d.OrderExplored,d.OrderWidenings,
            d.DeferredBatches,d.DeferredScreens,d.FullRollouts,d.FullFinishes,d.FullAccepted,
            d.DriftWarnings,d.SettledSkips,
            d.RimFits,d.RimContacts,
            d.PaymentBids,d.PaymentProbes,d.PaymentWins,
            d.DriftSearches,d.DriftLandings,d.IntervalProbes,d.IntervalWins,d.WideIntervalWins,d.LongestReplacement,
            d.ChallengerWins,d.ViaWins,d.JumpWins,d.TraverseWins,d.DrawStepsSaved,d.IntervalRestarts,d.IntervalFinishes,
            d.IntervalAttempts,d.IntervalSeconds,d.CrossRouteAttempts,d.CrossRouteWins,d.IntervalAdvances,
            d.PickupAttempts,d.PickupWins,
            orders=d.OrderAttempts?.Count, verified=d.OrderVerified?.Count }) + "\n");
    if (!more || stop) break;
    outcome = engine.Continue(Slice(n, elapsed));
}
watch.Stop();
var cpu = (process.TotalProcessorTime - cpuStart).TotalSeconds;
var winner = outcome.Candidates.FirstOrDefault()?.Plan;
var chain = winner?.Steps.SkipWhile(s => s.Action != RecipeAction.Collect).Skip(1)
    .TakeWhile(s => s.Action != RecipeAction.Collect).ToArray();
bool reset = chain?.Any(s => s.Action == RecipeAction.Pour &&
    s.ExpectedPosition?.DistanceTo(first.World.BasePosition) < .001f) == true;
var plans = outcome.Candidates.Take(4).Select(c => Stress.Evaluate(request, c.Plan, first.MaxTargetTier, true, samples)).ToArray();
var choices=PlanAlternative.Select(outcome.Candidates,request.SafeOnly).Select(c=>new {
    c.Label,cost=c.Plan.MaterialCost?.Added,ingredients=c.Plan.IngredientCount,
    route=CompoundPlanner.EffectTour.Routes.Key(c.Plan.Steps) }).ToArray();
// Measure preview quality separately: the first executable solution
// might have been superseded before the end of its slice.
var firstPlan = preview == null ? null : Stress.Evaluate(request, preview.Plan, first.MaxTargetTier, true, samples);
Console.WriteLine(JsonSerializer.Serialize(new {
    map, targets, fixedOrder, stock, library, travel, refine, ceiling, safeOnly=request.SafeOnly, vortex=request.AllowVortex, seconds, workers, samples, cpu, reset, firstSolutionSeconds, elapsed=watch.Elapsed.TotalSeconds,
    overrun=watch.Elapsed.TotalSeconds>seconds, status=outcome.Status.ToString(), slices, firstPlan, plans, choices
}));
