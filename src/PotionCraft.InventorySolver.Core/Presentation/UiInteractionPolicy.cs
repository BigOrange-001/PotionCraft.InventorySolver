using System;
using System.Collections.Generic;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Presentation;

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
