using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed class EffectGoal
{
    public EffectTarget Target { get; }
    public int Tier { get; }
    public float Radius { get; }
    public EffectGoal(EffectTarget target, int tier, float radius = 0)
    { Target = target; Tier = tier; Radius = radius; }
}

public sealed class CompoundSpec
{
    public IReadOnlyList<EffectGoal> Goals { get; }
    public IReadOnlyList<EffectGoal> Compatible { get; }
    public bool Auto { get; }
    public bool FixedOrder { get; }
    public CompoundSpec(IEnumerable<EffectGoal> goals, IEnumerable<EffectGoal>? compatible = null, bool fixedOrder = false)
    {
        if (fixedOrder && compatible != null) throw new ArgumentException("Fixed order requires explicit goals.");
        FixedOrder = fixedOrder;
        Goals = Frozen.Copy(goals);
        Auto = compatible != null;
        Compatible = Frozen.Copy(compatible ?? Array.Empty<EffectGoal>());
    }
    public EffectGoal? Find(string key) => Goals.Concat(Compatible).FirstOrDefault(g => key == "effect:" + g.Target.EffectId);
    // Five bits per entry, in the same coordinates as EffectTour._bits.
    // A missing or foreign goal must not alias a shorter legal order.
    internal int OrderKey(IEnumerable<EffectGoal?> path)
    {
        int key=0;
        foreach (var goal in path)
        {
            int i=0;
            while (i<Goals.Count && Goals[i]!=goal) ++i;
            if (i==Goals.Count) return 0;
            key=(key<<5)|(1<<i);
        }
        return key;
    }
    public bool Matches(SearchRequest request, IEnumerable<RecipeStep> steps)
    {
        var seen = request.Snapshot.Brew!.CollectedEffects.GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        var remaining = FixedOrder ? Goals.Where(g => !seen.ContainsKey(g.Target.EffectId)).ToArray() : null;
        int index = 0;
        foreach (var step in steps.Where(s => s.Action == RecipeAction.Collect))
        {
            var goal = Find(step.IngredientId);
            if (goal == null || seen.ContainsKey(goal.Target.EffectId) || step.Amount != goal.Tier) return false;
            if (remaining != null && (index >= remaining.Length || remaining[index++] != goal)) return false;
            seen.Add(goal.Target.EffectId, step.Amount);
        }
        if (request.RespectOrder && request.Snapshot.Order != null)
            foreach (var extra in request.Snapshot.Order.Requirements.Where(r => r.Mandatory && r.Type == "QuestRequirementsAdditionalEffects"))
            {
                if (extra.ItemId.Length == 0 && seen.Count < 2) return false;
                if (extra.ItemId.Length > 0 && (extra.ItemId == request.Target.EffectId ||
                    !seen.TryGetValue(extra.ItemId, out var amount) || amount < Math.Max(1, extra.Amount))) return false;
            }
        return seen.Values.Sum() <= 5 && Goals.All(g => seen.TryGetValue(g.Target.EffectId, out var n) && n == g.Tier)
            && (!Auto || Compatible.Any(g => seen.ContainsKey(g.Target.EffectId)));
    }
}

public static partial class CompoundPlanner
{
    internal sealed class Frontier
    {
        internal SolverRoutes? Library;
        internal SolverRoutes.Entry[]? LibraryEntries;
        internal readonly HashSet<SolverRoutes.Entry> TriedRoutes = new();
        internal readonly FrontierBudget Memory = new FrontierBudget();
        internal int Round;
        internal int Cursor;
        internal long FirstMs = -1;
        internal EffectTour.Cache? Tour;
        internal readonly List<SearchCandidate> Results = new List<SearchCandidate>();
        internal readonly List<int> SkirtBudgets = new();
        internal RecipeStep[]? SkirtHint { get; set; }
        internal SearchCandidate? BufferedSkirt { get; set; }
        internal readonly Dictionary<string, Branch> Branches = new Dictionary<string, Branch>();
    }

    internal sealed class Branch
    {
        internal int OnlineRound = -1;
        internal bool DirectChecked;
        internal readonly List<Node> Children = new List<Node>();
    }

    internal sealed class Node
    {
        internal readonly string Key;
        internal readonly GameSnapshot State;
        internal readonly PendingSegment[] Pending;
        internal readonly RecipeStep[] Steps;
        internal readonly double Cost;
        internal Node(string key, GameSnapshot snapshot, PendingSegment[] pending, RecipeStep[] steps, double cost)
        { Key = key; State = snapshot; Pending = pending; Steps = steps; Cost = cost; }
    }

