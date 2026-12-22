using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PotionCraft.Assemblies.BuildModeColliderSnapSystem.Managers;
using PotionCraft.ManagersSystem;
using PotionCraft.ObjectBased;
using PotionCraft.ObjectBased.Garden;
using PotionCraft.ScriptableObjects.BuildZone;
using PotionCraftInventorySolver.Snapshotting;
using UnityEngine;

namespace PotionCraftInventorySolver.Integrations;

internal static class SuperGarden
{
    private static Harmony? _hooks;
    private static Action<string>? _warn;
    public static bool Enabled { get; private set; }

    // The scene owns the plants. Retaining a baseline must not retain unloaded saves.
    private sealed class Original
    {
        public readonly float Radius;
        public readonly Vector3 Anchor;
        public Original(CircleCollider2D circle, Transform anchor)
        { Radius = circle.radius; Anchor = anchor.localScale; }
    }
    private static readonly ConditionalWeakTable<GrowingSpotController, Original> Originals = new();

    private static class Zones
    {
        private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
        internal static readonly FieldInfo State = typeof(BuildableItemFromInventory).GetField("buildColliderState", Instance)
            ?? throw new MissingFieldException("BuildableItemFromInventory.buildColliderState");
        internal static readonly Func<BuildZoneRoomActualCollider, BuildColliderInteractionMode, List<Collider2D>> Colliders =
            (Func<BuildZoneRoomActualCollider, BuildColliderInteractionMode, List<Collider2D>>)
            typeof(BuildZoneRoomActualCollider).GetMethod("GetInteractionColliders", Instance)!
                .CreateDelegate(typeof(Func<BuildZoneRoomActualCollider, BuildColliderInteractionMode, List<Collider2D>>));
        internal static readonly Action<BuildZoneRoomActualCollider> Refresh =
            (Action<BuildZoneRoomActualCollider>)typeof(BuildZoneRoomActualCollider).GetMethod("UpdateCompositeCollider", Instance)!
                .CreateDelegate(typeof(Action<BuildZoneRoomActualCollider>));
    }

    private static void Install()
    {
        if (_hooks != null) return;
        var harmony = new Harmony(Plugin.PluginGuid + ".supergarden");
        try
        {
            var surface = typeof(SnapSystemManager).Assembly.GetType(
                "PotionCraft.Assemblies.BuildModeColliderSnapSystem.Entities.SlidingSurface", throwOnError: true);
            harmony.Patch(AccessTools.Method(surface, "CreateCandidates"),
                transpiler: new HarmonyMethod(typeof(SuperGarden), nameof(IncludeShortSegments)));
            harmony.Patch(AccessTools.Method(typeof(BuildableItemFromInventoryVisualObject),
                nameof(BuildableItemFromInventoryVisualObject.UpdateScale)),
                postfix: new HarmonyMethod(typeof(SuperGarden), nameof(AfterScale)));
            harmony.Patch(AccessTools.Method(typeof(GrowingSpotController),
                nameof(GrowingSpotController.OnBuildableItemFromInventoryInit)),
                postfix: new HarmonyMethod(typeof(SuperGarden), nameof(AfterInit)));
            _hooks = harmony;
        }
        catch { harmony.UnpatchSelf(); throw; }
    }

    // 2.0.2 builds circles from 360 chords. At 1/3 radius a chord can be <= 0.01:
    // CreateCandidates skips it but UpdateSurface still reads candidates.Count.
    // Keep the native endpoint generation for every nonzero chord, including pooled surfaces.
    private static float SnapThreshold(float squared) => Enabled ? 0f : Mathf.Sqrt(squared);

    private static IEnumerable<CodeInstruction> IncludeShortSegments(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var sqrt = AccessTools.Method(typeof(Mathf), nameof(Mathf.Sqrt));
        int matches = 0;
        for (int i = 1; i < code.Count; i++)
        {
            if (code[i - 1].opcode != OpCodes.Ldc_R4 || !Equals(code[i - 1].operand, 0.0001f)
                || !code[i].Calls(sqrt)) continue;
            code[i].operand = AccessTools.Method(typeof(SuperGarden), nameof(SnapThreshold));
            matches++;
        }
        if (matches != 1) throw new InvalidOperationException("无法识别种植吸附阈值，已取消缩小作物");
        return code;
    }

