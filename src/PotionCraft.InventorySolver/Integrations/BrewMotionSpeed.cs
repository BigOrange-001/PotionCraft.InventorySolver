using System;
using HarmonyLib;
using PotionCraft.ManagersSystem.RecipeMap;

namespace PotionCraftInventorySolver.Integrations;

// Adjust the two native movement distances only. No changes to Unity time,
// the shared settings assets, manual inputs, or the heat/cooling curves.
internal static class BrewMotionSpeed
{
    private static Harmony? _hooks;
    private static RecipeMapManager? _pourMap, _vortexMap;
    private static float _pourRate = 1;
    private static int _vortexTenths = 10, _credit;
    private static Action<RecipeMapManager>? _move;
    private static bool _repeating;

    internal static void Install()
    {
        if (_hooks != null) return;
        var hooks = new Harmony(Plugin.PluginGuid + ".brewmotion");
        try
        {
            hooks.Patch(AccessTools.Method(typeof(RecipeMapManager), nameof(RecipeMapManager.GetSpeedOfMovingTowardsBase)),
                postfix: new HarmonyMethod(typeof(BrewMotionSpeed), nameof(ScalePour)));
            var motion = AccessTools.Method(typeof(RecipeMapManager), "MoveIndicatorTowardsVortex", Type.EmptyTypes);
            hooks.Patch(motion, prefix: new HarmonyMethod(typeof(BrewMotionSpeed), nameof(MoveVortex)));
            _move = (Action<RecipeMapManager>)motion.CreateDelegate(typeof(Action<RecipeMapManager>));
            _hooks = hooks;
        }
        catch
        {
            hooks.UnpatchSelf();
            throw;
        }
    }

    internal static void Uninstall()
    {
        Reset();
        _hooks?.UnpatchSelf();
        _hooks = null;
        _move = null;
    }

    internal static void Reset()
    {
        _vortexMap = null;
        _vortexTenths = 10;
        _credit = 0;
    }

    internal static void Pour(RecipeMapManager map, float input, float rate)
    {
        _pourMap = map;
        _pourRate = rate;
        try { map.MoveIndicatorByLadle(input); }
        finally { _pourMap = null; _pourRate = 1; }
    }

    private static void ScalePour(RecipeMapManager __instance, ref float __result)
    {
        if (ReferenceEquals(_pourMap, __instance)) __result *= _pourRate;
    }

    internal static void Vortex(RecipeMapManager map, int tenths)
    {
        _vortexMap = map;
        _vortexTenths = tenths;
    }

    // The native spiral integrates in discrete steps. One large step drifts
    // radially. Repeat the original small step instead, on this map only.
    private static bool MoveVortex(RecipeMapManager __instance)
    {
        var move = _move;
        if (_repeating || move == null || _vortexTenths == 10 || !ReferenceEquals(__instance, _vortexMap))
            return true;
        var vortex = __instance.CurrentVortexMapItem;
        if (vortex == null || __instance.indicator.IsIndicatorTeleporting()) return true;
        int count = ProbeInput.ReadyTicks(_vortexTenths, ref _credit);
        if (count == 1) return true;
        _repeating = true;
        try
        {
            for (int i = 0; i < count; i++)
            {
                move(__instance);
                if (__instance.indicator.IsIndicatorTeleporting() || __instance.CurrentVortexMapItem != vortex) break;
            }
        }
        finally { _repeating = false; }
        return false;
    }
}
