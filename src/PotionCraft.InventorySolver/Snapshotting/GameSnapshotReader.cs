using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Runtime.CompilerServices;
using PotionCraft.ManagersSystem;
using PotionCraft.QuestSystem;
using PotionCraft.SceneLoader;
using PotionCraft.ScriptableObjects;
using PotionCraft.ScriptableObjects.Ingredient;
using PotionCraft.ScriptableObjects.Salts;
using PotionCraft.Settings;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.PotionEffectMapItem;
using PotionCraft.ObjectBased.RecipeMap.Path;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.GameAccess;
using UnityEngine;

namespace PotionCraftInventorySolver.Snapshotting;

internal sealed class GameSnapshotReader
{
    private readonly int _mainThread = Thread.CurrentThread.ManagedThreadId;
    private readonly NativeAssets _assets;
    private readonly InterfaceBindings? _bindings;
    private readonly string _bindingError = "";
    private long _sequence;

    public GameSnapshotReader(NativeAssets assets)
    {
        _assets = assets;
        try { _bindings = new InterfaceBindings(); }
        catch (Exception ex) { _bindingError = ex.GetBaseException().Message; }
    }

    public GameSnapshot Capture()
    {
        if (Thread.CurrentThread.ManagedThreadId != _mainThread)
            throw new InvalidOperationException("Game snapshots must be captured on the Unity main thread.");
        var sequence = ++_sequence;
        if (!RuntimeReadiness.InputReady) return GameSnapshot.Waiting(sequence, "等待游戏输入初始化。");
        return CaptureReady(sequence);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private GameSnapshot CaptureReady(long sequence)
    {
        if (_bindings == null)
            return GameSnapshot.Waiting(sequence, "游戏接口不兼容：" + _bindingError, SnapshotAvailability.UnsupportedInterface);
        try
        {
            if (!GameUiState.InLoadedGame || !ObjectsLoader.isLoaded || GameUnloader.IsUnloadingStarted() || !SettingsInitializer.AllSettingsInitialized ||
                Managers.Player == null || Managers.Player.Inventory == null || Managers.RecipeMap == null ||
                Managers.RecipeMap.currentMap == null || Managers.RecipeMap.recipeMapObject == null ||
                Managers.RecipeMap.indicator == null || Managers.Potion == null || Managers.Ingredient == null)
                return GameSnapshot.Waiting(sequence, "等待游戏与炼金地图加载；不会主动加载或切换地图。");

            var map = Managers.RecipeMap;
            var state = map.currentMap;
            if (state.potionBase == null || !state.potionBase.IsLoaded || state.referencesContainer.transform == null)
                return GameSnapshot.Waiting(sequence, "当前基底地图尚未准备好。");

            var inventory = new List<InventoryEntry>();
            _assets.RememberBase(state.potionBase);
            foreach (var pair in Managers.Player.Inventory.items)
            {
                if (pair.Key == null || pair.Value <= 0) continue;
                if (pair.Key is Ingredient ingredient)
                {
                    inventory.Add(InventoryPricing.Capture(ingredient, pair.Value));
                    _assets.Remember(ingredient);
                }
                else if (pair.Key.GetItemType() == InventoryItemType.Salt)
                {
                    inventory.Add(InventoryPricing.Capture(pair.Key, pair.Value));
                    if (pair.Key is Salt salt) _assets.Remember(salt);
                }
            }

            var targets = new List<EffectTarget>();
            foreach (var item in state.referencesContainer.potionEffectsOnMap)
            {
                if (item == null || item.Effect == null) continue;
                var position = item.transform.localPosition;
                var discovery = item.Status == PotionEffectStatus.Collected ? EffectDiscovery.Collected :
                    item.Status == PotionEffectStatus.Unknown ? EffectDiscovery.Unknown : EffectDiscovery.Known;
                targets.Add(new EffectTarget(state.potionBase.name + "/" + item.Effect.name,
                    item.Effect.name, item.Effect.GetLocalizedTitle(), new Point2(position.x, position.y),
                    item.transform.eulerAngles.z, discovery));
                // A missing visual must not make the data snapshot fail.
                try { _assets.Remember(item); } catch { /* Color/line fallback remains available. */ }
            }

            var used = Managers.Potion.PotionUsedComponents.GetSummaryComponents()
                .Where(c => c.Component is InventoryItem)
                .Select(c => InventoryPricing.Capture((InventoryItem)c.Component, c.Amount)).ToArray();
            var current = map.currentPotionEffectMapItem;
            var liveTier = current != null && current.Effect != null && current.ParentMapState == state &&
                (current.Status == PotionEffectStatus.Known || current.Status == PotionEffectStatus.Unknown)
                ? _bindings.CurrentTier(map) : 0;
            var p = map.recipeMapObject.indicatorContainer.localPosition;
            var stack = Managers.Ingredient.mortar != null ? Managers.Ingredient.mortar.ContainedStack : null;
            var brew = new BrewSnapshot(new Point2(p.x, p.y), map.indicatorRotation.Value, _bindings.Health(map.indicator),
                Managers.Ingredient.coals != null ? Managers.Ingredient.coals.Heat : 0,
                map.path != null ? map.path.fixedPathHints.Count : 0, current?.Effect?.name ?? "", liveTier,
                stack?.Ingredient?.name ?? "", stack != null ? stack.overallGrindStatus : 0, used,
                Managers.Potion.collectedPotionEffects.Where(e => e != null).Select(e => e.name), ReadMotion());

            return new GameSnapshot(sequence, SnapshotAvailability.Ready, "只读数据已就绪；全基底求解器可用。",
                state.potionBase.name, state.potionBase.GetLocalizedTitleText(), ReadOrder(), brew,
                inventory.OrderBy(i => i.Category, StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal),
                targets.OrderBy(t => t.EffectId, StringComparer.Ordinal));
        }
        catch (Exception ex)
        {
            return GameSnapshot.Waiting(sequence, "读取暂不可用：" + ex.GetBaseException().Message, SnapshotAvailability.ReadFailed);
        }
    }

    // Called only after the runtime input/scene gate and while an opt-in probe is active.
    internal (float x, float y, float angle, float hp, float heat, float pendingDelete, bool vortex) ReadProbeFrame()
    {
        var map = Managers.RecipeMap;
        var p = map.recipeMapObject.indicatorContainer.localPosition;
        return (p.x, p.y, map.indicatorRotation.Value, _bindings!.Health(map.indicator),
            Managers.Ingredient.coals != null ? Managers.Ingredient.coals.Heat : 0f, map.indicator.lengthToDeleteFromPath, map.CurrentVortexMapItem != null);
    }

    internal string ProbePath()
    {
        var map = Managers.RecipeMap;
        var path = map.path;
        var target = map.indicator.TargetPosition;
        var hints = path.fixedPathHints.Select(h =>
        {
            var points = h.evenlySpacedPointsFixedPhysics?.points;
            if (points == null || points.Length == 0) return "-";
            var end = points[points.Length - 1];
            return FormattableString.Invariant($"{points.Length}/{end.x:R}/{end.y:R}");
        });
        return FormattableString.Invariant($"target={target.x:R},{target.y:R} visualAngle={map.indicatorRotation.VisualValue:R} segmentDelete={path.segmentLengthToDeletePhysics:R} rotate={path.rotateFixedHints} hints={string.Join("|",hints)}");
    }

    internal static BrewMotion ReadMotion()
    {
        var map = Managers.RecipeMap; var path = map.path; var length = 0f;
        var crystals = 0; var crystalTail = 0f;
        if (path != null)
        {
            foreach (var hint in path.fixedPathHints)
            {
                float part;
                if (hint is TeleportationFixedHint tele)
                {
                    // A spent crystal can stay as the last hint until the next spoon input.
                    if (!tele.isAvailableForTeleportation) continue;
                    crystals++;
                    part = tele.evenlySpacedPointsFixedGraphics?.Length ?? 0;
                }
                else part = hint.evenlySpacedPointsFixedPhysics?.Length ?? 0;
                length += part;
                if (crystals > 0) crystalTail += part;
            }
            if (path.fixedPathHints.Count > 0 && !(path.fixedPathHints[0] is TeleportationFixedHint))
                length = Math.Max(0, length - path.segmentLengthToDeletePhysics);
            var mapTransform = map.currentMap.referencesContainer.transform;
            var scale = mapTransform.InverseTransformVector(path.thisTransform.TransformVector(Vector3.right)).magnitude;
            length *= scale;
            crystalTail *= scale;
        }
        return new BrewMotion(length, Managers.Ingredient.cauldron != null && Math.Abs(Managers.Ingredient.cauldron.StirringValue) > 0.0001f,
            Managers.Ingredient.ladle != null && Managers.Ingredient.ladle.waterStream != null && Managers.Ingredient.ladle.waterStream.Pouring > 0.0001f,
            map.indicator.IsIndicatorTeleporting(), map.CurrentVortexMapItem != null, crystals, crystalTail);
    }

    private CustomerOrder? ReadOrder()
    {
        if (Managers.Npc == null || _bindings == null) return null;
        var npc = _bindings.CurrentNpc(Managers.Npc);
        if (npc == null || npc.currentQuest == null) return null;
        var quest = npc.currentQuest;
        var requirements = new List<RequirementSnapshot>();
        AddRequirements(npc.mandatoryQuestRequirements, true, requirements);
        AddRequirements(npc.optionalQuestRequirements, false, requirements);
        return new CustomerOrder(npc.GetInstanceID() + ":" + quest.name,
            (quest.desiredEffects ?? Array.Empty<PotionEffect>()).Where(e => e != null).Select(e => e.name), requirements);
    }

    private static void AddRequirements(IEnumerable<GeneratedQuestRequirement> values, bool mandatory, List<RequirementSnapshot> output)
    {
        foreach (var value in values)
        {
            if (value?.requirementInQuest?.requirement == null) continue;
            var type = value.requirementInQuest.requirement.GetType().Name;
            var item = value.stringValue1 ?? "";
            var name = Ingredient.allIngredients.FirstOrDefault(i => i != null && i.name == item)?.GetLocalizedTitleText() ?? item;
            output.Add(CustomerRequirementMapper.Map(type, mandatory, item, value.intValue1, name));
        }
    }
}
