using System;
using System.Collections.Generic;
using System.Reflection;
using PotionCraft.ManagersSystem;
using PotionCraft.ManagersSystem.Menu;
using PotionCraft.ManagersSystem.Player;
using PotionCraft.ObjectBased;
using PotionCraft.ObjectBased.Garden;
using PotionCraft.ScriptableObjects;
using PotionCraft.ScriptableObjects.BuildZone;
using PotionCraftInventorySolver.Snapshotting;
using UnityEngine;
using Potion = PotionCraft.ScriptableObjects.Potion.Potion;

namespace PotionCraftInventorySolver.Integrations;

internal enum GardenAction { Harvest, Fertilize, Water }

internal static class GardenActions
{
    private static bool IsGarden(RoomIndex index) =>
        index is RoomIndex.Garden or RoomIndex.Pond or RoomIndex.Cave or RoomIndex.Grotto;

    public static bool Available => GameUiState.InLoadedGame && Application.isFocused && Time.timeScale > 0 &&
        Managers.Room.CurrentRoom != null && IsGarden(Managers.Room.CurrentRoomIndex) &&
        Managers.Menu.CurrentMenu == MenuManager.MenuScreen.Off && !Managers.Room.CameraMover.IsMoving() &&
        Managers.Growth != null && Managers.BuildMode != null && !Managers.BuildMode.IsBuildModeEnabled &&
        Managers.Tutorial != null && !Managers.Tutorial.IsTutorialActive() && Managers.Player.Inventory != null &&
        !Managers.Player.Inventory.LockedByTutorial;

    // Bind once, outside the per-plant loop. No global patches to manual gardening.
    private static T Bind<T>(Type type, string name) where T : Delegate =>
        (T)(type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(type.FullName, name)).CreateDelegate(typeof(T));

    private static class Plant
    {
        internal static readonly Func<GrowingSpotController, GrowthHandler> Handler =
            Bind<Func<GrowingSpotController, GrowthHandler>>(typeof(GrowingSpotController), "get_GrowthHandler");
        internal static readonly Func<GrowthHandler, bool> Grown = Bind<Func<GrowthHandler, bool>>(typeof(GrowthHandler), "get_IsGrown");
        internal static readonly Func<GrowthHandler, bool> Ripe = Bind<Func<GrowthHandler, bool>>(typeof(GrowthHandler), "get_CanHarvest");
    }

    private static class Water
    {
        internal static readonly Func<GrowingSpotController, WateringHandler> Handler =
            Bind<Func<GrowingSpotController, WateringHandler>>(typeof(GrowingSpotController), "get_WateringHandler");
        internal static readonly Func<WateringHandler, bool> Allowed = Bind<Func<WateringHandler, bool>>(typeof(WateringHandler), "get_CanWater");
        internal static readonly Action<WateringHandler, Growth, bool> Refresh =
            Bind<Action<WateringHandler, Growth, bool>>(typeof(WateringHandler), "SetGrowth");
    }

    private static class Fertilizer
    {
        internal static readonly Func<GrowingSpotController, BuildZonesList> Zone =
            Bind<Func<GrowingSpotController, BuildZonesList>>(typeof(GrowingSpotController), "get_BuildsZones");
        internal static readonly Func<GrowingSpotController, PotionApplier> Applier =
            Bind<Func<GrowingSpotController, PotionApplier>>(typeof(GrowingSpotController), "get_PotionApplier");
        internal static readonly Func<PotionApplier, bool> Ready = Bind<Func<PotionApplier, bool>>(typeof(PotionApplier), "ReadyToApply");
        internal static readonly Func<GrowthHandler, int> Phases = Bind<Func<GrowthHandler, int>>(typeof(GrowthHandler), "get_PhasesCount");
        internal static readonly Action<GrowthHandler, int, bool, bool> Apply =
            Bind<Action<GrowthHandler, int, bool, bool>>(typeof(GrowthHandler), "AddGrowth");

        internal static PotionEffectBuildZonesList ReadZones()
        {
            var settings = typeof(PotionApplier).GetProperty("Settings", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
            return settings?.GetType().GetField("potionEffectBuildZonesList")?.GetValue(settings) as PotionEffectBuildZonesList
                ?? throw new InvalidOperationException("无法读取游戏施肥区域");
        }
    }

    public static string Run(GardenAction action)
    {
        if (!Available || Managers.Cursor.IsGrabbingItem) return "请先放下手中的物品";
        var spots = new List<GrowingSpotController>();
        // The global list includes planted spots in rooms outside the camera, even when inactive.
        foreach (var spot in Managers.Growth.GrowingSpots)
        {
            if (spot == null || spot.Ingredient == null || spot.buildableItem == null ||
                spot.buildableItem.markedAsDestroyed) continue;
            var room = spot.buildableItem.CurrentRoomBuildZoneSet?.room;
            if (room != null && !room.IsLocked && IsGarden(room.GetRoomIndex())) spots.Add(spot);
        }
        if (action == GardenAction.Fertilize) return Fertilize(spots);
        int count = 0;
        foreach (var spot in spots)
        {
            var handler = Plant.Handler(spot);
            if (handler == null) continue;
            if (action == GardenAction.Harvest)
            {
                if (!Plant.Ripe(handler)) continue;
                // Native gather includes yield bonuses, seeds, gold, XP and quest progress.
                spot.OnPrimaryCursorClickNotInBuildMode();
                if (handler.Growth.IsHarvested) count++;
            }
            else
            {
                var water = Water.Handler(spot);
                if (water == null || !Water.Allowed(water)) continue;
                // One non-animated refresh instead of simulating water drops.
                handler.Growth.WateringPercentage = WateringHandler.MAX_WATERING_PERCENTAGE;
                Water.Refresh(water, handler.Growth, false);
                if (!water.IsFullyWatered) continue;
                Managers.Room.plants.AddExperience(spot.Ingredient.GetItemType(), Plant.Grown(handler)
                    ? ExperienceCategory.WateringGrownPlant : ExperienceCategory.WateringUngrownPlant);
                count++;
            }
        }
        return action == GardenAction.Harvest
            ? count > 0 ? $"已收获 {count} 处" : "暂无可收获的作物"
            : count > 0 ? $"已浇满 {count} 处" : "暂无需要浇水的作物";
    }

