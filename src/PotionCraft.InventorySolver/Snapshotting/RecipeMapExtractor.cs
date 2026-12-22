using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using PathSystem;
using PotionCraft.ManagersSystem;
using PotionCraft.ManagersSystem.RecipeMap;
using PotionCraft.ObjectBased.RecipeMap;
using PotionCraft.ObjectBased.RecipeMap.Path;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.VortexMapItem;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.Zones;
using PotionCraft.ScriptableObjects;
using PotionCraft.ScriptableObjects.Ingredient;
using PotionCraft.ScriptableObjects.Salts;
using PotionCraft.Settings;
using PotionCraft.Utils.BezierCurves;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using UnityEngine;

namespace PotionCraftInventorySolver.Snapshotting;

// Only this adapter touches Unity geometry. Traversal is sliced; indexing and all simulation run on the worker.
internal sealed class RecipeMapExtractor
{
    private static readonly FieldInfo? VortexCollider = typeof(VortexMapItem).GetField("vortexCollider", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CurveLength = typeof(BezierCurve).GetField("_length", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CachedCommonPoints = typeof(EvenlySpacedPointsPath).GetField("cachedCommonPoints", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? MainPoints = typeof(EvenlySpacedPointsPath).GetField("evenlySpacedPointsMain", BindingFlags.Instance | BindingFlags.NonPublic);
    private readonly Stack<Transform> _pending = new Stack<Transform>();
    private readonly List<ZoneShape> _zones = new List<ZoneShape>();
    private readonly List<VortexDefinition> _vortexes = new List<VortexDefinition>();
    private readonly List<IngredientDefinition> _ingredients = new List<IngredientDefinition>();
    private readonly List<Ingredient> _materialSources = new List<Ingredient>();
    private readonly Dictionary<string, MaterialRevision> _materialStamps = new(StringComparer.Ordinal);
    private readonly Stopwatch _slice = new Stopwatch();
    private Transform? _root;
    private string _baseId = "";
    private int _rootId, _ingredientIndex, _nodes;
    private int _stampCursor, _sourceCount;
    private long _version;
    private bool _failed;
    public WorldSnapshot? World { get; private set; }
    public string Status { get; private set; } = "等待炼金地图。";

    public void Reset()
    {
        World = null; _root = null; _rootId = 0; _baseId = "";
        _pending.Clear(); _zones.Clear(); _vortexes.Clear(); _ingredients.Clear();
        _materialSources.Clear(); _materialStamps.Clear(); _stampCursor = 0; _failed = false; _version++;
    }

    public void Tick(GameSnapshot snapshot, bool brewing = false)
    {
        if (!snapshot.IsReady || !BeamSearch.IsSupportedBase(snapshot.BaseId))
        {
            if (_rootId != 0 || World != null || _baseId.Length > 0) Reset();
            Status = snapshot.IsReady ? "暂不支持当前基底：" + snapshot.BaseName : "等待地图加载。";
            return;
        }
        try
        {
            var currentMap = Managers.RecipeMap.currentMap;
            var mapIndex = currentMap.potionBase.GetRecipeMapIndexEnum();
            if (mapIndex != RecipeMapIndexEnum.Water && mapIndex != RecipeMapIndexEnum.Oil && mapIndex != RecipeMapIndexEnum.Wine)
            {
                if (_rootId != 0 || World != null) Reset();
                Status = "当前基底索引尚未支持：" + mapIndex;
                return;
            }
            var root = currentMap.referencesContainer.transform;
            if (_root == null || root.GetInstanceID() != _rootId || _baseId != snapshot.BaseId)
            {
                Reset();
                _root = root; _rootId = root.GetInstanceID(); _baseId = snapshot.BaseId;
                _ingredientIndex = 0; _nodes = 0; _pending.Push(root);
            }
            if (_failed) return;
            if (World != null)
            {
                if (_sourceCount != Ingredient.allIngredients.Count || _materialSources.Count > 0 &&
                    MaterialChanged(_materialSources[_stampCursor++ % _materialSources.Count], brewing)) BeginMaterialRefresh();
                return;
            }
            _slice.Restart(); var count = 0;
            while (_pending.Count > 0 && count++ < 128 && _slice.Elapsed.TotalMilliseconds < 1.5)
            {
                var current = _pending.Pop(); if (current == null) continue;
                for (var i = 0; i < current.childCount; i++) _pending.Push(current.GetChild(i));
                _nodes++;
                if (current.TryGetComponent<ZonePart>(out var zone))
                {
                    var kind = zone is StrongDangerZonePart ? ZoneKind.Strong :
                        zone is WeakDangerZonePart ? ZoneKind.Weak :
                        zone is HealZonePart ? ZoneKind.Heal :
                        zone is SwampZonePart ? ZoneKind.Swamp : ZoneKind.Excluded;
                    var colliders = current.GetComponents<Collider2D>();
                    if (colliders.Length == 0) throw new InvalidOperationException("ZonePart 缺少本体碰撞体：" + current.name);
                    foreach (var collider in colliders) CaptureCollider(collider, kind);
                }
                if (current.TryGetComponent<VortexMapItem>(out var vortex))
                {
                    CaptureVortex(vortex);
                }
            }
            while (_pending.Count == 0 && _ingredientIndex < Ingredient.allIngredients.Count && _slice.Elapsed.TotalMilliseconds < 1.5)
            {
                var ingredient = Ingredient.allIngredients[_ingredientIndex++];
                if (ingredient == null || ingredient.path?.path == null || ingredient.path.path.Count == 0) continue;
                var category = ingredient.GetItemType().ToString();
                if (!ingredient.isTeleportationIngredient && category != "Herb" && category != "Mushroom" && category != "Crystal") continue;
                if (CurveLength == null || CachedCommonPoints == null) throw new InvalidOperationException("原版材料缓存字段不兼容。");
                var basis = Managers.RecipeMap.path.thisTransform;
                var axisX = ToPoint(root.InverseTransformVector(basis.TransformVector(Vector3.right)));
                var axisY = ToPoint(root.InverseTransformVector(basis.TransformVector(Vector3.up)));
                if (axisX.Length < 1e-6f || Math.Abs(axisX.Length - axisY.Length) > 0.0001f || Math.Abs(Point2.Dot(axisX, axisY)) > 0.0001f)
                    throw new InvalidOperationException("材料路径坐标系存在非均匀缩放/剪切，需单独校准。");
                var curves = ingredient.path.path.Select(ReadIngredientCurve).ToArray();
                if (curves[0].P0.Length > 0.0001f) throw new InvalidOperationException("材料路径起点非零，需校准：" + ingredient.name);
                // TeleportationFixedHint moves the logical bottle along its graphics points.
                var spacing = ingredient.isTeleportationIngredient ? ingredient.path.GetSpacingGraphics() : ingredient.path.GetSpacingPhysics();
                var prefix = "True_" + Mathf.RoundToInt(spacing * 10000) + "_";
                var key = prefix + Mathf.RoundToInt(ingredient.path.grindedPathStartsFrom * 10000);
                var cache = CachedCommonPoints?.GetValue(ingredient.path) as Dictionary<string, EvenlySpacedPoints>;
                if (cache == null || !cache.TryGetValue(key, out var native) || native?.points == null || native.points.Length < 2)
                    throw new InvalidOperationException("材料原版物理等距缓存尚未初始化：" + ingredient.name);
                var caches = cache.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(pair =>
                    new PathSamplingCache(int.Parse(pair.Key.Substring(prefix.Length), CultureInfo.InvariantCulture), pair.Value.points.Select(ToPoint))).ToArray();
                _ingredients.Add(new IngredientDefinition(ingredient.name, ingredient.GetLocalizedTitleText(), curves,
                    spacing, ingredient.path.grindedPathStartsFrom, axisX: axisX, axisY: axisY, caches: caches,
                    isTeleportation: ingredient.isTeleportationIngredient));
                _materialSources.Add(ingredient); _materialStamps[ingredient.name] = MaterialStamp(ingredient);
            }
            Status = "分帧提取地图 · " + _nodes + " 节点 / " + _zones.Count + " 碰撞体 / " + _vortexes.Count + " 漩涡";
            if (_pending.Count != 0 || _ingredientIndex < Ingredient.allIngredients.Count) return;
            World = Finish(); _sourceCount = Ingredient.allIngredients.Count;
            Status = snapshot.BaseName + "就绪 · " + _zones.Count + " 碰撞体 / " + _vortexes.Count + " 漩涡 / " + _ingredients.Count + " 材料";
        }
        catch (Exception ex) { _failed = true; World = null; Status = "地图模型不可用：" + ex.GetBaseException().Message; }
    }

    private void CaptureVortex(VortexMapItem vortex)
    {
        var collider = VortexCollider?.GetValue(vortex) as CircleCollider2D;
        if (collider == null) throw new InvalidOperationException("漩涡碰撞体入口不兼容：" + vortex.name);
        var scale = Scale(collider.transform);
        var entryCenter = MapPoint(vortex.transform, Vector2.zero);
        var colliderCenter = MapPoint(collider.transform, collider.offset);
        var colliderRadius = collider.radius * Math.Max(scale.X, scale.Y);
        var vortexPath = vortex.GetComponent<VortexPath>();
        Polyline? flight = null;
        CubicSegment[]? curves = null;
        var spacing = 0.05f;
        var prefix = 1f;
        var flightAxisX = new Point2(1, 0); var flightAxisY = new Point2(0, 1);
        Point2 exitCenter;
        if (vortexPath != null && vortexPath.path != null && vortexPath.path.Count > 0)
        {
            var basis = Managers.RecipeMap.path.thisTransform;
            var x = ToPoint(_root!.InverseTransformVector(basis.TransformVector(Vector3.right)));
            var y = ToPoint(_root.InverseTransformVector(basis.TransformVector(Vector3.up)));
            if (x.Length < 1e-6f || Math.Abs(x.Length - y.Length) > 0.0001f || Math.Abs(Point2.Dot(x, y)) > 0.0001f)
                throw new InvalidOperationException("漩涡路径坐标存在非均匀缩放/剪切。");
            flightAxisX = x; flightAxisY = y;
            Point2 Vector(Vector2 p) => x * p.x + y * p.y;
            var first = vortexPath.path[0].PFirst;
            var main = MainPoints?.GetValue(vortexPath) as EvenlySpacedPoints;
            if (main?.points != null && main.points.Length > 1)
                flight = new Polyline(main.points.Select(p => Vector((Vector2)p - (Vector2)main.points[0])));
            curves = vortexPath.path.Select(c => new CubicSegment(ToPoint(c.PFirst - first), ToPoint(c.P1 - first),
                ToPoint(c.P2 - first), ToPoint(c.PLast - first), CurveLength?.GetValue(c) is float length ? length : -1)).ToArray();
            spacing = vortexPath.GetSpacingGraphics();
            prefix = vortexPath.grindedPathStartsFrom;
            exitCenter = entryCenter + (flight?.End ?? Vector(vortexPath.path[vortexPath.path.Count - 1].PLast - first));
        }
        else
            throw new InvalidOperationException("漩涡缺少完整飞行曲线：" + vortex.name);

        _vortexes.Add(new VortexDefinition(vortex.name + "#" + vortex.GetInstanceID(), entryCenter, colliderCenter, colliderRadius, exitCenter,
            flight, curves, spacing, prefix, flightAxisX, flightAxisY));
    }

    private WorldSnapshot Finish()
    {
        var root = _root!; var map = Managers.RecipeMap; var rect = map.currentMap.mapBgRect;
        var bounds = Bounds2.Points(new[] { new Vector3(rect.xMin, rect.yMin), new Vector3(rect.xMin, rect.yMax),
            new Vector3(rect.xMax, rect.yMin), new Vector3(rect.xMax, rect.yMax) }.Select(p => ToPoint(root.InverseTransformPoint(p))));
        var force = map.currentMap.referencesContainer.forcefieldContainerMapItem;
        Point2[]? polygon = null;
        if (force != null && force.zoneCollider != null)
        {
            if (force.zoneCollider.pathCount != 1) throw new InvalidOperationException("多轮廓力场暂不支持。");
            polygon = force.zoneCollider.GetPath(0).Select(p => MapPoint(force.zoneCollider.transform, p + force.zoneCollider.offset)).ToArray();
        }
        var collider = map.indicator.circleCollider; var scale = Scale(collider.transform);
        // Extraction spans frames, so the 250 ms UI snapshot can lag a moving bottle.
        // Read both parts of this static collider offset from the same current frame.
        var bottlePosition = ToPoint(map.recipeMapObject.indicatorContainer.localPosition);
        var offset = (MapPoint(collider.transform, collider.offset) - bottlePosition).Rotate(-map.indicatorRotation.VisualValue);
        var settings = Settings<RecipeMapManagerIndicatorSettings>.Asset;
        var teleSettings = Settings<RecipeMapManagerTeleportationSettings>.Asset;
        var vortexSettings = Settings<RecipeMapManagerVortexSettings>.Asset;
        var teleportation = new TeleportationSettings(
            teleSettings.totalStrongIndicatorDamageOnFadeOut, teleSettings.totalStrongIndicatorDamageOnFadeIn,
            teleSettings.totalWeakIndicatorDamageOnFadeOut, teleSettings.totalWeakIndicatorDamageOnFadeIn,
            CopyCurve(teleSettings.indicatorDisappearingScaleCurve), CopyCurve(teleSettings.indicatorAppearingScaleCurve));
        var vortex = new VortexSettings(
            CopyCurve(vortexSettings.vortexMovementFromHeatDependence), vortexSettings.vortexMovementSpeed,
            vortexSettings.vortexSpiralThetaPower, vortexSettings.vortexSpiralStep);
        var physics = new PhysicsSettings(collider.radius * Math.Max(scale.X, scale.Y), offset,
            settings.indicatorStrongHealthDecreasingCoefficient, settings.indicatorWeakHealthDecreasingCoefficient,
            settings.indicatorHealingInZoneCoefficient, map.currentMap.potionBase.instantIndicatorRegeneration,
            map.currentMap.potionBase.indicatorRegenerationCoefficient,
            swampPathDeletion: settings.indicatorInSwampPathDeletion,
            swampSpeed: settings.indicatorInSwampSpeed,
            teleportation: teleportation, vortex: vortex,
            coldStirArc: settings.indicatorSpeed * Mathf.Clamp01(settings.indicatorSpeedCoalsHeatDependence.Evaluate(0))
                * Time.fixedDeltaTime * map.currentMap.referencesContainer.transform
                    .InverseTransformVector(map.path.thisTransform.TransformVector(Vector3.right)).magnitude,
            boxSkin: map.currentMap.referencesContainer.transform.InverseTransformVector(Vector3.right * Physics2D.defaultContactOffset).magnitude,
            fixedDeltaTime: Time.fixedDeltaTime, useTriggerUpdates: true);
        var tierSettings = Settings<RecipeMapManagerPotionEffectsSettings>.Asset;
        var tiers = new TierRules(CopyCurve(tierSettings.effectPowerDistanceDependence), CopyCurve(tierSettings.effectPowerAngleDistanceDependence), tierSettings.middleEffectPowerPosition);
        var potionBase = map.currentMap.referencesContainer.potionBaseMapItem.transform;
        var fullSpeed = Settings<RecipeMapManagerPouringSettings>.Asset.standardSpeedByPouring.Evaluate(1);
        if (fullSpeed <= 0) throw new InvalidOperationException("原版倒水最大速度无效。");

        var sun = Salt.allSalts.OfType<SaltSun>().FirstOrDefault();
        var moon = Salt.allSalts.OfType<SaltMoon>().FirstOrDefault();
        // Vanilla RotateBy(byDegree) executes (Value - byDegree), so actual delta on Value is -GetRotationAngle().
        var salts = new RotationSaltSettings(
            sun?.name ?? "", sun != null ? sun.GetLocalizedTitleText() : "", sun != null ? -sun.GetRotationAngle() : 0,
            moon?.name ?? "", moon != null ? moon.GetLocalizedTitleText() : "", moon != null ? -moon.GetRotationAngle() : 0);

        return new WorldSnapshot(new MapGeometry(_version, bounds, _zones, polygon, _vortexes), physics, tiers, _ingredients,
            ToPoint(potionBase.localPosition), potionBase.eulerAngles.z, settings.ladleIndicatorRotationMaxAngleAbs / fullSpeed, salts);
    }

    private static CurveModel CopyCurve(AnimationCurve curve) => new CurveModel(curve.keys.Select(k => new CurveKey(k.time, k.value,
        k.inTangent, k.outTangent, k.inWeight, k.outWeight, (int)k.weightedMode)), (int)curve.preWrapMode, (int)curve.postWrapMode);
    internal static CubicSegment ReadIngredientCurve(CubicBezierCurve c) =>
        new CubicSegment(ToPoint(c.PFirst), ToPoint(c.P1), ToPoint(c.P2), ToPoint(c.PLast),
            CurveLength?.GetValue(c) is float length ? length : -1);

    private static Point2 ToPoint(Vector3 p) => new Point2(p.x, p.y);
    private bool MaterialChanged(Ingredient ingredient, bool brewing = false) =>
        ingredient == null || !_materialStamps.TryGetValue(ingredient.name, out var stamp) ||
        stamp.RequiresRefresh(MaterialStamp(ingredient), brewing);
    private void BeginMaterialRefresh()
    {
        World = null; _ingredients.Clear(); _materialSources.Clear(); _materialStamps.Clear(); _ingredientIndex = 0; _stampCursor = 0; _version++;
        Status = "原版材料路径/采样缓存已变化，正在分帧刷新；请稍后重新求解。";
    }
    private static MaterialRevision MaterialStamp(Ingredient ingredient)
    {
        if (ingredient == null || ingredient.path == null) return default;
        ulong value = 14695981039346656037UL;
        void Hash(int part) { unchecked { value = (value ^ (uint)part) * 1099511628211UL; } }
        void Float(float part) => Hash(part.GetHashCode());
        void Point(Vector3 p) { Float(p.x); Float(p.y); Float(p.z); }
        Float(ingredient.path.grindedPathStartsFrom); Float(ingredient.path.GetSpacingPhysics()); Float(ingredient.path.GetSpacingGraphics());
        Hash(ingredient.isTeleportationIngredient ? 1 : 0);
        foreach (var curve in ingredient.path.path)
        { Point(curve.PFirst); Point(curve.P1); Point(curve.P2); Point(curve.PLast); }
        var geometry = value;
        foreach (var curve in ingredient.path.path)
            Float(CurveLength?.GetValue(curve) is float length ? length : -1);
        var cache = CachedCommonPoints?.GetValue(ingredient.path) as Dictionary<string, EvenlySpacedPoints>;
        if (cache != null) foreach (var pair in cache)
        {
            foreach (var ch in pair.Key) Hash(ch);
            Hash(pair.Value.points.Length); foreach (var p in pair.Value.points) Point(p);
        }
        return new MaterialRevision(geometry, value);
    }
    private Point2 MapPoint(Transform transform, Vector2 point) => ToPoint(_root!.InverseTransformPoint(transform.TransformPoint(point)));
    private Point2 Scale(Transform transform)
    { var x = _root!.InverseTransformVector(transform.TransformVector(Vector3.right)); var y = _root.InverseTransformVector(transform.TransformVector(Vector3.up)); return new Point2(x.magnitude, y.magnitude); }
    private void CaptureCollider(Collider2D collider, ZoneKind kind)
    {
        // Disabled chunk renderers do not erase physics geometry. Include serialized colliders conservatively.
        var transform = collider.transform; var scale = Scale(transform);
        if (collider is CircleCollider2D circle) { _zones.Add(ZoneShape.Circle(kind, MapPoint(transform, circle.offset), circle.radius * Math.Max(scale.X, scale.Y))); return; }
        if (collider is BoxCollider2D box)
        {
            var x = ToPoint(_root!.InverseTransformVector(transform.TransformVector(Vector3.right))) / scale.X;
            var y = ToPoint(_root!.InverseTransformVector(transform.TransformVector(Vector3.up))) / scale.Y;
            if (Math.Abs(Point2.Dot(x, y)) > 0.0001f) throw new InvalidOperationException("不支持剪切碰撞体：" + collider.name);
            _zones.Add(ZoneShape.Box(kind, MapPoint(transform, box.offset), x, y,
                new Point2(box.size.x * scale.X * 0.5f, box.size.y * scale.Y * 0.5f), box.edgeRadius * Math.Max(scale.X, scale.Y))); return;
        }
        if (collider is PolygonCollider2D polygon)
        {
            for (var i = 0; i < polygon.pathCount; i++) _zones.Add(ZoneShape.Polygon(kind, polygon.GetPath(i).Select(p => MapPoint(transform, p + polygon.offset))));
            return;
        }
        if (collider is CapsuleCollider2D capsule)
        {
            var vertical = capsule.direction == CapsuleDirection2D.Vertical;
            var size = new Point2(capsule.size.x * scale.X, capsule.size.y * scale.Y);
            var radius = (vertical ? size.X : size.Y) * 0.5f;
            var direction = vertical ? Vector3.up : Vector3.right;
            var axis = ToPoint(_root!.InverseTransformVector(transform.TransformVector(direction))); axis /= axis.Length;
            var center = MapPoint(transform, capsule.offset); var half = Math.Max(0, (vertical ? size.Y : size.X) * 0.5f - radius);
            _zones.Add(ZoneShape.Edge(kind, center - axis * half, center + axis * half, radius)); return;
        }
        throw new InvalidOperationException("未支持的区域碰撞体：" + collider.GetType().Name);
    }

    public bool TryCreateRequest(GameSnapshot snapshot, EffectTarget target, bool respect, bool allowRotationSalts, bool allowVortex,
        out SearchRequest? request, out string reason, OptimizationMode optimization = OptimizationMode.CostFirst,
        IEnumerable<string>? selectedBonuses = null, int maxTargetTier = 3, IReadOnlyList<EffectGoal>? goals = null,
        bool safeOnly = SearchPolicy.SafeOnlyByDefault, bool allowMinerals = SearchPolicy.AllowMineralsByDefault)
    {
        request = null; reason = Status;
        if (World == null || !snapshot.IsReady || snapshot.Brew == null || !BeamSearch.IsSupportedBase(snapshot.BaseId) || _baseId != snapshot.BaseId)
            return false;
        try
        {
            // Tooltips and other information mods may cause the native length cache to be
            // recomputed after map extraction. Validate all profiles before accepting a job.
            if (_sourceCount != Ingredient.allIngredients.Count || _materialSources.Any(m => MaterialChanged(m)))
            { BeginMaterialRefresh(); reason = Status; return false; }
            var map = Managers.RecipeMap; var indicator = map.indicator;
            if (!BrewStabilityGuard.IsStable(
                Managers.Ingredient.cauldron.StirringValue,
                Managers.Ingredient.ladle.waterStream.Pouring,
                map.isMovingByLadleStarted,
                indicator.lengthToDeleteFromPath,
                indicator.IsIndicatorTeleporting(),
                Mathf.DeltaAngle(map.indicatorRotation.Value, map.indicatorRotation.VisualValue),
                ((Vector2)map.recipeMapObject.indicatorContainer.localPosition - indicator.TargetPosition).sqrMagnitude))
            { reason = "请停止搅拌、倒水和传送，等待药瓶稳定后再求解。"; return false; }

            var pendingSegments = new List<PendingSegment>();
            var path = map.path;
            var consumed = path.segmentLengthToDeletePhysics * Scale(path.thisTransform).X;
            var normalBuffer = new List<Point2>();
            void FlushNormalBuffer()
            {
                if (normalBuffer.Count <= 1) { normalBuffer.Clear(); return; }
                var abs = new Polyline(normalBuffer);
                if (pendingSegments.Count == 0)
                {
                    var current = abs.AtDistance(consumed);
                    if (current.DistanceTo(snapshot.Brew.Position) > 0.025f)
                        throw new InvalidOperationException("剩余路径起点与药瓶尚未同步，请停手稍候。");
                    var tail = abs.TailRelative(consumed);
                    if (tail.Length > 0.0001f) pendingSegments.Add(new PendingSegment(tail, false));
                }
                else
                {
                    var origin = normalBuffer[0];
                    var rel = new Polyline(normalBuffer.Select(p => p - origin));
                    if (rel.Length > 0.0001f) pendingSegments.Add(new PendingSegment(rel, false));
                }
                normalBuffer.Clear();
            }

            foreach (var hint in path.fixedPathHints)
            {
                if (hint is TeleportationFixedHint tele)
                {
                    FlushNormalBuffer();
                    if (!tele.isAvailableForTeleportation) continue;
                    var graphics = tele.evenlySpacedPointsFixedGraphics;
                    if (graphics?.points == null || graphics.points.Length < 2)
                    { reason = "剩余晶体缺少完整飞行路径，请等待路径准备完成。"; return false; }
                    var pts = graphics.points.Select(p => MapPoint(path.thisTransform, p)).ToArray();
                    if (pendingSegments.Count == 0 && pts[0].DistanceTo(snapshot.Brew.Position) > 0.025f)
                    { reason = "剩余晶体传送起点与药瓶尚未同步，请停手稍候。"; return false; }
                    var origin = pts[0];
                    pendingSegments.Add(new PendingSegment(new Polyline(pts.Select(p => p - origin)), true));
                }
                else
                {
                    var physical = hint.evenlySpacedPointsFixedPhysics;
                    if (physical?.points == null || physical.points.Length < 2) continue;
                    foreach (var p in physical.points)
                    {
                        var point = MapPoint(path.thisTransform, p);
                        if (normalBuffer.Count == 0 || normalBuffer[normalBuffer.Count - 1].DistanceTo(point) > 1e-6f)
                            normalBuffer.Add(point);
                    }
                }
            }
            FlushNormalBuffer();
            var remaining = pendingSegments.Count > 0 && !pendingSegments[0].IsTeleportation ? pendingSegments[0].Path : Polyline.Empty;

            var item = map.currentMap.referencesContainer.potionEffectsOnMap.FirstOrDefault(e => e.Effect != null && e.Effect.name == target.EffectId);
            if (item == null || !(item.fogCollider is CircleCollider2D effectCollider)) { reason = "目标药效接触碰撞体不可用。"; return false; }
            if (respect && snapshot.Order != null)
            {
                foreach (var existing in Managers.Potion.collectedPotionEffects)
                    if (existing != null && existing != item.Effect && !PotionEffect.IsEffectsCompatible(item.Effect, existing))
                    { reason = "本锅含与目标冲突的旧药效；请换一锅。"; return false; }
                var quality = snapshot.Order.Requirements.FirstOrDefault(r => r.Mandatory && r.Type == "QuestRequirementPotionQuality");
                if (quality != null && Managers.Potion.collectedPotionEffects.Where(e => e != null && snapshot.Order.DesiredEffectIds.Contains(e.name))
                    .GroupBy(e => e.name).Any(g => g.Count() > quality.Amount))
                { reason = "本锅已有更高等级的顾客药效；无法直接降级。"; return false; }
            }
            var contact = effectCollider.radius * Math.Max(Scale(effectCollider.transform).X, Scale(effectCollider.transform).Y) + World.Physics.Radius;
            // Any off-centre contact collider would need a distinct contact model. Never silently use its centre as the tier centre.
            if ((MapPoint(effectCollider.transform, effectCollider.offset) - target.Position).Length > 0.005f)
            { reason = "目标药效碰撞体偏心，当前接触模型需校准。"; return false; }
            var bonuses = (selectedBonuses ?? Array.Empty<string>()).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToArray();
            snapshot = SearchPolicy.ForSearch(snapshot, allowMinerals);
            var revision = SnapshotRevisionKey.Create(snapshot, target.Id, respect, World.Map.Version, remaining, path.rotateFixedHints,
                allowRotationSalts, allowVortex, pendingSegments, optimization, bonuses, maxTargetTier, safeOnly) + (allowMinerals ? "/minerals" : "/no-minerals");
            CompoundSpec? compound = null;
            var active = respect && snapshot.Order != null ? snapshot.Order.Requirements
                .Where(r => r.Mandatory || bonuses.Contains(CustomerBonuses.Key(r))).ToArray() : Array.Empty<RequirementSnapshot>();
            var extras = active.Where(r => r.Type == "QuestRequirementsAdditionalEffects").ToArray();
            if (goals?.Count > 0 || extras.Length > 0)
            {
                var requested = goals?.ToList() ?? new List<EffectGoal>();
                if (requested.Count == 0) requested.Add(new EffectGoal(target,
                    active.FirstOrDefault(r => r.Type == "QuestRequirementPotionQuality")?.Amount ?? maxTargetTier));
                foreach (var extra in extras.Where(r => r.ItemId.Length > 0))
                {
                    var named = snapshot.Targets.FirstOrDefault(t => t.EffectId == extra.ItemId);
                    if (named == null || named.EffectId == target.EffectId)
                    { reason = "本基底缺少指定副效 " + extra.ItemId; return false; }
                    if (!requested.Any(g => g.Target.EffectId == named.EffectId))
                        requested.Add(new EffectGoal(named, Math.Max(1, Math.Min(3, extra.Amount))));
                }
                bool auto = extras.Any(r => r.ItemId.Length == 0) && requested.Count == 1;
                var resolved = new List<EffectGoal>();
                var compatible = new List<EffectGoal>();
                foreach (var point in map.currentMap.referencesContainer.potionEffectsOnMap)
                {
                    if (point == null || point.Effect == null || !(point.fogCollider is CircleCollider2D circle)) continue;
                    var currentTarget = snapshot.Targets.FirstOrDefault(t => t.EffectId == point.Effect.name);
                    if (currentTarget == null || (MapPoint(circle.transform, circle.offset) - currentTarget.Position).Length > 0.005f) continue;
                    var wanted = requested.FirstOrDefault(g => g.Target.Id == currentTarget.Id);
                    if (wanted == null && !auto) continue;
                    var reach = circle.radius * Math.Max(Scale(circle.transform).X, Scale(circle.transform).Y) + World.Physics.Radius;
                    if (wanted != null) resolved.Add(new EffectGoal(currentTarget, wanted.Tier, reach));
                    else if (PotionEffect.IsEffectsCompatible(item.Effect, point.Effect) &&
                        Managers.Potion.collectedPotionEffects.All(e => e == null || e == point.Effect || PotionEffect.IsEffectsCompatible(e, point.Effect)))
                        compatible.Add(new EffectGoal(currentTarget, 1, reach));
                }
                if (resolved.Count != requested.Count) { reason = "当前基底无法定位全部多效目标。"; return false; }
                resolved = resolved.OrderBy(g => requested.FindIndex(x => x.Target.Id == g.Target.Id)).ToList();
                compound = new CompoundSpec(resolved, auto ? compatible : null);
                revision += "/multi/" + string.Join("|", resolved.Select(g => g.Target.Id + ":" + g.Tier)) + (auto ? "/auto" : "");
            }
            request = new SearchRequest(World, snapshot, target, contact, remaining, path.rotateFixedHints, respect, revision,
                allowRotationSalts, allowVortex, pendingSegments, optimization, bonuses, maxTargetTier, compound, safeOnly);
            reason = ""; return true;
        }
        catch (Exception ex) { reason = "求解快照失败：" + ex.GetBaseException().Message; return false; }
    }

    public static int VerifyNative(SearchCandidate candidate, SearchRequest request)
    {
        var settings = Settings<RecipeMapManagerPotionEffectsSettings>.Asset;
        if (request.Compound != null)
        {
            if (!request.Compound.Matches(request, candidate.Plan.Steps)) return 0;
            foreach (var collect in candidate.Plan.Steps.Where(s => s.Action == RecipeAction.Collect))
            {
                var goal = request.Compound.Find(collect.IngredientId);
                if (goal == null || !collect.ExpectedPosition.HasValue) return 0;
                var pos = collect.ExpectedPosition.Value;
                if ((pos + request.World.Physics.Offset.Rotate(collect.ExpectedAngle)).DistanceTo(goal.Target.Position) > goal.Radius) return 0;
                var value = Mathf.Clamp01(settings.effectPowerDistanceDependence.Evaluate(pos.DistanceTo(goal.Target.Position)) +
                    settings.effectPowerAngleDistanceDependence.Evaluate(Mathf.Abs(Mathf.DeltaAngle(collect.ExpectedAngle, goal.Target.Rotation))));
                if ((value == 1 ? 3 : value >= settings.middleEffectPowerPosition ? 2 : 1) != goal.Tier) return 0;
            }
            return candidate.Plan.PredictedTier;
        }
        if (!GrindRobustness.VerifyNativeEnvelope(candidate, request, settings.effectPowerDistanceDependence.Evaluate,
            settings.effectPowerAngleDistanceDependence.Evaluate, settings.middleEffectPowerPosition)) return 0;
        var distance = candidate.Position.DistanceTo(request.Target.Position);
        if ((candidate.Position + request.World.Physics.Offset.Rotate(candidate.Angle)).DistanceTo(request.Target.Position) > request.ContactRadius) return 0;
        var angle = Mathf.Abs(Mathf.DeltaAngle(candidate.Angle, request.Target.Rotation));
        var power = Mathf.Clamp01(settings.effectPowerDistanceDependence.Evaluate(distance) + settings.effectPowerAngleDistanceDependence.Evaluate(angle));
        return power == 1 ? 3 : power >= settings.middleEffectPowerPosition ? 2 : 1;
    }

    public static bool VerifyOrder(SearchCandidate candidate, SearchRequest request)
    {
        if (!request.RespectOrder || request.Snapshot.Order == null) return true;
        var order = request.Snapshot.Order;
        var effect = PotionEffect.GetByName(request.Target.EffectId, returnFirst: false, warning: false);
        if (effect == null) return false;
        var prospective = Managers.Potion.collectedPotionEffects.Where(e => e != null).ToList();
        if (request.Compound == null) prospective.AddRange(Enumerable.Repeat(effect, candidate.Plan.PredictedTier));
        else foreach (var step in candidate.Plan.Steps.Where(s => s.Action == RecipeAction.Collect))
        {
            var next = PotionEffect.GetByName(step.IngredientId.Substring(7), returnFirst: false, warning: false);
            if (next == null) return false;
            prospective.AddRange(Enumerable.Repeat(next, step.Amount));
        }
        var desired = order.DesiredEffectIds.Select(id => PotionEffect.GetByName(id, returnFirst: false, warning: false)).Where(e => e != null).ToArray();
        var review = PotionCraft.ScriptableObjects.Potion.Potion.GetPotionReview(prospective.ToArray(), desired.Length == 0 ? null : desired);
        if (order.Requirements.Any(r => r.Mandatory && r.Type == "QuestRequirementsAdditionalEffects") &&
            !review.compatibleEffectsClusters.Any(pair => pair.Value.Count > 0)) return false;
        return review.maxTier > 0 && (!candidate.Plan.MeetsOrder || order.Requirements
            .Where(r => r.Mandatory && r.Type == "QuestRequirementPotionQuality")
            .All(r => review.maxTierWithoutSideEffects == r.Amount));
    }
}
