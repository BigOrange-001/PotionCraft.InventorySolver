using System;
using System.IO;
using UnityEngine.InputSystem;

namespace PotionCraftInventorySolver.Planning;

// Optional one-way physics diagnostics. The marker enables logging only.
// There is no script/catalog reader or replay of previously recorded actions.
internal sealed partial class SolverController
{
    internal bool ProbesEnabled { get; } = File.Exists(Path.Combine(BepInEx.Paths.ConfigPath, "PotionCraft.InventorySolver.probes"));
    private bool _rawTrace;
    private (float x, float y, float angle, float hp, float heat, float delete, bool vortex)? _lastFrame;

    internal void EndProbe() { _rawTrace = false; _lastFrame = null; }

    internal void PollProbe(Keyboard? keyboard, int frame, float dt)
    {
        if (keyboard == null || _panel == null || !ProbesEnabled) return;
        if (keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed)
        {
            if (keyboard.digit0Key.wasPressedThisFrame || keyboard.digit8Key.wasPressedThisFrame)
            {
                EndProbe();
                _rawTrace = keyboard.digit8Key.wasPressedThisFrame;
                _panel.ShowNotice(_rawTrace ? "已开始记录原版动作，按 F9 标记" : "对账记录已停止");
            }
        }
        if (!_rawTrace) return;
        try
        {
            var f = _reader.ReadProbeFrame();
            var mark = keyboard.f9Key.wasPressedThisFrame;
            if (!mark && _lastFrame.HasValue && _lastFrame.Value.Equals(f)) return;
            _lastFrame = f;
            _log(FormattableString.Invariant($"[PhysicsFrame] mark={mark} frame={frame} dt={dt:R} xy={f.x:R},{f.y:R} a={f.angle:R} hp={f.hp:R} heat={f.heat:R} deleting={f.pendingDelete:R} vortex={f.vortex}"));
        }
        catch (Exception ex) { EndProbe(); _log("Physics probe stopped: " + ex.GetBaseException().Message); }
    }
}
