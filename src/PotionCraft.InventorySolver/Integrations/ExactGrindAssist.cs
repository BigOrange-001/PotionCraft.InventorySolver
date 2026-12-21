using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using PotionCraft.ManagersSystem;
using PotionCraft.ObjectBased.Stack;
using PotionCraft.ObjectBased.Stack.StackItem;
using PotionCraft.ObjectBased.Stack.StackItem.GrindedSubstance;
using PotionCraft.ObjectBased.Stack.StackItem.GrindedSubstanceInMortar;
using PotionCraft.ScriptableObjects.Ingredient;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Snapshotting;
using PotionCraftInventorySolver.GameAccess;
using System.Runtime.CompilerServices;
using UnityEngine;
using NativePrefix = PotionCraftInventorySolver.Integrations.GrindAssistPolicy.NativePrefix;
using NativeStack = PotionCraft.ObjectBased.Stack.Stack;

namespace PotionCraftInventorySolver.Integrations;

internal sealed class ExactGrindAssist
{
    private readonly Action<string> _warning;
    private readonly int _thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
    private static readonly FieldInfo? Ticks = FindField("grindTicksPerformed");
    private static readonly FieldInfo? LastTime = FindField("lastGrindTime");
    private static FieldInfo? FindField(string name) { try { return AccessTools.Field(typeof(SubstanceGrinding), name); } catch { return null; } }
    private sealed class Leaf
    {
        public IngredientFromStack Shape;
        public int State;
        public Leaf(IngredientFromStack shape, int state) { Shape = shape; State = state; }
    }
    public ExactGrindAssist(Action<string> warning) { _warning = warning; }
    public string Execute(bool enabled, RecipeStep? step, WorldSnapshot? world = null, SearchRequest? probe = null)
        => Execute(enabled, step, world, probe, out _);

