using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using PathSystem;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using UnityEngine;

namespace PotionCraftInventorySolver.Snapshotting;

// Run on the game thread. Crucible can register a path with a graphics preview but no physics cache.
internal static class NativeIngredientPath
{
    private static FieldInfo? Field(string name) =>
        typeof(EvenlySpacedPointsPath).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? Cached = Field("cachedCommonPoints");
    private static readonly FieldInfo? Common = Field("evenlySpacedPointsCommon");
    private static readonly FieldInfo? Main = Field("evenlySpacedPointsMain");
    private static readonly FieldInfo? Grinded = Field("evenlySpacedPointsGrinded");

    internal static Dictionary<string, EvenlySpacedPoints>? Cache(EvenlySpacedPointsPath path) =>
        Cached?.GetValue(path) as Dictionary<string, EvenlySpacedPoints>;

    internal static (Point2[]? FullPath, PathSamplingCache[] Caches) Capture(
        EvenlySpacedPointsPath path, float spacing, string id)
    {
        var cache = Cache(path) ?? throw new InvalidOperationException("材料缓存字段不兼容：" + id);
        var prefix = "True_" + Mathf.RoundToInt(spacing * 10000) + "_";
        var key = prefix + Mathf.RoundToInt(path.grindedPathStartsFrom * 10000);
        static Point2 Copy(Vector3 p) => new Point2(p.x, p.y);
        // Common spans the entire curve. Main only covers the current grind fraction.
        var cached = cache.TryGetValue(key, out var native);
        if (!cached) native = Sample(path, path.grindedPathStartsFrom, spacing, fullPath: true);
        if (native?.points == null || native.points.Length < 2)
            throw new InvalidOperationException("材料路线采样无效：" + id);
        var caches = cache.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(pair =>
            new PathSamplingCache(int.Parse(pair.Key.Substring(prefix.Length), CultureInfo.InvariantCulture),
                pair.Value.points.Select(Copy))).ToArray();
        return (cached ? null : native.points.Select(Copy).ToArray(), caches);
    }

    internal static EvenlySpacedPoints Sample(EvenlySpacedPointsPath path, float fraction, float spacing, bool fullPath)
    {
        if (Common == null || Main == null || Grinded == null)
            throw new InvalidOperationException("材料采样字段不兼容。");
        if (!(spacing > 0 && spacing < float.PositiveInfinity) || path.path == null || path.path.Count == 0)
            throw new InvalidOperationException("材料路线或采样间距无效。");

        // Even addToCache=false replaces all three live preview objects. Keep nulls intact too.
        var common = Common.GetValue(path);
        var main = Main.GetValue(path);
        var grinded = Grinded.GetValue(path);
        try
        {
            path.CalculateEvenlySpacedPoints(fraction, spacing, true, false);
            return fullPath ? path.EvenlySpacedPointsCommon : path.EvenlySpacedPointsMain;
        }
        finally
        {
            Common.SetValue(path, common);
            Main.SetValue(path, main);
            Grinded.SetValue(path, grinded);
        }
    }
}
