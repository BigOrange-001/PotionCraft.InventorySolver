using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Geometry;

public readonly struct CubicSegment
{
    public CubicSegment(Point2 p0, Point2 p1, Point2 p2, Point2 p3, float samplingLength = -1)
    { P0 = p0; P1 = p1; P2 = p2; P3 = p3; SamplingLength = samplingLength; }
    public Point2 P0 { get; }
    public Point2 P1 { get; }
    public Point2 P2 { get; }
    public Point2 P3 { get; }
    // Native assets can contain a serialized length cache. It controls sampling subdivisions,
    // even when it differs from a new 200-sample geometric estimate.
    public float SamplingLength { get; }
    public Point2 At(float t)
    {
        t = Math.Max(0, Math.Min(1, t)); var s = 1 - t;
        return P0 * (s * s * s) + P1 * (3 * t * s * s) + P2 * (3 * t * t * s) + P3 * (t * t * t);
    }
    public float EstimateLength()
    {
        float length = 0; var previous = P0;
        for (var i = 1; i <= 200; i++) { var p = At(i / 200f); length += p.DistanceTo(previous); previous = p; }
        return length;
    }
}

public sealed class Polyline
{
    private readonly Point2[] _points;
    private readonly float[] _arc;
    public Polyline(IEnumerable<Point2> points) : this(points.ToArray()) { }
    // The internal operations below create arrays exclusively for the
    // result. Public inputs must still be copied to keep paths immutable.
    private Polyline(Point2[] owned)
    {
        _points = owned.Length==0 ? new[] { new Point2(0,0) } : owned;
        _arc = new float[_points.Length];
        for (var i = 1; i < _points.Length; i++) _arc[i] = _arc[i - 1] + _points[i].DistanceTo(_points[i - 1]);
        Points = Array.AsReadOnly(_points);
        Bounds = Bounds2.Points(_points);
        ulong hash = 14695981039346656037UL;
        foreach (var point in _points)
        {
            hash = (hash ^ unchecked((ulong)(long)Math.Round(point.X * 10000))) * 1099511628211UL;
            hash = (hash ^ unchecked((ulong)(long)Math.Round(point.Y * 10000))) * 1099511628211UL;
        }
        Signature = hash;
    }
    public IReadOnlyList<Point2> Points { get; }
    public float Length => _arc[_arc.Length - 1];
    public Bounds2 Bounds { get; }
    public ulong Signature { get; }
    public Point2 End => _points[_points.Length - 1];
    public float ArcAt(int index) => _arc[index];
    public Point2 AtDistance(float distance)
    {
        distance = Math.Max(0, Math.Min(Length, distance));
        if (_points.Length < 2 || distance >= Length) return End;
        var lo = 1; var hi = _arc.Length - 1;
        while (lo < hi) { var mid = (lo + hi) / 2; if (_arc[mid] < distance) lo = mid + 1; else hi = mid; }
        return Interpolate(distance, lo);
    }
    // Physical stirring visits the arc in increasing order. Keep the
    // cursor on the stack of that replay, never on the shared polyline.
    internal Point2 Advance(float distance, ref int segment)
    {
        if (distance >= Length || _points.Length < 2) return End;
        while (segment < _arc.Length - 1 && _arc[segment] < distance) segment++;
        return Interpolate(distance, segment);
    }
    private Point2 Interpolate(float distance, int lo)
    {
        var span = _arc[lo] - _arc[lo - 1];
        return span > 0 ? _points[lo - 1] + (_points[lo] - _points[lo - 1]) * ((distance - _arc[lo - 1]) / span) : _points[lo];
    }
    internal int FirstAfter(float distance,bool strict)
    {
        int lo=1,hi=_arc.Length;
        while (lo<hi)
        {
            int mid=(lo+hi)/2;
            if (strict ? _arc[mid]<=distance : _arc[mid]<distance) lo=mid+1;
            else hi=mid;
        }
        return lo;
    }
    public Polyline Prefix(float distance)
    {
        distance=Math.Max(0,Math.Min(Length,distance));
        int count=FirstAfter(distance,false);
        var end=AtDistance(distance);
        var append=_points[count-1].DistanceTo(end)>1e-7f;
        var points=new Point2[count+(append ? 1 : 0)];
        Array.Copy(_points,points,count);
        if (append) points[count]=end;
        return new Polyline(points);
    }
    public Polyline TailRelative(float distance)
    {
        var origin=AtDistance(distance);
        int first=FirstAfter(distance+1e-6f,true);
        var points=new Point2[_points.Length-first+1];
        for (int i=first;i<_points.Length;i++) points[1+i-first]=_points[i]-origin;
        return new Polyline(points);
    }
    public Polyline Rotate(float degrees)
    {
        var radians=degrees*Math.PI/180;
        var sin=Math.Sin(radians);
        var cos=Math.Cos(radians);
        var points=new Point2[_points.Length];
        for (int i=0;i<points.Length;i++)
        {
            var p=_points[i];
            points[i]=new Point2((float)(p.X*cos-p.Y*sin),(float)(p.X*sin+p.Y*cos));
        }
        return new Polyline(points);
    }
    public Polyline Append(Polyline next)
    {
        var points=new Point2[_points.Length+next._points.Length-1];
        Array.Copy(_points,points,_points.Length);
        for (int i=1;i<next._points.Length;i++) points[_points.Length+i-1]=End+next._points[i];
        return new Polyline(points);
    }
    public static Polyline Empty { get; } = new Polyline(new[] { new Point2(0, 0) });
}

