using System;
using System.Collections.Generic;
using PotionCraft.ManagersSystem;
using PotionCraft.SceneLoader;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PotionCraftInventorySolver.UI;

/// <summary>
/// Read-only vintage ink waypoint overlay inside the recipe map scroll.
/// Parented under indicatorMetaContainer so it renders via TransmitterWindow's distantCamera,
/// strictly clipped to the scroll viewport and below the white hand cursor.
/// Uses purely procedural SpriteRenderers (zero TextMeshPro / external shader dependencies).
/// </summary>
internal sealed class MapWaypointOverlay : IDisposable
{
    private sealed class StepMarker
    {
        public int StepIndex;
        public float BadgeWidth;
        public RecipeAction Action;
        public Point2 Position;
        public GameObject Root = null!;
        public SpriteRenderer Ring = null!;
        public SpriteRenderer Cross = null!;
        public SpriteRenderer BadgeBg = null!;
        public SpriteRenderer BadgeDigits = null!;
        public LineRenderer? Line;
        public bool Completed, Active, HiddenByOverlap;
    }

    // 7-segment-style normalized strokes (x0, y0, x1, y1) inside [0, 1] x [0, 1] cell (y up).
    private static readonly float[][] DigitSegments =
    {
        // a(top), b(top-right), c(bottom-right), d(bottom), e(bottom-left), f(top-left), g(middle)
        new[] { 0.18f, 0.85f, 0.82f, 0.85f }, // 0: top
        new[] { 0.82f, 0.85f, 0.82f, 0.50f }, // 1: upper right
        new[] { 0.82f, 0.50f, 0.82f, 0.15f }, // 2: lower right
        new[] { 0.18f, 0.15f, 0.82f, 0.15f }, // 3: bottom
        new[] { 0.18f, 0.50f, 0.18f, 0.15f }, // 4: lower left
        new[] { 0.18f, 0.85f, 0.18f, 0.50f }, // 5: upper left
        new[] { 0.18f, 0.50f, 0.82f, 0.50f }  // 6: middle
    };

    private static readonly int[][] DigitMasks =
    {
        new[] { 0, 1, 2, 3, 4, 5 },       // 0
        new[] { 1, 2 },                   // 1
        new[] { 0, 1, 6, 4, 3 },          // 2
        new[] { 0, 1, 6, 2, 3 },          // 3
        new[] { 5, 6, 1, 2 },             // 4
        new[] { 0, 5, 6, 2, 3 },          // 5
        new[] { 0, 5, 4, 3, 2, 6 },       // 6
        new[] { 0, 1, 2 },                // 7
        new[] { 0, 1, 2, 3, 4, 5, 6 },    // 8
        new[] { 6, 5, 0, 1, 2, 3 }        // 9
    };

    private readonly Action<string>? _log;
    private readonly List<StepMarker> _markers = new List<StepMarker>();
    private readonly Dictionary<int, (Texture2D Tex, Sprite Sprite)> _digitSprites = new Dictionary<int, (Texture2D, Sprite)>();
    private GameObject? _root;
    private Transform? _parentContainer;
    private Texture2D? _ringTex;
    private Texture2D? _crossTex;
    private Texture2D? _discTex;
    private Texture2D? _dashTex;
    private Sprite? _ringSprite;
    private Sprite? _crossSprite;
    private Sprite? _discSprite;
    private Material? _lineMaterial;
    private RecipePlan? _builtPlan;
    private int _builtFirst;
    private string _builtBaseId = "";
    private int _builtTargetLayer = -1;
    private int _builtSortingLayerId;
    private int _builtBaseOrder;
    private float _lastZoomScale = -1f;
    private MapOverlayBinding _binding;
    private string _lastLoggedOverlayError = "";

    public MapWaypointOverlay(Action<string>? log = null)
    {
        _log = log;
    }
    public void Hide() => SetVisible(false);

