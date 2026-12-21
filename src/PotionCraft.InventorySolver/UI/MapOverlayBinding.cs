using System;
using PotionCraft.ManagersSystem;
using PotionCraftInventorySolver.Snapshotting;
using UnityEngine;
using UnityEngine.Rendering;

namespace PotionCraftInventorySolver.UI;

internal readonly struct MapOverlayBinding
{
    private MapOverlayBinding(Transform parent, SpriteRenderer reference, Camera camera, int objectLayer,
        MapOverlaySort sort, float units, string group)
    { Parent = parent; Reference = reference; Camera = camera; ObjectLayer = objectLayer; Sort = sort; UnitsPerPixel = units; Group = group; }
    public Transform Parent { get; }
    public SpriteRenderer Reference { get; }
    public Camera Camera { get; }
    public int ObjectLayer { get; }
    public MapOverlaySort Sort { get; }
    public float UnitsPerPixel { get; }
    public string Group { get; }
    public string Diagnostic => "camera=" + Camera.name + ", objectLayer=" + ObjectLayer + ", effective=" +
        SortingLayer.IDToName(Sort.Layer) + "/" + Sort.Order + ", child=" + Reference.sortingLayerName + "/" + Reference.sortingOrder +
        ", group=" + Group + ", localUnitsPerRefPixel=" + UnitsPerPixel.ToString("F5", System.Globalization.CultureInfo.InvariantCulture);

    public static bool TryResolve(out MapOverlayBinding binding)
    {
        binding = default;
        if (!GameUiState.InAlchemy) return false;
        var map = Managers.RecipeMap; var scene = map.recipeMapObject; var parent = scene.indicatorMetaContainer;
        var transmitter = scene.transmitterWindow;
        var camera = transmitter != null ? transmitter.distantCamera : null;
        var reference = map.indicator.tierRenderer != null ? map.indicator.tierRenderer : map.indicator.backgroundSpriteRenderer;
        if (parent == null || reference == null || camera == null || !camera.isActiveAndEnabled || !reference.transform.IsChildOf(parent)) return false;
        var layer = MapOverlayPolicy.VisibleObjectLayer(reference.gameObject.layer, parent.gameObject.layer, camera.cullingMask);
        if (layer < 0) return false;
        var sort = new MapOverlaySort(reference.sortingLayerID, reference.sortingOrder); var groupName = "none";
        // The overlay shares Parent's groups. Resolve only the bottle's additional
        // groups, taking the outermost active one before that shared coordinate parent.
        for (var t = reference.transform; t != null && t != parent; t = t.parent)
        {
            var group = t.GetComponent<SortingGroup>();
            if (group == null || !group.enabled || !group.gameObject.activeInHierarchy) continue;
            sort = MapOverlayPolicy.ThroughParent(sort, true, group.sortingLayerID, group.sortingOrder); groupName = group.name;
        }
        var parentScale = Math.Max(0.0001f, parent.TransformVector(Vector3.up).magnitude);
        var viewPixels = 0f; var main = Managers.Game.Cam;
        if (main != null && transmitter != null)
        {
            var rect = transmitter.ViewRect; var z = transmitter.transform.position.z;
            var bottom = main.WorldToScreenPoint(new Vector3(rect.center.x, rect.yMin, z));
            var top = main.WorldToScreenPoint(new Vector3(rect.center.x, rect.yMax, z));
            viewPixels = Math.Abs(top.y - bottom.y);
        }
        var mapHeight = camera.orthographicSize * 2;
        var units = MapOverlayPolicy.LocalUnitsPerPixel(mapHeight, viewPixels, parentScale, Screen.height);
        binding = new MapOverlayBinding(parent, reference, camera, layer, sort, units, groupName); return true;
    }
}
