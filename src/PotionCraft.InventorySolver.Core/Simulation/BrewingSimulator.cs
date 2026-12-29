using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Simulation;

public sealed class TeleportationSettings
{
    public static readonly TeleportationSettings Default = new TeleportationSettings();
    public TeleportationSettings(float strongFadeOut = 0.6f, float strongFadeIn = 0.6f, float weakFadeOut = 0.2f, float weakFadeIn = 0.2f,
        CurveModel? disappearingScale = null, CurveModel? appearingScale = null)
    {
        StrongFadeOutDamage = strongFadeOut; StrongFadeInDamage = strongFadeIn;
        WeakFadeOutDamage = weakFadeOut; WeakFadeInDamage = weakFadeIn;
        DisappearingScale = disappearingScale ?? new CurveModel(new[] { new CurveKey(0, 1), new CurveKey(0.05f, 1.2f), new CurveKey(1, 0) });
        AppearingScale = appearingScale ?? new CurveModel(new[] { new CurveKey(0, 0), new CurveKey(0.95f, 1.2f), new CurveKey(1, 1) });
    }
    public float StrongFadeOutDamage { get; }
    public float StrongFadeInDamage { get; }
    public float WeakFadeOutDamage { get; }
    public float WeakFadeInDamage { get; }
    public CurveModel DisappearingScale { get; }
    public CurveModel AppearingScale { get; }
}

public sealed class VortexSettings
{
    public static readonly VortexSettings Default = new VortexSettings();
    public VortexSettings(CurveModel? heatDependence = null, float movementSpeed = 2.5f, float spiralThetaPower = 1f, float spiralStep = 1f)
    {
        HeatDependence = heatDependence ?? new CurveModel(new[] { new CurveKey(0, 0, 2, 2), new CurveKey(1, 1, 0, 0) });
        MovementSpeed = movementSpeed; SpiralThetaPower = spiralThetaPower; SpiralStep = spiralStep;
    }
    public CurveModel HeatDependence { get; }
    public float MovementSpeed { get; }
    public float SpiralThetaPower { get; }
    public float SpiralStep { get; }
}

public sealed class VortexDefinition
{
    public VortexDefinition(string id, Point2 entryCenter, Point2 colliderCenter, float colliderRadius, Point2 exitCenter,
        Polyline? flightPath = null, IEnumerable<CubicSegment>? flightCurves = null, float flightSpacing = 0.05f, float flightPrefix = 1,
        Point2? flightAxisX = null, Point2? flightAxisY = null)
    {
        Id = id; EntryCenter = entryCenter; ColliderCenter = colliderCenter; ColliderRadius = colliderRadius; ExitCenter = exitCenter;
        ColliderBounds = new Bounds2(colliderCenter.X - colliderRadius, colliderCenter.Y - colliderRadius,
            colliderCenter.X + colliderRadius, colliderCenter.Y + colliderRadius);
        FlightPath = flightPath; FlightCurves = Frozen.Copy(flightCurves ?? Array.Empty<CubicSegment>());
        FlightSpacing = flightSpacing; FlightPrefix = Math.Max(0, Math.Min(1, flightPrefix));
        FlightAxisX = flightAxisX ?? new Point2(1, 0); FlightAxisY = flightAxisY ?? new Point2(0, 1);
    }
    public string Id { get; }
    public Point2 EntryCenter { get; }
    public Point2 ColliderCenter { get; }
    public float ColliderRadius { get; }
    public Point2 ExitCenter { get; }
    public Bounds2 ColliderBounds { get; }
    public Polyline? FlightPath { get; }
    public IReadOnlyList<CubicSegment> FlightCurves { get; }
    public float FlightSpacing { get; }
    public float FlightPrefix { get; }
    public Point2 FlightAxisX { get; }
    public Point2 FlightAxisY { get; }
    public Polyline ReconstructFlight()
    {
        if (FlightPath != null) return FlightPath;
        if (FlightCurves.Count > 0)
        {
            var full = PathGeometry.Reconstruct(FlightCurves, FlightSpacing);
            var prefix = full.Prefix(full.Length * FlightPrefix);
            var origin = prefix.Points[0];
            return new Polyline(prefix.Points.Select(p => FlightAxisX * (p.X - origin.X) + FlightAxisY * (p.Y - origin.Y)));
        }
        // Synthetic worlds may specify an explicitly straight vortex. The Unity adapter always
        // supplies the native flight curve or its already sampled graphics path.
        return new Polyline(new[] { new Point2(0, 0), ExitCenter - EntryCenter });
    }
}

