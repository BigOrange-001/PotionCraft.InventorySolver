using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

// The x-axis points from the base through the effect. For a fixed prefix the
// remaining displacement must cancel y and reach at least the target x.
// Bounds are outer bounds only. Never treat their overlap as a valid route.
internal sealed class PourRayTrack
{
    internal readonly struct Vertex
    {
        public readonly float X, Y, Arc;
        public Vertex(Point2 p, Point2 axis, float arc)
        { X = Point2.Dot(axis, p); Y = Point2.Cross(axis, p); Arc = arc; }
    }

    private readonly Vertex _a, _b;
    private readonly PourRayTrack? _left, _right;
    private readonly float _maxX, _minY, _maxY;
    private const float Epsilon = .00001f;

    public static PourRayTrack Build(IngredientPathProfile profile, Point2 axis,bool partial=false)
    {
        var path = profile.Full;
        var min = partial && !profile.Definition.IsTeleportation ? 0 : path.Length * profile.Definition.UngroundFraction;
        var points = new List<Vertex>(path.Points.Count + 1) { new(path.AtDistance(min), axis, min) };
        for (var i = 1; i < path.Points.Count; i++)
            if (path.ArcAt(i) > min) points.Add(new Vertex(path.Points[i], axis, path.ArcAt(i)));
        return new PourRayTrack(points, 0, points.Count - 1);
    }

    // A point track lets one-material closures use the same solver.
    public static readonly PourRayTrack Zero = new(new[] { default(Vertex) }, 0, 0);

    private PourRayTrack(IReadOnlyList<Vertex> points, int first, int last)
    {
        _a = points[first]; _b = points[last];
        if (last - first <= 1)
        {
            _maxX = Math.Max(_a.X, _b.X);
            _minY = Math.Min(_a.Y, _b.Y); _maxY = Math.Max(_a.Y, _b.Y);
            return;
        }
        var mid = (first + last) / 2;
        _left = new PourRayTrack(points, first, mid);
        _right = new PourRayTrack(points, mid, last);
        _maxX = Math.Max(_left._maxX, _right._maxX);
        _minY = Math.Min(_left._minY, _right._minY);
        _maxY = Math.Max(_left._maxY, _right._maxY);
    }

    public bool Overlaps(PourRayTrack other, float x, float y, float margin) =>
        _maxX + other._maxX >= x - margin && _minY + other._minY <= y + margin &&
        _maxY + other._maxY >= y - margin;

    // True stops this traversal, either on a verified hit or at the caller's budget.
    public bool Visit(PourRayTrack other, float x, float y, float margin,
        Func<float, float, bool> tryArcs, Func<bool> stop)
    {
        if (!Overlaps(other, x, y, margin + Epsilon)) return false;
        if (stop()) return true;
        if (_left != null && (other._left == null || _b.Arc - _a.Arc >= other._b.Arc - other._a.Arc))
            return _right!.Visit(other, x, y, margin, tryArcs, stop) ||
                _left.Visit(other, x, y, margin, tryArcs, stop);
        if (other._left != null)
            return Visit(other._right!, x, y, margin, tryArcs, stop) ||
                Visit(other._left, x, y, margin, tryArcs, stop);
        return Clip(other, x, y, margin, tryArcs);
    }

    // Each pair of segments sweeps a parallelogram, including the degenerate
    // case of parallel tangents. Intersect in (t,u) space, not by sampling grind %.
    private bool Clip(PourRayTrack other, float x, float y, float margin, Func<float, float, bool> visit)
    {
        var a = _a; var b = other._a;
        var dx = _b.X - a.X; var dy = _b.Y - a.Y;
        var ex = other._b.X - b.X; var ey = other._b.Y - b.Y;
        var da = _b.Arc - a.Arc; var db = other._b.Arc - b.Arc;
        var need = x - a.X - b.X;
        var side = y - a.Y - b.Y;
        bool Emit(float t, float u) => visit(a.Arc + Math.Clamp(t, 0, 1) * da, b.Arc + Math.Clamp(u, 0, 1) * db);

        if (Math.Max(Math.Abs(dy), Math.Abs(ey)) < Epsilon)
        {
            if (Math.Abs(side) > margin + 3 * Epsilon) return false;
            // Both parallel to the ray. Try maximum reach and an interior allocation.
            var t = dx > 0 ? 1f : 0f; var u = ex > 0 ? 1f : 0f;
            if (Emit(t, u)) return true;
            var span = Math.Abs(dx) + Math.Abs(ex);
            if (span < Epsilon) return false;
            var s = Math.Clamp((need - Math.Min(0, dx) - Math.Min(0, ex)) / span, 0, 1);
            return Emit(dx > 0 ? s : 1 - s, ex > 0 ? s : 1 - s);
        }

        // Eliminate the variable with larger lateral slope for numerical stability.
        var swap = Math.Abs(dy) > Math.Abs(ey);
        if (swap) { (dy, ey) = (ey, dy); (dx, ex) = (ex, dx); }
        var lo = 0f; var hi = 1f;
        var c = Math.Clamp(side, Math.Min(0, dy) + Math.Min(0, ey), Math.Max(0, dy) + Math.Max(0, ey)) / ey;
        var m = -dy / ey; // u = c + m*t
        if (!AtLeast(m, -c, ref lo, ref hi) || !AtLeast(-m, c - 1, ref lo, ref hi) ||
            !AtLeast(dx + ex * m, need - margin - ex * c, ref lo, ref hi)) return false;
        bool At(float t) => swap ? Emit(c + m * t, t) : Emit(t, c + m * t);
        // A wall may invalidate one ordering of travel even with the same endpoint.
        if (At((lo + hi) * .5f)) return true;
        if (hi - lo <= Epsilon) return false;
        if (At(hi) || At(lo)) return true;
        // When a long feasible interval crosses several obstacle shadows,
        // test its two interior halves before abandoning this pair of arcs.
        return (hi - lo) * Math.Max(da, db) > .05f &&
            (At(lo + (hi - lo) * .25f) || At(lo + (hi - lo) * .75f));
    }

    private static bool AtLeast(float slope, float bound, ref float lo, ref float hi)
    {
        if (Math.Abs(slope) < Epsilon) return bound <= Epsilon;
        if (slope > 0) lo = Math.Max(lo, bound / slope);
        else hi = Math.Min(hi, bound / slope);
        return lo <= hi + Epsilon;
    }
}
