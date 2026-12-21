using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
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
    public CompoundSpec(IEnumerable<EffectGoal> goals, IEnumerable<EffectGoal>? compatible = null)
    {
        Goals = Frozen.Copy(goals);
        Auto = compatible != null;
        Compatible = Frozen.Copy(compatible ?? Array.Empty<EffectGoal>());
    }
    public EffectGoal? Find(string key) => Goals.Concat(Compatible).FirstOrDefault(g => key == "effect:" + g.Target.EffectId);
    public bool Matches(SearchRequest request, IEnumerable<RecipeStep> steps)
    {
        var seen = request.Snapshot.Brew!.CollectedEffects.GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        foreach (var step in steps.Where(s => s.Action == RecipeAction.Collect))
        {
            var goal = Find(step.IngredientId);
            if (goal == null || seen.ContainsKey(goal.Target.EffectId) || step.Amount != goal.Tier) return false;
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

public static class CompoundPlanner
{
    internal sealed class Frontier
    {
        internal readonly FrontierBudget Memory = new FrontierBudget();
        internal int Round;
        internal int Cursor;
        internal long FirstMs = -1;
        internal readonly List<SearchCandidate> Results = new List<SearchCandidate>();
        internal readonly Dictionary<string, List<RecipeStep[]>> Cuts = new Dictionary<string, List<RecipeStep[]>>();
        internal readonly Dictionary<string, Branch> Branches = new Dictionary<string, Branch>();
    }

    internal sealed class Branch
    {
        internal int CatalogIndex, OnlineRound = -1;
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
        Run(request, options, token, revision, expected, null, new Frontier());

    internal static SearchOutcome Run(SearchRequest request, SearchOptions options, CancellationToken token,
        SearchRevision? revision, long expected, RecipeRouteLibrary? library, Frontier frontier)
    {
        var clock = Stopwatch.StartNew();
        var spec = request.Compound!;
        var state = request.Snapshot;
        var initial = state.Brew!;
        var rules = new OrderConstraints(state.Order, request.RespectOrder);
        var results = frontier.Results;
        var round = frontier.Round++;
        // Half the estimate is for retained compound prefixes. Only one
        // temporary single-effect search is live at a time.
        var memory = frontier.Memory;
        var share = Math.Max(1, options.MemoryMiB / 2);
        if (round == 0 || memory.Full || memory.Limit != share * 1048576L)
        {
            frontier.Branches.Clear();
            frontier.Cuts.Clear();
            memory.Reset(share);
        }
        var stats = new SearchDiagnostics { WorkerBudget = options.Workers };
        var width = Math.Min(12, 2 + round * 2);
        var poolSize = Math.Min(160, 16 + round * 24);
        var firstMs = frontier.FirstMs;
        long expanded = 0;
        SearchOutcome Finish(SolverStatus status, string detail)
        {
            stats.SearchLanes = stats.GeometryLanes + stats.HybridLanes;
            stats.PeakWorkers = stats.SearchLanes > 0 ? 1 : 0;
            stats.FrontierBytes += memory.Used;
            stats.MemoryLimited |= memory.Full;
            return new SearchOutcome(status, detail, results, expanded, spec.Goals.Count,
                clock.Elapsed.TotalSeconds, stats, request);
        }
        if (initial == null) return Finish(SolverStatus.Unavailable, "缺少药瓶快照。");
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
        if (fixedGoals.Length == 0 && !needExtra) return Finish(SolverStatus.OrderPlanReady, "本锅已收齐目标药效。");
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
        var root = new Node("", state, request.PendingSegments.ToArray(), Array.Empty<RecipeStep>(), 0);
        var ranked = paths.OrderBy(Estimate).ToArray();
        var risks = new Dictionary<string, double>();
        double ReturnRisk(EffectGoal goal)
        {
            if (risks.TryGetValue(goal.Target.Id, out var known)) return known;
            var back = simulator.Pour(goal.Target.Position, home, home, goal.Target.Rotation, world.BaseAngle,
                world.PourDegreesPerUnit, 1, out var finalAngle);
            var risk = goal.Target.Position.DistanceTo(home) +
                (!back.Success || Math.Abs(TierRules.DeltaAngle(finalAngle, world.BaseAngle)) > .01f ? 1000 : 20 * (1 - back.Minimum));
            return risks[goal.Target.Id] = risk;
        }
        bool Expired()
        {
            token.ThrowIfCancellationRequested();
            revision?.Check(expected, token);
            return memory.Full || Left() <= .008;
        }
        var baseline = ranked.OrderBy(path => path.Select((g, i) => (path.Length - 1 - i) * ReturnRisk(g)).Sum()).ToArray();
        var prepared = new HashSet<string>();
        var quick = true;
        bool Stop() => Expired() || quick && clock.Elapsed.TotalMilliseconds > 300;
        void Visit(EffectGoal[] path)
        {
            var beam = new List<Node> { root };
            for (int i = 0; i < path.Length && !Stop(); i++)
            {
                var goal = path[i];
                var last = i == path.Length - 1;
                var next = new List<Node>();
                foreach (var parent in beam)
                {
                    if (Stop()) break;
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
                        request.AllowRotationSalts, request.AllowVortex, pending, request.Optimization, maxTargetTier: goal.Tier);
                    var start = current.Brew!;
                    bool Accept(IReadOnlyList<RecipeStep> proposal)
                    {
                        if (Stop()) return false;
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
                        var cost = ledger.Estimate(all);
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
                        if (!rules.Accepts(request, all, tier)) return false;
                        if (cost.Added > options.GoldLimit) return false;
                        RecipePlan Plan(float minimum) => new RecipePlan(state.Sequence, request.Target.Id, all, PlanSummary.Consumption(all),
                            tier, minimum, true, all.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
                            all.Any(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexPulse or RecipeAction.VortexArc),
                            tier, rules.MandatoryTier, materialCost: cost, optimization: request.Optimization);
                        if (results.Any(c => c.Plan.Steps.Count == all.Length && c.Plan.Steps.Zip(all, (a, b) =>
                            a.IngredientId == b.IngredientId && a.Action == b.Action && a.GrindFraction == b.GrindFraction &&
                            Nullable.Equals(a.ExpectedPosition, b.ExpectedPosition) && a.Amount == b.Amount).All(equal => equal))) return false;
                        var full = RecipeReplay.Run(request, Plan(1), simulator: simulator);
                        if (!full.Success) return false;
                        results.Add(GrindRobustness.Exact(new SearchCandidate(Plan(full.MinimumHealth), full.Position, full.Angle, 0), request));
                        if (firstMs < 0) frontier.FirstMs = firstMs = clock.ElapsedMilliseconds;
                        return true;
                    }

                    // Drain precisely the remaining cold path before resetting. The next
                    // segment replay evaluates the real drain endpoint, pour, angle and HP.
                    if (library != null && Math.Abs(TierRules.DeltaAngle(start.Angle, world.BaseAngle)) < .001f)
                    {
                        var id = goal.Target.Id + ":" + goal.Tier;
                        if (!frontier.Cuts.TryGetValue(id, out var cuts))
                            frontier.Cuts[id] = cuts = new List<RecipeStep[]>();
                        if (prepared.Add(id))
                        {
                            var batch = library.CompoundTemplates(request, goal, poolSize, Stop).ToList();
                            if (batch.Count > cuts.Count && memory.Admit(batch.Sum(c => 64L + c.Length * 256L))) { cuts.Clear(); cuts.AddRange(batch); }
                            if (Stop()) prepared.Remove(id);
                        }
                        var connector = new List<RecipeStep>();
                        var pos = start.Position;
                        foreach (var part in pending)
                        {
                            pos += part.Path.End;
                            connector.Add(new RecipeStep("", "走完收效余路", 0, "冷却后搅拌至本段结束", pos,
                                part.IsTeleportation ? RecipeAction.Teleport : RecipeAction.Stir, start.Angle, part.Path.Length));
                        }
                        if (pending.Length != 0 || pos.DistanceTo(home) > .0001f)
                            connector.Add(new RecipeStep("base:" + state.BaseId, "倒基底液回原点", 0,
                                "倒至原点，确认角度归零后停手", home, RecipeAction.Pour, world.BaseAngle, pos.DistanceTo(home), false));
                        var accepted = 0;
                        while (branch.CatalogIndex < cuts.Count && !Stop() && (last || branch.Children.Count < (quick ? 1 : width)))
                        {
                            var cut = cuts[branch.CatalogIndex++];
                            if (Accept(connector.Concat(cut).ToArray()) && ++accepted >= (quick ? 1 : width)) break;
                        }
                    }
                    if (!branch.DirectChecked && !Stop() && (!quick || branch.Children.Count == 0 && (!last || results.Count == 0)))
                    {
                        foreach (var direct in Direct(segment, goal, Stop).Take(width * 2))
                            if (Accept(direct.Plan.Steps) && quick) break;
                        branch.DirectChecked = !Stop();
                    }
                    var nearby = start.Position.DistanceTo(goal.Target.Position) < home.DistanceTo(goal.Target.Position) * .98f;
                    if (!quick && branch.OnlineRound < round && !Stop() &&
                        (nearby || (last ? results.Count == 0 : branch.Children.Count == 0) || round > 0))
                    {
                        branch.OnlineRound = round;
                        var budget = Math.Min(Left() / (path.Length - i), .055 + .055 * round);
                        var startTime = clock.Elapsed.TotalSeconds;
                        SearchOptions ForSegment(double seconds) => new SearchOptions(seconds,
                            options.BeamWidth + 32 * Math.Min(12, round), Math.Min(36, options.MaxIngredients + 2 * round),
                            memoryMiB: share, workers: 1, enableHybridAStar: options.EnableHybridAStar);
                        if (options.EnableReachability && pending.Length == 0)
                        {
                            var until = startTime + (options.EnableHybridAStar ? budget * .5 : budget);
                            var geometry = new SearchDiagnostics();
                            var hit = ReachabilitySearch.Find(segment, ForSegment(budget), geometry, goal.Tier,
                                new OrderConstraints(order, true), () => Stop() || clock.Elapsed.TotalSeconds >= until, token);
                            stats.GeometryLanes = 1;
                            stats.AccumulateGeometry(geometry);
                            stats.GeometryMilliseconds += (clock.Elapsed.TotalSeconds - startTime) * 1000;
                            stats.FrontierBytes = Math.Max(stats.FrontierBytes, geometry.FrontierBytes);
                            expanded += geometry.GeometryPrefixes;
                            if (hit != null) Accept(hit.Plan.Steps);
                        }
                        var left = startTime + budget - clock.Elapsed.TotalSeconds;
                        if (options.EnableHybridAStar && left > 0 && !Stop())
                        {
                            stats.HybridLanes = 1;
                            var online = new HybridAStarSearch().Search(segment, ForSegment(left), token, revision, expected);
                            if (online.Diagnostics is { } sub)
                            {
                                stats.FrontierBytes = Math.Max(stats.FrontierBytes, sub.FrontierBytes);
                                stats.MemoryLimited |= sub.MemoryLimited;
                            }
                            expanded += online.Expanded;
                            foreach (var hit in online.Candidates.Where(c => c.Plan.PredictedTier == goal.Tier)
                                .OrderBy(c => c.Plan.MaterialCost?.Added).Take(width))
                                Accept(hit.Plan.Steps);
                        }
                    }
                    next.AddRange(branch.Children);
                    if (quick && results.Count != 0) return;
                }
                if (next.Count == 0) break;
                beam = next.OrderBy(n => n.Cost).ThenBy(n => n.Pending.Length)
                    .ThenByDescending(n => n.State.Brew!.Health).Take(quick ? 1 : width).ToList();
            }
        }
        if (round == 0)
            foreach (var path in baseline)
            {
                if (Stop() || results.Count != 0) break;
                Visit(path);
            }
        quick = false;
        if (round == 0 && results.Count == 0 && !Expired()) Visit(baseline[0]);
        var startIndex = frontier.Cursor;
        for (int k = 0; k < ranked.Length && !Expired(); k++)
        {
            var index = (startIndex + k) % ranked.Length;
            Visit(ranked[index]);
            frontier.Cursor = (index + 1) % ranked.Length;
            if (results.Count >= 32 + round * 16) break;
        }
        results.Sort((a, b) => {
            var cost = Nullable.Compare(a.Plan.MaterialCost?.Added, b.Plan.MaterialCost?.Added);
            return spec.Auto && cost != 0 ? cost : CandidateVerification.Compare(a, b);
        });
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