public sealed class MapGeometry
{
    private readonly Lazy<SpatialHash> _spatial;
    private readonly Lazy<MapFieldAtlas> _atlas;
    private readonly ShapeBvh _vortexTree;
    public MapGeometry(long version, Bounds2 bounds, IEnumerable<ZoneShape> zones, IEnumerable<Point2>? forcefield = null,
        IEnumerable<VortexDefinition>? vortexes = null)
    {
        Version = version; Bounds = bounds; var polygon = forcefield?.ToArray() ?? Array.Empty<Point2>();
        Forcefield = Array.AsReadOnly(polygon);
        var all = zones.ToList();
        if (polygon.Length > 2) for (var i = 0; i < polygon.Length; i++) all.Add(ZoneShape.Edge(ZoneKind.ForcefieldEdge, polygon[i], polygon[(i + 1) % polygon.Length]));
        Zones = Array.AsReadOnly(all.ToArray());
        Vortexes = Array.AsReadOnly((vortexes ?? Array.Empty<VortexDefinition>()).ToArray());
        _spatial=new Lazy<SpatialHash>(()=>new SpatialHash(Zones),true);
        _atlas=new Lazy<MapFieldAtlas>(()=>new MapFieldAtlas(this),true);
        _vortexTree=new ShapeBvh(Vortexes.Select(v=>ZoneShape.Circle(ZoneKind.Excluded,v.ColliderCenter,v.ColliderRadius)).ToArray());
    }
    public long Version { get; }
    public Bounds2 Bounds { get; }
    public IReadOnlyList<ZoneShape> Zones { get; }
    public IReadOnlyList<Point2> Forcefield { get; }
    public IReadOnlyList<VortexDefinition> Vortexes { get; }
    public SpatialHash SpatialIndex=>_spatial.Value;
    public MapFieldAtlas FieldAtlas=>_atlas.Value;
    public MapFieldAtlas? PreparedAtlas=>_atlas.IsValueCreated?_atlas.Value:null;
    public void QueryVortexes(Bounds2 bounds,List<int> result)=>_vortexTree.Query(bounds,result);
    public VortexDefinition? ClosestVortex(Point2 p,float reach)
    {var distance=_vortexTree.SignedDistance(p,out var index);return index>=0&&distance<=reach?Vortexes[index]:null;}
    public bool Contains(Point2 p) => Bounds.Contains(p) && (Forcefield.Count < 3 || ZoneShape.Inside(Forcefield, p));
}

public sealed class PhysicsSettings
{
    public PhysicsSettings(float radius, Point2 offset, float strong = -0.4f, float weak = -0.1f, float heal = 1,
        bool instantRegeneration = true, float regeneration = 0.05f, float clearance = 0.015f, float minimumHealth = 0.04f,
        float swampPathDeletion = 0, float swampSpeed = 1, TeleportationSettings? teleportation = null, VortexSettings? vortex = null,
        float coldStirArc = 0, float boxSkin = 0, float fixedDeltaTime = BrewingSimulator.ReferenceFixedDelta,
        bool useTriggerUpdates = false)
    {
        Radius = radius; Offset = offset; Strong = strong; Weak = weak; Heal = heal; InstantRegeneration = instantRegeneration;
        Regeneration = regeneration; Clearance = clearance; PreferredSafeHealth = Math.Max(0, minimumHealth);
        SwampPathDeletion = Math.Max(0, Math.Min(0.99f, swampPathDeletion)); SwampSpeed = swampSpeed;
        Teleportation = teleportation ?? TeleportationSettings.Default;
        Vortex = vortex ?? VortexSettings.Default;
        if (!(coldStirArc >= 0 && float.IsFinite(coldStirArc)) || !(boxSkin >= 0 && float.IsFinite(boxSkin)))
            throw new ArgumentOutOfRangeException(nameof(coldStirArc));
        if (!float.IsFinite(fixedDeltaTime) || fixedDeltaTime <= 0) throw new ArgumentOutOfRangeException(nameof(fixedDeltaTime));
        UseTriggerUpdates = useTriggerUpdates;
        FixedDeltaTime = fixedDeltaTime;
        ColdStirArc = coldStirArc;
        BoxSkin = boxSkin;
    }
    public float Radius { get; }
    public Point2 Offset { get; }
    public float Strong { get; }
    public float Weak { get; }
    public float Heal { get; }
    public bool InstantRegeneration { get; }
    public float Regeneration { get; }
    public float Clearance { get; }
    // Physical death is always zero. The constructor's legacy argument is only a search preference.
    public float MinimumHealth => 0;
    public float PreferredSafeHealth { get; }
    public float SwampPathDeletion { get; }
    public float SwampSpeed { get; }
    // Map units per cold physics tick. Zero means a synthetic world without a captured cadence.
    public float ColdStirArc { get; }
    public float FixedDeltaTime { get; }
    public float BoxSkin { get; }
    public bool UseTriggerUpdates { get; }
    public TeleportationSettings Teleportation { get; }
    public VortexSettings Vortex { get; }
}

