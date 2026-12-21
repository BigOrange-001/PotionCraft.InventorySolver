using System;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Simulation;

// Presence, not the number of colliders, affects the rate in an Update.
[Flags]
public enum ActiveZones { None = 0, Strong = 1, Weak = 2, Heal = 4, Swamp = 8 }

public static class IndicatorUpdate
{
    // Normal movement only. Teleport fade damage is accounted for separately.
    public static float Health(PhysicsSettings settings, float hp, float distance,
        ActiveZones zones, float stationaryPour = 0)
    {
        if (hp <= 0) return 0;
        var strong = (zones & ActiveZones.Strong) != 0;
        var weak = (zones & ActiveZones.Weak) != 0;
        var heal = (zones & ActiveZones.Heal) != 0;
        float change;
        if (strong || weak || heal)
        {
            change = (strong ? settings.Strong : weak ? settings.Weak : 0) * distance;
            if (heal) change += settings.Heal * distance;
        }
        else
        {
            if (settings.InstantRegeneration) return 1;
            change = settings.Regeneration * (distance > 0 ? distance : stationaryPour);
        }
        return Math.Max(0, Math.Min(1, hp + change));
    }

    // The target here is the interpolated target at MoveIndicatorAlongThePath,
    // not the arc already removed by the last physics tick.
    public static Point2 StirPosition(Point2 position, Point2 target, bool swamp, float deletion)
    {
        if (!swamp) return target;
        var adjusted = position + (target - position) * (1 - deletion);
        var difference = target - adjusted;
        return Point2.Dot(difference, difference) < 1e-8f ? target : adjusted;
    }
}