    public void Sync(GameSnapshot snapshot, RecipePlan? plan, StepProgress progress, bool enabled, int focus)
    {
        try
        {
            if (!enabled || !snapshot.IsReady || plan == null || plan.Steps.Count == 0 ||
                !ObjectsLoader.isLoaded || GameUnloader.IsUnloadingStarted() ||
                Managers.RecipeMap == null || Managers.RecipeMap.recipeMapObject == null ||
                Managers.RecipeMap.recipeMapObject.indicatorMetaContainer == null ||
                Managers.RecipeMap.indicator == null)
            {
                SetVisible(false);
                return;
            }

            if (!MapOverlayBinding.TryResolve(out var binding))
            {
                SetVisible(false);
                return;
            }

            _binding = binding;
            var container = binding.Parent;
            var targetLayer = binding.ObjectLayer;
            var sortingLayerId = binding.Sort.Layer;
            var baseOrder = MapOverlayPolicy.Order(binding.Sort.Order, 20);
            var (first, end) = StepProgress.VisibleRange(plan, focus);

            var needsRebuild = _root == null ||
                _parentContainer != container ||
                !ReferenceEquals(_builtPlan, plan) || _builtFirst != first ||
                _builtBaseId != snapshot.BaseId ||
                _builtTargetLayer != targetLayer ||
                _builtSortingLayerId != sortingLayerId ||
                _builtBaseOrder != baseOrder;

            if (needsRebuild)
            {
                Rebuild(container, snapshot.BaseId, plan, targetLayer, sortingLayerId, baseOrder, first, end);
                _log?.Invoke("Map waypoints bound: " + _markers.Count + " stops; " + binding.Diagnostic);
            }

            SetVisible(true);
            UpdateStates(snapshot, progress);
            RefreshZoom();
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            if (_lastLoggedOverlayError != message)
            {
                _lastLoggedOverlayError = message;
                _log?.Invoke("Map overlay disabled for current state: " + message);
            }
            _builtPlan = null;
            ClearMarkers();
            SetVisible(false);
        }
    }

    public void RefreshZoom()
    {
        try
        {
            if (_root == null || !_root.activeSelf || Managers.RecipeMap == null || Managers.RecipeMap.recipeMapObject == null)
                return;
            if (!MapOverlayBinding.TryResolve(out var binding)) { Hide(); return; }
            _binding = binding;
            var zoomScale = binding.UnitsPerPixel;
            if (Mathf.Abs(zoomScale - _lastZoomScale) < Math.Max(0.000001f, zoomScale * 0.002f))
                return;
            _lastZoomScale = zoomScale;

            for (var i = 0; i < _markers.Count; i++)
            {
                var marker = _markers[i];
                ApplyVisuals(marker, zoomScale);
            }
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            if (_lastLoggedOverlayError != message)
            {
                _lastLoggedOverlayError = message;
                _log?.Invoke("Map overlay zoom refresh skipped: " + message);
            }
        }
    }

    private void Rebuild(Transform container, string baseId, RecipePlan plan, int layer, int sortingLayerId, int baseOrder, int first, int end)
    {
        ClearMarkers();
        EnsureProceduralAssets();
        EnsureRoot(container, layer);

        _builtPlan = plan;
        _builtFirst = first;
        _builtBaseId = baseId;
        _builtTargetLayer = layer;
        _builtSortingLayerId = sortingLayerId;
        _builtBaseOrder = baseOrder;
        _lastZoomScale = -1f;

        for (var i = first; i < end; i++)
        {
            var step = plan.Steps[i];
            if (!step.ExpectedPosition.HasValue) continue;
            var pos = step.ExpectedPosition.Value;

            var go = new GameObject("Waypoint_" + (i + 1));
            go.layer = layer;
            go.transform.SetParent(_root!.transform, false);
            go.transform.localPosition = new Vector3(pos.X, pos.Y, 0);

            var ringObj = new GameObject("Ring");
            ringObj.layer = layer;
            ringObj.transform.SetParent(go.transform, false);
            var ring = ringObj.AddComponent<SpriteRenderer>();
            ring.sprite = _ringSprite;
            ring.sortingLayerID = sortingLayerId;
            ring.sortingOrder = baseOrder - 6;

            var crossObj = new GameObject("Cross");
            crossObj.layer = layer;
            crossObj.transform.SetParent(go.transform, false);
            var cross = crossObj.AddComponent<SpriteRenderer>();
            cross.sprite = _crossSprite;
            cross.sortingLayerID = sortingLayerId;
            cross.sortingOrder = baseOrder - 5;

            var badgeObj = new GameObject("Badge");
            badgeObj.layer = layer;
            badgeObj.transform.SetParent(go.transform, false);
            badgeObj.transform.localPosition = new Vector3(0.30f, 0.28f, 0);
            var badgeBg = badgeObj.AddComponent<SpriteRenderer>();
            badgeBg.sprite = _discSprite;
            badgeBg.sortingLayerID = sortingLayerId;
            badgeBg.sortingOrder = baseOrder - 4;
            badgeObj.transform.localScale = Vector3.one * 0.42f;

            var digitObj = new GameObject("Number");
            digitObj.layer = layer;
            digitObj.transform.SetParent(badgeObj.transform, false);
            digitObj.transform.localPosition = Vector3.zero;
            digitObj.transform.localScale = Vector3.one * 0.82f;
            var badgeDigits = digitObj.AddComponent<SpriteRenderer>();
            badgeDigits.sprite = GetOrCreateDigitSprite(i + 1);
            badgeDigits.sortingLayerID = sortingLayerId;
            badgeDigits.sortingOrder = baseOrder - 3;

            LineRenderer? line = null;
            if (_lineMaterial != null)
            {
                var lineObj = new GameObject("InkLine");
                lineObj.layer = layer;
                lineObj.transform.SetParent(go.transform, false);
                line = lineObj.AddComponent<LineRenderer>();
                line.useWorldSpace = false;
                line.positionCount = 2;
                line.sharedMaterial = _lineMaterial;
                line.textureMode = LineTextureMode.Tile;
                line.numCapVertices = 2;
                line.sortingLayerID = sortingLayerId;
                line.sortingOrder = baseOrder - 8;
                line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                line.receiveShadows = false;
            }

            _markers.Add(new StepMarker
            {
                StepIndex = i,
                BadgeWidth = i < 99 ? 1 : (i + 1).ToString().Length * .5f,
                Action = step.Action,
                Position = pos,
                Root = go,
                Ring = ring,
                Cross = cross,
                BadgeBg = badgeBg,
                BadgeDigits = badgeDigits,
                Line = line
            });
        }
    }

