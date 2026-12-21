using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public enum OptimizationMode { CostFirst, CountFirst }

public sealed class MaterialCost
{
    public MaterialCost(double alreadyUsed, double added, double protectionAdded = 0, bool complete = true)
    { AlreadyUsed = Math.Max(0, alreadyUsed); Added = Math.Max(0, added); ProtectionAdded = Math.Max(Added, protectionAdded); Complete = complete; }
    public double AlreadyUsed { get; }
    public double Added { get; }
    public double Total => AlreadyUsed + Added;
    public double ProtectionAdded { get; }
    public bool Complete { get; }
}

// Standard item prices, never merchant markups. Scarcity only breaks equal-price ties;
// it cannot make a more expensive recipe outrank a cheaper one of the same grade.
public sealed class MaterialCostLedger
{
    public static double StandardTotal(IEnumerable<InventoryEntry> components)
    {
        double total = 0;
        foreach (var entry in components) total += Math.Max(0, entry.Count) * entry.BasePrice;
        return total;
    }
    private readonly Dictionary<string, InventoryEntry> _items = new Dictionary<string, InventoryEntry>(StringComparer.Ordinal);
    private readonly double _used;
    private readonly bool _usedComplete = true;
    public MaterialCostLedger(GameSnapshot snapshot)
    {
        foreach (var entry in snapshot.Inventory) _items[entry.Id] = entry;
        if (snapshot.Brew == null) return;
        foreach (var entry in snapshot.Brew.UsedComponents)
        {
            if (!_items.ContainsKey(entry.Id)) _items[entry.Id] = entry;
            _used += Math.Max(0, entry.Count) * entry.BasePrice;
            _usedComplete &= entry.PriceKnown;
        }
    }
    public double Price(string id) => _items.TryGetValue(id, out var entry) ? entry.BasePrice : 1;
    public double ProtectedPrice(string id)
    {
        if (!_items.TryGetValue(id, out var entry)) return 1;
        var stockProtection = 1 + 0.1 / Math.Max(1, entry.Count);
        return entry.BasePrice * entry.RarityWeight * stockProtection;
    }
    public MaterialCost Estimate(IEnumerable<RecipeStep> steps)
    {
        double added = 0, protection = 0; var complete = _usedComplete;
        foreach (var step in steps)
        {
            if (step.Action != RecipeAction.Ingredient && step.Action != RecipeAction.Salt) continue;
            var count = step.Action == RecipeAction.Salt ? step.Amount : 1;
            added += Price(step.IngredientId) * count; protection += ProtectedPrice(step.IngredientId) * count;
            complete &= _items.TryGetValue(step.IngredientId, out var entry) && entry.PriceKnown;
        }
        return new MaterialCost(_used, added, protection, complete);
    }
}
