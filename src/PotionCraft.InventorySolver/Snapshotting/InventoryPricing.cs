using System;
using System.Collections.Generic;
using PotionCraft.ScriptableObjects;
using PotionCraft.ScriptableObjects.Ingredient;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Snapshotting;

internal static class InventoryPricing
{
    private static readonly HashSet<string> Warned = new HashSet<string>(StringComparer.Ordinal);
    public static Action<string>? Warning { get; set; }
    public static InventoryEntry Capture(InventoryItem item, int count)
    {
        var category = item.GetItemType().ToString(); double price = 1; var known = false;
        try
        {
            var raw = item.GetPrice(); known = !float.IsNaN(raw) && !float.IsInfinity(raw) && raw >= 0;
            if (known) price = raw;
        }
        catch (Exception ex)
        { if (Warned.Add(item.name)) Warning?.Invoke("Base price unavailable for " + item.name + ": " + ex.GetBaseException().Message); }
        var rarity = item is Ingredient ingredient && ingredient.isTeleportationIngredient ? 1.1 : category == "Salt" ? 1.05 : 1;
        return new InventoryEntry(item.name, item.GetLocalizedTitleText(), category, count, item is Ingredient, price, rarity, known);
    }
}