    private void UpdateStates(GameSnapshot snapshot, StepProgress progress)
    {
        var zoomScale = _binding.UnitsPerPixel;
        var activeIndex = progress.ActiveIndex;
        var bottlePos = snapshot.Brew != null ? snapshot.Brew.Position : new Point2(0, 0);

        // Choose a single winning marker for co-located steps so labels never stack unreadably.
        var hiddenByOverlap = new bool[_markers.Count];
        for (var i = 0; i < _markers.Count; i++)
        {
            var mi = _markers[i];
            var doneI = progress.IsCompleted(mi.StepIndex);
            var activeI = mi.StepIndex == activeIndex;
            for (var j = i + 1; j < _markers.Count; j++)
            {
                var mj = _markers[j];
                if (mi.Position.DistanceTo(mj.Position) > 12 * zoomScale) continue;
                var doneJ = progress.IsCompleted(mj.StepIndex);
                var activeJ = mj.StepIndex == activeIndex;

                if (activeJ && !activeI) { hiddenByOverlap[i] = true; break; }
                if (activeI && !activeJ) { hiddenByOverlap[j] = true; continue; }
                if (doneI && !doneJ) { hiddenByOverlap[i] = true; break; }
                if (!doneI && doneJ) { hiddenByOverlap[j] = true; continue; }
                // Both upcoming or both completed: keep earlier index.
                hiddenByOverlap[j] = true;
            }
        }

        Point2? prevAnchor = bottlePos;
        for (var i = 0; i < _markers.Count; i++)
        {
            var m = _markers[i];
            var done = progress.IsCompleted(m.StepIndex);
            var active = m.StepIndex == activeIndex;
            m.Completed = done; m.Active = active; m.HiddenByOverlap = hiddenByOverlap[i];

            if (m.Line != null)
            {
                var showLine = !done && prevAnchor.HasValue && prevAnchor.Value.DistanceTo(m.Position) > 0.05f;
                m.Line.enabled = showLine;
                if (showLine)
                {
                    var from = prevAnchor!.Value;
                    var delta = new Vector3(from.X - m.Position.X, from.Y - m.Position.Y, 0);
                    m.Line.SetPosition(0, delta);
                    m.Line.SetPosition(1, Vector3.zero);
                }
            }
            if (!done) prevAnchor = m.Position;

            ApplyVisuals(m, zoomScale);
        }
        _lastZoomScale = zoomScale;
    }

