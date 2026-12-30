using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PotionCraftInventorySolver.Core.Planning;

// Geometric opening groups share the worker budget with any opted-in legacy lanes.
public sealed class CooperativeSearchEngine
{
    private static readonly int HardwareLimit = Math.Clamp(Environment.ProcessorCount, 1, 32);
    public static int PreferredWorkers { get; set; }
    public static int WorkerLimit => ResolveWorkers(PreferredWorkers);
    internal static int ResolveWorkers(int workers)
    {
        if (workers <= 0) workers = PreferredWorkers;
        if (workers <= 0) workers = Environment.ProcessorCount * 4 / 5;
        return Math.Clamp(workers, 1, HardwareLimit);
    }
    private static int _active,_peak;
    public static int ActiveWorkers=>Volatile.Read(ref _active);
    public static int PeakWorkers=>Volatile.Read(ref _peak);
    private static readonly SemaphoreSlim Workers=new SemaphoreSlim(HardwareLimit,HardwareLimit);
    private HybridAStarSearch[] _engines = Array.Empty<HybridAStarSearch>();
    private SearchOutcome?[] _latest = Array.Empty<SearchOutcome?>();
    private SearchRequest?[] _laneRequests = Array.Empty<SearchRequest?>();
    private SharedParetoPool _pool=new SharedParetoPool();
    private double _lastPrice=double.PositiveInfinity;
    private int _flatSlices;
    private ReachabilitySearch.Frontier[] _geometry = Array.Empty<ReachabilitySearch.Frontier>();
    private SearchOptions? _lastOptions;
    private SearchRequest? _request;private OneStepCapture? _capture;
    private IReadOnlyList<SearchCandidate> _currentHits = Array.Empty<SearchCandidate>();
    public string? RetainedRevision=>_request?.Revision;
    public SharedParetoPool Pareto=>_pool;
    internal const int MaxCorridorShare=54;
    internal static int CorridorShare(int flatSlices) => flatSlices<2 ? 0 : flatSlices<6 ? 18 : flatSlices<12 ? 36 : MaxCorridorShare;
    internal Action<SearchRequest, SearchCandidate>? FirstSolution { get; set; }
    internal bool UseRouteLibrary { get; set; }
    internal bool UseTravel { get; set; }
    internal bool RefineStrong { get; set; }
    public SearchOutcome Search(SearchRequest request,SearchOptions? options=null,CancellationToken cancellation=default,
        SearchRevision? revision=null,long expectedRevision=0)
    {
        _request = CustomerBonuses.Apply(request); _capture = null;
        _currentHits = Array.Empty<SearchCandidate>(); _pool = new SharedParetoPool();
        _lastPrice=double.PositiveInfinity;
        _flatSlices=0;
        options = (options ?? new SearchOptions()).ForSkirts(request);
        _lastOptions = options;
        var kinds = request.Snapshot.Inventory.Count(i => i.IsIngredient && i.Count > 0);
        var cpu = options.EnableHybridAStar ? Math.Max(1, options.Workers / 2) : options.Workers;
        // With a tiny inventory give each opening several different heuristics.
        // Keep the original one-group-per-opening partition for small proof cases.
        var partitions = kinds >= 3 && options.MaxIngredients > 2 ? Math.Min(cpu, kinds * 5) : kinds;
        // A single long contour with rotation salts can have more useful
        // headings than an entire ordinary backpack. Partition the steering
        // policies, even if there is only one possible first ingredient.
        var limitedSteering = kinds is 1 or 2 && request.AllowRotationSalts && request.Compound==null &&
            !new OrderConstraints(request.Snapshot.Order,request.RespectOrder).ForbidsSalts &&
            request.Snapshot.Inventory.Any(i=>i.Count>0 &&
                (i.Id==request.World.Salts.SunId || i.Id==request.World.Salts.MoonId));
        if (limitedSteering && options.BudgetSeconds>=1 &&
            request.Target.Position.DistanceTo(request.World.BasePosition)>=9)
            partitions=Math.Max(partitions,6);
        var groups = options.EnableReachability && request.PendingSegments.Count == 0
            ? Math.Max(1, Math.Min(Math.Min(cpu, partitions), options.MemoryMiB / 8)) : 0;
        var inputs = new ReachabilitySearch.Inputs { Pool = _pool, UseTravel = UseTravel, LimitedSteering = limitedSteering };
        _geometry = Enumerable.Range(0, groups).Select(i => new ReachabilitySearch.Frontier(inputs, i, groups)).ToArray();
        var extra = Math.Min(Math.Max(0, options.Workers - 4), Math.Min(kinds * 3, options.MemoryMiB / 24));
        _engines = options.EnableHybridAStar
            ? Enumerable.Range(0, 4 + extra).Select(_ => new HybridAStarSearch()).ToArray()
            : Array.Empty<HybridAStarSearch>();
        _latest = new SearchOutcome?[_engines.Length];
        _laneRequests = new SearchRequest?[_engines.Length];
        return Run(options,false,cancellation,revision,expectedRevision);
    }
    public SearchOutcome Continue(SearchOptions? options=null,CancellationToken cancellation=default,
        SearchRevision? revision=null,long expectedRevision=0)
    {
        if (_request == null || _lastOptions == null) throw new InvalidOperationException("No retained cooperative search.");
        var prior = _lastOptions;
        options = (options ?? prior).ForSkirts(_request);
        // A frontier is only meaningful for the same algorithm and opening partition.
        if (prior.EnableHybridAStar != options.EnableHybridAStar || prior.EnableReachability != options.EnableReachability ||
            prior.Workers != options.Workers || prior.MemoryMiB != options.MemoryMiB ||
            prior.IngredientFamily != options.IngredientFamily || prior.GoldLimit != options.GoldLimit ||
            prior.MaxIngredients > options.MaxIngredients)
            return Search(_request, options, cancellation, revision, expectedRevision);
        _lastOptions = options;
        return Run(options, true, cancellation, revision, expectedRevision);
    }
    private SearchOutcome Run(SearchOptions options,bool continuing,CancellationToken cancellation,SearchRevision? revision,long expected)
    {
        var request=_request!;
        var clock=Stopwatch.StartNew();
        cancellation.ThrowIfCancellationRequested();
        revision?.Check(expected, cancellation);
        var constraints = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        var goal = TargetTierPolicy.GoalTier(constraints.RequiredTier, request.MaxTargetTier);
        var diagnostics = new SearchDiagnostics { WorkerBudget = options.Workers };
        if (request.SkirtViolation is { } conflict)
            return new SearchOutcome(SolverStatus.KnownImpossible, conflict, Array.Empty<SearchCandidate>(), 0, 0,
                clock.Elapsed.TotalSeconds, diagnostics);
        if (!options.EnableHybridAStar && ReachabilitySearch.Unavailable(request, constraints, goal) is { } reason)
            return new SearchOutcome(SolverStatus.Unsupported, reason, Array.Empty<SearchCandidate>(), 0, 0,
                clock.Elapsed.TotalSeconds, diagnostics);
        if (!options.EnableHybridAStar && goal==3 && ReachabilitySearch.LockedAngle(request,constraints) is { } locked)
            return new SearchOutcome(SolverStatus.KnownImpossible,locked,Array.Empty<SearchCandidate>(),0,0,
                clock.Elapsed.TotalSeconds,diagnostics);
        var minimum=request.SkirtFloor(goal);
        if (minimum.Pieces>request.RemainingSkirts)
            return new SearchOutcome(SolverStatus.KnownImpossible,$"即使忽略危险区域，到达目标也至少需要 {minimum.Pieces} 份幻影裙。",
                Array.Empty<SearchCandidate>(),0,0,clock.Elapsed.TotalSeconds,diagnostics);
        // Leave the search frontiers untouched. A native rejection or an
        // explicit continuation can still start a full, unrestricted search.
        SearchCandidate? bufferedSkirt=null;
        if (UseRouteLibrary && !continuing && goal == 3 && request.MaxTargetTier == 3 &&
            request.Compound == null && options.EnableReachability && options.IngredientFamily == null &&
            SearchRequest.IsFreshPot(request) && ReachabilitySearch.Unavailable(request, constraints, goal) == null &&
            SolverRoutes.Strong(request, constraints, options, diagnostics, cancellation,
                () => { cancellation.ThrowIfCancellationRequested(); revision?.Check(expected, cancellation); },
                () => clock.Elapsed.TotalSeconds >= options.BudgetSeconds - .01,
                first => bufferedSkirt=first) is { } ready)
        {
            diagnostics.FirstCandidateSeconds = diagnostics.FirstGoalSeconds = clock.Elapsed.TotalSeconds;
            bool padded=SkirtClearance.Prefer(request,bufferedSkirt,ready);
            var display=request.ForDisplay(padded ? bufferedSkirt! : ready);
            FirstSolution?.Invoke(request, display);
            if (request.ExactSkirts>0 ? ready.Plan.SaltGrains==minimum.Grains : !RefineStrong)
                return new SearchOutcome(SolverStatus.Tier3PlanReady, "自算路线库 · " + PlanSummary.Describe(display.Plan),
                    padded ? new[] { display,request.ForDisplay(ready) } : new[] { display },
                    0, 0, clock.Elapsed.TotalSeconds, diagnostics);
            _pool.Publish(request, ready);
        }
        var reported = diagnostics.LibraryAccepted;
        _pool.OnPublish = candidate =>
        {
            if (candidate.Plan.PredictedTier != goal || Interlocked.Exchange(ref reported, 1) != 0) return;
            var seconds = clock.Elapsed.TotalSeconds;
            diagnostics.FirstCandidateSeconds = diagnostics.FirstGoalSeconds = seconds;
            if (FirstSolution == null) return;
            var rebound = Rebind(candidate, request);
            FirstSolution(request, request.ForDisplay(candidate.Plan.GrindCertificate == null ? GrindRobustness.Exact(rebound, request) : rebound));
        };
        var haveGoal = continuing && !double.IsPositiveInfinity(_pool.GoalGold(goal, options.MaxIngredients));
        if (!haveGoal && continuing && !options.EnableHybridAStar && goal==3 &&
            options.Checkpoint && options.BudgetSeconds>=1 && request.Compound==null)
        {
            foreach (var lane in _geometry)
                if (lane.Work is { } work && work.ChangeApproach(lane.Index,lane.Count))
                {
                    // Stagger the first retry by worker group. This covers
                    // different terrain and price policies in the same slice.
                    // Odd lanes are the scouts. Some workers run only the
                    // layered opening pass and never own a wave.
                    int slot=(lane.Index/2+1)%4;
                    int attempt=work.Exploration>0 ? work.Exploration+1 : 1+3*slot;
                    lane.Work=new ReachabilitySearch.Wave { Exploration=attempt,
                        Variant=attempt%3==1 ? 0 : attempt };
                    diagnostics.DiversifiedLanes++;
                }
        }
        if (haveGoal && !options.EnableHybridAStar && goal==3 && options.BudgetSeconds>=1)
        {
            var gold=_pool.GoalGold(goal,options.MaxIngredients);
            int pieces=0;
            while (pieces<SharedParetoPool.MaxCount && _pool.At(pieces)?.Plan.PredictedTier!=goal) pieces++;
            foreach (var lane in _geometry)
                if (lane.Work is { } work && work.Stale(lane.Index,lane.Count,gold,pieces))
                {
                    lane.Work=work.Restart();
                    diagnostics.DiversifiedLanes++;
                }
        }
        // A probe or refiner may have run out of time before opening a
        // wave. Continue from the same query's geometry in that case.
        var groups = haveGoal && !_geometry.Any(g => g.Work != null ||
            continuing && !options.EnableHybridAStar && goal==3 && g.Shared.Materials!=null)
            ? 0 : _geometry.Length;
        var geometricStats = Enumerable.Range(0, groups).Select(_ => new SearchDiagnostics()).ToArray();
        var hits = new SearchCandidate?[groups];
        var deadline = options.BudgetSeconds - Math.Min(.16, options.BudgetSeconds * .055);
        var polishDeadline = options.BudgetSeconds - Math.Min(.06, options.BudgetSeconds * .025);
        // With one worker reserve a slice for the explicitly requested second algorithm.
        var geometryDeadline = options.EnableHybridAStar && options.Workers == 1
            ? (clock.Elapsed.TotalSeconds + deadline) * .5 : deadline;
        var stopTicks = geometryDeadline * Stopwatch.Frequency;
        bool distant = groups >= 4 && request.Target.Position.DistanceTo(request.World.BasePosition) >= 28;
        // Give the original queues their normal time again on a price drop.
        var price=_pool.GoalGold(goal,options.MaxIngredients);
        _flatSlices=!haveGoal || price<_lastPrice-.00001 ? 0 : _flatSlices+1;
        _lastPrice=price;
        int share=distant && haveGoal && goal==3 && request.Compound==null &&
            !options.EnableHybridAStar && options.BudgetSeconds>=1 && options.MemoryMiB>=512 &&
            request.Optimization==OptimizationMode.CostFirst && !constraints.PrefersCount &&
            request.AllowVortex && ReachabilitySearch.SupportsCorridors(request.World)
            ? CorridorShare(_flatSlices) : 0;
        for(int i=0;i<groups;i++)
            _geometry[i].BridgeShare=share>0 && (i+_flatSlices/3)%3==0 ? share : 0;
        void ProbeGeometry(int group)
        {
            // A terminal draw uses no more ingredients, even with a one-item cap.
            bool canRefine = !options.EnableHybridAStar && goal==3 &&
                options.BudgetSeconds>=1 && request.Compound==null;
            bool finishTurns = canRefine && group==0 && request.AllowVortex && request.World.Map.Vortexes.Count>0 &&
                request.AllowRotationSalts && !constraints.ForbidsSalts;
            if (haveGoal && (_geometry[group].Work==null || _geometry[group].Work is {Started:true,Open.Count:0,Proposals.Count:0}))
            {
                // An idle worker may rebuild a suffix, but never discard an
                // active queue or copy an incumbent from another request.
                if (options.EnableHybridAStar || goal!=3 || (options.MaxIngredients<3 && !finishTurns && request.ExactSkirts==0)) return;
                _geometry[group].Spare=true;
            }
            var start = clock.Elapsed.TotalSeconds;
            bool optimize = canRefine && options.MaxIngredients>2;
            bool skirtFit=request.ExactSkirts>0 && goal==3 && request.Compound==null && (group==0 || group==2);
            bool refining = false;
            // Don't make all the refiners wait for the same incumbent. On
            // long routes start some from earlier, different approaches.
            // A smaller inventory without salt leaves fewer useful turns.
            int stride = request.AllowRotationSalts && !constraints.ForbidsSalts ? 6 : 3;
            // Keep exploration and local improvement running concurrently.
            // Give a wave that cut the best verified price most of its next
            // few slices. Its credit decays even if another worker improves.
            var productive=_geometry[group].Work is { Scout:true, ProductiveSlices:>0 };
            if (productive) _geometry[group].BridgeShare=0;
            // Keep some unmodified broad lanes. The others explicitly time-box
            // rebuilding before they start fine adjustments to the same route.
            bool structural = distant && optimize && haveGoal && request.Optimization==OptimizationMode.CostFirst &&
                !constraints.PrefersCount && options.MemoryMiB>=256 && (_geometry[group].Round + group)%4!=0;
            var allocation=new StructureBudget(_flatSlices,productive);
            var refitTicks = stopTicks * (productive ? .96 : distant && group % stride == 2 ? .60 : .81);
            if (_geometry[group].BridgeShare>0) refitTicks=Math.Min(refitTicks,stopTicks*(.8-.01*share));
            if (structural) refitTicks=stopTicks*allocation.Explore;
            if (skirtFit) refitTicks=stopTicks*.76;
            bool ProbeExpired()
            {
                cancellation.ThrowIfCancellationRequested();
                revision?.Check(expected, cancellation);
                if (request.ExactSkirts>0 && _pool.At(request.RemainingSkirts)?.Plan is {} best &&
                    best.PredictedTier==goal && best.SaltGrains==minimum.Grains) return true;
                var ticks = clock.ElapsedTicks;
                return ticks >= stopTicks ||
                    (ticks >= refitTicks && (optimize || finishTurns || skirtFit) && !refining && (haveGoal || Volatile.Read(ref reported) != 0));
            }
            var stats = geometricStats[group];
            if (request.ExactSkirts>0 && request.Compound==null && goal==3)
            {
                double end=clock.ElapsedTicks+stopTicks*(groups>1 ? .48 : .37);
                if (group==(groups>1 ? 1 : 0))
                {
                    double fitEnd=clock.ElapsedTicks+stopTicks*(groups>1 ? .095 : .045);
                    ReachabilitySearch.ProbeSkirtBudget(request,options,stats,constraints,
                        ()=>ProbeExpired() || clock.ElapsedTicks>=fitEnd,cancellation,_geometry[group]);
                }
                ReachabilitySearch.ProbeSkirts(request,options,stats,constraints,
                    ()=>ProbeExpired() || clock.ElapsedTicks>=end,cancellation,_geometry[group],UseRouteLibrary);
            }
            var hit = ReachabilitySearch.Find(request, options, stats, goal, constraints, ProbeExpired, cancellation, _geometry[group]);
            if (hit != null && _pool.Publish(request, hit)) hits[group] = hit;
            stats.ExploreSeconds = clock.Elapsed.TotalSeconds - start;
            refining = true;
            if (skirtFit && !ProbeExpired())
                ReachabilitySearch.PolishSkirts(request,options,stats,constraints,ProbeExpired,cancellation,_geometry[group]);
            if ((optimize || finishTurns) && (haveGoal || Volatile.Read(ref reported) != 0) && !ProbeExpired())
            {
                bool RebuildExpired() => ProbeExpired() || clock.ElapsedTicks >= stopTicks * allocation.Rebuild;
                bool PolishExpired() => ProbeExpired() || clock.ElapsedTicks >= stopTicks * allocation.Polish;
                var before = clock.Elapsed.TotalSeconds;
                if (finishTurns)
                    ReachabilitySearch.RefineReturns(request,options,stats,constraints,ProbeExpired,cancellation,_geometry[group]);
                if (optimize)
                    ReachabilitySearch.RefitPool(request,options,stats,constraints,
                        structural ? RebuildExpired : ProbeExpired,cancellation,_geometry[group],structural);
                if (structural)
                {
                    stats.RebuildSeconds = clock.Elapsed.TotalSeconds - before;
                    before = clock.Elapsed.TotalSeconds;
                    ReachabilitySearch.PolishPool(request,options,stats,constraints,PolishExpired,cancellation,_geometry[group]);
                }
                stats.PolishSeconds = clock.Elapsed.TotalSeconds - before;
                // If local improvement saturates early, give remaining time
                // back to the interrupted geometric frontier on this worker.
                if (!ProbeExpired() && _geometry[group].Work?.Open.Count > 0)
                {
                    var resumed=clock.Elapsed.TotalSeconds;
                    ReachabilitySearch.Find(request,options,stats,goal,constraints,ProbeExpired,cancellation,_geometry[group]);
                    stats.ExploreSeconds+=clock.Elapsed.TotalSeconds-resumed;
                }
            }
            stats.GeometryMilliseconds = (clock.Elapsed.TotalSeconds - start) * 1000;
        }
        if (options.EnableHybridAStar && clock.Elapsed.TotalSeconds < options.BudgetSeconds)
            _capture ??= options.Capture ?? new OneStepCapture(request);
        var lanes = _engines.Length;
        diagnostics.GeometryLanes = groups;
        diagnostics.HybridLanes = lanes;
        diagnostics.SearchLanes = lanes + groups;
        var activeHere = 0; var peakHere = 0;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.Workers, CancellationToken = cancellation };
        try
        {
            Parallel.For(0, lanes + groups, parallel, job =>
            {
                Workers.Wait(cancellation);var active=Interlocked.Increment(ref _active);
                int peak;while(active>(peak=Volatile.Read(ref _peak))&&Interlocked.CompareExchange(ref _peak,active,peak)!=peak){}
                var busy = Interlocked.Increment(ref activeHere);
                while(busy>(peak=Volatile.Read(ref peakHere))&&Interlocked.CompareExchange(ref peakHere,busy,peak)!=peak){}
                try
                {
                    if (job < groups) { ProbeGeometry(job); return; }
                    var lane = job - groups;
                    var seconds=deadline-clock.Elapsed.TotalSeconds;
                    if(seconds<=0)return;
                    var kind=lane switch
                    {
                        0=>SearchLane.Economy, 1=>request.AllowVortex ? SearchLane.Vortex : SearchLane.Clearance,
                        2=>SearchLane.Rotation, 3=>SearchLane.SingleKind, _=>SearchLane.Economy
                    };
                    var r=_laneRequests[lane]??=CloneRequest(request,lane);
                    var cap=lane==1&&request.AllowVortex?Math.Min(4,options.MaxIngredients):options.MaxIngredients;
                    // Reserve half for the four broad lanes. Never multiply the
                    // configured frontier limit by the number of workers.
                    var divisor = lanes == 4 ? 4 : lane < 4 ? 8 : 2 * (lanes - 4);
                    var laneOptions=new SearchOptions(seconds,options.BeamWidth,cap,lane!=0 && lane<4,kind,_pool,_capture, options.Guidance, options.IngredientFamily, options.GoldLimit,
                        Math.Max(1, options.MemoryMiB / (groups > 0 ? 2 : 1) / divisor), options.Checkpoint, enableHybridAStar: true);
                    if (lane >= 4) { laneOptions.OpeningIndex = lane - 4; laneOptions.OpeningGroups = lanes - 4; }
                    _latest[lane]=continuing&&_engines[lane].RetainedRevision==r.Revision?
                        _engines[lane].Continue(laneOptions,cancellation,revision,expected):
                        _engines[lane].Search(r,laneOptions,cancellation,revision,expected);
                }
                finally{Interlocked.Decrement(ref activeHere);Interlocked.Decrement(ref _active);Workers.Release();}
            });
        }
        catch(AggregateException ex)
        {var cancelled=true;foreach(var e in ex.Flatten().InnerExceptions)cancelled &= e is OperationCanceledException;if(cancelled)throw new OperationCanceledException(cancellation);throw;}
        diagnostics.PeakWorkers = peakHere;
        diagnostics.DeferredEdges = _geometry.Sum(g => g.Work?.Open.Count ?? 0);
        cancellation.ThrowIfCancellationRequested();
        revision?.Check(expected, cancellation);
        foreach (var stats in geometricStats)
        {
            diagnostics.AccumulateGeometry(stats);
            diagnostics.ExploreSeconds += stats.ExploreSeconds;
            diagnostics.RebuildSeconds += stats.RebuildSeconds;
            diagnostics.PolishSeconds += stats.PolishSeconds;
            diagnostics.GeometryMilliseconds = Math.Max(diagnostics.GeometryMilliseconds, stats.GeometryMilliseconds);
            diagnostics.FrontierBytes += stats.FrontierBytes;
            diagnostics.CheckpointStates += stats.CheckpointStates;
        }
        if (hits.Any(c => c != null)) _currentHits = _currentHits.Concat(hits.OfType<SearchCandidate>()).ToArray();
        var candidates=new List<SearchCandidate>(_currentHits.Count+SharedParetoPool.MaxCount);
        foreach (var candidate in _currentHits)
        {
            var rebound=Rebind(candidate,request);
            candidates.Add(rebound.Plan.GrindCertificate==null ? GrindRobustness.Exact(rebound,request) : rebound);
        }
        long expanded=diagnostics.GeometryPrefixes;var depth=diagnostics.GeometryDepth;
        for(var i=0;i<lanes;i++)
        {
            var result=_latest[i];if(result==null)continue;expanded+=result.Expanded;depth=Math.Max(depth,result.Depth);
            foreach(var c in result.Candidates)candidates.Add(Rebind(c,request));
            var d=result.Diagnostics;if(d==null)continue;
            diagnostics.FrontierBytes += d.FrontierBytes;
            diagnostics.MemoryLimited |= d.MemoryLimited;
            diagnostics.CheckpointStates += d.CheckpointStates;
            diagnostics.ExpandedNodes+=d.ExpandedNodes;diagnostics.GeneratedNodes+=d.GeneratedNodes;
            diagnostics.DeduplicatedNodes+=d.DeduplicatedNodes;diagnostics.ResumedSlices=Math.Max(diagnostics.ResumedSlices,d.ResumedSlices);
            diagnostics.PotentialMilliseconds=Math.Max(diagnostics.PotentialMilliseconds,d.PotentialMilliseconds);
            diagnostics.PotentialCells=Math.Max(diagnostics.PotentialCells,d.PotentialCells);diagnostics.PotentialSeeds=Math.Max(diagnostics.PotentialSeeds,d.PotentialSeeds);
            diagnostics.PotentialComplete|=d.PotentialComplete;diagnostics.PotentialCacheHit|=d.PotentialCacheHit;
            diagnostics.OpenHighWater = Math.Max(diagnostics.OpenHighWater, d.OpenHighWater);
            diagnostics.WeightChanges += d.WeightChanges;
            diagnostics.VortexPathQueries += d.VortexPathQueries;
            diagnostics.VortexSimulations += d.VortexSimulations;
            diagnostics.VortexPruned += d.VortexPruned;
            diagnostics.VortexCacheHits += d.VortexCacheHits;
            diagnostics.VortexTransitions += d.VortexTransitions;
            diagnostics.PolishRuns += d.PolishRuns;
            diagnostics.Templates = Math.Max(diagnostics.Templates, d.Templates);
            diagnostics.FirstGoalSeconds ??= d.FirstGoalSeconds;
            diagnostics.FirstCandidateSeconds=Min(diagnostics.FirstCandidateSeconds,d.FirstCandidateSeconds);
        }
        for(var k=0;k<=SharedParetoPool.MaxCount;k++){var c=_pool.At(k);if(c!=null&&!_currentHits.Contains(c))candidates.Add(GrindRobustness.Exact(Rebind(c,request),request));}
        candidates.Sort(CandidateVerification.Compare);
        if(request.ExactSkirts == 0 && candidates.Count>0&&clock.Elapsed.TotalSeconds<polishDeadline)
        {
            var polished=PlanShrinkPass.Optimize(request,candidates[0],()=>clock.Elapsed.TotalSeconds>=polishDeadline);
            if (polished != null && CandidateVerification.Compare(polished,candidates[0])<0 &&
                ReachabilitySearch.ToleratesDrift(request, polished.Plan, () => clock.Elapsed.TotalSeconds >= polishDeadline))
            { candidates.Add(polished); candidates.Sort(CandidateVerification.Compare); }
        }
        candidates.RemoveAll(c => !constraints.Accepts(request, c.Plan.Steps, c.Plan.PredictedTier));
        if(candidates.Count>0 && SkirtClearance.Prefer(request,bufferedSkirt,candidates[0]))
        {
            candidates.Remove(bufferedSkirt!);
            candidates.Insert(0,bufferedSkirt!);
        }
        var success=candidates.Count>0&&candidates[0].Plan.MeetsOrder&&candidates[0].Plan.PredictedTier==goal;
        var status=success?(goal==3?SolverStatus.Tier3PlanReady:SolverStatus.OrderPlanReady):
            candidates.Count>0?SolverStatus.BudgetExhaustedFallback:SolverStatus.BudgetExhausted;
        var detail=candidates.Count>0?PlanSummary.Describe(candidates[0].Plan):"本轮预算内尚未找到可执行方案，不能据此判定库存无解。";
        if(_latest.Length > 0 && _latest[0]!=null)
        {
            if(candidates.Count==0)
            {
                var same=true;foreach(var lane in _latest)if(lane==null||lane.Status!=_latest[0]!.Status)same=false;
                if(same)status=_latest[0]!.Status;
                if (!request.AllowVortex || same && status != SolverStatus.BudgetExhausted)
                    detail += " " + _latest[0]!.Detail;
            }
        }
        return new SearchOutcome(status,detail,request.ForDisplay(candidates),expanded,depth,clock.Elapsed.TotalSeconds,diagnostics);
    }
    private static double? Min(double? a,double? b)=>!a.HasValue?b:!b.HasValue?a:Math.Min(a.Value,b.Value);
    private static SearchRequest CloneRequest(SearchRequest r,int lane)=>new SearchRequest(r.World,r.PricingSnapshot,r.Target,r.ContactRadius,r.RemainingPath,
        r.RotatePathOnPour,r.RespectOrder,r.Revision+"/lane"+lane,r.AllowRotationSalts,lane==0?false:r.AllowVortex,
        r.PendingSegments,
        lane == 0 ? OptimizationMode.CostFirst :
            lane == 1 && !r.AllowVortex || lane == 3 && new OrderConstraints(r.Snapshot.Order,r.RespectOrder).MaxIngredientTypes != 1
                ? OptimizationMode.CountFirst : r.Optimization,
        r.SelectedBonuses,r.MaxTargetTier,safeOnly:r.SafeOnly, rainbowCap: r.RainbowCap, exactSkirts: r.ExactSkirts);
    private static SearchCandidate Rebind(SearchCandidate candidate,SearchRequest r)
    {
        var p=candidate.Plan;var mode=new OrderConstraints(r.Snapshot.Order,r.RespectOrder).PrefersCount?OptimizationMode.CountFirst:r.Optimization;
        var plan=new RecipePlan(r.Snapshot.Sequence,r.Target.Id,p.Steps,p.Consumption,p.PredictedTier,p.MinimumHealth,p.MeetsOrder,p.SaltGrains,p.UsesVortex,
            p.GoalTier,p.MandatoryTier,p.GrindCertificate,p.MaterialCost,mode);
        return new SearchCandidate(plan,candidate.Position,candidate.Angle,candidate.Power);
    }
}
