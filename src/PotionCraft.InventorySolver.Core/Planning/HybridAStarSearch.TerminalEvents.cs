using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    // The collision integrator still walks every native segment. Terminal refinement
    // needs geometric extrema/crossings, not the clamped projection of the target onto
    // every tiny segment approaching that same extremum.
    private List<float> TerminalEventArcs(Polyline path, Point2 origin)
    {
        var arcs = new List<float>();
        if (!BoundsNearGoal(path.Bounds.Translate(origin))) return arcs;
        var points = path.Points;
        var target = _request.Target.Position;
        var ray = target - _request.World.BasePosition;
        for (var i = 1; i < points.Count; i++)
        {
            if ((i & 127) == 0) CheckBudget();
            var a = origin + points[i - 1]; var b = origin + points[i]; var d = b - a;
            var length2 = Point2.Dot(d, d); if (length2 < 1e-12f) continue;
            var t = Point2.Dot(target - a, d) / length2;
            if (t >= 0 && t <= 1) Add(path.ArcAt(i - 1) + t * (path.ArcAt(i) - path.ArcAt(i - 1)));
            // A corner may be a nearest point even when neither adjacent projection
            // lies inside its segment. Keep that exact vertex as well.
            if (i < points.Count - 1 && Point2.Dot(b - target, d) <= 0 &&
                Point2.Dot(b - target, points[i + 1] - points[i]) >= 0) Add(path.ArcAt(i));
            var divisor = Point2.Cross(d, ray);
            if (Math.Abs(divisor) > 1e-8f)
            {
                t = Point2.Cross(_request.World.BasePosition - a, ray) / divisor;
                if (t >= 0 && t <= 1) Add(path.ArcAt(i - 1) + t * (path.ArcAt(i) - path.ArcAt(i - 1)));
            }
        }
        Add(path.Length);
        arcs.Sort();
        for (var i = arcs.Count - 1; i > 0; i--)
            if (Math.Abs(arcs[i] - arcs[i - 1]) < 0.00001f) arcs.RemoveAt(i);
        return arcs;
        void Add(float arc) { if (arc > 0.0001f) arcs.Add(arc); }
    }
}
