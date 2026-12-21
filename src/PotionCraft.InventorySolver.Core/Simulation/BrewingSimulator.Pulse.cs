using System;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Simulation;

// Heat supplied to the original heat update pays that tick's cooling.
// The probe injects after the regular update, with cooling disabled for that
// extra call. The first movement therefore sees the entire injected amount.
public enum PulseTiming { WithCooling, AfterCooling }

public sealed partial class BrewingSimulator
{
    // Finite input followed by complete natural cooling. No path is consumed here.
    // Exact kernels and swept physical checks are used for replay as well as search.
    public VortexPulseResult SimulateHeatPulse(Point2 position,float angle,float health,float initialHeat,float frame=VortexPulsePhysics.DefaultFrame, Action<Point2,float,float>? observeFrame=null,
        Func<int, float>? renderDelta = null, PulseTiming timing = PulseTiming.WithCooling)
    {
        if (!float.IsFinite(frame) || frame < 0.0001f || frame > 0.25f) throw new ArgumentOutOfRangeException(nameof(frame));
        if (!float.IsFinite(initialHeat)) throw new ArgumentOutOfRangeException(nameof(initialHeat));
        var heat=Math.Max(0,Math.Min(1,initialHeat));var minimum=health;var distance=0f;var teleported=false;
        var offset = _settings.Offset.Rotate(angle);
        var index = 0;
        while(heat>0)
        {
            _cancellation.ThrowIfCancellationRequested();
            observeFrame?.Invoke(position, health, heat);
            // A LateUpdate injection is visible to the first map update at
            // full heat. Coals updates its value for the following movement.
            var dt = renderDelta?.Invoke(index++) ?? frame;
            if (!(dt >= .0001f && dt <= .25f)) throw new ArgumentOutOfRangeException(nameof(renderDelta));
            var cooled = Math.Max(0, heat - VortexPulsePhysics.Cooling * dt);
            var driveHeat = timing == PulseTiming.AfterCooling ? heat : cooled;
            var q=_settings.Vortex.HeatDependence.Evaluate(driveHeat)*_settings.Vortex.MovementSpeed*dt;
            heat = cooled;
            var vortex=TouchingVortex(position,angle,extraClearance:0);
            if(vortex==null||q<=0)break;
            var vector=position-vortex.EntryCenter;var radius=vector.Length;
            if(radius<.001f&&q>=.001f)
            {
                var moved = FlyVortex(vortex, angle, health, out var flightDistance);
                minimum=Math.Min(minimum,moved.Minimum);
                if(!moved.Success)return new VortexPulseResult(moved,position,distance,teleported);
                health=moved.Health;position=vortex.ExitCenter;distance+=flightDistance;teleported=true;continue;
            }
            var next = VortexFramePosition(_settings.Vortex, vortex.EntryCenter, position, q);
            var length=position.DistanceTo(next);
            var travel=MoveCenters(position+offset,next+offset,length,health,ignoreVortex:true);
            minimum=Math.Min(minimum,travel.Minimum);
            if(!travel.Success)return new VortexPulseResult(travel,next,distance,teleported);
            distance+=length;position=next;health=travel.Health;
        }
        return new VortexPulseResult(new TravelResult(health>0,health,minimum),position,distance,teleported);
    }

    // The caller supplies the heat read at RecipeMapManager.Update, not a
    // nominal frame rate. Center transitions are handled by the flight caller.
    public static Point2 VortexUpdate(VortexSettings settings, Point2 center, Point2 current, float heat, float deltaTime)
    {
        var q = settings.HeatDependence.Evaluate(heat) * settings.MovementSpeed * deltaTime;
        return q > 0 ? VortexFramePosition(settings, center, current, q) : current;
    }

    private static Point2 VortexFramePosition(VortexSettings settings, Point2 center, Point2 current, float q)
    {
        var radial = current - center;
        var radius = radial.Length;
        if (radius <= 0.000001f) return center;
        // Match native float arithmetic: align the polar spiral via SignedAngle,
        // then apply MoveTowards in map coordinates. Reducing to a local delta
        // before rounding changes repeated near-tangent pulses.
        var power = settings.SpiralThetaPower;
        var step = Math.Sign(power) * settings.SpiralStep;
        if (Math.Abs(power) < .000001f || Math.Abs(step) < .000001f) return current;
        var phi = (float)Math.Pow(radius * 2 * (float)Math.PI / step, 1f / power);
        var next = phi - q * Math.Sign(power) * Math.Sign(step);
        next = phi < 0 ? Math.Min(0, next) : Math.Max(0, next);
        var r = step * .5f / (float)Math.PI * (float)Math.Pow(next, power);
        var from = new Point2((float)Math.Cos(phi), (float)Math.Sin(phi)) * radius;
        var to = new Point2((float)Math.Cos(next), (float)Math.Sin(next)) * r;
        var divisor = (float)Math.Sqrt(Point2.Dot(from, from) * Point2.Dot(radial, radial));
        var cosine = divisor < 1e-15f ? 1 : Math.Max(-1, Math.Min(1, Point2.Dot(from, radial) / divisor));
        var degrees = (float)Math.Acos(cosine) * 57.29578f * (from.X * radial.Y < from.Y * radial.X ? -1 : 1);
        var radians = degrees * .0174532924f;
        var sin = (float)Math.Sin(radians);
        var cos = (float)Math.Cos(radians);
        var target = center + new Point2(cos * to.X - sin * to.Y, sin * to.X + cos * to.Y);
        var delta = target - current;
        var squared = Point2.Dot(delta, delta);
        if (squared <= q * q) return target;
        return current + delta / (float)Math.Sqrt(squared) * q;
    }

    private TravelResult FlyVortex(VortexDefinition vortex, float angle, float health, out float flightDistance)
    {
        if (!_vortexFlights.TryGetValue(vortex, out var flight))
            _vortexFlights[vortex] = flight = vortex.ReconstructFlight();
        flightDistance = flight.Length;
        if ((vortex.EntryCenter + flight.End).DistanceTo(vortex.ExitCenter) > 0.001f)
            return new TravelResult(false, health, health, "漩涡飞行路径与出口不一致");
        var result = Teleport(vortex.EntryCenter, flight, angle, health, ignoreVortexOnStart: true);
        if (!result.Success || InitialPositionAllowed(vortex.ExitCenter)) return result;
        return new TravelResult(false, result.Health, result.Minimum, "漩涡出口位于力场之外");
    }
}
