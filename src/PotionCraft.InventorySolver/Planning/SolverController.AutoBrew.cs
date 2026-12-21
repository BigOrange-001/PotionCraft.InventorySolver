using System;
using System.Linq;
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
            if ((_session.IsRunning && !KeepPreview()) || _probe != null || _pendingProbe != null || AutoProbeActive || _waitingSample != 0)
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
                if (!PlanStillValid(current, request, plan, out var reason) || reason.Length > 0)
                    throw new InvalidOperationException(reason);
                guard.Check(current.Brew!, index, true);
                var step = plan.Steps[index];
                _log(FormattableString.Invariant($"[AutoBrew] step={index+1}/{plan.Steps.Count} action={step.Action} name={step.Name} id={step.IngredientId} grind={step.GrindFraction:R} amount={step.Amount} distance={step.TravelDistance:R}"));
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
                Managers.Tutorial.IsTutorialActive()) return;
            // Give the player a moment to cancel before the first inventory debit.
            if (Time.unscaledTime - _brewStart < .65f) return;

            var index = _brewIndex;
            if (!driver.Tick(index, plan.Steps[index], panel.FastCooling))
            {
                panel.SetBrewPhase(driver.PlayerStatus);
                return;
            }
            var now = _reader.Capture();
            if (!PlanStillValid(now, request, plan, out var reason) || reason.Length > 0)
                throw new InvalidOperationException(reason);
            var brew = now.Brew!;
            _brewGuard!.Check(brew, index + 1, false);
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

    internal void StopAutoBrew(string reason, bool success = false)
    {
        if (_brewDriver == null) return;
        _brewDriver = null;
        RuntimeReadiness.EndBrew();
        _takeover?.Dispose(); _takeover = null;
        _brewGuard = null;
        _log($"[AutoBrew] completed={_brewIndex} success={success} elapsed={Time.unscaledTime - _brewStart:F2}s {reason}");
        _panel?.SetAutoBrewing(false);
        _panel?.ShowNotice(success ? reason : $"停止 · {reason}", success ? "已收效" : "已停止");
    }
}
