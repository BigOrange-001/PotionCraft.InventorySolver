using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 6) throw new ArgumentException("maps base effect tier stock seconds [workers] [mode] [vortex] [memoryMiB]");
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
var request = WorldData.Load(args[0], map, effect, tier, stock, mode, vortex);
ThreadPool.GetMinThreads(out var threads, out var io);
ThreadPool.SetMinThreads(Math.Max(threads, workers), io);
using var process = Process.GetCurrentProcess();
var startCpu = process.TotalProcessorTime;
var engine = new CooperativeSearchEngine(routes: null);
var budget = new SearchBudget((int)seconds,segmented,memory);
var opts = segmented ? budget.Options(0,0) : new SearchOptions(seconds, beamWidth:192, maxIngredients:24, workers:workers,
    memoryMiB:memory, enableReachability:true, enableHybridAStar:false);
var watch = Stopwatch.StartNew();
var result = engine.Search(request, opts);
var slices = new List<object>();
double? firstGoal = null;
double start = 0;
int round = 0;
while (true)
{
    var now = watch.Elapsed.TotalSeconds;
    var d = result.Diagnostics;
    if (d?.FirstGoalSeconds is { } first) firstGoal ??= start + first;
    slices.Add(new { start, now, opts.MaxIngredients, d?.CheckpointStates, d?.GeometryPrefixes, d?.GeometryDepth, d?.RefitTrials, d?.RefitWins, d?.DeferredEdges });
    if (!segmented || !budget.ShouldAdvance(now,result.Status,false,d?.DeferredEdges ?? 0)) break;
    start = now;
    opts = budget.Options(++round,now);
    result = engine.Continue(opts);
}
watch.Stop();
var elapsed = watch.Elapsed.TotalSeconds;
process.Refresh();
var cpu = (process.TotalProcessorTime - startCpu).TotalSeconds;
var peak = process.PeakWorkingSet64;
var stats = result.Diagnostics;
var plans = result.Candidates.Where(c => c.Plan.MeetsOrder && c.Plan.PredictedTier == tier)
    .Select(c => Evaluate(c.Plan)).ToArray();
Console.WriteLine(JsonSerializer.Serialize(new {
    map, effect, tier, stock, mode = mode.ToString(), vortex, seconds, opts.Workers, opts.MemoryMiB,
    process.Id, elapsed, cpu, peak, overrun = elapsed > seconds,
    status = result.Status.ToString(), result.Detail, stats?.GeometryDepth, stats?.GeometryIntersections,
    stats?.GeometryReplays, stats?.GeometryPrefixes, stats?.VortexSimulations, FirstGoalSeconds = firstGoal, segmented, slices,
    stats?.GeometryLanes, stats?.PeakWorkers, stats?.GeometryTimedOut, stats?.MemoryLimited, plans
}));