    public static SearchOutcome Solve(SearchRequest request, SearchOptions options, CancellationToken token = default,
        SearchRevision? revision = null, long expected = 0) =>
        Run(request, options, token, revision, expected, new Frontier());

    internal static SearchOutcome Run(SearchRequest request, SearchOptions options, CancellationToken token,
        SearchRevision? revision, long expected, Frontier frontier,
        Action<SearchRequest, SearchCandidate>? firstSolution = null)
    {
        long started = Stopwatch.GetTimestamp();
        var clock = Stopwatch.StartNew();
        options = options.ForSkirts(request);
        var spec = request.Compound!;
        var state = request.Snapshot;
        var initial = state.Brew!;
        var rules = new OrderConstraints(state.Order, request.RespectOrder);
        var results = frontier.Results;
        var round = frontier.Round++;
        var previousBest = results.FirstOrDefault();
        // Half the estimate is for retained compound prefixes. Only one
        // temporary single-effect search is live at a time.
        var memory = frontier.Memory;
        var share = Math.Max(1, options.MemoryMiB / 2);
        if (round == 0 || memory.Full || memory.Limit != share * 1048576L)
        {
            frontier.Branches.Clear();
            frontier.Tour = null;
            memory.Reset(share);
        }
        var stats = new SearchDiagnostics { WorkerBudget = options.Workers };
        var width = Math.Min(12, 4 + round * 2);
        var firstMs = frontier.FirstMs;
        long expanded = 0;
        SearchOutcome Finish(SolverStatus status, string detail)
        {
            stats.SearchLanes = stats.GeometryLanes + stats.HybridLanes;
            // Once a complete recipe is available, widen the waypoint beam
            // while the best is improving.
            if (results.Count > 0 && options.EnableReachability && !memory.Full &&
                (round < 2 || previousBest == null || CandidateVerification.Compare(results[0], previousBest) < 0))
                stats.DeferredEdges = Math.Max(1, frontier.Branches.Values.Sum(b => Math.Max(0, b.Children.Count - width)));
            stats.FrontierBytes += memory.Used;
            stats.MemoryLimited |= memory.Full;
            var routes = frontier.Tour?.Race != null ? frontier.Tour.Choices : null;
            stats.VerifiedShapes = routes?.Count ?? 0;
            if(results.Count>0 && SkirtClearance.Prefer(request,frontier.BufferedSkirt,results[0]))
            {
                var chosen=frontier.BufferedSkirt!;
                var shortlist=(routes?.WithAlternatives(results) ?? results).Concat(new[]{chosen}).Distinct();
                return new SearchOutcome(status,PlanSummary.Describe(chosen.Plan),request.ForDisplay(shortlist),expanded,
                    spec.Goals.Count,clock.Elapsed.TotalSeconds,stats,request);
            }
            return new SearchOutcome(status, detail, request.ForDisplay(routes?.WithAlternatives(results) ?? results), expanded, spec.Goals.Count,
                clock.Elapsed.TotalSeconds, stats, request);
        }
        if (initial == null) return Finish(SolverStatus.Unavailable, "缺少药瓶快照。");
        if (request.SkirtViolation != null) return Finish(SolverStatus.KnownImpossible, request.SkirtViolation);
        if (initial.Heat > 0.001f || initial.MortarIngredientId.Length > 0)
            return Finish(SolverStatus.Unsupported, "请先冷却并清空研钵。");
        if (spec.Goals.Count == 0 || spec.Goals[0].Target.EffectId != request.Target.EffectId ||
            spec.Goals.Count > 5 || spec.Goals.Select(g => g.Target.EffectId).Distinct().Count() != spec.Goals.Count ||
            spec.Goals.Any(g => g.Tier < 1 || g.Tier > 3) || !rules.TierSatisfiesMandatory(spec.Goals[0].Tier))
            return Finish(SolverStatus.KnownImpossible, "请检查重复药效、主效与指定等级。");
        var violation = rules.UnsupportedReason ?? rules.InitialViolation(state, request.Target, request.RespectOrder);
        if (violation != null) return Finish(SolverStatus.KnownImpossible, violation);
        var existing = initial.CollectedEffects;
        var fixedGoals = spec.Goals.Where(g => !existing.Contains(g.Target.EffectId)).ToArray();
        if (spec.Goals.Any(g => existing.Contains(g.Target.EffectId) && existing.Count(id => id == g.Target.EffectId) != g.Tier))
            return Finish(SolverStatus.KnownImpossible, "已收集药效的等级无法更改。");
        bool needExtra = spec.Auto && !spec.Compatible.Any(g => existing.Contains(g.Target.EffectId));
        if (existing.Count + fixedGoals.Sum(g => g.Tier) + (needExtra ? 1 : 0) > 5)
            return Finish(SolverStatus.KnownImpossible, "本锅与目标合计超过五级。");
        if (fixedGoals.Length == 0 && !needExtra)
            return request.RemainingSkirts > 0
                ? Finish(SolverStatus.KnownImpossible, "本锅已收齐目标药效，尚未用满指定的幻影裙份数。")
                : Finish(SolverStatus.OrderPlanReady, "本锅已收齐目标药效。");
        var paths = new List<EffectGoal[]>();
        void Permute(EffectGoal[] goals, int start)
        {
            if (start == goals.Length) { paths.Add(goals.ToArray()); return; }
            for (int i = start; i < goals.Length; i++)
            {
                (goals[i], goals[start]) = (goals[start], goals[i]);
                Permute(goals, start + 1);
                (goals[i], goals[start]) = (goals[start], goals[i]);
            }
        }
        if (needExtra)
        {
            foreach (var side in spec.Compatible.Where(g => g.Tier == 1 && !existing.Contains(g.Target.EffectId) &&
                !fixedGoals.Any(x => x.Target.EffectId == g.Target.EffectId)))
                Permute(fixedGoals.Concat(new[] { side }).ToArray(), 0);
        }
        else if (spec.FixedOrder) paths.Add(fixedGoals);
        else Permute(fixedGoals, 0);
        if (paths.Count == 0) return Finish(SolverStatus.KnownImpossible, "当前基底没有兼容副效。");
        double Estimate(EffectGoal[] goals)
        {
            var point = initial.Position; double distance = 0;
            foreach (var g in goals)
            {
                distance += Math.Min(point.DistanceTo(g.Target.Position), request.World.BasePosition.DistanceTo(g.Target.Position) + 0.2f);
                point = g.Target.Position;
            }
            return distance;
        }
        var ledger = new MaterialCostLedger(state);
        double Left() => options.BudgetSeconds - clock.Elapsed.TotalSeconds;
        var tier = spec.Goals[0].Tier;
        var world = request.World;
        var home = world.BasePosition;
        var simulator = new BrewingSimulator(world.Map, world.Physics, token, request.AllowVortex, world.SpatialIndex, false);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.Workers, CancellationToken = token };
        var root = new Node("", state, request.PendingSegments.ToArray(), Array.Empty<RecipeStep>(), 0);
        var ranked = paths.OrderBy(Estimate).ToArray();
        var quickDeadline = Math.Min(.45, options.BudgetSeconds * .35);
        var opening = false;
        bool Interrupted()
        {
            token.ThrowIfCancellationRequested();
            revision?.Check(expected, token);
            return memory.Full;
        }
        bool Expired() => Interrupted() || Left() <= .008 ||
            opening && clock.Elapsed.TotalSeconds >= quickDeadline;
        // The waypoint beam and the whole-order search share the exact same
        // inventory, replay and safety gate. Only the caller publishes plans.
        bool Submit(RecipeStep[] all)
        {
            if (!request.AcceptsSkirts(all)) return false;
            bool Review(string result, bool success=false)
            {
                if (Array.Exists(all,s=>s.QueueOnly))
                {
                    stats.QueueReviews.TryGetValue(result,out var n);
                    stats.QueueReviews[result]=n+1;
                }
                return success;
            }
            var failures=frontier.Tour?.Failures;
            if (failures!=null && failures.Contains(all))
            {
                stats.SkippedReviews++;
                return Review("Repeated");
            }
            var cost = ledger.Estimate(all);
            if (cost.Added > options.GoldLimit || all.Count(s => s.Action == RecipeAction.Ingredient) > options.MaxIngredients)
                return Review("Limit");
            if (!rules.Accepts(request, all, tier)) return Review("Order");
            RecipePlan Plan(float minimum) => new RecipePlan(state.Sequence, request.Target.Id, all, PlanSummary.Consumption(all),
                tier, minimum, true, all.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
                all.Any(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexPulse or RecipeAction.VortexArc),
                tier, rules.MandatoryTier, materialCost: cost, optimization: request.Optimization);
            if (results.Any(c => c.Plan.Steps.Count == all.Length && c.Plan.Steps.Zip(all, (a, b) =>
                a.IngredientId == b.IngredientId && a.Action == b.Action && a.GrindFraction == b.GrindFraction &&
                Nullable.Equals(a.ExpectedPosition, b.ExpectedPosition) && a.Amount == b.Amount).All(equal => equal))) return Review("Duplicate");
            // Do not spend the remainder of the time slice stress-testing
            // a more expensive reset that is already beaten on both axes.
            var provisional = Plan(1);
            var alternatives = frontier.Tour?.Race != null ? frontier.Tour.Choices : null;
            bool covered = results.Any(c => CandidateVerification.Covers(c.Plan, provisional) &&
                (c.Plan.IngredientCount < provisional.IngredientCount ||
                 c.Plan.MaterialCost!.Added < cost.Added - .00001));
            if (covered && (alternatives == null || !alternatives.Improves(all, cost.Added)))
                return Review("Dominated");
            var strikes=request.SafeOnly ? frontier.Tour?.Strikes : null;
            if (strikes!=null && strikes.Contains(all))
            {
                stats.BlockedPrefixes++;
                return Review("FailedStroke");
            }
            var full = RecipeReplay.Run(request, provisional, simulator: simulator);
            if (!full.Success) return Review(request.ExactSkirts>0 ? "Replay/"+full.Failure : "Replay");
            var recipe = Plan(full.MinimumHealth);
            string drift="Drift";
            void ObserveFailure(RecipeReplayResult failed)
            {
                if (request.ExactSkirts>0) drift="Drift/"+failed.Failure;
                if (frontier.Tour is not { Race: not null } tour || failed.FailedAt<=0) return;
                tour.Weak.Note(all,failed.FailedAt);
            }
            void RecordStrike(int length)
            {
                if (strikes==null) return;
                stats.FailedStrokes++;
                strikes.Remember(all,length);
            }
            if (!ReachabilitySearch.ToleratesDrift(request, recipe, Expired, simulator,
                rejected:ObserveFailure,parallel:parallel, minimum:low=>recipe=Plan(low),cadenceFailure:RecordStrike))
            {
                stats.RejectedIntervals++;
                if (!Expired() && failures!=null && failures.Count<1536 && all.Length<=256)
                    failures.Add(all);
                return Review(Expired() ? "BudgetAtCheck" : drift);
            }
            var verified = GrindRobustness.Exact(new SearchCandidate(recipe, full.Position, full.Angle, 0), request);
            results.RemoveAll(c => CandidateVerification.Covers(verified.Plan, c.Plan) &&
                CandidateVerification.Compare(verified, c) < 0);
            alternatives?.Add(verified);
            if (!covered) results.Add(verified);
            if (options.MemoryMiB>=512 && frontier.Tour is {} active)
            {
                active.Exchange.Note(verified.Plan);
                active.Refits.Note(verified.Plan);
            }
            if (frontier.Tour is {} searches && fixedGoals.Length>=2)
            {
                int sequence=spec.OrderKey(all.Where(s=>s.Action==RecipeAction.Collect)
                    .Select(s=>spec.Find(s.IngredientId)));
                searches.Selection.Complete(sequence,cost.Added);
                if (searches.Race is {} competition && competition.Labels.ContainsKey(sequence) &&
                    (!competition.Verified.TryGetValue(sequence,out var old) || old>cost.Added))
                    competition.Verified[sequence]=cost.Added;
            }
            if (firstMs < 0)
            {
                frontier.FirstMs = firstMs = clock.ElapsedMilliseconds;
                stats.FirstGoalSeconds = clock.Elapsed.TotalSeconds;
                firstSolution?.Invoke(request, request.ForDisplay(verified));
            }
            return Review("Accepted",true);
        }

