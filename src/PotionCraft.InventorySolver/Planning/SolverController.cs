using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Integrations;
using PotionCraftInventorySolver.Snapshotting;
using PotionCraftInventorySolver.UI;

namespace PotionCraftInventorySolver.Planning;

internal sealed partial class SolverController : IDisposable
{
    private readonly RecipeMapExtractor _map = new RecipeMapExtractor();
    private readonly GameSnapshotReader _reader;
    private readonly SearchSession _session;
    private readonly Stopwatch _elapsed = new Stopwatch();
    private readonly Action<string> _log;
    private InventoryPanel? _panel;
    private SearchRequest? _published;
    private long _checkedSequence;
    private int _round, _segment, _stalledSegments;
    private long _lastExpanded;
    private bool _searching;
    private CompletedSearch? _preview;
    private SearchBudget _budget = new SearchBudget();
    private SearchConvergence _convergence = new SearchConvergence();
    private long _lastProgress;
    private string _checkpointNote = "";
    private CompletedSearch? _fallback;
    private string _preparing = "";
    private string _publishedDetail = "";
    private string _publishedTechDetail = "";
    private SolverStatus _publishedStatus;
    private bool _stockWarning;
    private IReadOnlyList<PlanAlternative> _choices = Array.Empty<PlanAlternative>();
    private string _bonusNotice = "";
    private int _choice;
    private WorldSnapshot? _preparedWorld;
    private Task? _prepareWorld;

    public SolverController(GameSnapshotReader reader, Action<string> log, ExactGrindAssist grind)
    {
        _reader = reader; _log = log; _grind = grind;
        _session = new SearchSession(useRouteLibrary: true);
    }
    public void Attach(InventoryPanel? panel)
    {
        if (_panel == panel) return;
        StopAutoBrew("面板已关闭");
        EndProbe();
        _searching = false; _fallback = null;
        _session.Cancel(); _published = null; _preview = null; _panel = panel; _round = 0; _preparing = "";
        if (panel == null) return;
        panel.SolveRequested = () => Start(false);
        panel.ReplayRequested = LoadReplay;
        panel.ContinueRequested = () => Start(true);
        panel.AlternativeRequested = ChoosePlan;
        panel.AutoBrewRequested = ToggleAutoBrew;
        panel.CancelRequested = () =>
        {
            if (KeepPreview()) return;
            _searching = false; _fallback = null; _session.Stop();
            panel.SetSolverStatus(SolverStatus.Cancelled, "已取消，可在锅和库存不变时继续搜索。");
        };
        panel.SelectionChanged = () => { StopAutoBrew("目标或选项已变化"); EndProbe(); _searching = false; _fallback = _preview = null; _session.Cancel(); _published = null; _round = 0; };
    }