    private static string Fertilize(List<GrowingSpotController> spots)
    {
        var inventory = Managers.Player.Inventory;
        var zones = Fertilizer.ReadZones();
        var growth = new Queue<Potion>();
        var stone = new Queue<Potion>();
        foreach (var pair in inventory.items)
        {
            if (pair.Value <= 0 || pair.Key is not Potion potion || potion == null) continue;
            var effects = potion.Effects;
            if (effects == null || effects.Length != GardenPolicy.Tier ||
                !GardenPolicy.PureFertilizer(effects.Length, effects[0]?.name, effects[1]?.name, effects[2]?.name)) continue;
            (effects[0].name == GardenPolicy.Growth ? growth : stone).Enqueue(potion);
        }

        // Preserve the game's order within each group, across all four rooms.
        var priority = new List<GrowingSpotController>();
        var seedlings = new List<GrowingSpotController>();
        foreach (var spot in spots)
        {
            var handler = Plant.Handler(spot);
            if (handler == null) continue;
            var state = handler.Growth;
            switch (GardenPolicy.Classify(state.Value, Fertilizer.Phases(handler), state.IsFertilized, state.HasAppliedPotion))
            {
                case FertilizerUse.IncreaseYield: priority.Add(spot); break;
                case FertilizerUse.Accelerate: seedlings.Add(spot); break;
            }
        }
        priority.AddRange(seedlings);
        int usedGrowth = 0, usedStone = 0, accelerated = 0, lackGrowth = 0, lackStone = 0, locked = 0;
        bool changed = false;
        try
        {
            foreach (var spot in priority)
            {
                var handler = Plant.Handler(spot);
                var applier = Fertilizer.Applier(spot);
                if (handler == null || applier == null) continue;
                var state = handler.Growth;
                if (state.IsFertilized || state.HasAppliedPotion) continue;
                if (!applier.HasTalent()) { locked++; continue; }
                if (!Fertilizer.Ready(applier) || !applier.CanApply(handler, GardenPolicy.Tier)) continue;
                var type = spot.Ingredient.GetItemType();
                if (type is not (InventoryItemType.Crystal or InventoryItemType.Herb or InventoryItemType.Mushroom)) continue;
                bool crystal = type == InventoryItemType.Crystal;
                var stock = crystal ? stone : growth;
                while (stock.Count > 0 && inventory.GetItemCount(stock.Peek()) <= 0) stock.Dequeue();
                if (stock.Count == 0)
                {
                    if (crystal) lackStone++; else lackGrowth++;
                    continue;
                }
                var bottle = stock.Peek();
                if (!zones.TryGetValue(bottle.Effects[0], out var allowed) || !allowed.collection.Contains(Fertilizer.Zone(spot))) continue;

                // Same growth transition as PotionApplier.TryApply, without grabbing a bottle,
                // moving the cursor or spawning particles. Refresh the full inventory only once.
                bool mature = Plant.Grown(handler);
                int phase = state.Value;
                int before = inventory.GetItemCount(bottle);
                if (before <= 0) continue;
                inventory.RemoveItem(bottle, 1, false);
                changed = true;
                if (inventory.GetItemCount(bottle) != before - 1) throw new InvalidOperationException("药水库存发生变化");
                try
                {
                    state.HasAppliedPotion = true;
                    Fertilizer.Apply(handler, GardenPolicy.Tier, true, true);
                    if (!state.IsFertilized && state.Value <= phase) throw new InvalidOperationException("未获得增产或生长进度");
                }
                catch
                {
                    if (!state.IsFertilized && state.Value <= phase)
                    {
                        state.HasAppliedPotion = false;
                        inventory.AddItem(bottle, 1, true, false);
                    }
                    throw;
                }
                if (!mature && Plant.Grown(handler)) Managers.Room.plants.AddExperience(type, ExperienceCategory.GrowingPlant);
                if (!state.IsFertilized) accelerated++;
                if (crystal) usedStone++; else usedGrowth++;
            }
        }
        finally { if (changed) inventory.onItemChanged.Invoke(false); }

        if (usedGrowth + usedStone + lackGrowth + lackStone == 0)
            return locked > 0 ? "尚未解锁对应的施肥天赋" : "暂无可施肥或催生的作物";
        var result = $"增产 {usedGrowth + usedStone - accelerated}   催生 {accelerated}   疯长 {usedGrowth} 瓶   石化 {usedStone} 瓶";
        if (lackGrowth > 0) result += $"   缺疯长 {lackGrowth}";
        if (lackStone > 0) result += $"   缺石化 {lackStone}";
        return result;
    }
}
