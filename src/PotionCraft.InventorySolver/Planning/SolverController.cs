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
    private readonly LearnedRouteStore _routes;
    private readonly bool _freezeLearning;
    private Task _routeIo;
    private readonly Stopwatch _elapsed = new Stopwatch();
    private readonly Action<string> _log;
    private InventoryPanel? _panel;
    private SearchRequest? _published;
    private long _checkedSequence;
    private int _round;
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

    public SolverController(GameSnapshotReader reader, Action<string> log, string routeFile, ExactGrindAssist grind)
    {
        _reader = reader; _log = log; _grind = grind;
        _freezeLearning = System.IO.File.Exists(System.IO.Path.ChangeExtension(routeFile, ".probes"));
        _routes = new LearnedRouteStore(routeFile);
        _session = new SearchSession(_routes.Routes);
        _routeIo = Task.Run(() =>
        {
            try
            {
                var watch = Stopwatch.StartNew();
                _routes.Load();
                watch.Stop();
                log(FormattableString.Invariant($"[Physics] library rows={_routes.Routes.Count} load_ms={watch.Elapsed.TotalMilliseconds:F3}"));
                LoadProbes(routeFile);
            }
            catch (Exception ex) { log("Recipe route library unavailable: " + ex.GetBaseException().Message); }
        });
    }
    public void Attach(InventoryPanel? panel)
    {
        if (_panel == panel) return;
        StopAutoBrew("面板已关闭");
        EndProbe();
        _session.Cancel(); _published = null; _panel = panel; _round = 0; _preparing = "";
        if (panel == null) return;
        panel.SolveRequested = () => Start(false);
        panel.ContinueRequested = () => Start(true);
        panel.AlternativeRequested = ChoosePlan;
        panel.AutoBrewRequested = ToggleAutoBrew;
        panel.CancelRequested = () => { _session.Stop(); panel.SetSolverStatus(SolverStatus.Cancelled, "已请求停止；任务退出后保留当前快照的搜索进度，可继续搜索。"); };
        panel.SelectionChanged = () => { StopAutoBrew("目标或选项已变化"); EndProbe(); _session.Cancel(); _published = null; _round = 0; };
    }

    public void Tick(GameSnapshot snapshot)
    {
        _map.Tick(snapshot);
        var world = _map.World;
        _panel?.SetMapWorld(world);
        if (world != null && !ReferenceEquals(world, _preparedWorld) && (_prepareWorld == null || _prepareWorld.IsCompleted))
        {
            _preparedWorld = world;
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
                _session.Cancel(); _panel.SetSolverStatus(SolverStatus.Stale, "搜索期间锅、库存、订单、选项或目标已变化；旧结果已丢弃，请停手后重算。");
            }
            else if (!_session.IsRunning && _session.RetainedRequest is { } retained && !Matches(snapshot, retained))
                _session.Cancel(); // Invalidate idle search memory without erasing read-only brewing guidance.
            if (_published != null)
            {
                if (!PlanStillValid(snapshot, _published, _panel.Plan, out var reason))
                { StopAutoBrew(reason); _panel.InvalidatePlan(reason); _published = null; }
                else if (reason.Length > 0)
                { _stockWarning = true; _panel.SetSolverStatus(_publishedStatus, _publishedDetail + "\n" + reason, _publishedTechDetail); }
                else if (_stockWarning)
                { _stockWarning = false; _panel.SetSolverStatus(_publishedStatus, _publishedDetail, _publishedTechDetail); }
            }
        }
        try
        {
            var completed = _session.Poll();
            if (completed != null) Publish(completed);
        }
        catch (Exception ex)
        {
            _session.Cancel(); _panel.SetSolverStatus(SolverStatus.Unavailable, "后台搜索失败：" + ex.GetBaseException().Message);
            _log("Search failed: " + ex);
        }
        if (_session.ActiveRequest != null && _session.IsRunning)
            _panel.SetSolverStatus(SolverStatus.Calculating, "第 " + (_round + 1) + " 轮 · " + _elapsed.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) +
                " 秒；搜索期间请保持锅和背包不变。可取消。");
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
        if (!_map.TryCreateRequest(snapshot, target, panel.RespectOrder, panel.AllowRotationSalts, panel.AllowVortex, out var request, out var reason, panel.Optimization, panel.SelectedBonuses, panel.MaxTargetTier, panel.CompoundGoals))
        { panel.SetSolverStatus(SolverStatus.Unsupported, reason); return; }
        _round = more ? Math.Min(_round + 1, 3) : 0;
        var options = _round == 0 ? new SearchOptions(Math.Max(0, 1.65 - _elapsed.Elapsed.TotalSeconds)) :
            new SearchOptions(_round == 1 ? 8 : 15, _round == 1 ? 192 : 384, _round == 1 ? 18 : 24);
        var resumed = more && _session.TryContinue(request!, options);
        if (!resumed) { panel.ClearPlan(); _session.Start(request!, options); _published = null; }
        panel.SetSolverStatus(SolverStatus.Calculating, "后台避障势场 + Anytime Hybrid A*；本轮预算 " + options.BudgetSeconds +
            (resumed ? " 秒。沿用前沿、访问表和最佳候选，从上轮进度继续。" : " 秒。已建立当前快照的新搜索上下文。"));
        _log("Search started: target=" + target.Id + ", base=" + snapshot.BaseId + ", map=" + request!.World.Map.Version +
            ", budget=" + options.BudgetSeconds + "s, respectOrder=" + panel.RespectOrder +
            ", salts=" + panel.AllowRotationSalts + ", vortex=" + panel.AllowVortex + ", maxTier=" + panel.MaxTargetTier);
    }

    private bool Matches(GameSnapshot snapshot, SearchRequest request)
    {
        var target = _panel?.SelectedTarget;
        return target != null &&
            _map.TryCreateRequest(snapshot, target, _panel!.RespectOrder, _panel.AllowRotationSalts, _panel.AllowVortex, out var current, out _, _panel.Optimization, _panel.SelectedBonuses, _panel.MaxTargetTier, _panel.CompoundGoals) &&
            current!.Revision == request.Revision;
    }
    private void Publish(CompletedSearch completed)
    {
        var panel = _panel!; var fresh = _reader.Capture(); panel.SetSnapshot(fresh);
        if (!Matches(fresh, completed.Request))
        { panel.SetSolverStatus(SolverStatus.Stale, "发布前的实时快照已变化，已拒绝过期候选。"); return; }
        var result = completed.Outcome;
        var validation = result.ValidationRequest ?? completed.Request;
        bool Expired() => _round == 0 && _elapsed.Elapsed.TotalSeconds >= 1.95;
        var approved = new List<SearchCandidate>();
        var constraints = new OrderConstraints(validation.Snapshot.Order, validation.RespectOrder);
        foreach (var candidate in result.Candidates)
        {
            if (Expired()) break;
            if (constraints.Accepts(validation, candidate.Plan.Steps, candidate.Plan.PredictedTier) &&
                candidate.Plan.PredictedTier == RecipeMapExtractor.VerifyNative(candidate, validation) &&
                RecipeMapExtractor.VerifyOrder(candidate, validation)) approved.Add(candidate);
        }
        _choices = PlanAlternative.Select(approved);
        _choice = 0;
        if (Expired() && (_choices.Count == 0 || _elapsed.Elapsed.TotalSeconds >= 2))
        {
            _choices = Array.Empty<PlanAlternative>();
            panel.SetAlternatives(_choices, 0);
            panel.SetSolverStatus(SolverStatus.BudgetExhausted, "本轮在两秒期限内未完成全部复核。");
            return;
        }
        var verified = _choices.FirstOrDefault();
        if (verified != null)
        {
            // Capture only native-approved immutable data, never Unity objects.
            var choices = CandidateVerification.Frontier(approved, c => c.Plan.PredictedTier, _ => true);
            if (validation.Compound == null && !_freezeLearning && RecipeRouteLibrary.IsFreshPot(validation))
                _routeIo = _routeIo.ContinueWith(_ =>
                {
                    try { _routes.Learn(validation, choices); }
                    catch (Exception ex) { _log("Local recipe save failed: " + ex.GetBaseException().Message); }
                }, TaskScheduler.Default);
            _published = completed.Request;
            _bonusNotice = completed.Request.SelectedBonuses.Count > 0 && completed.Request.RespectOrder
                ? "满足已选加分要求。" : "";
            _publishedTechDetail = string.Format(CultureInfo.InvariantCulture,
                "原版曲线已复核 · {0:F2} 秒 / {1} 段扩展", _elapsed.Elapsed.TotalSeconds, result.Expanded);
            ShowChoice(panel, completed.Request, 0);
        }
        else
        {
            panel.SetAlternatives(_choices, 0);
            panel.SetSolverStatus(result.Candidates.Count > 0 ? SolverStatus.Unavailable : result.Status,
                result.Candidates.Count > 0 ? "未找到通过原版曲线及订单要求复核的方案。" : result.Detail);
        }
        _log(string.Format(CultureInfo.InvariantCulture, "Search finished: {0}; {1:F3}s, segments={2}, layer={3}; {4}", result.Status, result.Seconds, result.Expanded, result.Depth, result.Detail));
        if (result.Diagnostics is { } stats)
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

    private void ShowChoice(InventoryPanel panel, SearchRequest request, int index)
    {
        _choice = index;
        var plan = _choices[index].Plan;
        panel.SetPlan(plan, request.Snapshot, compact: _choices.Count == 1);
        panel.SetAlternatives(_choices, index);
        _publishedStatus = PlanSummary.Status(plan);
        _stockWarning = false;
        var salt = plan.SaltGrains > 0 ? $" · 盐 {plan.SaltGrains} 粒" : " · 无盐";
        var vortex = _choices[index].Vortex ? " · 含漩涡" : "";
        _publishedDetail = _bonusNotice + PlanSummary.Describe(plan) +
            (plan.IsFallback ? "，可继续搜索。" : "。") +
            $"新增 {plan.IngredientCount} 件 / {_choices[index].Kinds} 种{salt}{vortex} · 最低生命 {plan.MinimumHealth:P0}。";
        if (plan.GrindCertificate is { } proof)
            _publishedDetail += proof.HasNarrowStep ? " 含极窄容错步骤。" :
                proof.OperationalWidth >= 1 ? " 研磨可用硬限位。" :
                " 最窄研磨区间 " + (proof.OperationalWidth * 100).ToString("F1", CultureInfo.InvariantCulture) + "%。";
        panel.SetSolverStatus(_publishedStatus, _publishedDetail, _publishedTechDetail);
    }

    private bool PlanStillValid(GameSnapshot current, SearchRequest initial, RecipePlan? plan, out string reason)
    {
        reason = "计划上下文已变化，请重新求解。";
        if (plan == null || !current.IsReady || current.Brew == null || current.BaseId != initial.Snapshot.BaseId ||
            _panel?.SelectedTarget?.Id != initial.Target.Id || _map.World?.Map.Version != initial.World.Map.Version ||
            _panel.RespectOrder != initial.RespectOrder || _panel.AllowRotationSalts != initial.AllowRotationSalts ||
            _panel.AllowVortex != initial.AllowVortex || _panel.MaxTargetTier != initial.MaxTargetTier) return false;
        return PlanExecutionGuard.IsConsistent(current, initial.Snapshot, plan, initial.Target.EffectId, initial.RespectOrder, out reason);
    }
    public void Dispose() { StopAutoBrew("模组已关闭"); EndProbe(); _session.Dispose(); _map.Reset(); _panel = null; }
}