public readonly struct TravelResult
{
    public TravelResult(bool success, float health, float minimum, string reason = "") { Success = success; Health = health; Minimum = minimum; Reason = reason; }
    public bool Success { get; }
    public float Health { get; }
    public float Minimum { get; }
    public string Reason { get; }
}

public readonly struct StirSubSegment
{
    public StirSubSegment(Point2 a, Point2 b, float arcStart, float arcEnd, float healthAtA, float minHealthAtA)
    { A = a; B = b; ArcStart = arcStart; ArcEnd = arcEnd; HealthAtA = healthAtA; MinHealthAtA = minHealthAtA; }
    public Point2 A { get; }
    public Point2 B { get; }
    public float ArcStart { get; }
    public float ArcEnd { get; }
    public float HealthAtA { get; }
    public float MinHealthAtA { get; }
}

public readonly struct StirResult
{
    public StirResult(bool success, Point2 endPosition, float health, float minimum, string reason = "")
    { Success = success; EndPosition = endPosition; Health = health; Minimum = minimum; Reason = reason; }
    public bool Success { get; }
    public Point2 EndPosition { get; }
    public float Health { get; }
    public float Minimum { get; }
    public string Reason { get; }
}

// A simulator owns its query scratch buffers. Use one per worker; immutable geometry may be shared.
public sealed partial class BrewingSimulator
{
    private readonly MapGeometry _map;
    private readonly CancellationToken _cancellation;
    private readonly SpatialHash _index;
    private readonly PhysicsSettings _settings;
    private readonly bool _allowVortex;
    private readonly MapFieldAtlas? _atlas;
    private readonly List<ZoneShape> _nearby = new List<ZoneShape>();
    private readonly List<HitInterval> _hits = new List<HitInterval>();
    private readonly List<HitInterval> _swampHits = new List<HitInterval>();
    private readonly List<HitInterval> _mergedSwamp = new List<HitInterval>();
    private readonly List<float> _cuts = new List<float>();
    private readonly Dictionary<VortexDefinition, Polyline> _vortexFlights = new Dictionary<VortexDefinition, Polyline>();
    public BrewingSimulator(MapGeometry map, PhysicsSettings settings, CancellationToken cancellation = default, bool allowVortex = false,
        SpatialHash? spatialIndex = null, bool useAtlas = true)
    { _map = map; _settings = settings; _allowVortex = allowVortex; _index = spatialIndex ?? map.SpatialIndex; _atlas=useAtlas?map.PreparedAtlas:null; _cancellation=cancellation; }
    public bool InitialPositionAllowed(Point2 p) => _map.Contains(p);
    public TravelResult Move(Point2 a, Point2 b, float angle, float health) => MoveCenters(a + _settings.Offset.Rotate(angle), b + _settings.Offset.Rotate(angle), a.DistanceTo(b), health);

    public bool IsContactFree(Point2 start, Bounds2 relativeBounds, float angle, bool includeVortices = true)
    {
        var bounds = relativeBounds.Translate(start + _settings.Offset.Rotate(angle)).Expand(_settings.Radius + Math.Max(_settings.Clearance, _settings.BoxSkin) + _boneMargin);
        if (!_map.Bounds.Contains(new Point2(bounds.MinX, bounds.MinY)) || !_map.Bounds.Contains(new Point2(bounds.MaxX, bounds.MaxY)) || !_map.Contains(start)) return false;
        if (_index.AnyOverlap(bounds)) return false;
        if (_allowVortex && includeVortices) foreach (var vortex in _map.Vortexes) if (vortex.ColliderBounds.Overlaps(bounds)) return false;
        return true;
    }

    // Only after IsContactFree accepted the entire translated path AABB. Real arc length,
    // rather than endpoint displacement, determines Wine regeneration on the fast path.
    public TravelResult MoveContactFree(float length, float health)
    {
        if (health <= 0f) return new TravelResult(false, health, health, "生命值已耗尽");
        var end = _settings.InstantRegeneration ? 1 : Math.Min(1, health + _settings.Regeneration * length);
        return new TravelResult(end > 0f, end, Math.Min(health, end));
    }

    public VortexDefinition? TouchingVortex(Point2 position, float angle, float? extraClearance = null)
    {
        if (_map.Vortexes.Count == 0) return null;
        var center = position + _settings.Offset.Rotate(angle);
        var clearance = extraClearance ?? _settings.Clearance;
        return _map.ClosestVortex(center,_settings.Radius+clearance);
    }

