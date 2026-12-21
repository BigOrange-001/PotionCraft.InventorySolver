using System;
using System.Collections.Generic;
using System.Diagnostics;
using PotionCraft.ManagersSystem;
using PotionCraft.ObjectBased.RecipeMap.Path;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace PotionCraftInventorySolver.UI;

// Owned procedural ink only. The game's bottle, sprites, colliders and materials are never changed.
// The same distant map camera/scroll viewport as the existing waypoint pipeline clips all aids.
internal sealed class MapAidOverlay : IDisposable
{
    private sealed class Batch
    {
        public Mesh Mesh = null!;
        public readonly List<Vector3> Vertices = new List<Vector3>();
        public readonly List<Vector2> Uv = new List<Vector2>();
        public readonly List<Color32> Colors = new List<Color32>();
        public readonly List<int> Triangles = new List<int>();
        public void Append(IReadOnlyList<Point2> points, Color32 color, float width, float dashPeriod)
        {
            var arc = 0f;
            for (var i = 1; i < points.Count; i++)
            {
                var a = points[i - 1]; var b = points[i]; var delta = b - a; var length = delta.Length;
                if (length < 1e-6f) continue;
                var n = new Point2(-delta.Y, delta.X) * (width * 0.5f / length); var start = Vertices.Count;
                Vertices.Add(new Vector3(a.X + n.X, a.Y + n.Y)); Vertices.Add(new Vector3(a.X - n.X, a.Y - n.Y));
                Vertices.Add(new Vector3(b.X + n.X, b.Y + n.Y)); Vertices.Add(new Vector3(b.X - n.X, b.Y - n.Y));
                Uv.Add(new Vector2(arc / dashPeriod, 1)); Uv.Add(new Vector2(arc / dashPeriod, 0)); arc += length;
                Uv.Add(new Vector2(arc / dashPeriod, 1)); Uv.Add(new Vector2(arc / dashPeriod, 0));
                for (var k = 0; k < 4; k++) Colors.Add(color);
                Triangles.Add(start); Triangles.Add(start + 2); Triangles.Add(start + 1);
                Triangles.Add(start + 1); Triangles.Add(start + 2); Triangles.Add(start + 3);
            }
        }
        public void Submit()
        {
            Mesh.Clear(); Mesh.indexFormat = Vertices.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            Mesh.SetVertices(Vertices); Mesh.SetUVs(0, Uv); Mesh.SetColors(Colors); Mesh.SetTriangles(Triangles, 0); Mesh.RecalculateBounds();
        }
    }
    private readonly Action<string> _warning;
    private readonly Action<string>? _trace;
    private GameObject? _root, _contours;
    private Transform? _parent;
    private Texture2D? _dash;
    private Material? _material;
    private LineRenderer? _ray, _peek, _crossX, _crossY;
    private readonly Dictionary<ZoneKind, Batch> _batches = new Dictionary<ZoneKind, Batch>();
    private readonly List<Vector3> _path = new List<Vector3>();
    private MapGeometry? _built;
    private int _zoneIndex, _layer, _sorting, _order;
    private string _lastWarning = "";
    private float _retryAt;
    private float _contourUnits;
    private float _lineUnits;
    public MapAidOverlay(Action<string> warning, Action<string>? trace = null) { _warning = warning; _trace = trace; }
    public void Hide() { if (_root != null) _root.SetActive(false); }
    public void Sync(GameSnapshot snapshot, WorldSnapshot? world, EffectTarget? target, RecipeStep? active,
        bool visible, bool pourRay, bool collisionEdges, bool bottlePeek)
    {
        try
        {
            if (Time.unscaledTime < _retryAt) { Hide(); return; }
            if (!visible || !snapshot.IsReady || !pourRay && !collisionEdges && !bottlePeek || Managers.RecipeMap == null ||
                Managers.RecipeMap.recipeMapObject == null || Managers.RecipeMap.indicator == null) { Hide(); return; }
            if (!MapOverlayBinding.TryResolve(out var binding) || !EnsureMaterial()) { Hide(); return; }
            var map = Managers.RecipeMap; var container = binding.Parent;
            if (_root == null || _parent != container || _layer != binding.ObjectLayer || _sorting != binding.Sort.Layer || _order != binding.Sort.Order)
                Rebind(binding);
            _root!.SetActive(true);
            var p = map.recipeMapObject.indicatorContainer.localPosition; var bottle = new Point2(p.x, p.y);
            var origin = world?.BasePosition ?? new Point2(0, 0);
            var unit = binding.UnitsPerPixel;
            if (Math.Abs(unit - _lineUnits) > unit * 0.002f)
            {
                var scale = new Vector2(1 / (10 * unit), 1);
                _ray!.textureScale = scale; _peek!.textureScale = scale; _crossX!.textureScale = scale; _crossY!.textureScale = scale;
                _lineUnits = unit;
            }
            _ray!.gameObject.SetActive(pourRay);
            if (pourRay)
            {
                var aligned = world != null && MapAidGeometry.PourAligned(world, bottle, map.indicatorRotation.Value, target, active);
                var ink = aligned ? new Color32(46, 119, 48, 245) : new Color32(143, 37, 28, 225);
                Draw(_ray, new Vector3(bottle.X, bottle.Y), new Vector3(origin.X, origin.Y), 2 * unit, ink);
            }
            _peek!.gameObject.SetActive(bottlePeek); _crossX!.gameObject.SetActive(bottlePeek); _crossY!.gameObject.SetActive(bottlePeek);
            if (bottlePeek)
            {
                var radius = 6 * unit;
                var center = new Vector3(bottle.X, bottle.Y);
                var ink = new Color32(44, 73, 88, 240);
                Draw(_crossX, center + Vector3.left * radius, center + Vector3.right * radius, 1.5f * unit, ink);
                Draw(_crossY, center + Vector3.down * radius, center + Vector3.up * radius, 1.5f * unit, ink);
                ReadCoveredPath(container, bottle, Math.Max(1, (world?.Physics.Radius ?? 0.12f) * 6));
                _peek.positionCount = _path.Count;
                for (var i = 0; i < _path.Count; i++) _peek.SetPosition(i, _path[i]);
                _peek.startWidth = _peek.endWidth = 1.6f * unit; _peek.startColor = _peek.endColor = ink;
            }
            _contours!.SetActive(collisionEdges && world != null);
            if (collisionEdges && world != null) BuildContours(world, unit);
        }
        catch (Exception ex) { ClearGeometry(); _retryAt = Time.unscaledTime + 5; Warn("Map aids suspended: " + ex.GetBaseException().Message); }
    }
    private bool EnsureMaterial()
    {
        if (_material != null) return true;
        if (Time.unscaledTime < _retryAt) return false;
        var shader = Shader.Find("Sprites/Default");
        if (shader == null || !shader.isSupported) { _retryAt = Time.unscaledTime + 5; Warn("Map ink shader is unavailable; aids remain hidden."); return false; }
        Material? candidate = new Material(shader);
        try
        {
            if (!candidate.HasProperty("_MainTex")) { _retryAt = Time.unscaledTime + 5; Warn("Map ink shader lacks its texture property."); return false; }
            if (_dash == null)
            {
                _dash = new Texture2D(32, 4, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear, name = "InventorySolver.InkDash" };
                var pixels = new Color32[128];
                for (var y = 0; y < 4; y++) for (var x = 0; x < 32; x++)
                    pixels[y * 32 + x] = new Color32(255, 255, 255, (byte)(x < 21 ? y == 0 || y == 3 ? 70 : 255 : 0));
                _dash.SetPixels32(pixels); _dash.Apply(false, true);
            }
            candidate.mainTexture = _dash; _material = candidate; candidate = null; return true;
        }
        finally { if (candidate != null) Object.Destroy(candidate); }
    }
    private void Rebind(MapOverlayBinding binding)
    {
        ClearGeometry(); _parent = binding.Parent; _layer = binding.ObjectLayer; _sorting = binding.Sort.Layer; _order = binding.Sort.Order; _lineUnits = 0;
        _root = new GameObject("InventorySolver.MapAids") { layer = _layer }; _root.transform.SetParent(_parent, false);
        _contours = new GameObject("CollisionContours") { layer = _layer }; _contours.transform.SetParent(_root.transform, false);
        _ray = Line("PourRay", MapOverlayPolicy.Order(_order, -1)); _peek = Line("CoveredPath", MapOverlayPolicy.Order(_order, 2));
        _crossX = Line("BottleCenterX", MapOverlayPolicy.Order(_order, 3)); _crossY = Line("BottleCenterY", MapOverlayPolicy.Order(_order, 3));
        _trace?.Invoke("Map aids bound: " + binding.Diagnostic);
    }
    private LineRenderer Line(string name, int order)
    {
        var go = new GameObject(name) { layer = _layer }; go.transform.SetParent(_root!.transform, false);
        var line = go.AddComponent<LineRenderer>(); line.sharedMaterial = _material; line.useWorldSpace = false;
        line.textureMode = LineTextureMode.Tile; line.sortingLayerID = _sorting; line.sortingOrder = order;
        line.textureScale = new Vector2(6, 1);
        line.shadowCastingMode = ShadowCastingMode.Off; line.receiveShadows = false; line.positionCount = 2;
        return line;
    }
    private static void Draw(LineRenderer line, Vector3 a, Vector3 b, float width, Color color)
    { line.positionCount = 2; line.SetPosition(0, a); line.SetPosition(1, b); line.startWidth = line.endWidth = width; line.startColor = line.endColor = color; }
    private Batch BatchFor(ZoneKind kind)
    {
        if (_batches.TryGetValue(kind, out var batch)) return batch;
        var go = new GameObject("Ink_" + kind) { layer = _layer }; go.transform.SetParent(_contours!.transform, false);
        batch = new Batch { Mesh = new Mesh { name = "InventorySolver.Ink_" + kind } };
        go.AddComponent<MeshFilter>().sharedMesh = batch.Mesh;
        var renderer = go.AddComponent<MeshRenderer>(); renderer.sharedMaterial = _material;
        renderer.sortingLayerID = _sorting; renderer.sortingOrder = MapOverlayPolicy.Order(_order, -2); renderer.shadowCastingMode = ShadowCastingMode.Off; renderer.receiveShadows = false;
        _batches.Add(kind, batch); return batch;
    }
    private void BuildContours(WorldSnapshot world, float unit)
    {
        if (!ReferenceEquals(_built, world.Map) || Math.Abs(unit - _contourUnits) > Math.Max(0.00001f, _contourUnits * 0.08f))
        {
            foreach (var batch in _batches.Values) Object.Destroy(batch.Mesh); _batches.Clear();
            for (var i = _contours!.transform.childCount - 1; i >= 0; i--)
            { var child = _contours.transform.GetChild(i).gameObject; child.SetActive(false); Object.Destroy(child); }
            _built = world.Map; _zoneIndex = 0; _contourUnits = unit;
            var vortexInk = BatchFor(ZoneKind.Excluded);
            foreach (var v in world.Map.Vortexes)
                vortexInk.Append(MapAidGeometry.Circle(v.ColliderCenter, v.ColliderRadius + world.Physics.Radius), new Color32(75, 105, 120, 195), 1.25f * unit, 10 * unit);
            vortexInk.Submit();
        }
        if (_zoneIndex >= world.Map.Zones.Count) return;
        var timer = Stopwatch.StartNew(); var dirty = new HashSet<ZoneKind>();
        while (_zoneIndex < world.Map.Zones.Count && timer.Elapsed.TotalMilliseconds < 0.8)
        {
            var zone = world.Map.Zones[_zoneIndex++];
            if (zone.Kind != ZoneKind.Strong && zone.Kind != ZoneKind.Weak && zone.Kind != ZoneKind.Swamp) continue;
            var color = zone.Kind == ZoneKind.Strong ? new Color32(134, 62, 44, 180) : zone.Kind == ZoneKind.Weak ?
                new Color32(128, 102, 65, 165) : new Color32(90, 108, 55, 180);
            BatchFor(zone.Kind).Append(MapAidGeometry.Outline(zone), color, 1.1f * unit, 10 * unit); dirty.Add(zone.Kind);
        }
        foreach (var kind in dirty) _batches[kind].Submit();
    }
    private void ReadCoveredPath(Transform container, Point2 bottle, float maximumLength)
    {
        _path.Clear(); _path.Add(new Vector3(bottle.X, bottle.Y));
        var path = Managers.RecipeMap.path; if (path == null) return;
        var scale = container.InverseTransformVector(path.thisTransform.TransformVector(Vector3.right)).magnitude;
        var skip = path.segmentLengthToDeletePhysics * scale; var accumulated = 0f; Vector3? previous = null;
        foreach (var hint in path.fixedPathHints)
        {
            var points = hint is TeleportationFixedHint ? hint.evenlySpacedPointsFixedGraphics?.points : hint.evenlySpacedPointsFixedPhysics?.points;
            if (points == null) continue;
            foreach (var point in points)
            {
                var next = container.InverseTransformPoint(path.thisTransform.TransformPoint(point)); next.z = 0;
                if (previous.HasValue)
                {
                    var a = previous.Value; var length = Vector3.Distance(a, next);
                    if (skip >= length) skip -= length;
                    else
                    {
                        if (skip > 0) { a = Vector3.Lerp(a, next, skip / Math.Max(1e-6f, length)); skip = 0; }
                        var delta = next - a; var remaining = maximumLength - accumulated;
                        if (delta.magnitude > remaining) next = a + delta.normalized * remaining;
                        _path.Add(next); accumulated += Vector3.Distance(a, next);
                        if (accumulated >= maximumLength || _path.Count >= 128) return;
                    }
                }
                previous = next;
            }
        }
    }
    private void Warn(string message) { if (_lastWarning == message) return; _lastWarning = message; _warning(message); }
    private void ClearGeometry()
    {
        Hide(); foreach (var batch in _batches.Values) if (batch.Mesh != null) Object.Destroy(batch.Mesh);
        _batches.Clear(); if (_root != null) Object.Destroy(_root); _root = _contours = null; _built = null;
    }
    public void Dispose()
    {
        ClearGeometry(); if (_material != null) Object.Destroy(_material); if (_dash != null) Object.Destroy(_dash);
        _material = null; _dash = null;
    }
}