    // Native UpdateScale always starts from the unmodified mirrored and animated scale.
    // Only scale the sprite subtree (including its hit and watering polygons), never its parent position.
    private static void AfterScale(BuildableItemFromInventoryVisualObject __instance)
    {
        if (!Enabled || __instance.GetComponent<GrowingSpotVisualObjectExtender>() == null) return;
        __instance.transform.localScale = Small(__instance.transform.localScale);
    }

    private static Vector3 Small(Vector3 original) =>
        new Vector3(original.x * GardenPolicy.SmallScale, original.y * GardenPolicy.SmallScale, original.z);

    private static void AfterInit(GrowingSpotController __instance)
    {
        if (!Enabled) return;
        try { Resize(__instance, null); }
        catch (Exception ex) { _warn?.Invoke("New plant scale failed: " + ex); }
    }

    private static void Resize(GrowingSpotController spot, HashSet<BuildZoneRoomActualCollider>? dirty)
    {
        if (spot == null || spot.buildableItem == null || spot.buildableItem.markedAsDestroyed) return;
        var item = spot.buildableItem;
        var view = item.visualObjectController;
        if (view == null || view.visualObject == null || view.buildCollider is not CircleCollider2D circle) return;
        if (!Originals.TryGetValue(spot, out var original))
        {
            if (!Enabled) return;
            original = new Original(circle, view.slotAnchor);
            Originals.Add(spot, original);
        }
        float radius = Enabled ? original.Radius * GardenPolicy.SmallScale : original.Radius;
        // The planting preview reads radius directly. A placed plant also owns a separate
        // circle in the room's composite, which is not affected by transform scaling.
        if (dirty != null && item.CurrentRoomBuildZoneSet?.actualCollider is { } zone && zone != null)
        {
            var state = (BuildColliderState)Zones.State.GetValue(item);
            if (state.interactionMode == BuildColliderInteractionMode.AddedBuildableItem)
            {
                int index = zone.GetColliderIndex(state.instanceIdInActualCollider, state.interactionMode);
                if (index < 0 || Zones.Colliders(zone, state.interactionMode)[index] is not CircleCollider2D copy)
                    throw new InvalidOperationException("找不到作物的占地碰撞体");
                copy.radius = radius;
                dirty.Add(zone);
            }
        }
        circle.radius = radius;
        view.slotAnchor.localScale = Enabled ? Small(original.Anchor) : original.Anchor;
        view.visualObject.UpdateScale();
        view.visualObject.onPositionUpdated?.Invoke();
        if (dirty != null && Managers.BuildMode.snapSystemManager.IsBuildableItemInitialized(item.GetInstanceID()))
            item.SetItemToSnapSystem(item.GetInstanceID());
        if (!Enabled) Originals.Remove(spot);
    }

    private static void RefreshAll()
    {
        var dirty = new HashSet<BuildZoneRoomActualCollider>();
        foreach (var spot in Managers.Growth.GrowingSpots) Resize(spot, dirty);
        Physics2D.SyncTransforms();
        foreach (var zone in dirty) Zones.Refresh(zone);
    }

    public static bool Set(bool enabled, Action<string> warn)
    {
        if (enabled == Enabled) return true;
        _warn = warn;
        try
        {
            if (enabled) Install();
            Enabled = enabled;
            RefreshAll();
            return true;
        }
        catch (Exception ex)
        {
            warn("Garden resize failed: " + ex);
            if (Enabled == enabled)
            {
                Enabled = !enabled;
                try { RefreshAll(); }
                catch (Exception restore) { warn("Garden resize rollback failed: " + restore); }
            }
            return false;
        }
    }

    public static void Dispose(bool restorePlants)
    {
        if (_hooks == null) return;
        Enabled = false;
        try { if (restorePlants && GameUiState.InLoadedGame && Managers.Growth != null) RefreshAll(); }
        catch (Exception ex) { _warn?.Invoke("Garden cleanup failed: " + ex); }
        _hooks.UnpatchSelf();
        _hooks = null;
        _warn = null;
    }
}
