using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static class PlanExecutionGuard
{
    public static bool IsConsistent(GameSnapshot current, GameSnapshot initial, RecipePlan plan,
        string effectId, bool respectOrder, out string detail, int inTransitIndex = -1)
    {
        detail = "计划上下文已变化，请重新求解。";
        if (!current.IsReady || current.Brew == null || initial.Brew == null || current.BaseId != initial.BaseId) return false;
        var beforeEffects = initial.Brew.CollectedEffects; var afterEffects = current.Brew.CollectedEffects;
        if (afterEffects.Count < beforeEffects.Count || beforeEffects.Where((id, index) => afterEffects[index] != id).Any())
        { detail = "已重开锅或原有药效槽改变；请重新求解。"; return false; }
        var addedEffects = afterEffects.Skip(beforeEffects.Count).ToArray();
        var collects = plan.Steps.Where(s => s.Action == RecipeAction.Collect).ToArray();
        var expectedEffects = collects.Length <= 1 && (collects.Length == 0 || collects[0].IngredientId == "effect:" + effectId)
            ? Enumerable.Repeat(effectId, plan.PredictedTier)
            : collects.SelectMany(s => Enumerable.Repeat(s.IngredientId.Substring(7), s.Amount));
        if (!addedEffects.SequenceEqual(expectedEffects.Take(addedEffects.Length)) ||
            addedEffects.Length > 0 && (collects.Length <= 1 ? addedEffects.Length != expectedEffects.Count() :
                !Enumerable.Range(1, collects.Length).Any(n => collects.Take(n).Sum(s => s.Amount) == addedEffects.Length)))
        { detail = "已提前收集到不同药效/等级；原计划失效，请重新求解。"; return false; }
        if (respectOrder && OrderKey(current.Order) != OrderKey(initial.Order))
        { detail = "顾客订单已变化，请重新求解。"; return false; }
        var expected = plan.Steps.Where(s => s.Action == RecipeAction.Ingredient || s.Action == RecipeAction.Salt)
            .GroupBy(s => s.IngredientId).ToDictionary(g => g.Key, g => g.Sum(s => s.Action == RecipeAction.Salt ? s.Amount : 1), StringComparer.Ordinal);
        var original = initial.Brew.UsedComponents.ToDictionary(i => i.Id, i => i.Count, StringComparer.Ordinal);
        var used = current.Brew.UsedComponents.ToDictionary(i => i.Id, i => i.Count, StringComparer.Ordinal);
        foreach (var id in original.Keys.Union(used.Keys))
        {
            original.TryGetValue(id, out var before); used.TryGetValue(id, out var now); expected.TryGetValue(id, out var maximum);
            if (now < before || now - before > maximum)
            { detail = "已重开锅或加入计划外材料/盐；原计划失效。"; return false; }
        }
        detail = "";
        // A native throw debits one stack before the cauldron acknowledges it.
        // Credit only that particular occurrence, never the next copy or a salt.
        var flight = inTransitIndex >= 0 && inTransitIndex < plan.Steps.Count ? plan.Steps[inTransitIndex] : null;
        foreach (var pair in expected)
        {
            original.TryGetValue(pair.Key, out var before); used.TryGetValue(pair.Key, out var now);
            var stillNeeded = pair.Value - (now - before);
            var inventory = current.Inventory.FirstOrDefault(i => i.Id == pair.Key)?.Count ?? 0;
            if (current.Brew.MortarIngredientId == pair.Key) inventory++;
            else if (flight?.Action == RecipeAction.Ingredient && flight.IngredientId == pair.Key &&
                now - before == plan.Steps.Take(inTransitIndex).Count(s =>
                    s.Action == RecipeAction.Ingredient && s.IngredientId == pair.Key)) inventory++;
            if (inventory < stillNeeded)
                detail = "待用材料已离开背包：" + pair.Key + "。手持/飞行中可继续；若已丢失，请放回背包后重算。";
        }
        return true;
    }

    private static string OrderKey(CustomerOrder? order) => order == null ? "" : order.Id + ":" + string.Join(",", order.DesiredEffectIds) + ":" +
        string.Join("|", order.Requirements.Select(r => r.Type + ":" + r.ItemId + ":" + r.Amount + ":" + r.Mandatory));
}
