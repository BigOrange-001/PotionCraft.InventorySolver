using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Geometry;

public static class MapAidGeometry
{
    public static Point2 ClosestOnPour(Point2 bottle, Point2 origin, Point2 target)
    {
        var delta = origin - bottle; var length2 = Point2.Dot(delta, delta);
        return length2 < 1e-10f ? bottle : bottle + delta * Math.Max(0, Math.Min(1, Point2.Dot(target - bottle, delta) / length2));
    }
    public static bool PourAligned(WorldSnapshot world, Point2 bottle, float angle, EffectTarget? target, RecipeStep? active)
    {
        if (active?.Action == RecipeAction.Pour && active.ExpectedPosition.HasValue &&
            ClosestOnPour(bottle, world.BasePosition, active.ExpectedPosition.Value).DistanceTo(active.ExpectedPosition.Value) <= 0.02f) return true;
        if (target == null) return false;
        var point = ClosestOnPour(bottle, world.BasePosition, target.Position);
        var rotation = BrewingSimulator.PourRotation(bottle, point, world.BasePosition, angle, world.BaseAngle, world.PourDegreesPerUnit);
        return world.Tiers.RawPower(point.DistanceTo(target.Position), Math.Abs(TierRules.DeltaAngle(angle + rotation, target.Rotation))) >= 1.002f;
    }
    public static IReadOnlyList<Point2> Circle(Point2 center, float radius, int divisions = 64)
    {
        var points = new Point2[divisions + 1];
        for (var i = 0; i <= divisions; i++) { var a = i * Math.PI * 2 / divisions; points[i] = center + new Point2((float)Math.Cos(a), (float)Math.Sin(a)) * radius; }
        return points;
    }
    public static IReadOnlyList<Point2> Outline(ZoneShape zone)
    {
        if (zone.Shape == 0) return Circle(zone.Center, zone.Radius);
        if (zone.Shape == 2)
        {
            var polygon = new List<Point2>(zone.Vertices); polygon.Add(polygon[0]); return polygon;
        }
        var points = new List<Point2>();
        if (zone.Radius <= 0)
        {
            points.Add(zone.Center + zone.XAxis * zone.Half.X + zone.YAxis * zone.Half.Y);
            points.Add(zone.Center - zone.XAxis * zone.Half.X + zone.YAxis * zone.Half.Y);
            points.Add(zone.Center - zone.XAxis * zone.Half.X - zone.YAxis * zone.Half.Y);
            points.Add(zone.Center + zone.XAxis * zone.Half.X - zone.YAxis * zone.Half.Y);
        }
        else
        {
            for (var corner = 0; corner < 4; corner++)
            {
                var cx = corner == 0 || corner == 3 ? zone.Half.X : -zone.Half.X;
                var cy = corner <= 1 ? zone.Half.Y : -zone.Half.Y;
                for (var sample = 0; sample <= 8; sample++)
                {
                    var a = (corner * 0.5 + sample / 16d) * Math.PI;
                    points.Add(zone.Center + zone.XAxis * (cx + zone.Radius * (float)Math.Cos(a)) + zone.YAxis * (cy + zone.Radius * (float)Math.Sin(a)));
                }
            }
        }
        points.Add(points[0]); return points;
    }
}
