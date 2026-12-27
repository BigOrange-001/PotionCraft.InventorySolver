using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
        var minX=_points[0].X;
        var minY=_points[0].Y;
        var maxX=minX;
        var maxY=minY;
        for (var i=1;i<_points.Length;i++)
        {
            var p=_points[i];
            _arc[i]=_arc[i-1]+p.DistanceTo(_points[i-1]);
            minX=Math.Min(minX,p.X);
            minY=Math.Min(minY,p.Y);
            maxX=Math.Max(maxX,p.X);
            maxY=Math.Max(maxY,p.Y);
        }
        Points = Array.AsReadOnly(_points);
        Bounds = new Bounds2(minX,minY,maxX,maxY);
    }
    public IReadOnlyList<Point2> Points { get; }
    public float Length => _arc[_arc.Length - 1];
    public Bounds2 Bounds { get; }
    // Only the hybrid search and template deduplication use this hash.
    // Most transient replay paths never need it. Zero is safe to recompute.
    private long _signature;
    public ulong Signature
    {
        get
        {
            var cached=Interlocked.Read(ref _signature);
            if (cached!=0) return unchecked((ulong)cached);
            ulong hash=14695981039346656037UL;
            foreach (var point in _points)
            {
                hash = (hash ^ unchecked((ulong)(long)Math.Round(point.X * 10000))) * 1099511628211UL;
                hash = (hash ^ unchecked((ulong)(long)Math.Round(point.Y * 10000))) * 1099511628211UL;
            }
            Interlocked.Exchange(ref _signature,unchecked((long)hash));
            return hash;
        }
    }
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
    // Cold probes only read an arc once. A view shares the immutable source
    // and replaces the last vertex, preserving the exact single-precision
    // length of Prefix (which can differ from the requested distance).
    internal readonly struct StrokeView
    {
        private readonly Polyline _source;
        private readonly int _last;
        internal readonly Point2 End;
        internal readonly float Length;
        internal int Count => _last + 1;
        internal Point2 this[int index] => index == _last ? End : _source._points[index];

        internal StrokeView(Polyline source)
        {
            _source = source;
            _last = source._points.Length - 1;
            End = source.End;
            Length = source.Length;
        }

        internal StrokeView(Polyline source, float distance)
        {
            _source = source;
            distance = Math.Max(0, Math.Min(source.Length, distance));
            int prior = source.FirstAfter(distance, false) - 1;
            var end = source.AtDistance(distance);
            float extra = source._points[prior].DistanceTo(end);
            bool append = extra > 1e-7f;
            _last = append ? prior + 1 : prior;
            End = append ? end : source._points[prior];
            Length = append ? source._arc[prior] + extra : source._arc[prior];
        }

        internal Bounds2 Bounds
        {
            get
            {
                if (_last == _source._points.Length - 1 &&
                    End.X == _source.End.X && End.Y == _source.End.Y) return _source.Bounds;
                float minX = End.X, minY = End.Y, maxX = End.X, maxY = End.Y;
                for (int i = 0; i < _last; i++)
                {
                    var p = _source._points[i];
                    minX = Math.Min(minX, p.X);
                    minY = Math.Min(minY, p.Y);
                    maxX = Math.Max(maxX, p.X);
                    maxY = Math.Max(maxY, p.Y);
                }
                return new Bounds2(minX, minY, maxX, maxY);
            }
        }

        internal Point2 Advance(float distance, ref int segment)
        {
            if (distance >= Length || _last == 0) return End;
            while (segment < _last && _source._arc[segment] < distance) ++segment;
            if (segment < _last) return _source.Interpolate(distance, segment);
            var start = _source._points[segment - 1];
            float cursor = _source._arc[segment - 1], span = Length - cursor;
            return span > 0 ? start + (End - start) * ((distance - cursor) / span) : End;
        }
    }

    public Polyline TailRelative(float distance)
    {
        var origin=AtDistance(distance);
        int first=FirstAfter(distance+1e-6f,true);
        var points=new Point2[_points.Length-first+1];
        for (int i=first;i<_points.Length;i++) points[1+i-first]=_points[i]-origin;
        return new Polyline(points);
    }
    // Same vertices as TailRelative(start).Prefix(length).Rotate(degrees).
    // Cut in translated coordinates first. Rounding differences in the
    // running arc matter at the final segment, especially after a portal.
    internal Polyline Stroke(float start,float length,float degrees)
    {
        var origin=AtDistance(start);
        int first=FirstAfter(start+1e-6f,true);
        if (first==_points.Length) return Empty;
        float arc=0;
        Point2 previous=default;
        var end=_points[^1]-origin;
        int stop=first;
        for (;stop<_points.Length;stop++)
        {
            var next=_points[stop]-origin;
            float after=arc+previous.DistanceTo(next);
            if (after>=length || stop==_points.Length-1)
            {
                end=after<=arc || stop==_points.Length-1 && length>=after ? next :
                    previous+(next-previous)*((length-arc)/(after-arc));
                break;
            }
            previous=next;
            arc=after;
        }
        int n=stop-first+1;
        var points=new Point2[n+(previous.DistanceTo(end)>1e-7f ? 1 : 0)];
        for (int i=1;i<n;i++) points[i]=_points[first+i-1]-origin;
        if (points.Length>n) points[n]=end;
        if (Math.Abs(degrees)>1e-6f) RotatePoints(points,points,degrees);
        return new Polyline(points);
    }

    // Accumulate arc lengths exactly as successive Append calls do, without
    // rebuilding a polyline just to notify a replay observer after each throw.
    internal void MeasureAppend(ref Point2 end,ref float arc)
    {
        var origin=end;
        for (int i=1;i<_points.Length;i++)
        {
            var p=origin+_points[i];
            arc+=p.DistanceTo(end);
            end=p;
        }
    }
    public Polyline Rotate(float degrees)
    {
        var points=new Point2[_points.Length];
        RotatePoints(_points,points,degrees);
        return new Polyline(points);
    }
    private static void RotatePoints(Point2[] source,Point2[] points,float degrees)
    {
        var radians=degrees*Math.PI/180;
        var sin=Math.Sin(radians);
        var cos=Math.Cos(radians);
        for (int i=0;i<points.Length;i++)
        {
            var p=source[i];
            points[i]=new Point2((float)(p.X*cos-p.Y*sin),(float)(p.X*sin+p.Y*cos));
        }
    }

    // Batch a run of queued ingredients. Keep the addition order
    // identical to successive Append calls, including each single-precision
    // rounding at a material boundary. Build bounds and arcs only once.
    internal static Polyline JoinQueued(IReadOnlyList<Polyline> queue)
    {
        if (queue.Count==0) return Empty;
        int length=1;
        foreach (var part in queue) length+=part._points.Length-1;
        var points=new Point2[length];
        Array.Copy(queue[0]._points,points,queue[0]._points.Length);
        int at=queue[0]._points.Length;
        for (int i=1;i<queue.Count;i++)
        {
            var origin=points[at-1];
            var part=queue[i]._points;
            for (int j=1;j<part.Length;j++) points[at++]=origin+part[j];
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
