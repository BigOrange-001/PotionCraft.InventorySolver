using System;

namespace PotionCraftInventorySolver.UI;

internal readonly struct MapOverlaySort
{
    public MapOverlaySort(int layer, int order) { Layer = layer; Order = order; }
    public int Layer { get; }
    public int Order { get; }
}

// Pure rendering policy, linked into ContractChecks. Sorting orders inside a native
// group cannot be reused by a new sibling outside that group.
internal static class MapOverlayPolicy
{
    public static MapOverlaySort ThroughParent(MapOverlaySort child, bool enabled, int layer, int order) =>
        enabled ? new MapOverlaySort(layer, order) : child;
    public static int VisibleObjectLayer(int rendererLayer, int mapLayer, int cameraMask)
    {
        bool Visible(int layer) => layer >= 0 && layer <= 31 && (cameraMask & (1 << layer)) != 0;
        return Visible(rendererLayer) ? rendererLayer : Visible(mapLayer) ? mapLayer : -1;
    }
    public static int Order(int nativeOrder, int offset) => (int)Math.Max(-32768L, Math.Min(32767L, (long)nativeOrder + offset));
    public static float LocalUnitsPerPixel(float mapHeight, float viewPixels, float parentScale, float screenHeight)
    {
        if (!Valid(mapHeight) || !Valid(viewPixels) || !Valid(parentScale) || !Valid(screenHeight)) return 0.03f;
        var units = (double)mapHeight / viewPixels / parentScale * screenHeight / 1080;
        return (float)Math.Max(0.000001, Math.Min(10000, units));
    }
    public static float StepStrokePixels(bool completed, bool active) => completed ? 0.96f : active ? 2.2f : 1.52f;
    public static float MarkerPixels(bool completed, bool active) => completed ? 18 : active ? 32 : 25;
    private static bool Valid(float value) => !float.IsNaN(value) && !float.IsInfinity(value) && value > 0;
}
