using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using PotionCraft.ManagersSystem;
using PotionCraft.ManagersSystem.RecipeMap;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.IndicatorMapItem;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.Zones;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;
using UnityEngine;

namespace PotionCraftInventorySolver.Integrations;

// Only installed for an explicit diagnostic run. Samples the inputs at the actual
// call site; reading them in LateUpdate loses both the old target and the HP flags.
internal sealed class ProbeFrameMeter : IDisposable
{
    private static ProbeFrameMeter? _active;
    private readonly Harmony _hooks = new Harmony(Plugin.PluginGuid + ".frameMeter");
    private readonly PhysicsSettings _settings;
    private readonly IndicatorMapItem _bottle;
    private readonly Action<string> _log;
    private readonly int _sample;
    private ActiveZones _last;
    private int _frames, _moves, _wet, _pulses;
    private float _maxPulseError;
    // Independent stream. Health and vortex callbacks can run in either order.
    private readonly List<PulseFrame> _pulseLog = new(1024);
    private struct PulseFrame
    {
        internal int Frame;
        internal Point2 Start, Center, End, Local, Chained;
        internal float Heat, SimHeat, Dt;
        internal string Csv() => FormattableString.Invariant($"{Frame},{Dt:R},{Heat:R},{SimHeat:R},{Start.X:R},{Start.Y:R},{Center.X:R},{Center.Y:R},{End.X:R},{End.Y:R},{Local.X:R},{Local.Y:R},{Chained.X:R},{Chained.Y:R}");
    }
    private PulseFrame _pulse;
    private int _run;
    private float _maxHeatError, _maxChainError;

    private void EndPulse()
    {
        if (_run == 0) return;
        var f = _pulse;
        _log(FormattableString.Invariant($"[PhysicsPulse] sample={_sample} frames={_run} lastFrame={f.Frame} lastHeat={f.Heat:R} maxHeatError={_maxHeatError:R} maxChainError={_maxChainError:R} endError={f.End.DistanceTo(f.Chained):R}"));
        _run = 0;
        _maxHeatError = _maxChainError = 0;
    }
    private float _maxHealthError, _maxMoveError, _predictedHp, _lowest;
    private Point2 _lost;
    private bool _failed;
    internal bool Ready => !_failed && ReferenceEquals(_active, this);
    // Retain timestamps and both sides of the native calls without doing I/O
    // in the motion loop. The diagnostic manifest is required to start this.
    private readonly List<Sample> _samples = new List<Sample>(4096);
    private Sample _row;
    private struct Sample
    {
        internal int Frame, Flags;
        internal float Delta, Fixed, Queue, HpBefore, HpAfter, PredictedHp, Heat;
        internal Point2 Position, Target, Moved, PredictedMove, Pulse, PredictedPulse;
        internal bool HasMove, HasPulse;
        internal string Csv() => FormattableString.Invariant($"{Frame},{Delta:R},{Fixed:R},{Flags},{Queue:R},{Position.X:R},{Position.Y:R},{HpBefore:R},{HpAfter:R},{PredictedHp:R},{HasMove},{Target.X:R},{Target.Y:R},{Moved.X:R},{Moved.Y:R},{PredictedMove.X:R},{PredictedMove.Y:R},{HasPulse},{Heat:R},{Pulse.X:R},{Pulse.Y:R},{PredictedPulse.X:R},{PredictedPulse.Y:R}");
    }

    private void FlushRow()
    {
        if (_row.Frame > 0 && _samples.Count < 65536) _samples.Add(_row);
        _row = default;
    }