    public StirResult StirSegment(Point2 start, Point2 displacement, float angle, float health, List<StirSubSegment>? trace = null)
    {
        var totalArc = displacement.Length;
        if (_settings.SwampPathDeletion <= 1e-6f || totalArc <= 1e-7f)
        {
            var end = start + displacement;
            trace?.Add(new StirSubSegment(start, end, 0, totalArc, health, health));
            var moved = Move(start, end, angle, health);
            return new StirResult(moved.Success, end, moved.Health, moved.Minimum, moved.Reason);
        }
        var cur = start;
        var remaining = displacement;
        var minimum = health;
        var arcCursor = 0f;
        var offset = _settings.Offset.Rotate(angle);
        var factor = 1f - _settings.SwampPathDeletion;
        for (var iter = 0; iter < 64 && remaining.Length > 1e-6f; iter++)
        {
            var cCur = cur + offset;
            var remLen = remaining.Length;
            QueryMergedSwamp(cCur, cCur + remaining, _settings.Radius);
            var inSwamp = _mergedSwamp.Count > 0 && _mergedSwamp[0].Start <= 1e-5f;
            Point2 subEnd;
            float arcStep;
            if (inSwamp)
            {
                QueryMergedSwamp(cCur, cCur + remaining * factor, _settings.Radius);
                if (_mergedSwamp.Count > 0 && _mergedSwamp[0].Start <= 1e-5f)
                {
                    var sExit = Math.Min(1f, Math.Max(1e-4f, _mergedSwamp[0].End));
                    subEnd = cur + remaining * (factor * sExit);
                    arcStep = remLen * sExit;
                    remaining *= (1f - sExit);
                }
                else
                {
                    var tEnter = _mergedSwamp.Count > 0 ? Math.Max(1e-4f, _mergedSwamp[0].Start) : 1f;
                    subEnd = cur + remaining * tEnter;
                    arcStep = remLen * tEnter;
                    remaining *= (1f - tEnter);
                }
            }
            else
            {
                var tEnter = _mergedSwamp.Count > 0 ? Math.Max(1e-4f, _mergedSwamp[0].Start) : 1f;
                subEnd = cur + remaining * tEnter;
                arcStep = remLen * tEnter;
                remaining *= (1f - tEnter);
            }
            trace?.Add(new StirSubSegment(cur, subEnd, arcCursor, arcCursor + arcStep, health, minimum));
            var move = Move(cur, subEnd, angle, health);
            minimum = Math.Min(minimum, move.Minimum);
            if (!move.Success) return new StirResult(false, subEnd, move.Health, minimum, move.Reason);
            health = move.Health; cur = subEnd; arcCursor += arcStep;
        }
        return new StirResult(true, cur, health, minimum);
    }

    // Captured cold client cadence. A live world supplies its own step.
    public const float ReferenceFixedDelta = .004999993f;
    public const float ColdStirSpeed = 8f * .5f;
    public const float ReferenceStirArc = ColdStirSpeed * ReferenceFixedDelta;
    public int SwampFrames { get; private set; }
    public int StrongIntervals { get; private set; }

    internal void CountRepeatedMotion(int swampFrames,int strongIntervals)
    {
        _cancellation.ThrowIfCancellationRequested();
        SwampFrames+=swampFrames;
        StrongIntervals+=strongIntervals;
    }

    public StirResult StirFrames(Point2 position, Polyline path, float angle, float health, float arcPerFrame)
    {
        if (_settings.ColdStirArc > 0)
            return StirPhysical(position, path, angle, health, arcPerTick: arcPerFrame);
        // Explicit displacement samples for synthetic worlds without a native input clock.
        if (!float.IsFinite(arcPerFrame) || arcPerFrame < 0.0001f) throw new ArgumentOutOfRangeException(nameof(arcPerFrame));
        var angleOffset = _settings.Offset.Rotate(angle);
        var minimum = health;
        var cursor = 0f;
        var previous = path.Points[0];
        while (cursor < path.Length)
        {
            _cancellation.ThrowIfCancellationRequested();
            var inSwamp = false;
            if (_settings.SwampPathDeletion > 0)
            {
                var center = position + angleOffset;
                QueryMergedSwamp(center, center, _settings.Radius);
                inSwamp = _mergedSwamp.Count > 0;
            }
            if (inSwamp) SwampFrames++;
            var stop = Math.Min(path.Length, cursor + arcPerFrame * (inSwamp ? _settings.SwampSpeed : 1));
            if (stop <= cursor)
                return new StirResult(false, position, health, minimum, "该帧搅拌无路径进展");
            var next = path.AtDistance(stop);
            var end = position + (next - previous) * (inSwamp ? 1 - _settings.SwampPathDeletion : 1);
            var result = Move(position, end, angle, health);
            minimum = Math.Min(minimum, result.Minimum);
            if (!result.Success) return new StirResult(false, end, result.Health, minimum, result.Reason);
            position = end;
            health = result.Health;
            previous = next;
            cursor = stop;
        }
        return new StirResult(true, position, health, minimum);
    }

