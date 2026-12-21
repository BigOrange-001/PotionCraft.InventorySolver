using System;
using System.Collections.Generic;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Presentation;

public enum DropdownRowVisual { Normal, Hover, Selected, SelectedHover }

public sealed class DropdownRowState
{
    public bool Hovered { get; private set; }
    public bool Selected { get; private set; }
    public DropdownRowVisual Visual => Selected ? Hovered ? DropdownRowVisual.SelectedHover : DropdownRowVisual.Selected :
        Hovered ? DropdownRowVisual.Hover : DropdownRowVisual.Normal;
    public void SetHovered(bool hovered) => Hovered = hovered;
    public void SetSelected(bool selected) => Selected = selected;
    public void ResetHover() => Hovered = false;
}

public static class DropdownWheelPolicy
{
    public const float ItemHeight = 32;
    public const float RowsPerNotch = 1.75f;
    public static float Pixels(float eventDeltaY, float hardwareDeltaY, float rowHeight = ItemHeight)
    {
        if (!Finite(eventDeltaY) || Math.Abs(eventDeltaY) < 0.00001f || !Finite(rowHeight) || rowHeight <= 0) return 0;
        // Windows hardware reports 120 units/notch; the UI module can scale that to 6,
        // 120 or another value. Preserve high-resolution input and cap coalesced bursts.
        var raw = Finite(hardwareDeltaY) ? Math.Abs(hardwareDeltaY) : 0;
        var notches = raw > 1 ? raw / 120 : Math.Min(1, Math.Abs(eventDeltaY));
        return Math.Sign(eventDeltaY) * Math.Min(2, notches) * RowsPerNotch * rowHeight;
    }
    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}

public static class WaypointVisualPolicy
{
    public static float Zoom(float zoom) => float.IsNaN(zoom) || float.IsInfinity(zoom) ? 1 : Math.Max(0.55f, Math.Min(2.2f, zoom));
    public static float LineWidth(bool completed, bool active, float zoom) => (completed ? 0.024f : active ? 0.055f : 0.038f) * Zoom(zoom);
}

public static class FontMaterialPolicy
{
    public static bool CanUseUiFont(bool hasMaterial, bool hasShader, bool hasAtlas, bool hasStencil, bool hasClipRect,
        bool hasCullMode, bool verifiedNotoFallback) => hasMaterial && hasShader && hasAtlas && hasStencil && hasClipRect &&
        (hasCullMode || verifiedNotoFallback);
    public static bool CanApplyCulling(bool rootHasProperty, IEnumerable<bool> submeshProperties) =>
        rootHasProperty && submeshProperties.All(hasProperty => hasProperty);
}