    public void Tick(GameSnapshot snapshot)
    {
        _map.Tick(snapshot, AutoBrewActive);
        var world = _map.World;
        _panel?.SetMapWorld(world);
        if (world != null && !ReferenceEquals(world, _preparedWorld) && (_prepareWorld == null || _prepareWorld.IsCompleted))
        {
            _preparedWorld = world;
            _log($"[Ingredients] base={snapshot.BaseId} registered={world.Ingredients.Count} sampledWithoutCache={world.Ingredients.Count(i => i.NativePoints != null)}");
            _prepareWorld = Task.Run(() =>
            {
                try { world.PrepareStaticGeometry(); }
                catch (Exception ex) { _log("Background map preparation failed: " + ex.GetBaseException().Message); }
            });
        }
        if (_panel == null)
        {
            try { _session.Poll(); } catch (Exception ex) { _log("Retired search failed: " + ex.GetBaseException().Message); }
            return;
        }
        if (snapshot.Sequence != _checkedSequence)
        {
            _checkedSequence = snapshot.Sequence;
            var active = _session.ActiveRequest;
            if (active != null && !Matches(snapshot, active))
            {
                _searching = false; _fallback = _preview = null; _session.Cancel(); _panel.SetSolverStatus(SolverStatus.Stale, "搜索期间锅、库存、订单、选项或目标已变化；旧结果已丢弃，请停手后重算。");
            }
            else if (!_session.IsRunning && _session.RetainedRequest is { } retained && !Matches(snapshot, retained))
                _session.Cancel(); // Invalidate idle search memory without erasing read-only brewing guidance.
            if (_published != null)
            {
                var flight = _brewDriver?.IngredientInFlight == true ? _brewIndex : -1;
                if (!PlanStillValid(snapshot, _published, _panel.Plan, out var reason, flight))
                { StopAutoBrew(reason); _panel.InvalidatePlan(reason); _published = null; }
                else if (reason.Length > 0)
                { _stockWarning = true; _panel.SetSolverStatus(_publishedStatus, _publishedDetail + "\n" + reason, _publishedTechDetail); }
                else if (_stockWarning)
                { _stockWarning = false; _panel.SetSolverStatus(_publishedStatus, _publishedDetail, _publishedTechDetail); }
            }
        }
        try
        {
            if (_searching && _panel.HasCheckedSteps) KeepPreview();
            var completed = _session.Poll();
            if (_searching && completed != null) Publish(completed);
            else if (_searching && _session.PollFirst() is { } early) Preview(early);
            else if (_searching && !_session.IsRunning && _session.DeadlineReached)
            {
                if (KeepPreview()) return;
                _searching = false;
                if (_fallback != null) Publish(_fallback, final: true);
                else _panel.SetSolverStatus(SolverStatus.BudgetExhausted, $"已达 {_budget.Seconds} 秒上限，可继续搜索。");
            }
        }
        catch (Exception ex)
        {
            _searching = false; _fallback = null; _session.Cancel(); _panel.SetSolverStatus(SolverStatus.Unavailable, "后台搜索失败：" + ex.GetBaseException().Message);
            _log("Search failed: " + ex);
        }
        if (_searching && _session.ActiveRequest != null && _session.IsRunning)
        {
            if (_elapsed.ElapsedMilliseconds - _lastProgress >= 100)
            {
                _lastProgress = _elapsed.ElapsedMilliseconds;
                var seconds = _elapsed.Elapsed.TotalSeconds;
                if (_preview != null)
                    _panel.SetSolverStatus(SolverStatus.Calculating, $"方案已复核，可立即执行。正在优化 · {seconds:F1} 秒",
                        _publishedTechDetail, verifiedPreview: true);
                else _panel.SetSolverStatus(SolverStatus.Calculating,
                    $"第 {_segment} 段  ·  {seconds:F1} / {_budget.Seconds} 秒  ·  状态预算 {_budget.MemoryMiB} MiB" +
                    _checkpointNote + "\n搜索中请保持锅和背包不变，可随时取消。");
                _panel.SetSearchProgress(seconds / _budget.Seconds);
            }
        }
        else if (_map.World == null && _preparing != _map.Status && _published == null)
        { _preparing = _map.Status; _panel.SetSolverStatus(SolverStatus.Unavailable, _preparing); }
    }

