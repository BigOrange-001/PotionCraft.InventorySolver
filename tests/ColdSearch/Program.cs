using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.FirstOrDefault()=="--skirt-choices")
{
    SkirtLibrary.Choices(args);
    return;
}
if (args.FirstOrDefault()=="--skirt-archive")
{
    SkirtArchive.Run(args);
    return;
}
if (args.FirstOrDefault()=="--skirt-lift")
{
    SkirtBuffer.Lift(args);
    return;
}
if (args.FirstOrDefault()=="--skirt-buffer")
{
    SkirtBuffer.Run(args);
    return;
}
if (args.FirstOrDefault()=="--skirt-circuits")
{
    SkirtCircuits.Run(args);
    return;
}
if (args.FirstOrDefault()=="--skirt-margin")
{
    SkirtLibrary.Margin(args);
    return;
}
if (args.FirstOrDefault()=="--skirt-front")
{
    SkirtFront.Run(args);
    return;
}
if (args.FirstOrDefault()=="--skirt-lines")
{
    SkirtLineChecks.Run(args);
    return;
}
if (args.FirstOrDefault()=="--skirt-floors")
{
    SkirtLibrary.Floors(args);
    return;
}
if (args.FirstOrDefault()=="--audit-skirts")
{
    SkirtLibrary.Audit(args);
    return;
}
if (args.FirstOrDefault()=="--pack-skirts")
{
    SkirtLibrary.Pack(args);
    return;
}
if (args.FirstOrDefault()=="--skirts")
{
    SkirtBatch.Run(args);
    return;
}
if (args is ["--atlas", var inputs, var output])
{
    MotionMap.Export(inputs,output);
    return;
}
if (args.Length < 6) throw new ArgumentException("maps base effect tier stock|@inventory.json seconds [workers] [mode] [vortex] [memoryMiB] [segmented] [fixed|adaptive] [safeOnly]");
var map = args[1];
var effect = args[2];
var tier = int.Parse(args[3]);
var stock = args[4];
var seconds = double.Parse(args[5]);
if (!(seconds >= .1 && seconds <= 300)) throw new ArgumentOutOfRangeException(nameof(seconds));
var workers = int.Parse(args.ElementAtOrDefault(6) ?? Environment.ProcessorCount.ToString());
var mode = Enum.Parse<OptimizationMode>(args.ElementAtOrDefault(7) ?? "CostFirst");
var vortex = bool.Parse(args.ElementAtOrDefault(8) ?? "true");
var memory = int.Parse(args.ElementAtOrDefault(9) ?? "4096");
var segmented = bool.Parse(args.ElementAtOrDefault(10) ?? "false");
if (segmented && (seconds < 1 || Math.Round(seconds) != seconds)) throw new ArgumentException("whole seconds required for segments");
CooperativeSearchEngine.PreferredWorkers = workers;
var request = WorldData.Load(args[0], map, effect, tier, stock, mode, vortex,
    bool.Parse(args.ElementAtOrDefault(12) ?? SearchPolicy.SafeOnlyByDefault.ToString()));
ThreadPool.GetMinThreads(out var threads, out var io);
ThreadPool.SetMinThreads(Math.Max(threads, workers), io);
using var process = Process.GetCurrentProcess();
var startCpu = process.TotalProcessorTime;
var startAllocated=GC.GetTotalAllocatedBytes();
var startPause=GC.GetTotalPauseDuration();
var engine = new CooperativeSearchEngine();
SearchCandidate? firstCandidate = null;
engine.FirstSolution = (_, candidate) => firstCandidate ??= candidate;
var budget = new SearchBudget((int)seconds,segmented,memory,adaptiveStop:args.ElementAtOrDefault(11) != "fixed");
var progress = new SearchConvergence();
var opts = segmented ? budget.Options(0,0,request) : new SearchOptions(seconds, beamWidth:192, maxIngredients:budget.Options(0,0).MaxIngredients, workers:workers,
    memoryMiB:memory, enableReachability:true, enableHybridAStar:false);