object Evaluate(RecipePlan plan)
{
    var simulator = new BrewingSimulator(request.World.Map, request.World.Physics, allowVortex:vortex, useAtlas:false);
    var steps = plan.Steps;
    var nominal = RecipeReplay.Run(request, plan, simulator:simulator);
    var active = Enumerable.Range(0,steps.Count).Where(i => steps[i].Action == RecipeAction.Ingredient).ToArray();
    var grinds = steps.Select(s => s.GrindFraction).ToArray();
    var checks = new Dictionary<string, int[]>();
    var errors = new Dictionary<string,int>();
    var minHealth = nominal.MinimumHealth;
    var maxShift = 0f;
    void Check(string name, RecipePlan input, int fps = 0,
        PulseTiming timing = PulseTiming.WithCooling, Func<int,int,float>? jitter = null)
    {
        var replay = RecipeReplay.Run(request, input, grinds, simulator:simulator,
            pulseDelta:jitter ?? (fps == 0 ? null : (_,_) => 1f / fps), pulseTiming:timing, correctFinalPour:false);
        if (!checks.TryGetValue(name, out var totals)) checks.Add(name, totals = new int[2]);
        totals[1]++;
        if (!replay.Success || replay.Tier != tier)
        {
            var key = name + "/" + replay.Failure;
            errors[key] = errors.GetValueOrDefault(key) + 1;
            return;
        }
        totals[0]++;
        minHealth = Math.Min(minHealth, replay.MinimumHealth);
        maxShift = Math.Max(maxShift, replay.Position.DistanceTo(nominal.Position));
    }
    foreach (int i in active)
    {
        var f = steps[i].GrindFraction;
        foreach (float delta in new[] { -.00001f, .00001f })
        {
            grinds[i] = Math.Clamp(f + delta,0,1);
            if (grinds[i] != f) Check("single", plan);
        }
        foreach (var shifted in new[] {MathF.BitIncrement(f), MathF.BitDecrement(f)})
            if (shifted is >=0 and <=1) { grinds[i] = shifted; Check("ulp", plan); }
        grinds[i] = f;
    }
    var random = new Random(3901);
    for (int j = 0; j < 34; ++j)
    {
        foreach (var i in active)
            grinds[i] = Math.Clamp(steps[i].GrindFraction + .0001f * (j < 2 ? 2*j-1 : random.NextSingle()*2-1),0,1);
        Check("joint",plan);
    }
    foreach (int i in active) grinds[i] = steps[i].GrindFraction;
    for (int i=0; i<steps.Count; i++)
    {
        var s = steps[i];
        if (!HasTravel(s)) continue;
        foreach (var delta in new[]{-.0005f,.0005f})
        {
            var altered = steps.ToArray();
            altered[i] = ChangeTravel(s,delta);
            Check("travel", new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,tier));
        }
    }
    static bool HasTravel(RecipeStep s) => s.Action is RecipeAction.Pour or RecipeAction.VortexArc ||
        (s.Action is RecipeAction.Stir or RecipeAction.Ingredient && !s.StirToEnd && !s.QueueOnly);
    static RecipeStep ChangeTravel(RecipeStep s, float delta) => new(s.IngredientId,s.Name,s.GrindFraction,s.Instruction,s.ExpectedPosition,
        s.Action,s.ExpectedAngle,Math.Max(0,s.TravelDistance+delta),s.StirToEnd,s.MinimumGrind,
        s.IsTeleportation,s.Amount,s.TargetHeat,s.ExpectedRemainingPathLength,s.GrindInterval,
        s.PositionTolerance,s.AdaptiveStir,s.QueueOnly);
    if (steps.Any(s => s.Action is RecipeAction.VortexPulse or RecipeAction.VortexArc))
        foreach (int fps in new[]{30,60,90,120,144,165,240})
        {
            Check("pulse"+fps,plan,fps);
            Check("after"+fps,plan,fps,PulseTiming.AfterCooling);
        }
    // Independent random stream and timings, no lane can read the test outcomes.
    for (int j = 0; j < 32; ++j)
    {
        foreach (var i in active) grinds[i] = Math.Clamp(steps[i].GrindFraction +
            .0001f * (random.NextSingle()*2-1),0,1);
        var altered = steps.Select(s => HasTravel(s) ? ChangeTravel(s,.0005f*(random.NextSingle()*2-1)) : s);
        var mixed = new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,tier);
        var hz = new[]{30,60,144,240}[j%4];
        Check("combined",mixed,hz,j%8 < 4 ? PulseTiming.AfterCooling : PulseTiming.WithCooling,
            (_,_) => (.86f + .28f*random.NextSingle()) / hz);
    }
    return new {
        cost = plan.MaterialCost?.Added, count = plan.IngredientCount, salt = plan.SaltGrains,
        nominal.Success, nominal.Tier, nominal.Failure, minHealth, maxShift,
        robust = nominal.Success && nominal.Tier == tier && errors.Count == 0, checks, errors,
        steps = steps.Select(s => new { action = s.Action.ToString(), id = s.IngredientId,
            grind = s.GrindFraction, travel = s.TravelDistance, s.Amount, s.StirToEnd, s.QueueOnly,
            s.ExpectedAngle, x = s.ExpectedPosition?.X, y = s.ExpectedPosition?.Y, s.TargetHeat,
            s.AdaptiveStir, s.IsTeleportation, s.ExpectedRemainingPathLength })
    };
}