    private void ApplyVisuals(StepMarker m, float zoomScale)
    {
        var done = m.Completed; var active = m.Active;
        if (m.Line != null)
        {
            var width = MapOverlayPolicy.StepStrokePixels(done, active) * zoomScale;
            m.Line.startWidth = m.Line.endWidth = width;
            m.Line.textureScale = new Vector2(1 / (10 * zoomScale), 1);
            var lineColor = done ? new Color32(92, 70, 48, 42) : active ? new Color32(164, 52, 30, 170) : new Color32(72, 46, 28, 95);
            m.Line.startColor = m.Line.endColor = lineColor;
        }
        if (m.HiddenByOverlap)
        {
            m.Ring.enabled = false;
            m.Cross.enabled = false;
            m.BadgeBg.enabled = false;
            m.BadgeDigits.enabled = false;
            return;
        }

        m.Ring.enabled = true;
        m.Cross.enabled = true;

        if (done)
        {
            var scale = MapOverlayPolicy.MarkerPixels(true, false) * zoomScale;
            m.Ring.transform.localScale = Vector3.one * scale;
            m.Cross.transform.localScale = Vector3.one * scale;
            var ghost = new Color32(92, 70, 48, 42);
            m.Ring.color = ghost;
            m.Cross.color = ghost;
            m.Ring.sortingOrder = _builtBaseOrder - 9;
            m.Cross.sortingOrder = _builtBaseOrder - 8;
            m.BadgeBg.enabled = false;
            m.BadgeDigits.enabled = false;
        }
        else if (active)
        {
            var scale = MapOverlayPolicy.MarkerPixels(false, true) * zoomScale;
            m.Ring.transform.localScale = Vector3.one * scale;
            m.Cross.transform.localScale = Vector3.one * scale;
            var accent = new Color32(174, 48, 28, 240);
            m.Ring.color = accent;
            m.Cross.color = new Color32(198, 128, 34, 245);
            m.Ring.sortingOrder = _builtBaseOrder - 4;
            m.Cross.sortingOrder = _builtBaseOrder - 3;

            m.BadgeBg.enabled = true;
            m.BadgeDigits.enabled = true;
            m.BadgeBg.color = new Color32(246, 229, 188, 245);
            m.BadgeBg.transform.localPosition = new Vector3(19 * zoomScale, 18 * zoomScale, 0);
            m.BadgeBg.transform.localScale = new Vector3(m.BadgeWidth, 1, 1) * (25 * zoomScale);
            m.BadgeBg.sortingOrder = _builtBaseOrder - 2;
            m.BadgeDigits.color = new Color32(152, 34, 22, 255);
            m.BadgeDigits.sortingOrder = _builtBaseOrder - 1;
        }
        else
        {
            var scale = MapOverlayPolicy.MarkerPixels(false, false) * zoomScale;
            m.Ring.transform.localScale = Vector3.one * scale;
            m.Cross.transform.localScale = Vector3.one * scale;
            var inkColor = m.Action switch
            {
                RecipeAction.Pour => new Color32(46, 82, 114, 195),
                RecipeAction.Teleport or RecipeAction.Vortex => new Color32(112, 56, 122, 195),
                RecipeAction.Ingredient when m.StepIndex >= 0 => new Color32(70, 44, 26, 185),
                _ => new Color32(70, 44, 26, 180)
            };
            m.Ring.color = inkColor;
            m.Cross.color = inkColor;
            m.Ring.sortingOrder = _builtBaseOrder - 7;
            m.Cross.sortingOrder = _builtBaseOrder - 6;

            m.BadgeBg.enabled = true;
            m.BadgeDigits.enabled = true;
            m.BadgeBg.color = new Color32(232, 211, 166, 225);
            m.BadgeBg.transform.localPosition = new Vector3(16 * zoomScale, 15 * zoomScale, 0);
            m.BadgeBg.transform.localScale = new Vector3(m.BadgeWidth, 1, 1) * (22 * zoomScale);
            m.BadgeBg.sortingOrder = _builtBaseOrder - 5;
            m.BadgeDigits.color = new Color32(58, 36, 22, 235);
            m.BadgeDigits.sortingOrder = _builtBaseOrder - 4;
        }
    }

    private void SetVisible(bool visible)
    {
        if (_root != null && _root.activeSelf != visible) _root.SetActive(visible);
    }

    private void EnsureRoot(Transform container, int layer)
    {
        if (_root != null && _parentContainer == container)
        {
            _root.layer = layer;
            return;
        }
        if (_root != null) Object.Destroy(_root);
        _parentContainer = container;
        _root = new GameObject("InventorySolver.MapMarkers");
        _root.layer = layer;
        _root.transform.SetParent(container, false);
        _root.transform.localPosition = Vector3.zero;
        _root.transform.localRotation = Quaternion.identity;
        _root.transform.localScale = Vector3.one;
    }