var watch = Stopwatch.StartNew();
var result = engine.Search(request, opts);
var slices = new List<object>();
double? firstGoal = null;
double start = 0;
int round = 0, stalled = 0;
long lastExpanded = -1;
while (true)
{
    var now = watch.Elapsed.TotalSeconds;
    var d = result.Diagnostics;
    if (d?.FirstGoalSeconds is { } first) firstGoal ??= start + first;
    var goals=result.Candidates.Select(c=>c.Plan).Where(p=>p.MeetsOrder && p.PredictedTier==tier).ToArray();
    // Match SolverController when every lane has already exhausted its
    // depth or inventory. Avoid timing thousands of empty continuations.
    stalled = result.Seconds < .15 && result.Expanded == lastExpanded ? stalled + 1 : 0;
    lastExpanded = result.Expanded;
    var more = stalled < 3 && budget.ShouldAdvance(now,result.Status,false,d?.DeferredEdges ?? 0,d?.GeometryTimedOut==true);
    var choice = PlanAlternative.Select(result.Candidates,request.SafeOnly).FirstOrDefault()?.Plan;
    var stop = more && progress.Observe(budget,request,choice,now);
    slices.Add(new { start, now, reason=stop ? progress.Reason : null, d?.GeometryWorkerSeconds, opts.MaxIngredients, d?.CheckpointStates,d?.GeometryPrefixes,
        d?.GeometryDepth,d?.BoundPrunes,d?.EnvelopePrunes,d?.VortexTargets,d?.VortexArrivals,d?.TangentPlans,d?.BestRayGap,d?.StagnantLayers,d?.BeamLandings,d?.RepeatedLandings,d?.SkippedLandings,
        d?.ExploreSeconds,d?.RebuildSeconds,d?.PolishSeconds,d?.PortfolioWaves,
        d?.VortexSimulations,d?.GeometryReplays,d?.JoinOffers,d?.JoinHits,d?.RefitTrials,d?.RefitWins,d?.DeferredEdges,d?.MemoryLimited,
        d?.ReverseWindows,d?.ReverseAttempts,d?.ReverseWins,d?.BridgeAttempts,d?.BridgeWins,d?.SlideAttempts,d?.SlideWins,d?.HullFamilies,d?.HullWins,d?.RotatedPairWins,
        d?.SweepPairs,d?.SweepWins,
        d?.SingleReplays,d?.SingleNominal,d?.SingleFragile,
        d?.SingleMotion,d?.SingleHealth,d?.SingleDistance,d?.SingleAngle,
        d?.SeparateTrials,d?.SeparateWins,d?.BarrierStarts,d?.BarrierGap,d?.PullPairTests,d?.PullPairWins,d?.RimTests,d?.RimWins,d?.RimPullTests,d?.RimPullWins,d?.PumpTests,d?.PumpWins,d?.ArrangeTests,d?.ArrangeWins,d?.MudProbes,d?.MudSkips,d?.RecastTests,d?.RecastWins,d?.DoseTests,d?.DoseReplays,d?.DoseWins,d?.GateTests,d?.GateArrivals,d?.GateWins,d?.GateSurvivals,d?.GateLandings,d?.DrawTests,d?.DrawWins,d?.ExitStates,d?.ExitReplays,d?.ExitWins,d?.MixtureSets,d?.MixtureStates,d?.MixtureReplays,d?.MixtureWins,d?.MeetMixWins,d?.MeetMixPairs,d?.SweepOrigins,d?.SweepOriginReplays,d?.SweepOriginWins,d?.SweepHeadDraws,d?.SweepHeadDrawWins,d?.PriceStrokes,d?.PriceStops,d?.PriceWins,d?.UndoDraws,d?.UndoWins,d?.QueueFits,d?.QueueFinishes,d?.OffsetFits,d?.OffsetFinishes,d?.RelayStarts,d?.RelayWins,d?.FanFamilies,d?.FanHits,d?.FanWins,d?.FanPullHits,d?.FanPullWins,d?.TransitPairs,d?.TransitStarts,d?.TransitWins,d?.RequeueTrials,d?.RequeueWins,d?.DirectionPrograms,d?.DirectionTrials,d?.DirectionWins,d?.SuffixPrograms,d?.SuffixTrials,d?.SuffixWins,d?.GateChords,d?.GateQueues,d?.GateQueueWins,d?.OrbitCuts,d?.OrbitTrials,d?.OrbitWins,d?.DelayChains,d?.DelayAngles,d?.DelayTrials,d?.DelayWins,d?.BalanceTests,d?.BalanceWins,
        d?.TripleSweeps,d?.TripleWins,d?.TripleChains,d?.ChainWins,
        d?.QueueBridgeTrials,d?.QueueBridgeWins,d?.WallClips,d?.WallRedirects,
        d?.ReentryTrials,d?.ReentryWins,d?.InverseWins,d?.SlideAcrossTrials,d?.SlideAcrossWins,
        d?.ExchangeTrials,d?.ExchangeWins,d?.LinkPairs,d?.LinkFinishes,d?.BatchTrials,d?.BatchWins,
        d?.LiveGateStarts,d?.MultiRegionWindows,d?.MultiRegionHits,d?.MultiRegionFinishes,
        d?.QueueAppends,d?.QueuePartialAppends,d?.RegionWindows,d?.RegionHits,d?.RegionFinishes,d?.BundleWins,
        d?.TideSeeds,d?.TideFree,d?.TideNear,d?.TideExpanded,d?.TideTrials,d?.TideWins,d?.TideEdges,d?.TideTurns,
        d?.CorridorPasses,d?.CorridorCrossings,d?.CorridorReplays,d?.CorridorWins,
        d?.TransferFits,d?.TransferWins,
        d?.LocalTrials,d?.LocalFinishes,
        d?.DetourTrials,d?.DetourWins,
        d?.WindowSearches,d?.WindowStates,d?.WindowTrials,d?.WindowFinishes,
        d?.ChordMoves,d?.ChordFinishes,d?.OneGap,d?.PairGap,d?.FocusedLanes,d?.DiversifiedLanes,d?.PeakWorkers,
        cost=goals.Min(p=>p.MaterialCost?.Added), count=goals.Min(p=>(int?)p.IngredientCount) });
    if (!more || stop) break;
    start = now;
    opts = budget.Options(++round,now,request);
    result = engine.Continue(opts);
}
watch.Stop();
var elapsed = watch.Elapsed.TotalSeconds;
process.Refresh();
var cpu = (process.TotalProcessorTime - startCpu).TotalSeconds;
var peak = process.PeakWorkingSet64;
var bytesAllocated=GC.GetTotalAllocatedBytes()-startAllocated;
var gcPaused=(GC.GetTotalPauseDuration()-startPause).TotalSeconds;
var stats = result.Diagnostics;
var firstPlan = firstCandidate == null ? null : Stress.Evaluate(request,firstCandidate.Plan,tier,vortex);
var plans = result.Candidates.Where(c => c.Plan.MeetsOrder && c.Plan.PredictedTier == tier)
    .Select(c => Stress.Evaluate(request,c.Plan,tier,vortex)).ToArray();
Console.WriteLine(JsonSerializer.Serialize(new {
    map, effect, tier, stock, safeOnly=request.SafeOnly, mode = mode.ToString(), vortex, seconds, opts.Workers, opts.MemoryMiB,
    process.Id, elapsed, cpu, peak, bytesAllocated, gcPaused, overrun = elapsed > seconds,
    status = result.Status.ToString(), result.Detail, stats?.GeometryDepth, stats?.GeometryIntersections,
    stats?.GeometryReplays, stats?.GeometryPrefixes, stats?.VortexSimulations, FirstGoalSeconds = firstGoal, segmented, slices,
    stats?.ChordMoves, stats?.ChordFinishes, stats?.OneGap, stats?.PairGap,
    stats?.GeometryLanes, stats?.PeakWorkers, stats?.GeometryTimedOut, stats?.MemoryLimited, firstPlan, plans
}));
