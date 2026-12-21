using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using HarmonyLib;
using PotionCraft.InputSystem;
using PotionCraft.ManagersSystem;
using PotionCraft.ManagersSystem.Input.ControlProviders;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.GameAccess;
using PotionCraftInventorySolver.Snapshotting;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PotionCraftInventorySolver.UI;

/// <summary>Neutralize only game pointer commands owned by our UGUI; never disable hardware or shared UI actions.</summary>
internal sealed class PointerInputGuard : IDisposable
{
    private readonly Harmony _harmony;
    private readonly PointerOwnership _ownership = new PointerOwnership();
    private readonly Func<Vector2, bool> _hitTest;
    private bool _uiInputReady;
    private bool _installed;
    private ManualLogSource? _log;
    private string _lastWarning = "";
    private static PointerInputGuard? _active;

    public PointerInputGuard(string owner, Func<Vector2, bool> hitTest)
    {
        _hitTest = hitTest;
        _harmony = new Harmony(owner);
    }

    public bool Install(ManualLogSource log)
    {
        if (_installed) return true;
        if (!GameUiState.InLoadedGame) return false;
        _log = log;
        try
        {
            var original = typeof(Command).GetMethod("UpdateValues", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingMethodException("Command.UpdateValues");
            foreach (var field in new[] { "state", "previousState", "value" })
            {
                var info = typeof(Command).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
                if (info == null || info.FieldType != (field == "value" ? typeof(float) : typeof(State)))
                    throw new MissingFieldException("Command." + field);
            }
            _active = this;
            _harmony.Patch(original, prefix: new HarmonyMethod(typeof(PointerInputGuard), nameof(FilterCommand)));
            _installed = true;
            return true;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_active, this)) _active = null;
            log.LogWarning("UGUI input guard unavailable; panel controls remain disabled: " + ex);
            return false;
        }
    }

    private void Sample()
    {
        if (!RuntimeReadiness.InputReady) return;
        var mouse = Mouse.current;
        if (mouse == null)
        {
            _ownership.Sample(Time.frameCount, false, false, false, false);
            return;
        }
        var held = mouse.leftButton.isPressed || mouse.rightButton.isPressed || mouse.middleButton.isPressed;
        var pressed = mouse.leftButton.wasPressedThisFrame || mouse.rightButton.wasPressedThisFrame || mouse.middleButton.wasPressedThisFrame;
        var mouseControlsActive = Managers.Input == null || Managers.Input.controlsProvider is KeyboardMouse || held || pressed || mouse.scroll.ReadValue().sqrMagnitude > 0;
        _ownership.Sample(Time.frameCount, _uiInputReady && mouseControlsActive && _hitTest(mouse.position.ReadValue()), held, pressed,
            Managers.Cursor != null && Managers.Cursor.grabbedInteractiveItem != null);
    }

    public bool AllowUi
    {
        get
        {
            if (!RuntimeReadiness.InputReady) return false;
            try { Sample(); return _ownership.AllowUi; }
            catch (Exception ex) { Warn(ex); return false; }
        }
    }

    public void SetUiInputReady(bool ready) { _uiInputReady = ready; }

    private static bool FilterCommand(Command __instance, ref State ___state, ref State ___previousState, ref float ___value)
    {
        var guard = _active;
        if (guard == null || !guard._uiInputReady || !RuntimeReadiness.InputReady) return true;
        try { return FilterReadyCommand(guard, __instance, ref ___state, ref ___previousState, ref ___value); }
        catch (Exception ex) { guard.Warn(ex); return true; }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FilterReadyCommand(PointerInputGuard guard, Command command, ref State state, ref State previousState, ref float value)
    {
        if (!IsPointerCommand(command)) return true;
        guard.Sample();
        if (!guard._ownership.BlockGamePointer) return true;
        // UpdateAll clears its event queues first; suppressing UpdateValues also suppresses click/release/value events.
        // Repeaters observe the neutral state, so holding the panel cannot keep repeating game clicks.
        state = State.Upped;
        previousState = State.Upped;
        value = 0;
        return false;
    }

    private static bool IsPointerCommand(Command command) => ReferenceEquals(command, Commands.cursorPrimary) ||
        ReferenceEquals(command, Commands.cursorSecondary) || ReferenceEquals(command, Commands.cursorTertiary) ||
        ReferenceEquals(command, Commands.cursorPan) || ReferenceEquals(command, Commands.cursorPanSecondary) ||
        ReferenceEquals(command, Commands.scrollUp) || ReferenceEquals(command, Commands.scrollDown);

    private void Warn(Exception ex)
    {
        var text = ex.ToString(); if (text == _lastWarning) return;
        _lastWarning = text; _log?.LogWarning("UGUI input sampling deferred: " + text);
    }

    public void Dispose()
    {
        if (ReferenceEquals(_active, this)) _active = null;
        if (!_installed) return;
        _installed = false;
        if (!RuntimeReadiness.InputReady) return;
        try { _harmony.UnpatchSelf(); } catch (Exception ex) { _log?.LogWarning("UGUI input guard cleanup: " + ex); }
    }
}
