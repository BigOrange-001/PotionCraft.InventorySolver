using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PotionCraftInventorySolver.Core.Planning;

// One owner, four independent retained contexts, one bounded global worker budget.
public sealed class CooperativeSearchEngine
{
    public static int WorkerLimit{get;}=Math.Clamp(Environment.ProcessorCount/2,2,4);
    private static int _active,_peak;
    public static int ActiveWorkers=>Volatile.Read(ref _active);
    public static int PeakWorkers=>Volatile.Read(ref _peak);
    private static readonly SemaphoreSlim Workers=new SemaphoreSlim(WorkerLimit,WorkerLimit);
    private readonly HybridAStarSearch[] _engines={new(),new(),new(),new()};
    private readonly SearchOutcome?[] _latest=new SearchOutcome?[4];
    private readonly SearchRequest?[] _laneRequests=new SearchRequest?[4];
    private SharedParetoPool _pool=new SharedParetoPool();
    private SearchRequest? _request;private OneStepCapture? _capture;
    private readonly RecipeRouteLibrary? _routes;
    private IReadOnlyList<SearchCandidate> _routeCandidates = Array.Empty<SearchCandidate>();
    public CooperativeSearchEngine(RecipeRouteLibrary? routes = null) { _routes = routes; }
    public string? RetainedRevision=>_request?.Revision;
    public SharedParetoPool Pareto=>_pool;
    public SearchOutcome Search(SearchRequest request,SearchOptions? options=null,CancellationToken cancellation=default,
        SearchRevision? revision=null,long expectedRevision=0)
    {_request=CustomerBonuses.Apply(request);_capture=null;_routeCandidates=Array.Empty<SearchCandidate>();_pool=new SharedParetoPool();for(var i=0;i<4;i++){_engines[i]=new HybridAStarSearch();_latest[i]=null;_laneRequests[i]=null;}return Run(options??new SearchOptions(),false,cancellation,revision,expectedRevision);}
    public SearchOutcome Continue(SearchOptions? options=null,CancellationToken cancellation=default,
        SearchRevision? revision=null,long expectedRevision=0)
    {if(_request==null)throw new InvalidOperationException("No retained cooperative search.");return Run(options??new SearchOptions(),true,cancellation,revision,expectedRevision);}
    private SearchOutcome Run(SearchOptions options,bool continuing,CancellationToken cancellation,SearchRevision? revision,long expected)
    {
        var request=_request!;
        var clock=Stopwatch.StartNew();
        cancellation.ThrowIfCancellationRequested();
        revision?.Check(expected, cancellation);
        var constraints = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        var goal = TargetTierPolicy.GoalTier(constraints.RequiredTier, request.MaxTargetTier);
        if (!continuing && _routes != null && options.BudgetSeconds > 0)
        {
            var lookupBudget = Math.Min(.4, options.BudgetSeconds * .25);
            _routeCandidates = _routes.Find(request, options.MaxIngredients,
                () => clock.Elapsed.TotalSeconds >= lookupBudget, cancellation)
                .Where(c => (c.Plan.MaterialCost?.Added ?? double.PositiveInfinity) <= options.GoldLimit).ToArray();
        }
        // Keep the verified lookup results even if every probe runs out of time.
        // A shifted starting state needs the general engine, as does Continue.
        var improve = !continuing && goal == 3 && RecipeRouteLibrary.IsFreshPot(request) &&
            _routeCandidates.Any(c => c.Plan.MeetsOrder && c.Plan.PredictedTier == goal);
        var stopAt = Math.Min(options.BudgetSeconds, clock.Elapsed.TotalSeconds + 1.25);
        bool Expired()
        {
            cancellation.ThrowIfCancellationRequested();
            revision?.Check(expected, cancellation);
            return clock.Elapsed.TotalSeconds >= stopAt;
        }
        if (improve)
        {
            foreach (var route in _routeCandidates.OrderBy(c => c.Plan.MaterialCost?.Added))
            {
                if (Expired()) break;
                if (route.Plan.PredictedTier == goal) _pool.Publish(request, route);
            }
        }
        else if (clock.Elapsed.TotalSeconds < options.BudgetSeconds) _capture ??= options.Capture ?? new OneStepCapture(request);
        var probes = new int[4];
        var tasks=new Task[4];
        for(var i=0;i<4;i++)
        {
            var lane=i;
            tasks[i]=Task.Run(()=>
            {
                Workers.Wait(cancellation);var active=Interlocked.Increment(ref _active);
                int peak;while(active>(peak=Volatile.Read(ref _peak))&&Interlocked.CompareExchange(ref _peak,active,peak)!=peak){}
                try
                {
                    if (improve)
                    {
                        if (Expired()) return;
                        var optimizer = new InverseRouteSearch(request, options, _pool, Expired);
                        optimizer.Run(lane, _routeCandidates);
                        probes[lane] = optimizer.Probes;
                        return;
                    }
                    var seconds=options.BudgetSeconds-clock.Elapsed.TotalSeconds-Math.Min(.06,options.BudgetSeconds*.05);
                    if(seconds<=0)return;
                    var kind=lane switch
                    {
                        0=>SearchLane.Economy, 1=>request.AllowVortex ? SearchLane.Vortex : SearchLane.Clearance,
                        2=>SearchLane.Rotation, _=>SearchLane.SingleKind
                    };
                    var r=_laneRequests[lane]??=CloneRequest(request,lane);
                    var cap=lane==1&&request.AllowVortex?Math.Min(4,options.MaxIngredients):options.MaxIngredients;
                    var laneOptions=new SearchOptions(seconds,options.BeamWidth,cap,lane!=0,kind,_pool,_capture, options.Guidance, options.IngredientFamily, options.GoldLimit,
                        Math.Max(1, options.MemoryMiB / 4), options.Checkpoint);
                    _latest[lane]=continuing&&_engines[lane].RetainedRevision==r.Revision?
                        _engines[lane].Continue(laneOptions,cancellation,revision,expected):
                        _engines[lane].Search(r,laneOptions,cancellation,revision,expected);
                }
                finally{Interlocked.Decrement(ref _active);Workers.Release();}
            },cancellation);
        }
        try{Task.WaitAll(tasks);}catch(AggregateException ex)
        {var cancelled=true;foreach(var e in ex.Flatten().InnerExceptions)cancelled &= e is OperationCanceledException;if(cancelled)throw new OperationCanceledException(cancellation);throw;}
        cancellation.ThrowIfCancellationRequested();
        revision?.Check(expected, cancellation);
        var candidates=new List<SearchCandidate>(_routeCandidates);var diagnostics=new SearchDiagnostics();long expanded=0;var depth=0;
        diagnostics.ImprovementProbes = probes.Sum();
        for(var i=0;i<4;i++)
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
            diagnostics.FirstGoalSeconds=Min(diagnostics.FirstGoalSeconds,d.FirstGoalSeconds);
            diagnostics.FirstCandidateSeconds=Min(diagnostics.FirstCandidateSeconds,d.FirstCandidateSeconds);
        }
        for(var k=0;k<=15;k++){var c=_pool.At(k);if(c!=null&&!_routeCandidates.Contains(c))candidates.Add(GrindRobustness.Exact(Rebind(c,request),request));}
        candidates.Sort(CandidateVerification.Compare);
        if(!improve&&candidates.Count>0&&clock.Elapsed.TotalSeconds<options.BudgetSeconds)
        {
            var polished=PlanShrinkPass.Optimize(request,candidates[0],()=>clock.Elapsed.TotalSeconds>=options.BudgetSeconds);
            if(polished!=null){candidates.Add(polished);candidates.Sort(CandidateVerification.Compare);}
        }
        candidates.RemoveAll(c => !constraints.Accepts(request, c.Plan.Steps, c.Plan.PredictedTier));
        var success=candidates.Count>0&&candidates[0].Plan.MeetsOrder&&candidates[0].Plan.PredictedTier==goal;
        var status=success?(goal==3?SolverStatus.Tier3PlanReady:SolverStatus.OrderPlanReady):
            candidates.Count>0?SolverStatus.BudgetExhaustedFallback:SolverStatus.BudgetExhausted;
        var detail=candidates.Count>0?PlanSummary.Describe(candidates[0].Plan):"四泳道本轮预算内尚未找到可执行方案；不能据此判定库存无解。";
        if(_latest[0]!=null)
        {
            detail+=" "+_latest[0]!.Detail;
            if(candidates.Count==0)
            {
                var same=true;foreach(var lane in _latest)if(lane==null||lane.Status!=_latest[0]!.Status)same=false;
                if(same)status=_latest[0]!.Status;
            }
        }
        return new SearchOutcome(status,detail,candidates,expanded,depth,clock.Elapsed.TotalSeconds,diagnostics);
    }
    private static double? Min(double? a,double? b)=>!a.HasValue?b:!b.HasValue?a:Math.Min(a.Value,b.Value);
    private static SearchRequest CloneRequest(SearchRequest r,int lane)=>new SearchRequest(r.World,r.Snapshot,r.Target,r.ContactRadius,r.RemainingPath,
        r.RotatePathOnPour,r.RespectOrder,r.Revision+"/lane"+lane,r.AllowRotationSalts,lane==0?false:r.AllowVortex,
        r.PendingSegments,
        lane == 0 ? OptimizationMode.CostFirst :
            lane == 1 && !r.AllowVortex || lane == 3 && new OrderConstraints(r.Snapshot.Order,r.RespectOrder).MaxIngredientTypes != 1
                ? OptimizationMode.CountFirst : r.Optimization,
        r.SelectedBonuses,r.MaxTargetTier);
    private static SearchCandidate Rebind(SearchCandidate candidate,SearchRequest r)
    {
        var p=candidate.Plan;var mode=new OrderConstraints(r.Snapshot.Order,r.RespectOrder).PrefersCount?OptimizationMode.CountFirst:r.Optimization;
        var plan=new RecipePlan(r.Snapshot.Sequence,r.Target.Id,p.Steps,p.Consumption,p.PredictedTier,p.MinimumHealth,p.MeetsOrder,p.SaltGrains,p.UsesVortex,
            p.GoalTier,p.MandatoryTier,p.GrindCertificate,p.MaterialCost,mode);
        return new SearchCandidate(plan,candidate.Position,candidate.Angle,candidate.Power);
    }
}