    private void ClearMarkers()
    {
        for (var i = 0; i < _markers.Count; i++)
        {
            if (_markers[i].Root != null) Object.Destroy(_markers[i].Root);
            // Retain the usual two-digit cache. Larger labels are local to
            // the current page, even after following a very long route.
            int number = _markers[i].StepIndex + 1;
            if (number > 99 && _digitSprites.TryGetValue(number, out var entry))
            {
                Object.Destroy(entry.Sprite);
                Object.Destroy(entry.Tex);
                _digitSprites.Remove(number);
            }
        }
        _markers.Clear();
        if (_root != null)
        {
            for (var i = _root.transform.childCount - 1; i >= 0; i--)
            {
                var child = _root.transform.GetChild(i).gameObject;
                if (child != null) Object.Destroy(child);
            }
        }
    }

    private Sprite GetOrCreateDigitSprite(int number)
    {
        if (_digitSprites.TryGetValue(number, out var cached))
            return cached.Sprite;

        var tex = CreateNumberTexture(64, number);
        var sprite = Sprite.Create(tex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 64f);
        _digitSprites[number] = (tex, sprite);
        return sprite;
    }

    private static Texture2D CreateNumberTexture(int size, int number)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var buffer = new Color[size * size];

        if (number < 10)
        {
            DrawDigit(buffer, size, number, 18f, 12f, 28f, 40f, 3.3f);
        }
        else if (number < 100)
        {
            DrawDigit(buffer, size, number / 10, 10f, 15f, 20f, 34f, 2.8f);
            DrawDigit(buffer, size, number % 10, 34f, 15f, 20f, 34f, 2.8f);
        }
        else
        {
            var digits = number.ToString();
            var cell = 46f / digits.Length;
            for (int i = 0; i < digits.Length; i++)
                DrawDigit(buffer, size, digits[i] - '0', 9f + cell * i, 15f, cell * .9f, 34f, cell * .12f);
        }