    private void QueryMergedSwamp(Point2 a, Point2 b, float radius)
    {
        _index.Query(Bounds2.Segment(a, b).Expand(radius), _nearby);
        _swampHits.Clear();
        _mergedSwamp.Clear();
        foreach (var zone in _nearby)
            if (zone.Kind == ZoneKind.Swamp) zone.Intersections(a, b, radius, _swampHits);
        if (_swampHits.Count == 0) return;
        _swampHits.Sort((x, y) => x.Start.CompareTo(y.Start));
        var curStart = _swampHits[0].Start;
        var curEnd = _swampHits[0].End;
        for (var i = 1; i < _swampHits.Count; i++)
        {
            var next = _swampHits[i];
            if (next.Start <= curEnd + 1e-5f) curEnd = Math.Max(curEnd, next.End);
            else { _mergedSwamp.Add(new HitInterval(curStart, curEnd, ZoneKind.Swamp)); curStart = next.Start; curEnd = next.End; }
        }
        _mergedSwamp.Add(new HitInterval(curStart, curEnd, ZoneKind.Swamp));
    }

    private TravelResult MoveCenters(Point2 a, Point2 b, float travelledDistance, float health, bool ignoreVortex = false, bool traceAtlas = true)
    {
        if (health <= 0f) return new TravelResult(false, health, health, "生命值已耗尽");
        var radius = _settings.Radius + _settings.Clearance;
        if (!_map.Bounds.Contains(a, radius) || !_map.Bounds.Contains(b, radius)) return new TravelResult(false, health, health, "地图边界");
        if(_atlas!=null&&_atlas.ClearSegment(a,a.DistanceTo(b),radius,includeVortex:!ignoreVortex))
            return MoveContactFree(travelledDistance,health);
        if(traceAtlas&&_atlas!=null)
        {
            var length=a.DistanceTo(b);var done=0f;var sphereMinimum=health;
            while(length>0.00001f&&done<length)
            {
                var current=a+(b-a)*(done/length);
                var safe=_atlas.SafeRadius(current,includeVortex:!ignoreVortex)-radius;
                if(safe<=MapFieldAtlas.Resolution)break;
                var step=Math.Min(length-done,safe*.99f);
                var moved=MoveContactFree(travelledDistance*step/length,health);
                health=moved.Health;sphereMinimum=Math.Min(sphereMinimum,moved.Minimum);done+=step;
                if(done>=length-0.000001f)return new TravelResult(true,health,sphereMinimum);
            }
            if(done>0)
            {
                var rest=MoveCenters(a+(b-a)*(done/length),b,travelledDistance*(1-done/length),health,ignoreVortex,false);
                return new TravelResult(rest.Success,rest.Health,Math.Min(sphereMinimum,rest.Minimum),rest.Reason);
            }
        }
        _ = ignoreVortex;
        _index.Query(Bounds2.Segment(a, b).Expand(radius), _nearby);
        _hits.Clear(); _cuts.Clear(); _cuts.Add(0); _cuts.Add(1);
        foreach (var zone in _nearby)
        {
            if (zone.Kind == ZoneKind.Swamp) continue;
            zone.Intersections(a, b, zone.Kind == ZoneKind.Excluded || zone.Kind == ZoneKind.ForcefieldEdge ? radius : _settings.Radius, _hits);
        }
        return IntegrateHits(health, travelledDistance, out _);
    }

