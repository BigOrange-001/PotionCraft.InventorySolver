using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed class GrindTemplate
{
    internal GrindTemplate(float grind, Polyline path) { Grind = grind; Path = path; }
    public float Grind { get; }
    public Polyline Path { get; }
    public Bounds2 Bounds => Path.Bounds;
}

// Reconstruct once at initialization. Hot-loop templates and polish both reuse sampled arcs.
public sealed class IngredientPathProfile
{
    private readonly GrindPath _default, _full;
    private readonly Lazy<PourRayTrack> _track;
    internal PourRayTrack GroundTrack => _track.Value;
    private readonly Lazy<WaterEnvelope> _water;
    internal WaterEnvelope Water => _water.Value;
    private readonly Dictionary<int, GrindPath> _cached;
    // Avoid enumerating every lock of a full ConcurrentDictionary on
    // each off-template grind. All stock views share one admission count.
    private sealed class Prefixes
    {
        internal readonly ConcurrentDictionary<int,Polyline> Items=new();
        private int _reserved;
        internal void Admit(int key,Polyline value)
        {
            if (Volatile.Read(ref _reserved)>=256) return;
            if (Interlocked.Increment(ref _reserved)<=256 && Items.TryAdd(key,value)) return;
            Interlocked.Decrement(ref _reserved);
        }
    }
    private readonly Prefixes _prefixes;
    private static readonly ConditionalWeakTable<IngredientDefinition, IngredientPathProfile> GeometryCache = new();
    public static IngredientPathProfile For(IngredientDefinition definition,int stock) => new IngredientPathProfile(GeometryCache.GetValue(definition,d=>new IngredientPathProfile(d,0)),stock);
    private IngredientPathProfile(IngredientPathProfile source,int stock)
    { Definition=source.Definition;Stock=stock;_default=source._default;_cached=source._cached;_prefixes=source._prefixes;_full=source._full;_water=source._water;_track=source._track;HasCacheDifference=source.HasCacheDifference;Templates=source.Templates; }
    public IngredientPathProfile(IngredientDefinition definition, int stock)
    {
        Definition = definition; Stock = stock; _prefixes=new Prefixes();
        var reconstructed = PathGeometry.Reconstruct(definition.Curves, definition.Spacing);
        bool Differs(Polyline native) => native.Points.Count != reconstructed.Points.Count ||
            native.Points.Where((p, i) => i < reconstructed.Points.Count && p.DistanceTo(reconstructed.Points[i]) > 0.00001f).Any();
        HasCacheDifference = definition.NativePoints != null && Differs(definition.NativePoints) || definition.Caches.Any(c => Differs(c.Path));
        GrindPath Map(Polyline local) => new GrindPath(local,
            new Polyline(local.Points.Select(p => definition.AxisX * p.X + definition.AxisY * p.Y)));
        _default = Map(definition.NativePoints ?? reconstructed);
        _cached = definition.Caches.ToDictionary(c => c.PrefixKey, c => Map(c.Path));
        _full = Source(1);
        _track = new Lazy<PourRayTrack>(()=>PourRayTrack.Build(this,new Point2(1,0)),true);
        _water = new Lazy<WaterEnvelope>(()=>new WaterEnvelope(Full),true);
        var grinds = new List<float> { 0, 0.25f, 0.5f, 0.75f, 1 };
        var features = new List<(float Grind, float Importance)>();
        var farthest = 0; var radius = 0f;
        for (var i = 1; i < Full.Points.Count; i++)
        {
            var r = Full.Points[i].Length; if (r > radius) { radius = r; farthest = i; }
            if (i + 1 >= Full.Points.Count) continue;
            var before = Full.Points[i] - Full.Points[i - 1]; var after = Full.Points[i + 1] - Full.Points[i];
            var extremum = before.X * after.X < 0 || before.Y * after.Y < 0;
            if (extremum) features.Add((GrindAtArc(Full.ArcAt(i)), r + 100));
            if (i > 1)
            {
                var previous = Full.Points[i - 1] - Full.Points[i - 2];
                var c0 = previous.X * before.Y - previous.Y * before.X;
                var c1 = before.X * after.Y - before.Y * after.X;
                // Ignore floating-point wiggles in straight sampled segments.
                if (c0 * c1 < -1e-12f) features.Add((GrindAtArc(Full.ArcAt(i)), r));
            }
        }
        features.Add((GrindAtArc(Full.ArcAt(farthest)), radius + 1000));
        foreach (var feature in features.OrderByDescending(f => f.Importance))
        {
            var g = Math.Max(0, Math.Min(1, (float)Math.Round(feature.Grind * 1000) / 1000));
            if (grinds.All(existing => Math.Abs(existing - g) >= 0.02f)) grinds.Add(g);
            if (grinds.Count >= 11) break;
        }
        var templates = new List<GrindTemplate>();
        foreach (var g in grinds.OrderBy(g => g))
        {
            var path = AtGrind(g);
            if (templates.Any(t => t.Path.Signature == path.Signature)) continue;
            templates.Add(new GrindTemplate(g, path));
        }
        Templates = templates.AsReadOnly();
    }
    public IngredientDefinition Definition { get; }
    public int Stock { get; }
    public Polyline Full => _full.Path;
    internal float MaxTravel => _cached.Values.Aggregate(_default.Path.Length, (longest, path) => Math.Max(longest, path.Path.Length));
    public bool HasCacheDifference { get; }
    public IReadOnlyList<GrindTemplate> Templates { get; }
    public float GrindAtArc(float arc) => Math.Max(0, Math.Min(1, (_full.Fraction(arc) - Definition.UngroundFraction) /
        Math.Max(0.00001f, 1 - Definition.UngroundFraction)));
    private GrindPath Source(float fraction)
    {
        if (_cached.Count == 0) return _default;
        var key = (int)Math.Round(fraction * 10000);
        return _cached.TryGetValue(key, out var points) ? points : _default;
    }
    internal (Polyline Path,float Length) PrefixAt(float grind)
    {
        var fraction = PathGeometry.GrindPrefix(Definition.UngroundFraction, grind);
        var source = Source(fraction);
        return (source.Path, source.Arc(fraction));
    }
    public Point2 EndAtGrind(float grind)
    {
        var (path, length) = PrefixAt(grind);
        return path.AtDistance(length);
    }
    internal Polyline.StrokeView StrokeAtGrind(float grind)
    {
        if (_prefixes.Items.TryGetValue(BitConverter.SingleToInt32Bits(grind), out var path))
            return new Polyline.StrokeView(path);
        var (source, length) = PrefixAt(grind);
        return new Polyline.StrokeView(source, length);
    }

    public Polyline AtGrind(float grind)
    {
        // Distinct manual stops must not inherit an earlier, rounded prefix.
        var key = BitConverter.SingleToInt32Bits(grind);
        if (_prefixes.Items.TryGetValue(key, out var path)) return path;
        var (source, length) = PrefixAt(grind);
        path = source.Prefix(length);
        _prefixes.Admit(key,path);
        return path;
    }
}