        tex.SetPixels(buffer);
        tex.Apply();
        return tex;
    }

    private static void DrawDigit(Color[] buffer, int size, int digit, float ox, float oy, float w, float h, float radius)
    {
        if (digit < 0 || digit >= DigitMasks.Length) return;
        var mask = DigitMasks[digit];
        for (var s = 0; s < mask.Length; s++)
        {
            var seg = DigitSegments[mask[s]];
            var x0 = ox + seg[0] * w;
            var y0 = oy + seg[1] * h;
            var x1 = ox + seg[2] * w;
            var y1 = oy + seg[3] * h;
            DrawCapsule(buffer, size, x0, y0, x1, y1, radius);
        }
    }

    private static void DrawCapsule(Color[] buffer, int size, float x0, float y0, float x1, float y1, float radius)
    {
        var minX = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(x0, x1) - radius - 2f));
        var maxX = Mathf.Min(size - 1, Mathf.CeilToInt(Mathf.Max(x0, x1) + radius + 2f));
        var minY = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(y0, y1) - radius - 2f));
        var maxY = Mathf.Min(size - 1, Mathf.CeilToInt(Mathf.Max(y0, y1) + radius + 2f));

        var vx = x1 - x0;
        var vy = y1 - y0;
        var lenSq = vx * vx + vy * vy;

        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var wx = x - x0;
                var wy = y - y0;
                var t = lenSq > 1e-5f ? Mathf.Clamp01((wx * vx + wy * vy) / lenSq) : 0f;
                var px = x0 + vx * t;
                var py = y0 + vy * t;
                var dist = Mathf.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
                var alpha = Mathf.Clamp01(1f - Mathf.Max(0f, dist - radius) / 1.4f);
                if (alpha > 0f)
                {
                    var idx = y * size + x;
                    var existing = buffer[idx].a;
                    var merged = Mathf.Max(existing, alpha);
                    buffer[idx] = new Color(1f, 1f, 1f, merged);
                }
            }
        }
    }

    private void EnsureProceduralAssets()
    {
        if (_ringSprite == null)
        {
            if (_ringTex == null) _ringTex = CreateRingTexture(64);
            _ringSprite = Sprite.Create(_ringTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 64f);
        }
        if (_crossSprite == null)
        {
            if (_crossTex == null) _crossTex = CreateCrossTexture(64);
            _crossSprite = Sprite.Create(_crossTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 64f);
        }
        if (_discSprite == null)
        {
            if (_discTex == null) _discTex = CreateDiscTexture(64);
            _discSprite = Sprite.Create(_discTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 64f);
        }
        if (_lineMaterial == null)
        {
            var shader = Shader.Find("Sprites/Default");
            if (shader != null && shader.isSupported)
            {
                Material? candidate = new Material(shader);
                try
                {
                    if (candidate.HasProperty("_MainTex"))
                    {
                        if (_dashTex == null) _dashTex = CreateDashTexture();
                        candidate.mainTexture = _dashTex; _lineMaterial = candidate; candidate = null;
                    }
                }
                finally { if (candidate != null) Object.Destroy(candidate); }
            }
        }
    }

    private static Texture2D CreateRingTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var half = (size - 1) * 0.5f;
        var rOuter = size * 0.43f;
        var rInner = size * 0.34f;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x - half; var dy = y - half;
                var d = Mathf.Sqrt(dx * dx + dy * dy);
                // Slight hand-drawn ink wobble
                var wobble = Mathf.Sin(Mathf.Atan2(dy, dx) * 5f) * 0.45f;
                var dist = d + wobble;
                var alpha = Mathf.Clamp01(1f - Mathf.Abs(dist - (rOuter + rInner) * 0.5f) / ((rOuter - rInner) * 0.65f));
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
            }
        }
        tex.Apply();
        return tex;
    }

    private static Texture2D CreateCrossTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var half = (size - 1) * 0.5f;
        var arm = size * 0.22f;
        var thickness = size * 0.055f;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var cx = x - half; var cy = y - half;
                var r = Mathf.Sqrt(cx * cx + cy * cy);
                var d1 = Mathf.Abs(cx - cy) * 0.7071f;
                var d2 = Mathf.Abs(cx + cy) * 0.7071f;
                var d = Mathf.Min(d1, d2);
                var edge = r <= arm ? 1f : Mathf.Clamp01(1f - (r - arm) / 2f);
                var alpha = Mathf.Clamp01(1f - Mathf.Max(0, d - thickness * 0.5f) / 1.8f) * edge;
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
            }
        }
        tex.Apply();
        return tex;
    }

    private static Texture2D CreateDiscTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var half = (size - 1) * 0.5f;
        var radius = size * 0.44f;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x - half; var dy = y - half;
                var d = Mathf.Sqrt(dx * dx + dy * dy);
                var fillAlpha = Mathf.Clamp01(1f - Mathf.Max(0, d - radius) / 3.0f);
                // Subtle dark rim around parchment badge
                var rim = Mathf.Clamp01(1f - Mathf.Abs(d - radius * 0.92f) / 2.2f);
                var shade = Mathf.Lerp(1f, 0.72f, rim);
                tex.SetPixel(x, y, new Color(shade, shade, shade, fillAlpha));
            }
        }
        tex.Apply();
        return tex;
    }

    private static Texture2D CreateDashTexture()
    {
        var tex = new Texture2D(32, 4, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear };
        for (var y = 0; y < 4; y++)
        {
            var edgeY = y == 0 || y == 3 ? 0.5f : 1f;
            for (var x = 0; x < 32; x++)
            {
                var dash = x < 18 ? 1f : 0f;
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, dash * edgeY));
            }
        }
        tex.Apply();
        return tex;
    }

    public void Dispose()
    {
        ClearMarkers();
        if (_root != null) Object.Destroy(_root);
        _root = null;
        _parentContainer = null;
        foreach (var entry in _digitSprites.Values)
        {
            if (entry.Sprite != null) Object.Destroy(entry.Sprite);
            if (entry.Tex != null) Object.Destroy(entry.Tex);
        }
        _digitSprites.Clear();
        if (_ringSprite != null) Object.Destroy(_ringSprite);
        if (_crossSprite != null) Object.Destroy(_crossSprite);
        if (_discSprite != null) Object.Destroy(_discSprite);
        if (_ringTex != null) Object.Destroy(_ringTex);
        if (_crossTex != null) Object.Destroy(_crossTex);
        if (_discTex != null) Object.Destroy(_discTex);
        if (_dashTex != null) Object.Destroy(_dashTex);
        if (_lineMaterial != null) Object.Destroy(_lineMaterial);
        _ringSprite = null; _crossSprite = null; _discSprite = null;
        _ringTex = null; _crossTex = null; _discTex = null; _dashTex = null; _lineMaterial = null;
    }
}