    private TravelResult IntegrateHits(float health, float travelledDistance, out float depletedAt)
    {
        depletedAt = 1;
        foreach (var hit in _hits)
        {
            if (hit.End - hit.Start > 1e-7f && (hit.Kind == ZoneKind.Excluded || hit.Kind == ZoneKind.ForcefieldEdge))
                return new TravelResult(false, health, health, hit.Kind == ZoneKind.Excluded ? "未支持区域" : "力场边界");
            _cuts.Add(hit.Start); _cuts.Add(hit.End);
        }
        _cuts.Sort(); var minimum = health;
        for (var i = 1; i < _cuts.Count; i++)
        {
            var width = _cuts[i] - _cuts[i - 1]; if (width <= 1e-7f) continue;
            var mid = (_cuts[i] + _cuts[i - 1]) * 0.5f;
            bool strong = false, weak = false, heal = false;
            foreach (var hit in _hits) if (mid >= hit.Start && mid <= hit.End)
            { strong |= hit.Kind == ZoneKind.Strong; weak |= hit.Kind == ZoneKind.Weak; heal |= hit.Kind == ZoneKind.Heal; }
            var before = health;
            if (strong) StrongIntervals++;
            if (!strong && !weak && !heal && _settings.InstantRegeneration) health = 1;
            else
            {
                var rate = (strong ? _settings.Strong : weak ? _settings.Weak : 0) + (heal ? _settings.Heal : 0);
                if (!strong && !weak && !heal) rate += _settings.Regeneration;
                health = Math.Min(1, health + rate * travelledDistance * width);
            }
            minimum = Math.Min(minimum, health);
            if (health <= 0f)
            {
                depletedAt = _cuts[i - 1] + width * (before / (before - health));
                return new TravelResult(false, health, minimum, "危险区生命值不足");
            }
        }
        return new TravelResult(true, health, minimum);
    }

    public TravelResult RotateInPlace(Point2 position, float startAngle, float deltaDegrees, float health)
    {
        if (health <= 0f) return new TravelResult(false, health, health, "生命值已耗尽");
        if (Math.Abs(deltaDegrees) < 1e-5f || _settings.Offset.Length < 1e-6f)
            return Move(position, position, startAngle + deltaDegrees, health);
        return SweepRotating(position, position, startAngle, deltaDegrees, 0, health);
    }

    public TravelResult Teleport(Point2 from, Point2 to, float angle, float health, bool ignoreVortexOnStart = false)
        => Teleport(from, new Polyline(new[] { new Point2(0, 0), to - from }), angle, health, ignoreVortexOnStart);

    // Flight points are relative to the current bottle position. Production crystal and vortex
    // callers must pass the complete path; the endpoint overload represents a straight flight.
    public TravelResult Teleport(Point2 from, Polyline flight, float angle, float health, bool ignoreVortexOnStart = false)
    {
        if (health <= 0f) return new TravelResult(false, health, health, "生命值已耗尽");
        var to = from + flight.End;
        var offset = _settings.Offset.Rotate(angle);
        var cFrom = from + offset;
        var cTo = to + offset;
        // KillOutOfMap uses the logical bottle anchor, independently of its collider/layer.
        // A rectangle is convex, so checking every vertex covers each intervening line segment.
        // Match Rect.Contains: maximum X/Y are exclusive; collider radius does not shrink it.
        if (!FlightPositionInMap(from) || flight.Points.Any(p => !FlightPositionInMap(from + p)))
            return new TravelResult(false, health, health, "传送飞行路径超出地图边界");
        // MoveIndicatorAlongThePath skips forcefield correction while IsIndicatorTeleporting.
        // Stable landing/continuation is checked separately by the search after fade-in.
        if (!CheckPointSafe(cFrom, ignoreVortexOnStart, out var reason, ignoreForcefield: true) ||
            !CheckPointSafe(cTo, false, out reason, ignoreForcefield: true))
            return new TravelResult(false, health, health, reason);

        var tele = _settings.Teleportation;
        var minimum = health;
        const int steps = 20;
        const float du = 1f / steps;

        // Phase 1: Fade-out at start position
        for (var i = 0; i < steps; i++)
        {
            var s0 = Math.Max(0, Math.Min(1, tele.DisappearingScale.Evaluate(i * du)));
            var s1 = Math.Max(0, Math.Min(1, tele.DisappearingScale.Evaluate((i + 1) * du)));
            var rEff = _settings.Radius * Math.Max(s0, s1);
            if (rEff > 1e-6f)
            {
                QueryPointZones(cFrom, rEff, out var strong, out var weak, out var heal);
                if (strong) health -= tele.StrongFadeOutDamage * du;
                else if (weak) health -= tele.WeakFadeOutDamage * du;
                else if (!heal && _settings.InstantRegeneration) health = 1;
            }
            else if (_settings.InstantRegeneration) health = 1;
            minimum = Math.Min(minimum, health);
            if (health <= 0f) return new TravelResult(false, health, minimum, "晶体淡出时生命值不足");
        }

        // Phase 2: layer 0 removes strong/weak/heal/swamp contacts, not UpdateHealth itself.
        // Water/Oil regain full health; Wine regenerates by actual travelled polyline length.
        // This runs only after surviving fade-out, and before any fade-in damage.
        for (var i = 1; i < flight.Points.Count; i++)
        {
            var distance = flight.Points[i - 1].DistanceTo(flight.Points[i]);
            if (distance <= 0) continue;
            health = _settings.InstantRegeneration ? 1 : Math.Max(0, Math.Min(1, health + _settings.Regeneration * distance));
            minimum = Math.Min(minimum, health);
            if (health <= 0f) return new TravelResult(false, health, minimum, "传送飞行时生命值不足");
        }

        // Phase 3: Fade-in at destination position
        for (var i = 0; i < steps; i++)
        {
            var s0 = Math.Max(0, Math.Min(1, tele.AppearingScale.Evaluate(i * du)));
            var s1 = Math.Max(0, Math.Min(1, tele.AppearingScale.Evaluate((i + 1) * du)));
            var rEff = _settings.Radius * Math.Max(s0, s1);
            if (rEff > 1e-6f)
            {
                QueryPointZones(cTo, rEff, out var strong, out var weak, out var heal);
                if (strong) health -= tele.StrongFadeInDamage * du;
                else if (weak) health -= tele.WeakFadeInDamage * du;
                else if (!heal && _settings.InstantRegeneration) health = 1;
            }
            else if (_settings.InstantRegeneration) health = 1;
            minimum = Math.Min(minimum, health);
            if (health <= 0f) return new TravelResult(false, health, minimum, "晶体淡入时生命值不足");
        }
        return new TravelResult(true, health, minimum);
    }