// The game sums each segment's share in single precision, before mapping to world space.
// A single totalLength * fraction can miss the native stop on long, winding ingredients.
internal sealed class GrindPath
{
    public readonly Polyline Path;
    private readonly float[] _fractions;
    private readonly float[] _shares;
    public GrindPath(Polyline local, Polyline mapped)
    {
        Path = mapped;
        _fractions = new float[local.Points.Count];
        _shares = new float[local.Points.Count];
        if (local.Length <= 0) return;
        for (var i = 1; i < _fractions.Length; ++i)
        {
            _shares[i] = local.Points[i].DistanceTo(local.Points[i - 1]) / local.Length;
            _fractions[i] = Math.Min(1f, _fractions[i - 1] + _shares[i]);
        }
    }

    public float Arc(float fraction)
    {
        if (fraction <= 0) return 0;
        if (fraction >= _fractions[_fractions.Length - 1]) return Path.Length;
        int i = 1, hi = _fractions.Length - 1;
        while (i < hi)
        {
            var mid = (i + hi) / 2;
            if (_fractions[mid] <= fraction) i = mid + 1;
            else hi = mid;
        }
        // Only the cumulative fraction is clamped. On the final segment the
        // game still interpolates backwards using the original, unclamped share.
        var t = Math.Clamp(1f - (_fractions[i] - fraction) / _shares[i], 0f, 1f);
        return Path.ArcAt(i - 1) + t * (Path.ArcAt(i) - Path.ArcAt(i - 1));
    }

    public float Fraction(float arc)
    {
        if (arc <= 0) return 0;
        if (arc >= Path.Length) return 1;
        var i = Path.FirstAfter(arc, false);
        var t = (arc - Path.ArcAt(i - 1)) / (Path.ArcAt(i) - Path.ArcAt(i - 1));
        return Math.Max(_fractions[i - 1], _fractions[i] - (1f - t) * _shares[i]);
    }
}

public static class PathGeometry
{
    // Independently implemented sampling contract: 200 subdivisions for each curve's length,
    // then ceil(length*10) curve samples and a carried equal-spacing accumulator across curves.
    public static Polyline Reconstruct(IReadOnlyList<CubicSegment> curves, float spacing)
    {
        if (curves.Count == 0 || spacing <= 0) throw new ArgumentException("A non-empty path and positive spacing are required.");
        var points = new List<Point2> { curves[0].P0 }; var previous = points[0]; float carried = 0;
        foreach (var curve in curves)
        {
            var divisions = Math.Max(1, (int)Math.Ceiling((curve.SamplingLength >= 0 ? curve.SamplingLength : curve.EstimateLength()) * 10));
            for (var i = 0; i <= divisions; i++)
            {
                var p = curve.At((float)i / divisions); carried += p.DistanceTo(previous);
                while (carried >= spacing)
                {
                    carried -= spacing; var delta = previous - p; var length = delta.Length;
                    var sample = length > 0 ? p + delta * (carried / length) : p;
                    points.Add(sample); previous = sample;
                }
                previous = p;
            }
        }
        var end = curves[curves.Count - 1].P3;
        if (points[points.Count - 1].DistanceTo(end) > 1e-7f) points.Add(end);
        return new Polyline(points);
    }

    public static float GrindPrefix(float start, float grind) => Math.Max(0, Math.Min(1, start + Math.Max(0, Math.Min(1, grind)) * (1 - start)));
    public static Polyline Grind(Polyline complete, float start, float grind) =>
        complete.Prefix(new GrindPath(complete, complete).Arc(GrindPrefix(start, grind)));
}
