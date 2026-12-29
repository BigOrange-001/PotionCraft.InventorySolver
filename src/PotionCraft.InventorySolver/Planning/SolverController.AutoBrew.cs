using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PotionCraft.ManagersSystem;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.GameAccess;
using PotionCraftInventorySolver.Integrations;
using PotionCraftInventorySolver.Snapshotting;
using UnityEngine;

namespace PotionCraftInventorySolver.Planning;

internal sealed partial class SolverController
{
    private readonly ExactGrindAssist _grind;
    private NativeProbeDriver? _brewDriver;
    private BrewTakeover? _takeover;
    private AutoBrewGuard? _brewGuard;
    private Task<SearchCandidate[]>? _recovery;
    private SearchRequest? _liveAnchor;
    private bool _initialChecked;
    private CancellationTokenSource? _recoveryCancellation;
    private Task<bool>? _preflight;
    private CancellationTokenSource? _preflightCancellation;
    private int _brewIndex;
    private int _checkedStop, _plannedGrains, _lastGrains;
    private bool _freeAdjusted, _grainScheduled;
    private string _recoveryKind = "";
    private float _brewStart;
    internal bool AutoBrewActive => _brewDriver != null;

    private void ToggleAutoBrew()
    {
        if (AutoBrewActive) { StopAutoBrew("已手动停止"); return; }
        var panel = _panel;
        if (panel == null) return;
        try
        {
            var plan = panel.Plan;
            var request = _published;
            if (!GameUiState.InAlchemy || !Application.isFocused || Time.timeScale <= 0)
                throw new InvalidOperationException("请回到炼金室并关闭菜单");
            if ((_session.IsRunning && !KeepPreview()))
                throw new InvalidOperationException("请先等求解或对账结束");
            if (request == null || plan == null || _choice >= _choices.Count || plan != _choices[_choice].Plan ||
                panel.HasCheckedSteps)
                throw new InvalidOperationException("请从当前锅重新求解，再自动炼药");

            var guard = new AutoBrewGuard(plan, request.Snapshot.Brew!, request.PendingSegments.Count(s => s.IsTeleportation),
                isCompound: request.Compound != null);
            // Recheck immediately before each action. A click can precede the first
            // native input by several frames, and the HUD snapshot is throttled.
            void BeforeAction(int index)
            {
                var current = _reader.Capture();
                if (index == 0 && !Matches(current, request))
                    throw new InvalidOperationException("锅、库存或目标已变化，请重新求解");
                // Recovery can replace the remaining commands between ticks.
                var active = panel.Plan ?? throw new InvalidOperationException("当前路线已被替换");
                if (!PlanStillValid(current, request, active, out var reason) || reason.Length > 0)
                    throw new InvalidOperationException(reason);
                _brewGuard!.Check(current.Brew!, index, true);
                var step = active.Steps[index];
                _log(FormattableString.Invariant($"[AutoBrew] step={index+1}/{active.Steps.Count} action={step.Action} name={step.Name} id={step.IngredientId} grind={step.GrindFraction:R} amount={step.Amount} distance={step.TravelDistance:R}"));
            }

            var fresh = _reader.Capture();
            if (!Matches(fresh, request)) throw new InvalidOperationException("锅或库存已变化，请先重新求解");
            guard.Check(fresh.Brew!, 0, false);
            var driver = new NativeProbeDriver(request, plan, _grind, _log, resumeHalf: true,
                pulseHz: 0, timing: PulseTiming.WithCooling, beforeAction: BeforeAction);
            _brewIndex = 0;
            _checkedStop = -1;
            _initialChecked = false;
            _freeAdjusted = _grainScheduled = false;
            _lastGrains = AutoBrewGuard.Grains(fresh.Brew!);
            _plannedGrains = _lastGrains + plan.SaltGrains;
            _brewStart = Time.unscaledTime;
            // The first debit retires the search snapshot. From here on check
            // the actual settled recipe prefix, not the pre-brew revision.
            _session.Cancel();
            _takeover = new BrewTakeover(Managers.Cursor);
            _brewDriver = driver;
            _brewGuard = guard;
            RuntimeReadiness.BeginBrew();
            panel.SetAutoBrewing(true);
            if (request.SafeOnly)
            {
                _preflightCancellation = new CancellationTokenSource();
                var token = _preflightCancellation.Token;
                _preflight = Task.Run(() => RecipeReplay.SafeToReplay(CustomerBonuses.Apply(request), plan,
                    token.ThrowIfCancellationRequested), token);
                panel.SetBrewPhase("正在复核完整路线");
            }
            _log($"[AutoBrew] start target={plan.TargetId} tier={plan.PredictedTier} ingredients={plan.IngredientCount} salt={plan.SaltGrains}");
        }
        catch (Exception ex)
        {
            var reason = ex.GetBaseException().Message;
            if (AutoBrewActive) StopAutoBrew(reason);
            else { panel.ShowNotice(reason); _log("[AutoBrew] rejected: " + reason); }
        }
    }