    private bool FlightPositionInMap(Point2 p) => p.X >= _map.Bounds.MinX && p.X < _map.Bounds.MaxX &&
        p.Y >= _map.Bounds.MinY && p.Y < _map.Bounds.MaxY;

    public TravelResult SimulateVortex(VortexDefinition vortex, Point2 startPos, float angle, float health, float heat, out float spiralDistance,
        Func<int,float>? renderDelta=null,Action? checkpoint=null)
    {
        spiralDistance = 0;
        if (TouchingVortex(startPos, angle, extraClearance: 0)?.Id != vortex.Id)
            return new TravelResult(false, health, health, "药瓶未处于该漩涡触发区域内");
        var settings = _settings.Vortex;
        var speed = settings.HeatDependence.Evaluate(heat) * settings.MovementSpeed;
        if (!(speed > 0) || Math.Abs(settings.SpiralThetaPower) < 1e-6f || settings.SpiralStep < 1e-6f)
            return new TravelResult(false, health, health, "漩涡热力或螺线参数无法触发传送");
        var current = startPos;
        var minimum = health;
        var offset = _settings.Offset.Rotate(angle);
        var reach = vortex.ColliderRadius + _settings.Radius;
        // The signed-angle update and MoveTowards depend on frame size.
        // Bound elapsed physical time rather than penalizing high refresh rates.
        double elapsed=0;
        for (var i=0;elapsed<60;i++)
        {
            if ((i&31)==0) { _cancellation.ThrowIfCancellationRequested(); checkpoint?.Invoke(); }
            var frame=renderDelta?.Invoke(i) ?? VortexPulsePhysics.DefaultFrame;
            var q=speed*frame;
            if (!float.IsFinite(q) || q<=.001f || frame<.0001f)
                return new TravelResult(false,health,minimum,"漩涡每帧位移不足以触发传送");
            elapsed+=frame;
            if ((current + offset).DistanceTo(vortex.ColliderCenter) > reach + 1e-5f)
                return new TravelResult(false, health, minimum, "吸入途中离开漩涡触发区域");
            var radial = current - vortex.EntryCenter;
            var radius = radial.Length;
            if (radius <= .001f)
            {
                var moved = FlyVortex(vortex, angle, health, out _);
                return new TravelResult(moved.Success, moved.Health, Math.Min(minimum, moved.Minimum), moved.Reason);
            }
            var next = VortexFramePosition(settings, vortex.EntryCenter, current, q);
            var distance = current.DistanceTo(next);
            if (distance <= 1e-8f) break;
            var move = MoveCenters(current + offset, next + offset, distance, health, ignoreVortex: true);
            minimum = Math.Min(minimum, move.Minimum);
            if (!move.Success) return new TravelResult(false, move.Health, minimum, move.Reason);
            health = move.Health;
            current = next;
            spiralDistance += distance;
        }
        return new TravelResult(false, health, minimum, "漩涡吸入未到达触发传送的中心");
    }

