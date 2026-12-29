using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Integrations;

internal static class ProbeInput
{
    // A pull to the base is stored as an endpoint in some older scripts.
    // Its command is to use the entire live radius, even after earlier drift.
    internal static float PourDistance(RecipeStep step, float radius, Point2 origin)
    {
        if (step.ExpectedPosition is { } end)
        {
            var finalRadius = end.DistanceTo(origin);
            if (finalRadius < 1e-6f) return radius;
            if (step.TravelDistance == 0) return Math.Max(0, radius - finalRadius);
        }
        return Math.Min(radius, step.TravelDistance);
    }

    // At the origin the ladle still turns the bottle (and the paid tail).
    // Do not chase an overshot marker through the opposite half-turn.
    internal static float PourAtOrigin(float angle, float target, float origin, float degreesPerUnit)
    {
        if (!(degreesPerUnit > 0)) return 0;
        var remaining = TierRules.DeltaAngle(angle, origin);
        var wanted = TierRules.DeltaAngle(angle, target);
        return Math.Sign(remaining) == Math.Sign(wanted) && Math.Abs(wanted) <= Math.Abs(remaining) + .001f
            ? Math.Abs(wanted) / degreesPerUnit : 0;
    }

    internal static int SaltBatch(int tenths, int remaining, ref int credit) =>
        Math.Min(remaining, ReadyTicks(tenths, ref credit));

    // Keep fractional ticks between frames. Never round the order itself.
    internal static int ReadyTicks(int tenths, ref int credit)
    {
        credit += Math.Clamp(tenths, 5, 30);
        int count = credit / 10;
        credit %= 10;
        return count;
    }

    // Briefly retain the slowest recent frame. A fast frame immediately
    // before a slow one must not command a full step at the final marker.
    internal static float ArcFrame(float dt, ref float recent)
    {
        recent = Math.Max(dt, recent * .98f);
        return recent;
    }

    internal static int ArcTenths(int tenths, float remaining) =>
        (int)Math.Round(MotionRate(tenths, remaining, .045f) * 10);

    // Keep the last portion at native precision. Slower settings stay slow.
    internal static float MotionRate(int tenths, float remaining, float brakingDistance)
    {
        float rate = Math.Clamp(tenths, 5, 30) / 10f;
        if (rate <= 1) return rate;
        return 1 + (rate - 1) * Math.Clamp(remaining / brakingDistance - 1, 0, 1);
    }

    // Stored vortex names include a Unity instance id. Only a unique physical
    // contact with the recorded destination can be rebound to a new scene.
    internal static string ResolveVortex(IEnumerable<VortexDefinition> vortexes, Point2 center, float radius, Point2 exit)
    {
        string? id = null;
        foreach (var v in vortexes)
        {
            if (!(center.DistanceTo(v.ColliderCenter) <= radius + v.ColliderRadius &&
                  exit.DistanceTo(v.ExitCenter) <= .025f)) continue;
            if (id != null) throw new InvalidOperationException("漩涡入口与出口匹配不唯一");
            id = "vortex:" + v.Id;
        }
        return id ?? throw new InvalidOperationException("当前地图上没有匹配的漩涡入口与出口");
    }

    // DeleteSegmentsFromPath_FixedUpdate stops when the only normal
    // hint has no segment. Its cached Length may still have roundoff.
    internal static bool PathConsumed(int hints, int points, bool teleport) =>
        hints == 0 || (hints == 1 && !teleport && points <= 1);

    // StirToEnd consumes only the leading continuous ordinary segment.
    // Later crystals and everything behind them belong to separate actions.
    internal static float StirTail(BrewMotion motion, bool toEnd, float? plannedTail, float travel, bool allowDrift = false)
    {
        var reserved = motion.CrystalTail;
        var target = toEnd ? reserved : plannedTail ?? (motion.RemainingPathLength - travel);
        // If the predicted tail is unreachable, use the planned stroke up to the
        // real end. Never relax the boundary of a queued crystal.
        if (allowDrift && !toEnd && motion.PendingCrystals == 0 && float.IsFinite(target) &&
            (target < 0 || target >= motion.RemainingPathLength) && float.IsFinite(travel) && travel > 0)
            target = Math.Max(0, motion.RemainingPathLength - travel);
        if (!(target >= 0 && target < motion.RemainingPathLength) ||
            motion.PendingCrystals > 0 && !(target >= reserved - .0001f))
            throw new InvalidOperationException("余路不足或搅拌目标越过晶体");
        return Math.Max(target, reserved);
    }