    private void Start(bool more)
    {
        var panel = _panel; if (panel == null) return;
        StopAutoBrew("已开始重新求解");
        EndProbe();
        _elapsed.Restart();
        var snapshot = _reader.Capture(); panel.SetSnapshot(snapshot);
        var target = panel.SelectedTarget;
        if (target == null) { panel.SetSolverStatus(SolverStatus.Unavailable, "请先选择目标。"); return; }
        if (!TryPanelRequest(snapshot, target, panel, out var request, out var reason,
                more && _session.RetainedRequest?.RainbowCap == RainbowCapMode.Plain))
        { panel.SetSolverStatus(SolverStatus.Unsupported, reason); return; }
        _round = more ? Math.Min(_round + 1, 3) : 0;
        _budget = panel.Budget;
        _convergence = new SearchConvergence();
        _segment = 1; _lastProgress = -100; _checkpointNote = ""; _fallback = _preview = null;
        _lastExpanded = -1; _stalledSegments = 0;
        _session.SetDeadline(_budget.Seconds - _elapsed.Elapsed.TotalSeconds);
        var options = _budget.Options(_round, _elapsed.Elapsed.TotalSeconds, request);
        var resumed = more && _session.TryContinue(request!, options);
        if (!resumed) { panel.ClearPlan(); _session.Start(request!, options); _published = null; }
        _searching = true;
        panel.SetSearchProgress(0);
        panel.SetSolverStatus(SolverStatus.Calculating, (resumed ? "继续搜索" : "正在规划") +
            $"  ·  最多 {_budget.Seconds} 秒  ·  状态预算 {_budget.MemoryMiB} MiB");
        _log("Search started: target=" + target.Id + ", base=" + snapshot.BaseId + ", map=" + request!.World.Map.Version +
            ", budget=" + _budget.Seconds + "s, segmented=" + _budget.Segmented + ", memoryMiB=" + _budget.MemoryMiB + ", respectOrder=" + panel.RespectOrder +
            ", minerals=" + panel.AllowMinerals + ", rainbow=" + request.RainbowCap + ", salts=" + request.AllowRotationSalts + ", vortex=" + panel.AllowVortex + ", safeOnly=" + panel.SafeOnly + ", maxTier=" + panel.MaxTargetTier +
            ", hybrid=" + _budget.EnableHybridAStar + ", exactSkirts=" + request.ExactSkirts);
    }

    private bool TryPanelRequest(GameSnapshot snapshot, EffectTarget target, InventoryPanel panel,
        out SearchRequest? request, out string reason, bool plainRainbowFallback, EffectGoal[]? replayGoals = null) =>
        _map.TryCreateRequest(panel.FilterForSearch(snapshot), target, panel.RespectOrder, panel.AllowRotationSalts, panel.AllowVortex,
            out request, out reason, panel.Optimization, panel.SelectedBonuses,
            replayGoals == null ? panel.MaxTargetTier : replayGoals[0].Tier,
            replayGoals == null ? panel.CompoundGoals : replayGoals.Length > 1 ? replayGoals : Array.Empty<EffectGoal>(),
            panel.SafeOnly, true, panel.AllowSaltedRainbowCap, plainRainbowFallback, panel.ExactSkirts);

    private bool Matches(GameSnapshot snapshot, SearchRequest request)
    {
        var target = _panel?.SelectedTarget;
        return target != null &&
            TryPanelRequest(snapshot, target, _panel!, out var current, out _, request.RainbowCap == RainbowCapMode.Plain) &&
            current!.Revision == request.Revision;
    }
    private void Preview(CompletedSearch early)
    {
        var panel = _panel!;
        if (_preview != null || panel.Plan != null) return;
        var fresh = _reader.Capture();
        if (!Matches(fresh, early.Request)) return;
        var validation = early.Outcome.ValidationRequest!;
        var candidate = early.Outcome.Candidates[0];
        if (!new OrderConstraints(validation.Snapshot.Order, validation.RespectOrder)
                .Accepts(validation, candidate.Plan.Steps, candidate.Plan.PredictedTier) ||
            candidate.Plan.PredictedTier != RecipeMapExtractor.VerifyNative(candidate, validation) ||
            !RecipeMapExtractor.VerifyOrder(candidate, validation)) return;
        panel.SetSnapshot(fresh);
        _choices = PlanAlternative.Select(early.Outcome.Candidates, early.Request.SafeOnly);
        _published = early.Request; _preview = early;
        _bonusNotice = "";
        _publishedTechDetail = $"首个方案已复核 · {_elapsed.Elapsed.TotalSeconds:F3} 秒";
        _log("[Search] " + _publishedTechDetail);
        ShowChoice(panel, early.Request, 0);
        _lastProgress = -100;
    }

