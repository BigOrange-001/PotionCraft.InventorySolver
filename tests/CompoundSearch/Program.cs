using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 1) throw new ArgumentException("Expected maps directory, [seconds] [workers] [samples] [stock] [effect:tier ...]");
int seconds = int.Parse(args.ElementAtOrDefault(1) ?? "10");
if (seconds is < 1 or > 300) throw new ArgumentOutOfRangeException(nameof(seconds));
int workers = int.Parse(args.ElementAtOrDefault(2) ?? "16");
int samples = int.Parse(args.ElementAtOrDefault(3) ?? "32");
string stock = args.ElementAtOrDefault(4) ?? "paired";
var targets = args.Skip(5).ToArray();
if (targets.Length == 0) targets = ["Dexterity:2", "MagicalVision:3"];
var goals = targets.Select(s => {
    var parts = s.Split(':');
    return WorldData.Load(args[0], "Water", parts[0], int.Parse(parts[1]), stock, OptimizationMode.CostFirst, true);
}).ToArray();
var first = goals[0];
var snapshot = first.Snapshot;
if (stock == "paired")
{
    var order = new CustomerOrder("paired", ["Strength", "Dexterity", "Swiftness", "MagicalVision"], []);
    snapshot = new GameSnapshot(snapshot.Sequence, snapshot.Availability, "", snapshot.BaseId, snapshot.BaseName,
        order, snapshot.Brew, snapshot.Inventory, snapshot.Targets);
}
var request = new SearchRequest(first.World, snapshot, first.Target, first.ContactRadius,
    first.RemainingPath, true, true, string.Join("+", targets), allowRotationSalts:true, allowVortex:true,
    maxTargetTier:first.MaxTargetTier, compound:new CompoundSpec(goals.Select(g => new EffectGoal(g.Target, g.MaxTargetTier, g.ContactRadius))));
CooperativeSearchEngine.PreferredWorkers = workers;
ThreadPool.GetMinThreads(out var min, out var io);
ThreadPool.SetMinThreads(Math.Max(min, workers), io);
var budget = new SearchBudget(seconds, true, 4096);
var engine = new BonusAwareSearch(routes:null);
SearchCandidate? preview = null;
engine.FirstSolution = (_, candidate) => preview ??= candidate;
using var process = Process.GetCurrentProcess();
var cpuStart = process.TotalProcessorTime;
var watch = Stopwatch.StartNew();
var slices = new List<object>();
var outcome = engine.Search(request, budget.Options(0, 0));
for (int n=1;;n++)
{
    var d = outcome.Diagnostics;
    var elapsed = watch.Elapsed.TotalSeconds;
    var best = outcome.Candidates.FirstOrDefault()?.Plan;
    slices.Add(new { elapsed, outcome.Detail, d?.PeakWorkers, d?.GeometryLanes, d?.GeometryPrefixes, d?.FrontierBytes,
        d?.FirstGoalSeconds, d?.DeferredEdges, count=outcome.Candidates.Count, cost=best?.MaterialCost?.Added, best?.IngredientCount });
    if (!budget.ShouldAdvance(elapsed, outcome.Status, false, d?.DeferredEdges ?? 0, d?.GeometryTimedOut == true)) break;
    outcome = engine.Continue(budget.Options(n, elapsed));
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
    targets, stock, seconds, workers, samples, cpu, reset, elapsed=watch.Elapsed.TotalSeconds,
    overrun=watch.Elapsed.TotalSeconds>seconds, status=outcome.Status.ToString(), slices, firstPlan, plans
}));