    internal static float StirSpeed(float normal, bool swamp, float multiplier, float deletion)
    {
        if (!swamp) return normal;
        if (!(multiplier > 0 && deletion >= 0 && deletion < 1))
            throw new InvalidOperationException("原版沼泽参数异常");
        return normal * (multiplier / (1 - deletion));
    }

    internal static bool NeedsSalt(int requested, int delivered, int stockDelta, int usedDelta)
    {
        if (requested <= 0 || delivered < 0 || delivered > requested ||
            delivered != stockDelta || delivered != usedDelta)
            throw new InvalidOperationException("盐库存与锅内用量不一致，已停止加盐");
        return delivered < requested;
    }

    internal static float StirInput(float left, float queued, float speed, float dt, float cap)
    {
        if (!(speed > 0 && dt > 0 && cap > 0) || !float.IsFinite(left + queued + speed + dt + cap))
            throw new InvalidOperationException("搅拌输入不可用");
        return Math.Min(cap, Math.Max(0, left - queued) / (speed * dt));
    }

    // The coals component subtracts rate * dt and clamps the result to zero.
    // Keep the heat while it still drives the trajectory.
    internal static float CoolingRate(float heat, float dt, bool locked, bool teleporting, bool inVortex)
    {
        if (locked || teleporting || inVortex || !(heat > 0 && heat <= 1 && dt > 0)) return 0;
        var rate = (heat + .00001f) / dt;
        return float.IsFinite(rate) ? rate : 0;
    }

    // Full flow engages the game's gradual acceleration. On the final ticks
    // the game resets its speed bonus BEFORE computing the distance moved.
    internal static float AutoPourInput(float remaining, float frameScale, float maxSpeed, float resetThreshold,
        Func<float, float> standardSpeed)
    {
        if (!float.IsFinite(remaining) || !float.IsFinite(frameScale) || frameScale <= 0)
            throw new InvalidOperationException("倒液距离或帧间隔异常");
        if (remaining <= .00002f) return 0;
        var full = standardSpeed(1);
        if (!(full > 0) || !float.IsFinite(full + maxSpeed))
            throw new InvalidOperationException("原版倒液速度异常");
        if (remaining > Math.Max(full, maxSpeed) * frameScale + .0001f) return 1;
        var cap = Math.Min(.7f, 1 - resetThreshold - .0001f);
        return PourInput(remaining, input => standardSpeed(input) * frameScale, cap);
    }

    // The vanilla ladle can have a nonzero floor even at nearly zero input.
    // Choose between stopping and one last native tick by absolute residual.
    internal static float PourInput(float remaining, Func<float, float> arc, float cap = .7f)
    {
        if (!float.IsFinite(remaining)) throw new InvalidOperationException("倒液余量异常");
        if (remaining <= .00002f) return 0;
        var input = Invert(remaining, arc, cap);
        if (input > 0) return input;
        const float smallest = .00001f;
        var unit = arc(smallest);
        if (!float.IsFinite(unit) || unit <= 0) throw new InvalidOperationException("倒液曲线无有效步长");
        return Math.Abs(unit - remaining) < remaining ? smallest : 0;
    }

    // Invert a monotonic native input curve, bounded by the largest legal single input.
    internal static float Invert(float desired, Func<float, float> output, float cap)
    {
        if (!float.IsFinite(desired) || desired < 0 || !(cap > 0)) throw new ArgumentOutOfRangeException(nameof(desired));
        if (desired == 0) return 0;
        var ceiling = output(cap);
        if (!float.IsFinite(ceiling) || ceiling <= 0) throw new InvalidOperationException("原版输入曲线不可用");
        if (desired >= ceiling) return cap;
        var lo = 0f;
        var hi = cap;
        for (var i = 0; i < 24; i++)
        {
            var mid = (lo + hi) * .5f;
            var value = output(mid);
            if (!float.IsFinite(value)) throw new InvalidOperationException("原版输入曲线读数无效");
            if (value > desired) hi = mid;
            else lo = mid;
        }
        return lo;
    }
}