        if (request.ExactSkirts>0 && !spec.Auto && options.EnableReachability &&
            root.Pending.Length<=1 && !root.Pending.Any(p=>p.IsTeleportation) &&
            state.Inventory.FirstOrDefault(i=>i.IsIngredient && i.Id==SearchPolicy.PhantomSkirtId) is {} skirt &&
            world.Ingredients.FirstOrDefault(i=>i.Id==skirt.Id && !i.IsTeleportation) is {} definition)
        {
            frontier.Tour ??= new EffectTour.Cache();
            if (request.SafeOnly) frontier.Tour.Strikes ??= new EffectTour.StrokeFailures();
            int Limit() => results.Count==0 ? int.MaxValue : results.Min(c=>c.Plan.SaltGrains);
            int trialCap=int.MaxValue;
            int rescue=0;
            bool mud=request.SafeOnly && world.Map.Zones.Any(z=>z.Kind==ZoneKind.Swamp);
            bool OfferSkirt(RecipeStep[] steps)
            {
                if (Submit(steps)) return true;
                if (!request.SafeOnly || results.Count>0 || rescue++>=9 || Expired()) return false;
                foreach (var adjusted in FinishOffsets(request,steps))
                    if (!Expired() && adjusted.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)<=trialCap &&
                        Submit(adjusted)) return true;
                return false;
            }
            RecipePlan? marginSeed=null;
            bool CheckHint(RecipeStep[] script)
            {
                if (!request.AcceptsSkirts(script) || SolverRoutes.Replay(request,script) is not {} rebound) return false;
                if (OfferSkirt(rebound)) return true;
                if (!request.SafeOnly) return false;
                int grains=rebound.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
                if (marginSeed==null || marginSeed.SaltGrains>grains)
                    marginSeed=new RecipePlan(state.Sequence, request.Target.Id, rebound,"",tier,saltGrains:grains);
                return false;
            }
            if (round==0 && frontier.SkirtHint is {} hint) CheckHint(hint);
            if (round==0 && frontier.Library!=null)
            {
                foreach (var row in SolverRoutes.SkirtEntries(request))
                {
                    if (Expired()) break;
                    // Keep the padded preview while loading a cheaper
                    // witness for pruning and the minimum-salt alternative.
                    if (frontier.BufferedSkirt!=null &&
                        int.TryParse(row.Id.Substring(row.Id.LastIndexOf('/')+1),out var cost) && cost>=Limit()) continue;
                    stats.LibraryAttempts++;
                    if (row.Resolve(request) is {} script && CheckHint(script))
                    {
                        stats.LibraryAccepted++;
                        if(request.SafeOnly || results.Count==0) break;
                        frontier.BufferedSkirt ??= results[0];
                        if(Limit()==0) break;
                    }
                }
            }
            var length=SkirtCompoundFloor.For(request);
            var profile=IngredientPathProfile.For(definition,skirt.Count);
            if (results.Count==0 && length.InsufficientArc)
                return Finish(SolverStatus.KnownImpossible,
                    $"即使忽略碰撞并允许自由转向，也至少要走 {length.RequiredArc:F2}，现有路径至多 {profile.Full.Length*request.RemainingSkirts:F2}。");
            int lower=request.SkirtFloor(request.MaxTargetTier).Grains;
            var special=new SkirtTour(request,profile,skirt,token,Expired,OfferSkirt,Limit,round,
                options,rules,()=>results.OrderBy(c=>c.Plan.SaltGrains).FirstOrDefault()?.Plan,mud);
            if (marginSeed!=null && marginSeed.SaltGrains<Limit()) special.WidenMargin(marginSeed,lower);
            special.Run(paths,round,lower,Left,cap=>
            {
                trialCap=cap;
                if (round==0 && cap!=int.MaxValue) frontier.SkirtBudgets.Add(cap);
            });
            stats.TourDepths=special.Reached;
            stats.GeometryLanes=1;
            stats.GeometryPrefixes=special.Trials;
            expanded+=special.Trials;
            stats.DeferredEdges=Limit()<=lower ? 0 : 1;
            results.Sort(CandidateVerification.Compare);
            return results.Count == 0 ? Finish(SolverStatus.BudgetExhausted,"未找到满足份数的完整多效方案，可继续扩大搜索。") :
                Finish(SolverStatus.OrderPlanReady,$"多效首解 {firstMs} ms，幻影裙 {request.ExactSkirts} 份，新增日月盐共 {Limit()} 粒。");
        }

        bool mixed = fixedGoals.Any(g => g.Tier != 1);
        bool tour = !spec.Auto && options.EnableReachability &&
            (mixed ? fixedGoals.Length >= 2 && options.BudgetSeconds >= 1 : fixedGoals.Length >= 3) &&
            root.Pending.Length == 0 &&
            state.Inventory.Any(i => i.IsIngredient && i.Count > 0 && i.PriceKnown && i.BasePrice > 0) &&
            Math.Abs(TierRules.DeltaAngle(initial.Angle, world.BaseAngle)) < .0001f &&
            request.Optimization == OptimizationMode.CostFirst;
        bool reuse = request.ExactSkirts == 0 && frontier.Library != null && options.EnableReachability &&
            (spec.Auto || fixedGoals.Length >= 2) && SearchRequest.IsFreshPot(request);
        if (reuse && options.BudgetSeconds >= .2 && round < 3)
        {
            if (tour) frontier.Tour ??= new EffectTour.Cache();
            var stop = Math.Min(options.BudgetSeconds * .22, 1.0);
            expanded += TryLibrary(request, options, rules, token, frontier, stats, round,
                () => Expired() || clock.Elapsed.TotalSeconds >= stop, Submit);
        }
        if (tour)
        {
            var cache = frontier.Tour ??= new EffectTour.Cache();
            cache.UseTravel = frontier.Library != null;
            if (request.SafeOnly) cache.Strikes ??= new EffectTour.StrokeFailures();
            var tours = new EffectTour(request, options, rules, token, cache);
            // A final batch can use the whole expansion window. Its results still
            // need wall time for full replay and the mandatory perturbation checks.
            bool competing = !mixed && fixedGoals.Length >= 4 && paths.Count > 1;
            double review = competing ? .25 : options.Workers>=3 ? .12 : 0;
            double until = results.Count == 0 ? options.BudgetSeconds * (mixed ? .50 : .78)
                : options.BudgetSeconds - Math.Min(review, options.BudgetSeconds * .08);
            double Limit() => results.Count == 0 ? options.GoldLimit :
                Math.Min(options.GoldLimit, results.Min(c => c.Plan.MaterialCost!.Added));
            var phase = clock.Elapsed.TotalSeconds;
            // A search wave has a tighter deadline than verification. Compare
            // a single monotonic clock reading with the earliest cutoff.
            var deadline=started+Math.Min(until,options.BudgetSeconds-.008)*Stopwatch.Frequency;
            expanded += tours.Run(paths, round, parallel, Interrupted, Limit, Submit, stats, Expired, deadline);
            stats.ExploreSeconds = clock.Elapsed.TotalSeconds - phase;
            stats.ChainTotals = cache.Chains.Snapshot();
            cache.Race?.Report(stats);
            if (results.Count > 0) stats.DeferredEdges = 1;
        }
        void Visit(EffectGoal[] path, bool quick = false)
        {
            var beam = new List<Node> { root };
            for (int i = 0; i < path.Length && !Expired(); i++)
            {
                var goal = path[i];
                var last = i == path.Length - 1;
                var next = new List<Node>();
                foreach (var parent in beam)
                {
                    if (Expired()) break;
                    var current = parent.State;
                    var pending = parent.Pending;
                    var steps = parent.Steps;
                    var key = parent.Key + "/" + goal.Target.EffectId + ":" + goal.Tier;
                    if (!frontier.Branches.TryGetValue(key, out var branch))
                    {
                        if (!memory.Admit(256 + key.Length * 2L)) return;
                        frontier.Branches[key] = branch = new Branch();
                    }
                    var requirements = new List<RequirementSnapshot>();
                    if (request.RespectOrder && state.Order != null)
                        requirements.AddRange(state.Order.Requirements.Where(r => r.Mandatory && r.Type != "QuestRequirementPotionQuality" &&
                            r.Type != "QuestRequirementsAdditionalEffects" && (last || r.Type != "QuestRequirementMainIngredient" &&
                            r.Type != "QuestRequirementNeedOneParticularIngredient")));
                    requirements.Add(new RequirementSnapshot("QuestRequirementPotionQuality", "指定等级", true, true, "", goal.Tier));
                    var order = new CustomerOrder(key, new[] { goal.Target.EffectId }, requirements);
                    var snapshot = new GameSnapshot(state.Sequence, state.Availability, "", state.BaseId, state.BaseName,
                        order, current.Brew, current.Inventory, state.Targets);
                    var segment = new SearchRequest(request.World, snapshot, goal.Target, goal.Radius,
                        pending.Length == 0 ? Polyline.Empty : pending[0].Path, request.RotatePathOnPour, true, request.Revision + key,
                        request.AllowRotationSalts, request.AllowVortex, pending, request.Optimization, maxTargetTier: goal.Tier,
                        safeOnly: request.SafeOnly, rainbowCap: request.RainbowCap);
                    var start = current.Brew!;
                    bool Accept(IReadOnlyList<RecipeStep> proposal)
                    {
                        if (Expired()) return false;
                        expanded++;
                        var plan = new RecipePlan(state.Sequence, goal.Target.Id, proposal, "", goal.Tier, goalTier: goal.Tier);
                        var health = start.Health;
                        var tail = Array.Empty<PendingSegment>();
                        var trace = new List<RecipeStep>();
                        var replay = RecipeReplay.Run(segment, plan, simulator: simulator, trace: trace,
                            onCollect: (h, q) => { health = h; tail = q; });
                        if (!replay.Success || trace.Count == 0 || trace[trace.Count - 1].Action != RecipeAction.Collect) return false;
                        trace[trace.Count - 1] = new RecipeStep("effect:" + goal.Target.EffectId,
                            "拉风箱收集 " + goal.Target.Name + " " + PlanSummary.Grade(goal.Tier), 0,
                            "确认等级后拉风箱，待冷却再继续", replay.Position, RecipeAction.Collect, replay.Angle,
                            amount: goal.Tier, expectedRemainingPathLength: tail.Sum(s => s.Path.Length));
                        var all = steps.Concat(trace).ToArray();
                        if (all.Count(s => s.Action == RecipeAction.Ingredient) > options.MaxIngredients) return false;
                        var cost = ledger.Estimate(all);
                        if (cost.Added > options.GoldLimit) return false;
                        if (!last)
                        {
                            if (branch.Children.Any(n => n.State.Brew!.Position.DistanceTo(replay.Position) < .001f &&
                                n.Steps.Length == all.Length && n.Steps.Select(s => s.IngredientId).SequenceEqual(all.Select(s => s.IngredientId)) &&
                                Math.Abs(n.Pending.Sum(s => s.Path.Length) - tail.Sum(s => s.Path.Length)) < .001f)) return false;
                            if (!memory.Admit(2048L + current.Inventory.Count * 96L + all.Length * 256L +
                                tail.Sum(p => p.Path.Points.Count * 12L))) return false;
                            var after = Advance(current, goal, trace, replay, health, tail);
                            branch.Children.Add(new Node(key + "#" + branch.Children.Count, after, tail, all, cost.Added));
                            return true;
                        }
                        return Submit(all);
                    }

                    if (!branch.DirectChecked && !Expired())
                    {
                        if (!last && options.EnableReachability && pending.Length == 0)
                            ThroughStroke(segment, goal, Accept, Expired);
                        foreach (var direct in Direct(segment, goal, Expired).Take(width * 2))
                            Accept(direct.Plan.Steps);
                        branch.DirectChecked = !Expired();
                    }
                    bool Offer(IReadOnlyList<RecipeStep> candidate)
                    {
                        if (!Accept(candidate)) return false;
                        if (last || !options.EnableReachability || Expired()) return true;
                        var trace = branch.Children[^1].Steps;
                        int k = trace.Length - 2;
                        while (k >= steps.Length && trace[k].Action is RecipeAction.Pour or RecipeAction.Salt) k--;
                        if (k < steps.Length || trace[k].Action != RecipeAction.Ingredient ||
                            !trace[k].StirToEnd || trace[k].IsTeleportation || trace[k].QueueOnly ||
                            trace[k].GrindFraction >= .999f || trace[k].TravelDistance <= .001f ||
                            (k == steps.Length ? pending.Length > 0 : trace[k-1].ExpectedRemainingPathLength > .0001f))
                            return true;
                        // The same first waypoint can be reached by stopping
                        // a longer stroke. Replay any intervening pour/salt
                        // so the tail has the correct position and rotation.
                        var alternate = trace.Skip(steps.Length).ToArray();
                        var stroke = trace[k];
                        alternate[k - steps.Length] = new RecipeStep(stroke.IngredientId, stroke.Name, 1,
                            "搅到标记处，保留余路", stroke.ExpectedPosition, expectedAngle: stroke.ExpectedAngle,
                            travelDistance: stroke.TravelDistance, stirToEnd: false);
                        Accept(alternate);
                        return true;
                    }
                    if ((quick || branch.OnlineRound < round) && !Expired())
                    {
                        if (!quick) branch.OnlineRound = round;
                        int leftCount = options.MaxIngredients - steps.Count(s => s.Action == RecipeAction.Ingredient);
                        var budget = Math.Min(Left() / (path.Length - i), .20 + .16 * round);
                        if (budget > .012 && leftCount >= 0)
                        {
                            SearchOptions ForSegment(double seconds) => new SearchOptions(seconds, options.BeamWidth, leftCount,
                                goldLimit: Math.Max(0, options.GoldLimit - parent.Cost),
                                memoryMiB: share,
                                workers: options.Workers, enableReachability: options.EnableReachability,
                                enableHybridAStar: options.EnableHybridAStar);
                            expanded += ContinuePath(segment, goal, options, budget, ForSegment,
                                simulator, stats, Expired, Offer, token, revision, expected, quick);
                        }
                    }
                    next.AddRange(branch.Children);
                }
                if (next.Count == 0) break;
                if (!last) beam = RankHandoffs(next, path[i + 1], home, request.Optimization, quick ? 10 : width);
            }
        }
        // Give the whole chain a chance before spending a search slice
        // on any one handoff. A non-tour search keeps the original sweep.
        if (!tour && round == 0 && options.EnableReachability && ranked[0].Length > 1 && !Expired())
        {
            opening = true;
            Visit(ranked[0], quick: true);
            opening = false;
        }
        if (tour && frontier.Tour?.Selection is { Count: >0 } selected)
            ranked=ranked.Where(path=>selected.Selected(spec.OrderKey(path))).ToArray();
        var startIndex = frontier.Cursor;
        for (int k = 0; k < ranked.Length && !Expired(); k++)
        {
            if (frontier.Tour?.Race != null && results.Count != 0) break;
            var index = (startIndex + k) % ranked.Length;
            Visit(ranked[index]);
            frontier.Cursor = (index + 1) % ranked.Length;
            if (results.Count >= 32 + round * 16) break;
        }
        if (tour && fixedGoals.Length>=2)
            frontier.Tour!.Selection.Report(spec,paths,stats);
        results.Sort(CandidateVerification.Compare);
        if (reuse && results.Count > 0)
            frontier.Library!.Remember(request, results[0].Plan);
        return results.Count == 0 ? Finish(SolverStatus.BudgetExhausted, "未找到完整多效方案，可继续扩大搜索。") :
            Finish(SolverStatus.OrderPlanReady, $"多效首解 {firstMs} ms，候选宽度 {width}，按顺序收效并等待冷却。");
    }

    // Cheap exact endpoints first. Only forward replay can approve an endpoint or return pour.
    private static IEnumerable<SearchCandidate> Direct(SearchRequest request, EffectGoal goal, Func<bool> expired)
    {
        var brew = request.Snapshot.Brew!;
        if (request.PendingSegments.Count != 0) yield break;
        var world = request.World;
        var ledger = new MaterialCostLedger(request.Snapshot);
        var stock = request.Snapshot.Inventory.Where(i => i.Count > 0 && i.IsIngredient).ToDictionary(i => i.Id);
        var collect = new RecipeStep("effect:" + goal.Target.EffectId, goal.Target.Name, 0, "", goal.Target.Position,
            RecipeAction.Collect, amount: goal.Tier);
        foreach (var material in world.Ingredients.Where(d => stock.ContainsKey(d.Id)).OrderBy(d => ledger.Price(d.Id)))
        {
            if (expired()) yield break;
            var profile = IngredientPathProfile.For(material, 1);
            foreach (var home in new[] { false, true })
            {
                if (home && brew.Position.DistanceTo(world.BasePosition) < 0.001f) continue;
                var origin = home ? world.BasePosition : brew.Position;
                foreach (var grind in new[] { 1f, 0f })
                {
                    var end = origin + profile.EndAtGrind(grind);
                    if (end.DistanceTo(goal.Target.Position) > goal.Radius + world.Physics.Offset.Length + 0.01f) continue;
                    var steps = new List<RecipeStep>();
                    if (home) steps.Add(new RecipeStep("", "倒基底液回原点", 0, "倒至原点后停手", origin,
                        RecipeAction.Pour, world.BaseAngle, brew.Position.DistanceTo(origin), false));
                    var ingredient = stock[material.Id];
                    steps.Add(new RecipeStep(material.Id, ingredient.Name, grind, "加入一份，冷锅搅拌到底", end,
                        isTeleportation: material.IsTeleportation));
                    steps.Add(collect);
                    var plan = new RecipePlan(request.Snapshot.Sequence, goal.Target.Id, steps, "", goal.Tier, goalTier: goal.Tier);
                    var result = RecipeReplay.Run(request, plan);
                    if (result.Success) yield return new SearchCandidate(plan, result.Position, result.Angle, 0);
                }
            }
        }
    }

    private static GameSnapshot Advance(GameSnapshot state, EffectGoal goal, List<RecipeStep> steps,
        RecipeReplayResult end, float health, PendingSegment[] pending)
    {
        var used = state.Brew!.UsedComponents.ToDictionary(i => i.Id);
        var costs = steps.Where(s => s.Action == RecipeAction.Ingredient || s.Action == RecipeAction.Salt)
            .GroupBy(s => s.IngredientId).ToDictionary(g => g.Key, g => g.Sum(s => s.Action == RecipeAction.Salt ? s.Amount : 1));
        InventoryEntry Copy(InventoryEntry item, int n) => new InventoryEntry(item.Id, item.Name, item.Category, n,
            item.IsIngredient, item.BasePrice, item.RarityWeight, item.PriceKnown);
        var stock = state.Inventory.Select(item =>
        {
            if (!costs.TryGetValue(item.Id, out var n)) return item;
            used[item.Id] = Copy(item, n + (used.TryGetValue(item.Id, out var old) ? old.Count : 0));
            return Copy(item, item.Count - n);
        }).ToArray();
        var brew = new BrewSnapshot(end.Position, end.Angle, health, 0, pending.Length, "", 0, "", 0,
            used.Values, state.Brew!.CollectedEffects.Concat(Enumerable.Repeat(goal.Target.EffectId, goal.Tier)));
        return new GameSnapshot(state.Sequence, state.Availability, "", state.BaseId, state.BaseName, state.Order,
            brew, stock, state.Targets);
    }
}
