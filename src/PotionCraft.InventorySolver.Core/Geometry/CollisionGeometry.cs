using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Geometry;

public readonly struct Bounds2
{
    public Bounds2(float minX, float minY, float maxX, float maxY) { MinX = minX; MinY = minY; MaxX = maxX; MaxY = maxY; }
    public float MinX { get; }
    public float MinY { get; }
    public float MaxX { get; }
    public float MaxY { get; }
    public bool Contains(Point2 p, float inset = 0) => p.X >= MinX + inset && p.X <= MaxX - inset && p.Y >= MinY + inset && p.Y <= MaxY - inset;
    public bool Overlaps(Bounds2 b) => MaxX >= b.MinX && b.MaxX >= MinX && MaxY >= b.MinY && b.MaxY >= MinY;
    public Bounds2 Expand(float r) => new Bounds2(MinX - r, MinY - r, MaxX + r, MaxY + r);
    public Bounds2 Translate(Point2 p) => new Bounds2(MinX + p.X, MinY + p.Y, MaxX + p.X, MaxY + p.Y);
    public static Bounds2 Segment(Point2 a, Point2 b) => new Bounds2(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    public static Bounds2 Points(IEnumerable<Point2> points)
    {
        var minX = float.PositiveInfinity; var minY = float.PositiveInfinity;
        var maxX = float.NegativeInfinity; var maxY = float.NegativeInfinity;
        foreach (var point in points) { minX = Math.Min(minX, point.X); minY = Math.Min(minY, point.Y); maxX = Math.Max(maxX, point.X); maxY = Math.Max(maxY, point.Y); }
        return new Bounds2(minX, minY, maxX, maxY);
    }
}

public enum ZoneKind { Strong, Weak, Heal, Excluded, ForcefieldEdge, Swamp }

public readonly struct HitInterval
{
    public HitInterval(float start, float end, ZoneKind kind) { Start = Math.Max(0, start); End = Math.Min(1, end); Kind = kind; }
    public float Start { get; }
    public float End { get; }
    public ZoneKind Kind { get; }
}

public sealed class ZoneShape
{
    private readonly Point2[] _polygon;
    private readonly ZoneShape[] _edges;
    private ZoneShape(ZoneKind kind, Point2 center, float radius, Point2 xAxis, Point2 yAxis, Point2 half, Point2[] polygon, int shape)
    {
        Kind = kind; Center = center; Radius = radius; XAxis = xAxis; YAxis = yAxis; Half = half; _polygon = polygon; Shape = shape;
        Vertices = Array.AsReadOnly(polygon);
        Bounds = shape == 0 ? new Bounds2(center.X - radius, center.Y - radius, center.X + radius, center.Y + radius) :
            shape == 1 ? Bounds2.Points(new[] { center + xAxis * half.X + yAxis * half.Y, center + xAxis * half.X - yAxis * half.Y,
                center - xAxis * half.X + yAxis * half.Y, center - xAxis * half.X - yAxis * half.Y }).Expand(radius) : Bounds2.Points(polygon);
        _edges = shape == 2 ? new ZoneShape[polygon.Length] : Array.Empty<ZoneShape>();
        for (var i = 0; i < _edges.Length; i++) _edges[i] = Edge(kind, polygon[i], polygon[(i + 1) % polygon.Length]);
    }
    public ZoneKind Kind { get; }
    public Point2 Center { get; }
    public float Radius { get; }
    public Point2 XAxis { get; }
    public Point2 YAxis { get; }
    public Point2 Half { get; }
    public int Shape { get; }
    public IReadOnlyList<Point2> Vertices { get; }
    public Bounds2 Bounds { get; }
    public static ZoneShape Circle(ZoneKind kind, Point2 center, float radius) => new ZoneShape(kind, center, radius, default, default, default, Array.Empty<Point2>(), 0);
    public static ZoneShape Box(ZoneKind kind, Point2 center, Point2 xAxis, Point2 yAxis, Point2 half, float edgeRadius = 0) =>
        new ZoneShape(kind, center, edgeRadius, xAxis, yAxis, half, Array.Empty<Point2>(), 1);
    public static ZoneShape Polygon(ZoneKind kind, IEnumerable<Point2> vertices)
    { var p = vertices.ToArray(); if (p.Length < 3) throw new ArgumentException("Polygon requires three vertices."); return new ZoneShape(kind, default, 0, default, default, default, p, 2); }
    public static ZoneShape Edge(ZoneKind kind, Point2 a, Point2 b, float radius = 0)
    { var delta = b - a; var length = delta.Length; var axis = length > 0 ? delta / length : new Point2(1, 0); return Box(kind, (a + b) * 0.5f, axis, new Point2(-axis.Y, axis.X), new Point2(length * 0.5f, 0), radius); }

    public bool IntersectsCircle(Point2 point, float radius)
    {
        if (Shape == 0)
        {
            var r = Radius + radius;
            var d = point - Center;
            return Point2.Dot(d, d) <= r * r;
        }
        if (Shape == 1)
        {
            var rel = point - Center;
            var lx = Point2.Dot(rel, XAxis);
            var ly = Point2.Dot(rel, YAxis);
            var cx = Math.Max(-Half.X, Math.Min(Half.X, lx));
            var cy = Math.Max(-Half.Y, Math.Min(Half.Y, ly));
            var dx = lx - cx;
            var dy = ly - cy;
            var r = Radius + radius;
            return dx * dx + dy * dy <= r * r;
        }
        if (!Bounds.Expand(radius).Contains(point)) return false;
        if (Inside(_polygon, point)) return true;
        var r2 = radius * radius;
        for (var i = 0; i < _polygon.Length; i++)
        {
            var a = _polygon[i];
            var ab = _polygon[(i + 1) % _polygon.Length] - a;
            var len2 = Point2.Dot(ab, ab);
            var t = len2 > 1e-12f ? Math.Max(0f, Math.Min(1f, Point2.Dot(point - a, ab) / len2)) : 0f;
            var delta = point - (a + ab * t);
            if (Point2.Dot(delta, delta) <= r2) return true;
        }
        return false;
    }

    public void Intersections(Point2 a, Point2 b, float bottleRadius, List<HitInterval> hits)
    {
        if (Shape == 0) { AddCircle(a, b, Center, Radius + bottleRadius, Kind, hits); return; }
        if (Shape == 1)
        {
            var localA = new Point2(Point2.Dot(a - Center, XAxis), Point2.Dot(a - Center, YAxis));
            var localB = new Point2(Point2.Dot(b - Center, XAxis), Point2.Dot(b - Center, YAxis));
            var start = hits.Count; var radius = bottleRadius + Radius;
            AddRect(localA, localB, Half.X + radius, Half.Y, Kind, hits);
            AddRect(localA, localB, Half.X, Half.Y + radius, Kind, hits);
            if (radius > 0)
            {
                AddCircle(localA, localB, new Point2(-Half.X, -Half.Y), radius, Kind, hits);
                AddCircle(localA, localB, new Point2(-Half.X, Half.Y), radius, Kind, hits);
                AddCircle(localA, localB, new Point2(Half.X, -Half.Y), radius, Kind, hits);
                AddCircle(localA, localB, new Point2(Half.X, Half.Y), radius, Kind, hits);
            }
            if (hits.Count > start)
            {
                float lo = 1, hi = 0;
                for (var i = start; i < hits.Count; i++) { lo = Math.Min(lo, hits[i].Start); hi = Math.Max(hi, hits[i].End); }
                hits.RemoveRange(start, hits.Count - start); hits.Add(new HitInterval(lo, hi, Kind));
            }
            return;
        }
        var cuts = ArrayPool<float>.Shared.Rent(_polygon.Length + 2);
        try
        {
            var count = 2; cuts[0] = 0; cuts[1] = 1;
            for (var i = 0; i < _polygon.Length; i++)
            {
                var c = _polygon[i]; var d = _polygon[(i + 1) % _polygon.Length];
                if (LineIntersection(a, b, c, d, out var t)) cuts[count++] = t;
                _edges[i].Intersections(a, b, bottleRadius, hits);
            }
            Array.Sort(cuts, 0, count);
            for (var i = 1; i < count; i++)
                if (Inside(_polygon, a + (b - a) * ((cuts[i - 1] + cuts[i]) * 0.5f))) hits.Add(new HitInterval(cuts[i - 1], cuts[i], Kind));
        }
        finally { ArrayPool<float>.Shared.Return(cuts); }
    }

    public static bool Inside(IReadOnlyList<Point2> polygon, Point2 point)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var a = polygon[i]; var b = polygon[j];
            if ((a.Y > point.Y) != (b.Y > point.Y) && point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }
    public static bool LineIntersection(Point2 a, Point2 b, Point2 c, Point2 d, out float t)
    {
        var ab = b - a; var cd = d - c; var denominator = Point2.Cross(ab, cd); t = 0;
        if (Math.Abs(denominator) < 1e-9f) return false;
        t = Point2.Cross(c - a, cd) / denominator; var u = Point2.Cross(c - a, ab) / denominator;
        return t >= 0 && t <= 1 && u >= 0 && u <= 1;
    }
    private static void AddRect(Point2 a, Point2 b, float hx, float hy, ZoneKind kind, List<HitInterval> hits)
    {
        float lo = 0, hi = 1; var d = b - a;
        if (Slab(a.X, d.X, hx, ref lo, ref hi) && Slab(a.Y, d.Y, hy, ref lo, ref hi)) hits.Add(new HitInterval(lo, hi, kind));
    }
    private static bool Slab(float p, float delta, float half, ref float lo, ref float hi)
    {
        if (Math.Abs(delta) < 1e-10f) return Math.Abs(p) <= half;
        var a = (-half - p) / delta; var b = (half - p) / delta;
        lo = Math.Max(lo, Math.Min(a, b)); hi = Math.Min(hi, Math.Max(a, b)); return lo <= hi;
    }
    private static void AddCircle(Point2 a, Point2 b, Point2 center, float radius, ZoneKind kind, List<HitInterval> hits)
    {
        var delta = b - a; var offset = a - center;
        double aa = Point2.Dot(delta, delta), bb = 2 * Point2.Dot(offset, delta), cc = Point2.Dot(offset, offset) - radius * radius;
        if (aa < 1e-18) { if (cc <= 0) hits.Add(new HitInterval(0, 1, kind)); return; }
        var discriminant = bb * bb - 4 * aa * cc; if (discriminant < 0) return;
        var root = Math.Sqrt(discriminant); var lo = (float)((-bb - root) / (2 * aa)); var hi = (float)((-bb + root) / (2 * aa));
        if (hi >= 0 && lo <= 1) hits.Add(new HitInterval(lo, hi, kind));
    }
}

public sealed class SpatialHash
{
    private readonly ZoneShape[] _shapes;
    private readonly float _cell;
    private readonly (int x,int y)[] _first;
    private readonly int _x0, _y0, _x1, _y1, _height;
    private readonly int[]? _offsets, _items;
    private readonly Dictionary<long,List<int>>? _sparse;

    public SpatialHash(IEnumerable<ZoneShape> shapes, float cell = 1, CancellationToken cancellation = default)
    {
        if (!(cell > 0) || !float.IsFinite(cell)) throw new ArgumentOutOfRangeException(nameof(cell));
        _shapes = shapes.ToArray();
        _cell = cell;
        _first = new (int,int)[_shapes.Length];
        _x0 = _y0 = int.MaxValue;
        _x1 = _y1 = int.MinValue;
        if (_shapes.Length==0) return;
        for (int i=0;i<_shapes.Length;i++)
        {
            if ((i&127)==0) cancellation.ThrowIfCancellationRequested();
            var b=_shapes[i].Bounds;
            var x=Cell(b.MinX);
            var y=Cell(b.MinY);
            _first[i]=(x,y);
            _x0=Math.Min(_x0,x);
            _y0=Math.Min(_y0,y);
            _x1=Math.Max(_x1,Cell(b.MaxX));
            _y1=Math.Max(_y1,Cell(b.MaxY));
        }

        // A compact index for ordinary maps. Keep widely separated custom
        // shapes sparse, regardless of the distance between them.
        long width=(long)_x1-_x0+1, height=(long)_y1-_y0+1;
        const int maxCells=1024*1024;
        if (width>maxCells || height>maxCells || width*height>Math.Min(maxCells,4096L+32L*_shapes.Length))
            _sparse=new Dictionary<long,List<int>>();
        else
        {
            _height=(int)height;
            _offsets=new int[(int)(width*height)+1];
        }
        for (int i=0;i<_shapes.Length;i++)
        {
            if ((i&127)==0) cancellation.ThrowIfCancellationRequested();
            var b=_shapes[i].Bounds;
            int endX=Cell(b.MaxX),endY=Cell(b.MaxY);
            for (int x=_first[i].x;x<=endX;x++)
            for (int y=_first[i].y;y<=endY;y++)
            {
                if (_offsets!=null) _offsets[Slot(x,y)]++;
                else
                {
                    var key=Key(x,y);
                    if (!_sparse!.TryGetValue(key,out var list)) _sparse[key]=list=new List<int>();
                    list.Add(i);
                }
            }
        }
        if (_offsets==null) return;
        // First accumulate end offsets. Filling backwards converts them
        // to start offsets and preserves the original order in each cell.
        for (int j=1;j<_offsets.Length;j++) _offsets[j]=checked(_offsets[j]+_offsets[j-1]);
        _items=new int[_offsets[^1]];
        for (int i=_shapes.Length-1;i>=0;i--)
        {
            if ((i&127)==0) cancellation.ThrowIfCancellationRequested();
            var b=_shapes[i].Bounds;
            int endX=Cell(b.MaxX),endY=Cell(b.MaxY);
            for (int x=_first[i].x;x<=endX;x++)
            for (int y=_first[i].y;y<=endY;y++)
                _items[--_offsets[Slot(x,y)]]=i;
        }
    }
    private int Cell(float n) => (int)Math.Floor(n / _cell);
    private int Slot(int x,int y) => (x-_x0)*_height+(y-_y0);
    private static long Key(int x, int y) => unchecked(((long)(x * 2654435761u) << 32) | (uint)y);

    public void Query(Bounds2 bounds, List<ZoneShape> result, HashSet<int> seen)
    {
        // Preserve the public scratch-set contract for external callers.
        seen.Clear();
        Scan(bounds,result,seen);
    }
    internal void Query(Bounds2 bounds,List<ZoneShape> result) => Scan(bounds,result,null);
    internal bool AnyOverlap(Bounds2 bounds) => Scan(bounds,null,null);

    private bool Scan(Bounds2 bounds,List<ZoneShape>? result,HashSet<int>? seen)
    {
        result?.Clear();
        int x0=Math.Max(_x0,Cell(bounds.MinX)), y0=Math.Max(_y0,Cell(bounds.MinY));
        int x1=Math.Min(_x1,Cell(bounds.MaxX)), y1=Math.Min(_y1,Cell(bounds.MaxY));
        for (int x=x0;x<=x1;x++)
        for (int y=y0;y<=y1;y++)
        {
            int start,end;
            List<int>? list=null;
            if (_offsets!=null)
            {
                int slot=Slot(x,y);
                start=_offsets[slot];
                end=_offsets[slot+1];
            }
            else
            {
                if (!_sparse!.TryGetValue(Key(x,y),out list)) continue;
                start=0;
                end=list.Count;
            }
            for (int j=start;j<end;j++)
            {
                int i=list==null ? _items![j] : list[j];
                // A shape and a query each cover a rectangle of cells.
                // Their first shared cell is (max of the two left edges,
                // max of the two bottom edges). Visit the shape only there.
                var first=_first[i];
                if (x!=x0 && x!=first.x || y!=y0 && y!=first.y) continue;
                seen?.Add(i);
                var shape=_shapes[i];
                if (!shape.Bounds.Overlaps(bounds)) continue;
                if (result==null) return true;
                result.Add(shape);
            }
        }
        return result is {Count:>0};
    }
}