    private bool CheckPointSafe(Point2 center, bool ignoreVortex, out string reason, bool ignoreForcefield = false)
    {
        var radius = _settings.Radius + _settings.Clearance;
        _ = ignoreVortex;
        _index.Query(new Bounds2(center.X - radius, center.Y - radius, center.X + radius, center.Y + radius), _nearby);
        _hits.Clear();
        foreach (var zone in _nearby)
            if (zone.Kind == ZoneKind.Excluded || !ignoreForcefield && zone.Kind == ZoneKind.ForcefieldEdge)
                zone.Intersections(center, center, radius, _hits);
        if (_hits.Count > 0) { reason = _hits[0].Kind == ZoneKind.Excluded ? "未支持区域" : "力场边界"; return false; }
        reason = ""; return true;
    }

    private void QueryPointZones(Point2 center, float radius, out bool strong, out bool weak, out bool heal)
    {
        strong = false; weak = false; heal = false;
        _index.Query(new Bounds2(center.X - radius, center.Y - radius, center.X + radius, center.Y + radius), _nearby);
        _hits.Clear();
        foreach (var zone in _nearby)
            if (zone.Kind == ZoneKind.Strong || zone.Kind == ZoneKind.Weak || zone.Kind == ZoneKind.Heal)
                zone.Intersections(center, center, radius, _hits);
        for (var i = 0; i < _hits.Count; i++)
        {
            strong |= _hits[i].Kind == ZoneKind.Strong;
            weak |= _hits[i].Kind == ZoneKind.Weak;
            heal |= _hits[i].Kind == ZoneKind.Heal;
        }
    }

    public static float PourRotation(Point2 from, Point2 to, Point2 origin, float angle, float baseAngle,
        float maxDegreesPerUnit, float extraDistanceAtBase = 0)
    {
        var whole = from.DistanceTo(origin); var distance = from.DistanceTo(to);
        var delta = TierRules.DeltaAngle(angle, baseAngle);
        var progress = whole > 1e-7f ? Math.Min(1, distance / whole) : 1;
        return Math.Sign(delta) * Math.Min(Math.Abs(delta) * progress, maxDegreesPerUnit * (distance + extraDistanceAtBase));
    }

    public TravelResult Pour(Point2 from, Point2 to, Point2 origin, float angle, float baseAngle, float maxDegreesPerUnit, float health,
        out float endAngle, float extraDistanceAtBase = 0)
    {
        var distance = from.DistanceTo(to);
        if (extraDistanceAtBase > 0 && to.DistanceTo(origin) > 0.00001f) throw new ArgumentException("Extra pouring rotation requires reaching the base.");
        var rotation = PourRotation(from, to, origin, angle, baseAngle, maxDegreesPerUnit, extraDistanceAtBase);
        var movingRotation = PourRotation(from, to, origin, angle, baseAngle, maxDegreesPerUnit);
        endAngle = ((angle + rotation) % 360 + 360) % 360;
        TravelResult result;
        if (_settings.Offset.Length < 1e-6f) result = MoveCenters(from, to, distance, health);
        else
        {
            var moving = SweepRotating(from, to, angle, movingRotation, distance, health);
            if (!moving.Success || Math.Abs(rotation - movingRotation) < 1e-6f) result = moving;
            else
            {
                var stationary = SweepRotating(to, to, angle + movingRotation, rotation - movingRotation, 0, moving.Health);
                result = new TravelResult(stationary.Success, stationary.Health, Math.Min(moving.Minimum, stationary.Minimum), stationary.Reason);
            }
        }
        if (result.Success && extraDistanceAtBase > 0 && !_settings.InstantRegeneration && _settings.Regeneration > 0)
        {
            QueryPointZones(to + _settings.Offset.Rotate(endAngle), _settings.Radius, out var strong, out var weak, out var heal);
            if (!strong && !weak && !heal)
                result = new TravelResult(true, Math.Min(1, result.Health + _settings.Regeneration * extraDistanceAtBase), result.Minimum, result.Reason);
        }
        return result;
    }

    private TravelResult SweepRotating(Point2 from, Point2 to, float angle, float rotation, float distance, float health)
    {
        var divisions = Math.Max(1, (int)Math.Ceiling(Math.Abs(rotation) / 0.5f));
        var previous = from + _settings.Offset.Rotate(angle); var minimum = health;
        for (var i = 1; i <= divisions; i++)
        {
            var fraction = (float)i / divisions;
            var center = from + (to - from) * fraction + _settings.Offset.Rotate(angle + rotation * fraction);
            var move = MoveCenters(previous, center, distance / divisions, health);
            minimum = Math.Min(minimum, move.Minimum);
            if (!move.Success) return new TravelResult(false, move.Health, minimum, move.Reason);
            health = move.Health; previous = center;
        }
        return new TravelResult(true, health, minimum);
    }
}