    internal void DriveAutoBrew()
    {
        var driver = _brewDriver;
        if (driver == null) return;
        try
        {
            var panel = _panel;
            var request = _published;
            var plan = panel?.Plan;
            if (panel == null || !GameUiState.InLoadedGame) throw new InvalidOperationException("已退出当前存档");
            if (request == null || plan == null || _choice >= _choices.Count || plan != _choices[_choice].Plan)
                throw new InvalidOperationException("当前路线已被替换");
            if (_map.World != request.World)
                throw new InvalidOperationException("地图模型已变化，" + _map.Status);
            if (_takeover == null || _takeover.Taken)
                throw new InvalidOperationException("已手动接管炼药");
            if (Time.timeScale <= 0 || !GameUiState.InAlchemy || Managers.Room.CameraMover.IsMoving() ||
                Managers.Tutorial.IsTutorialActive())
            {
                driver.RestoreClock();
                BrewMotionSpeed.Reset();
                return;
            }
            // Give the player a moment to cancel before the first inventory debit.
            if (Time.unscaledTime - _brewStart < .65f) return;
            if (_preflight != null)
            {
                if (!_preflight.IsCompleted) return;
                if (!_preflight.GetAwaiter().GetResult())
                    throw new InvalidOperationException("完整路线未通过操作误差复核，尚未投料");
                _preflight = null;
                _preflightCancellation?.Dispose();
                _preflightCancellation = null;
            }

            var index = _brewIndex;
            if (_recovery != null && !_recovery.IsCompleted) return;
            // A resumed pot can begin directly at a collection boundary.
            var starting = !_initialChecked && index == 0 && plan.Steps[0].Action == RecipeAction.Collect;
            var completed = starting ? 0 : index + 1;
            if (!starting && _recovery == null && !driver.Tick(index, plan.Steps[index], panel.FastCooling, panel.BrewSpeedTenths, panel.StepFrameRate(index)))
            {
                panel.SetBrewPhase(driver.PlayerStatus);
                return;
            }
            var now = _reader.Capture();
            if (!PlanStillValid(now, request, plan, out var reason) || reason.Length > 0)
                throw new InvalidOperationException(reason);
            var brew = now.Brew!;
            _brewGuard!.Check(brew, completed, false);
            _lastGrains = AutoBrewGuard.Grains(brew);
            var missed = _brewGuard.NeedsCollectionRecovery(brew, completed);
            // Let the effect UI catch up with the last rotation before planning
            // another input. The native driver is already in its Done phase.
            if (missed && _checkedStop != completed && _recovery == null)
            {
                _checkedStop = completed;
                return;
            }
            if (_recovery != null)
            {
                var candidates = _recovery.GetAwaiter().GetResult();
                var live = _liveAnchor!;
                ClearRecovery();
                var accepted = false;
                foreach (var candidate in candidates)
                {
                    var extra = candidate.Plan.SaltGrains - plan.SaltGrains;
                    if (extra != 0 && (extra != 1 || !missed || _grainScheduled) ||
                        !missed && plan.Steps[completed].Action == RecipeAction.Collect ||
                        !PlanStillValid(now, request, candidate.Plan, out var check) || check.Length > 0 ||
                        RecipeMapExtractor.VerifyNative(candidate, request) != candidate.Plan.PredictedTier) continue;
                    var alternatives = PlanAlternative.Select(new[] { candidate }, request.SafeOnly);
                    if (alternatives.Count == 0) continue;
                    var frames = BrewFramePlan.Analyze(live, candidate.Plan, completed);
                    plan = alternatives[0].Plan;
                    if (missed && plan.Steps.Skip(completed).TakeWhile(s=>s.Action!=RecipeAction.Collect)
                            .Any(s=>s.Action is RecipeAction.Stir or RecipeAction.Pour)) _freeAdjusted = true;
                    if (extra == 1) _grainScheduled = true;
                    _brewGuard = new AutoBrewGuard(plan, request.Snapshot.Brew!, request.PendingSegments.Count(s => s.IsTeleportation),
                        isCompound: request.Compound != null);
                    _choices = alternatives;
                    _publishedTechDetail = extra == 1 ? $"收效偏差，计划补盐 1 粒，整锅预计 {_plannedGrains + 1} 粒" :
                        $"已按{_recoveryKind}实际落点重算后续步骤，未增加用盐";
                    ShowChoice(panel, request, 0, completed, frames);
                    _log($"[AutoBrew] recovery={_recoveryKind} next={completed + 1}/{plan.Steps.Count} tier={plan.PredictedTier} extraSalt={extra}");
                    accepted = true;
                    break;
                }
                if (!accepted)
                    _log($"[AutoBrew] recovery={_recoveryKind} not verified step={completed}, keeping original steps");
            }
            else if (missed ? !_freeAdjusted || !_grainScheduled :
                _brewGuard.NeedsVortexRecovery(brew, completed) || _brewGuard.NeedsMotionRecovery(brew, completed))
            {
                _recoveryKind = missed ? "收效" : _brewGuard.NeedsVortexRecovery(brew, completed) ? "漩涡" : "移动";
                if (_map.TryCreateRequest(panel.FilterForSearch(now), request.Target, request.RespectOrder, request.AllowRotationSalts,
                    request.AllowVortex, out var live, out var failure, request.Optimization, request.SelectedBonuses,
                    request.MaxTargetTier, request.Compound?.Goals, request.SafeOnly, true,
                    panel.AllowSaltedRainbowCap, request.RainbowCap == RainbowCapMode.Plain, request.ExactSkirts, request.RainbowCap) && live != null)
                {
                    var step = plan.Steps[index];
                    var frame = Mathf.Clamp(Time.smoothDeltaTime, .0001f, .25f);
                    _log(FormattableString.Invariant($"[AutoBrew] drift={_recoveryKind} step={index+1} expected=({step.ExpectedPosition?.X:F4},{step.ExpectedPosition?.Y:F4}) actual=({brew.Position.X:F4},{brew.Position.Y:F4}) tier={brew.LiveTier} tail={brew.Motion!.RemainingPathLength:F4} dt={frame:R}"));
                    panel.SetBrewPhase($"正在按{_recoveryKind}落点重算");
                    _recoveryCancellation = new CancellationTokenSource();
                    var token = _recoveryCancellation.Token;
                    var allowGrain = missed && !_grainScheduled;
                    var allowFree = !_freeAdjusted;
                    _liveAnchor = live;
                    var minimumPour = missed ? driver.MinimumPour() : 0;
                    _recovery = Task.Run(() => VortexRecovery.Choices(live, plan, completed, frame, token,
                        request, allowGrain, allowFree, minimumPour), token);
                    return;
                }
                _log($"[AutoBrew] recovery={_recoveryKind} unavailable step={index + 1}, keeping original steps: {failure}");
            }
            if (starting) { _initialChecked = true; return; }
            // Finish this input exactly once, even when optional vortex correction
            // could not improve it. The next native action still checks the live pot.
            _brewGuard!.Check(brew, index + 1, false, _log);
            _log(FormattableString.Invariant($"[AutoBrew] done={index+1} position=({brew.Position.X:F4},{brew.Position.Y:F4}) angle={brew.Angle:F2} tail={brew.Motion!.RemainingPathLength:F4} hp={brew.Health:F3} effects={string.Join(",",brew.CollectedEffects)}"));
            if (plan.Steps[index].Action == RecipeAction.Collect) _freeAdjusted = false;
            _brewIndex++;
            panel.CompleteBrewStep(index, now);
            if (_brewIndex == plan.Steps.Count)
                StopAutoBrew($"已收效 · 本次用料 {plan.IngredientCount} 件 · 请检查后装瓶", success: true);
        }
        catch (Exception ex)
        {
            _log($"[AutoBrew] step={_brewIndex + 1} {driver.PhaseInfo} error={ex}");
            StopAutoBrew(ex.GetBaseException().Message);
        }
    }