    private bool KeepPreview()
    {
        if (_preview == null || _panel == null || _preview.Request != _published ||
            _panel.Plan != _preview.Outcome.Candidates[0].Plan) return false;
        _searching = false; _fallback = _preview = null;
        _session.Cancel();
        _panel.SetSolverStatus(_publishedStatus, _publishedDetail, _publishedTechDetail);
        return true;
    }

    private void Publish(CompletedSearch completed, bool final = false)
    {
        _searching = false;
        var panel = _panel!; var fresh = _reader.Capture(); panel.SetSnapshot(fresh);
        if (!Matches(fresh, completed.Request))
        { panel.SetSolverStatus(SolverStatus.Stale, "发布前的实时快照已变化，已拒绝过期候选。"); return; }
        var result = completed.Outcome;
        var validation = result.ValidationRequest ?? completed.Request;
        var verification = Stopwatch.StartNew();
        var approved = new List<SearchCandidate>();
        var previous = _preview?.Request == completed.Request ? _preview.Outcome.Candidates[0] : null;
        _preview = null;
        var constraints = new OrderConstraints(validation.Snapshot.Order, validation.RespectOrder);
        foreach (var candidate in result.Candidates)
        {
            // Give the best candidate a native check even at the end of a slice.
            if (verification.ElapsedMilliseconds >= 80 && approved.Count > 0) break;
            if (constraints.Accepts(validation, candidate.Plan.Steps, candidate.Plan.PredictedTier) &&
                candidate.Plan.PredictedTier == RecipeMapExtractor.VerifyNative(candidate, validation) &&
                RecipeMapExtractor.VerifyOrder(candidate, validation)) approved.Add(candidate);
        }
        // Prefer the worker's final interval certificate on ties, but never
        // lose a verified first solution when refinement produces no improvement.
        if (previous != null && !approved.Contains(previous)) approved.Add(previous);
        var choices = PlanAlternative.Select(approved, completed.Request.SafeOnly);
        var verified = choices.FirstOrDefault();
        var statsNow = result.Diagnostics;
        if (statsNow != null)
        {
            if (statsNow.LibraryAttempts + statsNow.LibraryDonors > 0)
                _log($"[Search] route library accepted={statsNow.LibraryAccepted}/{statsNow.LibraryAttempts} donors={statsNow.LibraryDonors} joins={statsNow.LibraryWins}/{statsNow.LibraryJoins}");
            if (statsNow.TravelTrials > 0)
                _log($"[Search] travel arrivals={statsNow.TravelArrivals}/{statsNow.TravelTrials}");
            _checkpointNote = $"  ·  上段约 {statsNow.FrontierBytes / 1048576.0:F1} MiB" +
                (statsNow.MemoryLimited ? "（已限流）" : "");
            _log($"[Search] segment={_segment}, retainedEstimate={statsNow.FrontierBytes}, capped={statsNow.MemoryLimited}, resumedStates={statsNow.CheckpointStates}, workers={statsNow.PeakWorkers}/{statsNow.WorkerBudget}, lanes={statsNow.SearchLanes}, geometry={statsNow.GeometryLanes}, hybrid={statsNow.HybridLanes}");
            if (completed.Request.AllowVortex)
                _log($"[Vortex] full={statsNow.VortexSimulations}, cached={statsNow.VortexCacheHits}, pruned={statsNow.VortexPruned}");
            if (statsNow.GeometryMilliseconds > 0)
                _log(FormattableString.Invariant($"[Geometry] ms={statsNow.GeometryMilliseconds:F2} solved={statsNow.GeometrySolved} timeout={statsNow.GeometryTimedOut} depth={statsNow.GeometryDepth} joins={statsNow.GeometryIntersections} replays={statsNow.GeometryReplays} frontOffers={statsNow.JoinOffers} frontHits={statsNow.JoinHits} bestRayGap={statsNow.BestRayGap:F2} maxStalled={statsNow.StagnantLayers} bounds={statsNow.BoundPrunes} envelopes={statsNow.EnvelopePrunes} vortexTargets={statsNow.VortexTargets} vortexVerified={statsNow.VortexArrivals} landings={statsNow.BeamLandings} repeats={statsNow.RepeatedLandings} skipped={statsNow.SkippedLandings}"));
            if (verified != null)
                _log(FormattableString.Invariant($"[Search] approved tier={verified.Plan.PredictedTier} cost={(verified.Plan.MaterialCost == null ? "?" : RecipePricing.Number(verified.Plan.MaterialCost.Added, panel.UseV3))} unit={(panel.UseV3 ? "V3" : "gold")} ingredients={verified.Plan.IngredientCount} minimumHealth={verified.Plan.MinimumHealth:F4}"));
        }
        var rejected = verified == null && result.Candidates.Count > 0;
        var retryWithoutLibrary = rejected && !final && _session.RejectSkirtLibrary(completed);
        var status = verified != null ? PlanSummary.Status(verified.Plan) : result.Status;
        // An exhausted state space can answer in less than one frame. Do not
        // relaunch identical searches for the full five minutes in that case.
        _stalledSegments = result.Seconds < .15 && result.Expanded == _lastExpanded ? _stalledSegments + 1 : 0;
        _lastExpanded = result.Expanded;
        var advance = !final && !_session.DeadlineReached && (retryWithoutLibrary
            ? _budget.Seconds - _elapsed.Elapsed.TotalSeconds >= .32
            : _stalledSegments < 3 && _budget.ShouldAdvance(_elapsed.Elapsed.TotalSeconds, status, rejected, statsNow?.DeferredEdges ?? 0,
                statsNow?.GeometryTimedOut==true, validation.ExactSkirts > 0 && verified?.Plan.SaltGrains > 0));
        if (advance && _convergence.Observe(_budget, validation, verified?.Plan, _elapsed.Elapsed.TotalSeconds))
        {
            _checkpointNote += "  ·  " + _convergence.Reason;
            _log("[Search] " + _convergence.Reason);
            advance = false;
        }
        // Only spend the last slice on unsalted caps when no verified route exists.
        // Start a separate frontier without changing the original click deadline.
        if (!final && verified == null && _fallback == null && completed.Request.ExactSkirts == 0 &&
            completed.Request.RainbowCap == RainbowCapMode.Avoid &&
            SearchPolicy.TryPlainCapInRemainingTime(_budget, _elapsed.Elapsed.TotalSeconds, advance) &&
            fresh.Inventory.Any(i => i.Id == SearchPolicy.RainbowCapId && i.Count > 0) &&
            panel.SelectedTarget is { } target &&
            TryPanelRequest(fresh, target, panel, out var plain, out _, true) && plain?.RainbowCap == RainbowCapMode.Plain)
        {
            _round = 0; _segment++; _lastExpanded = -1; _stalledSegments = 0;
            _checkpointNote = "  ·  尝试无盐彩虹盖备选";
            _session.Start(plain, _budget.Options(_round, _elapsed.Elapsed.TotalSeconds, plain));
            _searching = true;
            return;
        }
        if (advance)
        {
            var next = retryWithoutLibrary ? 0 : Math.Min(_round + 1, 3);
            if (_session.TryContinue(completed.Request, _budget.Options(next, _elapsed.Elapsed.TotalSeconds, completed.Request)))
            {
                if (retryWithoutLibrary)
                {
                    _lastExpanded = -1; _stalledSegments = 0;
                    _checkpointNote = "  ·  库中方案未通过原版复核，正在重新搜索";
                    _log("[Search] Native verification rejected all skirt library candidates. Restarting without the library or its bound.");
                }
                if (verified != null)
                {
                    _fallback = completed;
                    if (!verified.Plan.IsFallback)
                    {
                        // Let the player start now. Further segments optimize the
                        // same isolated frontier; changing the pot cancels them.
                        _choices = choices;
                        _published = completed.Request;
                        _preview = new CompletedSearch(completed.Request, new SearchOutcome(status, result.Detail,
                            new[] { verified.Candidate }, result.Expanded, result.Depth, result.Seconds,
                            validationRequest: validation));
                        if (completed.Request.ExactSkirts > 0) _fallback = _preview;
                        _publishedTechDetail = $"第 {_segment} 段已复核 · {_elapsed.Elapsed.TotalSeconds:F2} 秒";
                        ShowChoice(panel, completed.Request, 0);
                    }
                }
                _round = next; _segment++; _searching = true;
                return;
            }
        }
        if (verified == null && _fallback != null && !ReferenceEquals(completed, _fallback))
        {
            var saved = _fallback; _fallback = null; Publish(saved, final: true); return;
        }
        _fallback = null;
        _choices = choices;
        _choice = 0;
        if (verified != null)
        {
            _published = completed.Request;
            _bonusNotice = completed.Request.SelectedBonuses.Count > 0 && completed.Request.RespectOrder
                ? "满足已选加分要求。" : "";
            _publishedTechDetail = string.Format(CultureInfo.InvariantCulture,
                "原版曲线已复核 · {0:F2} 秒 · {1} 次扩展 · {2} 段", _elapsed.Elapsed.TotalSeconds, result.Expanded, _segment) + _checkpointNote;
            ShowChoice(panel, completed.Request, 0);
        }
        else
        {
            panel.SetAlternatives(_choices, 0);
            var message = result.Detail;
            if (rejected) message = "候选方案未通过原版路径或订单复核，可继续搜索。";
            else if (result.Status == SolverStatus.BudgetExhausted)
            {
                var nextStep = _stalledSegments >= 3 ? "连续多段没有新进展，已暂停。" :
                    statsNow?.MemoryLimited == true ? "已达到状态预算，可增加内存或继续搜索。" :
                    "可点「继续」扩大搜索范围。";
                if (!_budget.EnableHybridAStar)
                    nextStep += "也可在设置勾选「同时启用原版 Hybrid A*」。";
                else if (!completed.Request.AllowVortex && completed.Request.World.Map.Vortexes.Count > 0)
                    nextStep += "也可以勾选「允许漩涡」。";
                message = $"已搜 {_segment} 段，耗时 {_elapsed.Elapsed.TotalSeconds:F1} 秒。{nextStep}";
            }
            panel.SetSolverStatus(rejected ? SolverStatus.BudgetExhausted : result.Status, message,
                (message == result.Detail ? "" : result.Detail) + _checkpointNote);
        }
        _log(string.Format(CultureInfo.InvariantCulture,
            "Search finished: {0}, total={1:F3}s, segments={2}, lastSegment={3:F3}s, expanded={4}, layer={5}, {6}",
            result.Status, _elapsed.Elapsed.TotalSeconds, _segment, result.Seconds, result.Expanded, result.Depth, result.Detail));
        if (result.Diagnostics is { HybridLanes: > 0 } stats)
            _log(string.Format(CultureInfo.InvariantCulture,
                "Hybrid A*: flow={0:F2}ms/{1}cells/{2}seeds, nodes={3}/{4}, deduplicated={5}, peakOpen={6}, templates={7}, polish={8}, weights={9}, firstCandidate={10:F4}s, firstGoal={11:F4}s, flowComplete={12}",
                stats.PotentialMilliseconds, stats.PotentialCells, stats.PotentialSeeds, stats.ExpandedNodes, stats.GeneratedNodes,
                stats.DeduplicatedNodes, stats.OpenHighWater, stats.Templates, stats.PolishRuns, stats.WeightChanges,
                stats.FirstCandidateSeconds, stats.FirstGoalSeconds, stats.PotentialComplete));
    }