    private void SaveTrace()
    {
        FlushRow();
        if (_samples.Count == 0 && _pulseLog.Count == 0) return;
        var directory = Path.Combine(BepInEx.Paths.BepInExRootPath, "InventorySolverDiagnostics");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"sample-{_sample}-{DateTime.UtcNow:yyyyMMdd-HHmmss-ffff}.csv");
        using (var stream = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)))
        {
            stream.WriteLine("frame,renderDt,fixedTime,zoneFlags,queued,x,y,hpIn,hpOut,hpSim,moved,targetX,targetY,outX,outY,simX,simY,vortex,heat,vortexX,vortexY,simVortexX,simVortexY");
            foreach (var s in _samples) stream.WriteLine(s.Csv());
        }
        if (_pulseLog.Count > 0)
        {
            var pulses = Path.ChangeExtension(path, ".pulse.csv");
            using var writer = new StreamWriter(new FileStream(pulses, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            writer.WriteLine("frame,dt,heat,simHeat,inX,inY,centerX,centerY,outX,outY,localX,localY,chainX,chainY");
            foreach (var f in _pulseLog) writer.WriteLine(f.Csv());
            _log($"[PhysicsMeter] pulses={pulses} rows={_pulseLog.Count}");
        }
        _log($"[PhysicsMeter] trace={path} rows={_samples.Count} limitReached={_samples.Count == 65536}");
    }

    internal ProbeFrameMeter(int sample, PhysicsSettings settings, float health, Action<string> log)
    {
        _sample = sample;
        _settings = settings;
        _log = log;
        _lowest = _predictedHp = health;
        _bottle = Managers.RecipeMap.indicator;
        try
        {
            Hook("UpdateHealth", nameof(BeforeHealth), nameof(AfterHealth));
            Hook("MoveIndicatorAlongThePath", nameof(BeforeMove), nameof(AfterMove));
            var pulse = AccessTools.DeclaredMethod(typeof(RecipeMapManager), "MoveIndicatorTowardsVortex")
                ?? throw new MissingMethodException("MoveIndicatorTowardsVortex");
            _hooks.Patch(pulse, prefix: new HarmonyMethod(typeof(ProbeFrameMeter), nameof(BeforePulse)),
                postfix: new HarmonyMethod(typeof(ProbeFrameMeter), nameof(AfterPulse)));
            _active = this;
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Hook(string method, string before, string after)
    {
        var original = AccessTools.DeclaredMethod(typeof(IndicatorMapItem), method)
            ?? throw new MissingMethodException(method);
        _hooks.Patch(original, prefix: new HarmonyMethod(typeof(ProbeFrameMeter), before),
            postfix: new HarmonyMethod(typeof(ProbeFrameMeter), after));
    }

    private void Fail(Exception ex)
    {
        if (_failed) return;
        _failed = true;
        _log("[PhysicsMeter] disabled " + ex.GetBaseException().Message);
    }

    private static Point2 Position()
    {
        var p = Managers.RecipeMap.recipeMapObject.indicatorContainer.localPosition;
        return new Point2(p.x, p.y);
    }

    private static void BeforeHealth(IndicatorMapItem __instance, Vector3 ___previousPosition,
        float ___health, out bool __state)
    {
        __state = false;
        var m = _active;
        if (m == null || m._failed || !ReferenceEquals(__instance, m._bottle)) return;
        try
        {
            if (__instance.IsIndicatorTeleporting()) return;
            var zones = ActiveZones.None;
            if (ZonePart.GetZonesActivePartsCount(typeof(StrongDangerZonePart)) > 0) zones |= ActiveZones.Strong;
            if (ZonePart.GetZonesActivePartsCount(typeof(WeakDangerZonePart)) > 0) zones |= ActiveZones.Weak;
            if (ZonePart.GetZonesActivePartsCount(typeof(HealZonePart)) > 0) zones |= ActiveZones.Heal;
            if (ZonePart.GetZonesActivePartsCount(typeof(SwampZonePart)) > 0) zones |= ActiveZones.Swamp;
            var p = Position();
            var distance = p.DistanceTo(new Point2(___previousPosition.x, ___previousPosition.y));
            m.FlushRow();
            m._row = new Sample { Frame = Time.frameCount, Delta = Time.deltaTime, Fixed = Time.fixedTime,
                Flags = (int)zones, Queue = __instance.lengthToDeleteFromPath, Position = p, HpBefore = ___health };
            if (zones != m._last)
            {
                m._log(FormattableString.Invariant($"[PhysicsContact] sample={m._sample} frame={Time.frameCount} fixed={Time.fixedTime:R} flags={(int)zones} xy={p.X:R},{p.Y:R} moved={distance:R} hpBefore={___health:R}"));
                m._last = zones;
            }
            // All current probes use instant-regeneration bases. No position or
            // input writes. HP comparison is conditioned on native contacts.
            m._predictedHp = IndicatorUpdate.Health(m._settings, ___health, distance, zones);
            __state = true;
        }
        catch (Exception ex) { m.Fail(ex); }
    }

    private static void AfterHealth(bool __state, float ___health)
    {
        var m = _active;
        if (m == null || !__state || m._failed) return;
        m._frames++;
        m._row.HpAfter = ___health;
        m._row.PredictedHp = m._predictedHp;
        m._maxHealthError = Math.Max(m._maxHealthError, Math.Abs(___health - m._predictedHp));
        m._lowest = Math.Min(m._lowest, m._predictedHp);
    }

    private struct MoveSample
    {
        internal bool Valid, Wet;
        internal Point2 Predicted, Target;
    }

    private static void BeforeMove(IndicatorMapItem __instance, bool ___isMoveIndicatorAlongThePathMustCallInNextUpdate,
        out MoveSample __state)
    {
        __state = default;
        var m = _active;
        if (m == null || m._failed || !___isMoveIndicatorAlongThePathMustCallInNextUpdate ||
            !ReferenceEquals(__instance, m._bottle)) return;
        try
        {
            if (__instance.IsIndicatorTeleporting()) return;
            var t = __instance.TargetPosition;
            var target = new Point2(t.x,t.y);
            var wet = ZonePart.GetZonesActivePartsCount(typeof(SwampZonePart)) > 0;
            var predicted = IndicatorUpdate.StirPosition(Position(), target, wet, m._settings.SwampPathDeletion);
            __state = new MoveSample { Valid = true, Wet = wet, Predicted = predicted, Target = target };
        }
        catch (Exception ex) { m.Fail(ex); }
    }

    private static void AfterMove(MoveSample __state)
    {
        var m = _active;
        if (m == null || m._failed || !__state.Valid) return;
        try
        {
            m._moves++;
            if (m._row.Frame == Time.frameCount)
            {
                m._row.HasMove = true;
                m._row.Target = __state.Target;
                m._row.PredictedMove = __state.Predicted;
                m._row.Moved = Position();
            }
            if (__state.Wet) { m._wet++; m._lost += __state.Target - __state.Predicted; }
            m._maxMoveError = Math.Max(m._maxMoveError, Position().DistanceTo(__state.Predicted));
        }
        catch (Exception ex) { m.Fail(ex); }
    }

    private static void BeforePulse(RecipeMapManager __instance, out Point2? __state)
    {
        __state = null;
        var m = _active;
        if (m == null || m._failed) return;
        try
        {
            var vortex = __instance.CurrentVortexMapItem;
            if (vortex == null || !ReferenceEquals(__instance.indicator, m._bottle) || m._bottle.IsIndicatorTeleporting()) return;
            var heat = Managers.Ingredient.coals.Heat;
            if (heat <= 0) return;
            var c = vortex.thisTransform.localPosition;
            var center = new Point2(c.x, c.y);
            var p = Position();
            if (p.DistanceTo(center) < .001f) return;
            if (m._row.Frame == Time.frameCount) m._row.Heat = heat;
            var previous = m._pulse;
            if (previous.Frame + 1 != Time.frameCount || previous.Center.DistanceTo(center) > .00001f)
                m.EndPulse();
            var independentHeat = m._run == 0 ? heat :
                Math.Max(0, previous.SimHeat - VortexPulsePhysics.Cooling * previous.Dt);
            var independentPos = m._run == 0 ? p : previous.Chained;
            var dt = Time.deltaTime;
            m._pulse = new PulseFrame {
                Frame = Time.frameCount, Start = p, Center = center, Heat = heat, SimHeat = independentHeat, Dt = dt,
                Local = BrewingSimulator.VortexUpdate(m._settings.Vortex, center, p, heat, dt),
                Chained = BrewingSimulator.VortexUpdate(m._settings.Vortex, center, independentPos, independentHeat, dt)
            };
            __state = m._pulse.Local;
        }
        catch (Exception ex) { m.Fail(ex); }
    }

    private static void AfterPulse(Point2? __state)
    {
        var m = _active;
        if (m == null || m._failed || !__state.HasValue) return;
        try
        {
            m._pulses++;
            m._run++;
            m._pulse.End = Position();
            if (m._pulseLog.Count < 65536) m._pulseLog.Add(m._pulse);
            m._maxHeatError = Math.Max(m._maxHeatError, Math.Abs(m._pulse.SimHeat - m._pulse.Heat));
            m._maxChainError = Math.Max(m._maxChainError, m._pulse.End.DistanceTo(m._pulse.Chained));
            if (m._row.Frame == Time.frameCount)
            {
                m._row.HasPulse = true;
                m._row.Pulse = Position();
                m._row.PredictedPulse = __state.Value;
            }
            m._maxPulseError = Math.Max(m._maxPulseError, Position().DistanceTo(__state.Value));
        }
        catch (Exception ex) { m.Fail(ex); }
    }

    public void Dispose()
    {
        if (ReferenceEquals(_active, this)) _active = null;
        try { EndPulse(); SaveTrace(); }
        catch (Exception ex) { Fail(ex); }
        try { _hooks.UnpatchSelf(); }
        catch (Exception ex) { Fail(ex); }
        _log(FormattableString.Invariant($"[PhysicsMeter] sample={_sample} failed={_failed} hpFrames={_frames} maxHpError={_maxHealthError:R} predictedMinNonFlight={_lowest:R} moves={_moves} wetMoves={_wet} predictedLost={_lost.X:R},{_lost.Y:R} maxMoveError={_maxMoveError:R} vortexFrames={_pulses} maxVortexError={_maxPulseError:R}"));
    }
}