    internal string Execute(bool enabled, RecipeStep? step, WorldSnapshot? world, SearchRequest? probe, out bool completed)
    {
        completed = false;
        if (!RuntimeReadiness.InputReady) return "等待游戏输入与场景就绪。";
        if (!GameUiState.InAlchemy) return "请回到局内炼金室后操作。";
        return ExecuteReady(enabled, step, world, probe, out completed);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string ExecuteReady(bool enabled, RecipeStep? step, WorldSnapshot? world, SearchRequest? probe, out bool completed)
    {
        completed = false;
        try
        {
            if (_thread != System.Threading.Thread.CurrentThread.ManagedThreadId) return "本次操作需在游戏主线程执行。";
            var manager = Managers.Ingredient;
            var mortar = manager != null ? manager.mortar : null;
            var stack = mortar != null ? mortar.ContainedStack : null;
            var item = stack != null ? stack.Ingredient : null;
            var reason = GrindAssistPolicy.Check(enabled, GameUiState.InAlchemy, step, item != null ? item.name : null, stack != null ? stack.overallGrindStatus : 0);
            if (reason != null) return reason;
            if (stack == null || item == null || mortar == null || !ReferenceEquals(stack.currentlyInteractingWith, mortar) || manager == null ||
                stack.substanceGrinding == null || Ticks == null || LastTime == null || manager.pestle == null ||
                manager.pestle.grindCollisionIgnoreController == null || item.grindedSubstance == null ||
                item.grindedSubstance.inGamePrefab == null || item.grindedSubstance.inMortarPrefab == null ||
                item.grindedSubstance.inGamePrefab.GetComponent<GrindedSubstanceInPlay>() == null ||
                item.grindedSubstance.inMortarPrefab.GetComponent<GrindedSubstanceInMortar>() == null ||
                stack.GetComponent<Rigidbody2D>() == null || stack.sortingOrderSetter == null)
                return "研钵尚未稳定或原版接口不可用，本次未执行。";
            var target = GrindAssistPolicy.Target(step!);
            if (Math.Abs(step!.GrindFraction - target) > 0.000001f)
                return "当前步骤尚未同步研磨目标，请重新求解后操作。";
            IngredientDefinition? definition = null;
            NativePrefix planned = default;
            if (probe != null)
            {
                // The path difference is what the probe measures. Don't regenerate the native
                // path cache or require a predicted prefix match before measuring it.
                if (Managers.RecipeMap.currentMap?.potionBase?.name != probe.Snapshot.BaseId)
                    return "基底已变化，请重新载入对账样本。";
            }
            else
            {
                if (world != null) foreach (var ingredient in world.Ingredients) if (ingredient.Id == item.name) { definition = ingredient; break; }
                if (definition == null)
                {
                    _warning($"Grind snapshot missing: {item.name} target={target:R} world={world != null}");
                    return "尚未读取该材料的地图数据，请等待地图载入后重试。";
                }
                if (!SamePathInputs(item, definition))
                {
                    _warning($"Grind path inputs changed: {item.name} target={target:R}");
                    return "材料曲线或采样参数已变化，请重新求解。";
                }
                if (!TryNativePrefix(item, definition, target, out planned))
                {
                    _warning($"Native grind prefix unavailable: {item.name} target={target:R}");
                    return "原版材料路径暂不可用，请稍后重试。";
                }
                var model = IngredientPathProfile.For(definition, 0).AtGrind(target);
                var predicted = new NativePrefix(model.End, model.Length);
                if (!planned.Matches(predicted))
                {
                    var endDelta = planned.End.DistanceTo(predicted.End);
                    var lengthDelta = planned.Length - predicted.Length;
                    _warning($"Grind sampling difference: {item.name} target={target:R} endDelta={endDelta:R} lengthDelta={lengthDelta:R} stepTolerance={step.PositionTolerance:R}");
                    if (!predicted.Valid || endDelta > step.PositionTolerance || Math.Abs(lengthDelta) > step.PositionTolerance)
                        return "原版材料路径偏差超出本步允许范围，已停止研磨。";
                }
            }
            if (!TryPrepare(stack, target, out var operations, out reason))
            {
                _warning($"Grind preflight {item.name} target={target:R} leaves={stack.leavesGrindStatus:R} pile={stack.substanceGrinding.CurrentGrindStatus:R} stages={operations.Count}: {reason}");
                return reason;
            }
            try
            {
                foreach (var op in operations)
                {
                    if (mortar.ContainedStack != stack || stack.Ingredient != item)
                        throw new InvalidOperationException("Mortar contents changed.");
                    // Unity destroys objects at frame end. Resolve a live part by stage and
                    // successor shape; sibling insertion need not match the virtual order.
                    var live = LiveLeaves(stack);
                    var part = live.Find(op.Matches);
                    if (part == null || live.Count != op.BeforeCount)
                        throw new InvalidOperationException("Fragment stage/count changed.");
                    var state = part.currentGrindState;
                    part.TryToGrind();
                    var actual = stack.leavesGrindStatus;
                    if (!GrindAssistPolicy.Unit(actual) || Math.Abs(actual - op.After) > GrindAssistPolicy.Tolerance ||
                        (!part.IsDestroyed && part.currentGrindState <= state))
                        throw new InvalidOperationException($"Unexpected fragment transition {state}: {actual:R} vs {op.After:R}");
                }
                if (!TryPileClock(stack, stack.leavesGrindStatus, target, out var pile, out var ticks))
                    throw new InvalidOperationException("Measured fragment/pile state cannot reach the requested target.");
                Ticks.SetValue(stack.substanceGrinding, ticks);
                LastTime.SetValue(stack.substanceGrinding, Time.time);
                stack.substanceGrinding.CurrentGrindStatus = pile;
            }
            finally
            {
                // Also refresh the native readout and visuals after an interrupted split.
                if (stack != null && mortar.ContainedStack == stack)
                {
                    stack.UpdateOverallGrindStatus();
                    stack.UpdateGrindedSubstance();
                    if (stack.grindedSubstanceInMortar != null) stack.grindedSubstanceInMortar.UpdatePileHeight();
                }
            }
            if (!GrindAssistPolicy.Unit(stack.overallGrindStatus) ||
                Mathf.Abs(stack.overallGrindStatus - target) > GrindAssistPolicy.Tolerance)
                throw new InvalidOperationException("Native grind result differs from its preflight state.");
            if (definition != null &&
                (!TryNativePrefix(item, definition, stack.overallGrindStatus, out var measured) || !planned.Matches(measured)))
                throw new InvalidOperationException($"Native prefix changed: {item.name} target={target:R} actual={stack.overallGrindStatus:R} endDelta={planned.End.DistanceTo(measured.End):R} lengthDelta={planned.Length - measured.Length:R}");
            completed = true;
            return "研磨已到位：" + stack.overallGrindStatus.ToString("P1") + "。请按步骤手动投入。";
        }
        catch (Exception ex)
        {
            _warning("Grinding action stopped: " + ex.GetBaseException().Message);
            return "本次操作已停止，请核对研钵当前进度。";
        }
    }

    private static bool SamePathInputs(Ingredient item, IngredientDefinition definition)
    {
        var path = item.path;
        if (path?.path == null || path.path.Count == 0 || path.path.Count != definition.Curves.Count ||
            item.isTeleportationIngredient != definition.IsTeleportation ||
            path.grindedPathStartsFrom != definition.UngroundFraction ||
            (item.isTeleportationIngredient ? path.GetSpacingGraphics() : path.GetSpacingPhysics()) != definition.Spacing)
            return false;
        for (var i = 0; i < path.path.Count; i++)
            if (!GrindAssistPolicy.SameCurve(definition.Curves[i], RecipeMapExtractor.ReadIngredientCurve(path.path[i])))
                return false;
        return true;
    }

    private static bool TryNativePrefix(Ingredient item, IngredientDefinition definition, float grind, out NativePrefix prefix)
    {
        prefix = default;
        var path = item.path;
        var fraction = path.grindedPathStartsFrom + Mathf.Clamp01(grind) * (1 - path.grindedPathStartsFrom);
        path.CalculateEvenlySpacedPoints(fraction, definition.Spacing, true, false);
        var points = path.EvenlySpacedPointsMain;
        if (points?.points == null || points.points.Length == 0) return false;
        var last = points.points[points.points.Length - 1];
        prefix = new NativePrefix(definition.AxisX * last.x + definition.AxisY * last.y,
            points.Length * definition.AxisX.Length);
        return prefix.Valid;
    }

    private sealed class BreakStep
    {
        public readonly int BeforeCount;
        public readonly float After;
        private readonly int _state;
        private readonly GameObject[] _children;
        public BreakStep(Leaf leaf, int count, float after)
        {
            BeforeCount = count; After = after; _state = leaf.State;
            _children = leaf.Shape.NextStagePrefabs;
        }
        public bool Matches(IngredientFromStack part)
        {
            var children = part.NextStagePrefabs;
            if (part.currentGrindState != _state || children == null || children.Length != _children.Length) return false;
            for (int i=0; i<children.Length; i++) if (children[i] != _children[i]) return false;
            return true;
        }
    }

    private static bool TryPileClock(NativeStack stack, float leaves, float target, out float pile, out float ticks)
    {
        var settings = stack.Ingredient.substanceGrindingSettings;
        var current = stack.substanceGrinding.CurrentGrindStatus;
        ticks = (float)Ticks!.GetValue(stack.substanceGrinding);
        if (!GrindAssistPolicy.TryPile(leaves, current, settings.percentOfSubstanceGrinding, target, out pile)) return false;
        if (pile == current) return true;
        return GrindAssistPolicy.TryAdvancePileClock(current, pile, ticks, settings.grindTicksToFullGrind,
            settings.TotalCurveValue, settings.grindStatusByPileGrindingCurve.Evaluate, out ticks);
    }

    private static bool TryPrepare(NativeStack stack, float target, out List<BreakStep> operations, out string reason)
    {
        operations = new List<BreakStep>();
        reason = "当前碎裂档位无法安全达到目标，未执行研磨。";
        var item = stack.Ingredient;
        var settings = item.substanceGrindingSettings;
        var pile = stack.substanceGrinding.CurrentGrindStatus;
        var value = stack.leavesGrindStatus;
        if (settings == null || settings.grindStatusByPileGrindingCurve == null ||
            !GrindAssistPolicy.Unit(settings.percentOfSubstanceGrinding) || !GrindAssistPolicy.Unit(pile) ||
            !GrindAssistPolicy.Unit(value)) return false;
        var weight = settings.percentOfSubstanceGrinding;
        var parts = new List<Leaf>();
        var visited = new HashSet<int>();
        foreach (var leaf in LiveLeaves(stack))
        {
            if (!Validate(leaf, visited, new HashSet<int>(), 0)) return false;
            parts.Add(new Leaf(leaf, leaf.currentGrindState));
        }
        int present = 0;
        foreach (var part in stack.itemsFromThisStack)
            if (part is IngredientFromStack fragment && fragment != null) present++;
        // Prefer comparable progress on all large pieces. A step at the end of
        // one branch cannot invalidate its siblings. Never spin on zero deltas.
        while (parts.Count > 0 && (value < target || target == 1 || value == 0))
        {
            if (operations.Count >= 256 || parts.Count > 512) return false;
            int chosen = -1;
            float nextValue = value;
            for (int i=0; i<parts.Count; i++)
            {
                var part = parts[i];
                if (part.State < 0 || item.LeavesGrindChangeByStage == null ||
                    part.State >= item.LeavesGrindChangeByStage.Length) continue;
                var children = part.Shape.NextStagePrefabs.Length;
                // IncreaseLeavesGrindStatus checks all destroyed; FixLeavesGrindStatus
                // counts still-present native objects after the state transition.
                var stage = part.State + (children == 0 ? 0 : 1);
                var finish = (parts.Count == 1 && children == 0) ||
                    (stage + 1 > item.MaxGrindState && present + Math.Max(0, children - 1) == 1);
                if (!GrindAssistPolicy.MayBreak(value, item.GetLeavesGrindingChange(part.State),
                        finish, weight, pile, target, out var next)) continue;
                if (chosen < 0 || part.State < parts[chosen].State ||
                    (part.State == parts[chosen].State && next < nextValue))
                { chosen = i; nextValue = next; }
            }
            if (chosen < 0) break;
            var selected = parts[chosen];
            operations.Add(new BreakStep(selected, parts.Count, nextValue));
            var prefabs = selected.Shape.NextStagePrefabs;
            if (prefabs.Length > 512 - parts.Count + 1) return false;
            parts.RemoveAt(chosen);
            foreach (var prefab in prefabs)
                parts.Add(new Leaf(prefab.GetComponent<IngredientFromStack>(), selected.State + 1));
            present += Math.Max(0, prefabs.Length - 1);
            value = nextValue;
        }
        if (value == 0 && target > 0 && weight < 1) return false;
        return TryPileClock(stack, value, target, out _, out _);
    }
    private static List<IngredientFromStack> LiveLeaves(NativeStack stack)
    {
        var leaves = new List<IngredientFromStack>();
        foreach (var part in stack.itemsFromThisStack) if (part is IngredientFromStack leaf && leaf != null && !leaf.IsDestroyed) leaves.Add(leaf);
        return leaves;
    }
    private static bool Validate(IngredientFromStack leaf, HashSet<int> visited, HashSet<int> branch, int depth)
    {
        if (leaf == null || depth > 24 || leaf.colliderInner == null || leaf.colliderOuter == null || leaf.NextStagePrefabs == null ||
            leaf.spriteRenderers == null || leaf.spriteRenderers.Length == 0 || leaf.spriteRenderers[0] == null) return false;
        var id = leaf.GetInstanceID(); if (branch.Contains(id)) return false; if (visited.Contains(id)) return true;
        if (visited.Count > 512) return false;
        branch.Add(id);
        foreach (var prefab in leaf.NextStagePrefabs)
            if (prefab == null || !Validate(prefab.GetComponent<IngredientFromStack>(), visited, branch, depth + 1)) return false;
        branch.Remove(id); visited.Add(id); return true;
    }
}
