using System;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Simulation;

// An arc is measured by the distance the indicator actually travels. The game
// still determines the next position. No clock override or position correction.
public static class VortexArcControl
{
    public const float Tolerance = .00065f;
    public const float MaxDrive = .0082f;
    public static float HeatFor(VortexSettings settings, float remaining, float dt)
    {
        if (!(remaining > Tolerance) || !(dt > 0) || !(settings.MovementSpeed > 0)) return 0;
        var target = Math.Min(MaxDrive, remaining * .65f) / (settings.MovementSpeed * dt);
        float lo = 0, hi = .64f;
        if (settings.HeatDependence.Evaluate(hi) <= target) return hi;
        for (var i = 0; i < 18; i++)
        {
            var mid = (lo+hi)*.5f;
            if (settings.HeatDependence.Evaluate(mid) < target) lo = mid;
            else hi = mid;
        }
        return Math.Min(.64f, hi + VortexPulsePhysics.Cooling * dt * .65f);
    }
}

public sealed partial class BrewingSimulator
{
    // Walk the same feedback controller as the automatic driver. It may stop
    // inside a swirl but may not silently turn an arc into a portal flight.
    public StirResult FollowArc(VortexDefinition vortex, Point2 position, float angle, float health, float distance,
        Func<int,float>? renderDelta = null, Action? check = null, bool coolBeforeMotion = false)
    {
        var minimum = health;
        var offset = _settings.Offset.Rotate(angle);
        var remaining = distance;
        var reach = vortex.ColliderRadius + _settings.Radius;
        if (!_allowVortex || !float.IsFinite(distance) || distance <= VortexArcControl.Tolerance ||
            TouchingVortex(position, angle, 0) != vortex)
            return new StirResult(false, position, health, minimum, "Arc entry");
        var last = renderDelta?.Invoke(0) ?? VortexPulsePhysics.DefaultFrame;
        var stalled = 0;
        for (int frame=0; remaining > VortexArcControl.Tolerance; frame++)
        {
            if ((frame & 31) == 0) { _cancellation.ThrowIfCancellationRequested(); check?.Invoke(); }
            if (position.DistanceTo(vortex.EntryCenter) < .005f ||
                (position+offset).DistanceTo(vortex.ColliderCenter) > reach || stalled > 4)
                return new StirResult(false, position, health, minimum, "Arc left vortex");
            var dt = renderDelta?.Invoke(frame+1) ?? VortexPulsePhysics.DefaultFrame;
            if (!(dt >= .0001f && dt <= .25f)) throw new ArgumentOutOfRangeException(nameof(renderDelta));
            var heat = VortexArcControl.HeatFor(_settings.Vortex, remaining, last);
            if (coolBeforeMotion) heat = Math.Max(0, heat - VortexPulsePhysics.Cooling*dt);
            var next = VortexUpdate(_settings.Vortex, vortex.EntryCenter, position, heat, dt);
            var traveled = next.DistanceTo(position);
            var motion = MoveCenters(position+offset, next+offset, traveled, health, ignoreVortex:true);
            minimum = Math.Min(minimum,motion.Minimum);
            if (!motion.Success) return new StirResult(false,next,motion.Health,minimum,motion.Reason);
            health = motion.Health;
            stalled = traveled < .00001f ? stalled+1 : 0;
            remaining -= traveled;
            position = next;
            last = dt;
        }
        return new StirResult(true,position,health,minimum);
    }
}