    private void ChoosePlan(int index)
    {
        if (AutoBrewActive) return;
        var panel = _panel;
        var request = _published;
        if (panel == null || request == null || _session.IsRunning || index < 0 || index >= _choices.Count ||
            index == _choice || _choice >= _choices.Count || panel.Plan != _choices[_choice].Plan) return;
        var snapshot = _reader.Capture();
        if (!Matches(snapshot, request))
        {
            panel.ShowNotice("锅内状态或库存已变化，切换前请重新求解。");
            return;
        }
        panel.SetSnapshot(snapshot);
        ShowChoice(panel, request, index);
    }

    private void ShowChoice(InventoryPanel panel, SearchRequest request, int index, int completed = 0,
        BrewFramePlan? recoveryFrames = null)
    {
        _choice = index;
        var plan = _choices[index].Plan;
        var frames = recoveryFrames ?? BrewFramePlan.Analyze(request, plan);
        panel.SetPlan(plan, request.PricingSnapshot, completed, frames);
        panel.SetAlternatives(_choices, index);
        _publishedStatus = PlanSummary.Status(plan);
        _stockWarning = false;
        var salt = plan.SaltGrains > 0 ? $" · 盐 {plan.SaltGrains} 粒" : " · 无盐";
        if (request.ExactSkirts > 0)
        {
            var previousSalt = request.Snapshot.Brew!.UsedComponents.Where(i => i.Category == "Salt").Sum(i => i.Count);
            salt = $" · 整锅幻影裙 {request.ExactSkirts} 份，盐共 {previousSalt + plan.SaltGrains} 粒";
            if (recoveryFrames == null && request.AtKnownSaltFloor(plan)) salt += "（该份数理论最低）";
        }
        var vortex = _choices[index].Vortex ? " · 含漩涡" : "";
        _publishedDetail = (request.SafeOnly ? "" : "允许冒险，未检查操作误差。") + _bonusNotice + PlanSummary.Describe(plan) +
            (plan.IsFallback ? "，可继续搜索。" : "。") +
            $"新增 {plan.IngredientCount} 件 / {_choices[index].Kinds} 种{salt}{vortex} · 最低生命 {plan.MinimumHealth:P0}。";
        if (frames.HasLocks)
        {
            _publishedDetail += $" 危险步骤已标记，自动执行时锁 {frames.Rate} 帧。";
            if (!frames.Verified) _publishedDetail += " 局部锁帧回放仍有风险。";
            else if (frames.FailedRate > 0) _publishedDetail += $" 回放在 {frames.FailedRate} 帧时出现偏差。";
        }
        else if (Enumerable.Range(0, plan.Steps.Count).Any(frames.IsCritical))
            _publishedDetail += " 极限血量步骤未找到通过的帧率。";
        if (plan.GrindCertificate is { } proof)
            _publishedDetail += proof.HasNarrowStep ? " 含极窄容错步骤。" :
                proof.OperationalWidth >= 1 ? " 研磨可用硬限位。" :
                " 最窄研磨区间 " + (proof.OperationalWidth * 100).ToString("F1", CultureInfo.InvariantCulture) + "%。";
        panel.SetSolverStatus(_publishedStatus, _publishedDetail, _publishedTechDetail);
    }

    private bool PlanStillValid(GameSnapshot current, SearchRequest initial, RecipePlan? plan, out string reason, int inTransitIndex = -1)
    {
        reason = "计划上下文已变化，请重新求解。";
        if (plan == null || !current.IsReady || current.Brew == null || current.BaseId != initial.Snapshot.BaseId ||
            _panel?.SelectedTarget?.Id != initial.Target.Id || _map.World?.Map.Version != initial.World.Map.Version ||
            _panel.RespectOrder != initial.RespectOrder || _panel.ExactSkirts != initial.ExactSkirts ||
            !initial.MatchesSaltSettings(_panel.AllowRotationSalts, _panel.AllowSaltedRainbowCap) ||
            _panel.AllowVortex != initial.AllowVortex || _panel.SafeOnly != initial.SafeOnly ||
            _panel.MaxTargetTier != initial.MaxTargetTier) return false;
        return PlanExecutionGuard.IsConsistent(current, initial.Snapshot, plan, initial.Target.EffectId, initial.RespectOrder, out reason, inTransitIndex);
    }
    public void Dispose() { StopAutoBrew("模组已关闭"); EndProbe(); _session.Dispose(); _map.Reset(); _panel = null; }
}
