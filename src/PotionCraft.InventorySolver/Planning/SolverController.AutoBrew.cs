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
    private Task<SearchCandidate?>? _vortexRecovery;
    private CancellationTokenSource? _recoveryCancellation;
    private int _brewIndex;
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
            _brewStart = Time.unscaledTime;
            // The first debit retires the search snapshot. From here on check
            // the actual settled recipe prefix, not the pre-brew revision.
            _session.Cancel();
            _takeover = new BrewTakeover(Managers.Cursor);
            _brewDriver = driver;
            _brewGuard = guard;
            RuntimeReadiness.BeginBrew();
            panel.SetAutoBrewing(true);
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

            var index = _brewIndex;
            if (_vortexRecovery != null && !_vortexRecovery.IsCompleted) return;
            if (_vortexRecovery == null && !driver.Tick(index, plan.Steps[index], panel.FastCooling, panel.BrewSpeedTenths, panel.StepFrameRate(index)))
            {
                panel.SetBrewPhase(driver.PlayerStatus);
                return;
            }
            var now = _reader.Capture();
            if (!PlanStillValid(now, request, plan, out var reason) || reason.Length > 0)
                throw new InvalidOperationException(reason);
            var brew = now.Brew!;
            if (_vortexRecovery != null)
            {
                var candidate = _vortexRecovery.GetAwaiter().GetResult();
                ClearRecovery();
                var alternatives = candidate != null && RecipeMapExtractor.VerifyNative(candidate, request) == candidate.Plan.PredictedTier
                    ? PlanAlternative.Select(new[] { candidate }, request.SafeOnly) : null;
                if (alternatives != null && alternatives.Count > 0)
                {
                    plan = alternatives[0].Plan;
                    _brewGuard = new AutoBrewGuard(plan, request.Snapshot.Brew!, request.PendingSegments.Count(s => s.IsTeleportation),
                        isCompound: request.Compound != null);
                    _choices = alternatives;
                    _publishedTechDetail = "已根据漩涡实际落点重新计算后续步骤";
                    ShowChoice(panel, request, 0, completed: index);
                    _log($"[AutoBrew] vortex resumed next={index + 2}/{plan.Steps.Count} tier={plan.PredictedTier}");
                }
                else
                    _log($"[AutoBrew] vortex recovery not verified step={index + 1}, keeping original steps");
            }
            else if (_brewGuard!.NeedsVortexRecovery(brew, index + 1))
            {
                if (_map.TryCreateRequest(panel.FilterForSearch(now), request.Target, request.RespectOrder, request.AllowRotationSalts,
                    request.AllowVortex, out var live, out var failure, request.Optimization, request.SelectedBonuses,
                    request.MaxTargetTier, request.Compound?.Goals, request.SafeOnly, true,
                    panel.AllowSaltedRainbowCap, request.RainbowCap == RainbowCapMode.Plain) && live != null)
                {
                    var step = plan.Steps[index];
                    var frame = Mathf.Clamp(Time.smoothDeltaTime, .0001f, .25f);
                    _log(FormattableString.Invariant($"[AutoBrew] vortex drift step={index+1} expected=({step.ExpectedPosition?.X:F4},{step.ExpectedPosition?.Y:F4}) actual=({brew.Position.X:F4},{brew.Position.Y:F4}) tail={brew.Motion!.RemainingPathLength:F4} dt={frame:R}"));
                    panel.SetBrewPhase("正在按漩涡落点重算");
                    _recoveryCancellation = new CancellationTokenSource();
                    var token = _recoveryCancellation.Token;
                    _vortexRecovery = Task.Run(() => VortexRecovery.Recover(live, plan, index + 1, frame, token), token);
                    return;
                }
                _log($"[AutoBrew] vortex recovery unavailable step={index + 1}, keeping original steps: {failure}");
            }
            // Finish this input exactly once, even when optional vortex correction
            // could not improve it. The next native action still checks the live pot.
            _brewGuard!.Check(brew, index + 1, false, _log);
            _log(FormattableString.Invariant($"[AutoBrew] done={index+1} position=({brew.Position.X:F4},{brew.Position.Y:F4}) angle={brew.Angle:F2} tail={brew.Motion!.RemainingPathLength:F4} hp={brew.Health:F3} effects={string.Join(",",brew.CollectedEffects)}"));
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
        _vortexRecovery = null;
    }

    internal void StopAutoBrew(string reason, bool success = false)
    {
        if (_brewDriver == null) return;
        BrewMotionSpeed.Reset();
        _brewDriver.RestoreClock();
        _brewDriver = null;
        ClearRecovery();
        RuntimeReadiness.EndBrew();
        _takeover?.Dispose(); _takeover = null;
        _brewGuard = null;
        _log($"[AutoBrew] completed={_brewIndex} success={success} elapsed={Time.unscaledTime - _brewStart:F2}s {reason}");
        _panel?.SetAutoBrewing(false);
        _panel?.ShowNotice(success ? reason : $"停止 · {reason}", success ? "已收效" : "已停止");
    }
}