    private void ClearRecovery()
    {
        _recoveryCancellation?.Cancel();
        _recoveryCancellation?.Dispose();
        _recoveryCancellation = null;
        _recovery = null;
        _liveAnchor = null;
    }

    internal void StopAutoBrew(string reason, bool success = false)
    {
        if (_brewDriver == null) return;
        BrewMotionSpeed.Reset();
        _brewDriver.RestoreClock();
        _brewDriver = null;
        _preflightCancellation?.Cancel();
        _preflightCancellation?.Dispose();
        _preflightCancellation = null;
        _preflight = null;
        ClearRecovery();
        RuntimeReadiness.EndBrew();
        _takeover?.Dispose(); _takeover = null;
        _brewGuard = null;
        bool confirmed = success;
        if (!success)
        {
            // Manual takeover may occur halfway through a salt batch.
            try
            {
                if (_reader.Capture() is { IsReady: true, Brew: { } current } shot && shot.BaseId == _published?.Snapshot.BaseId)
                { _lastGrains = AutoBrewGuard.Grains(current); confirmed = true; }
            }
            catch (Exception ex) { _log($"[AutoBrew] final inventory unavailable: {ex.Message}"); }
        }
        var saltReport = AutoBrewGuard.SaltSummary(_plannedGrains, _lastGrains, confirmed);
        reason = success ? saltReport + " · " + reason : reason + " · " + saltReport;
        _log($"[AutoBrew] completed={_brewIndex} success={success} elapsed={Time.unscaledTime - _brewStart:F2}s {reason}");
        _panel?.SetAutoBrewing(false);
        _panel?.ShowNotice(success ? reason : $"停止 · {reason}", success ? $"已收效 · 盐 {_lastGrains} 粒" : "已停止");
    }
}
