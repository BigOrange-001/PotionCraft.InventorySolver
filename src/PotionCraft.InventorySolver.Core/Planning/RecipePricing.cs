using System;
using System.Globalization;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static class RecipePricing
{
    // Tome V3 gives standard ingredients and crystals four points per gold.
    // Keep search costs in quarter-points to preserve existing pruning thresholds.
    private const double Scale = 4;

    public static double UnitCost(string id, double gold, bool useV3)
    {
        if (!useV3) return gold;
        return id switch
        {
            "Void Salt" => .09 / Scale,
            "Moon Salt" => .23 / Scale,
            "Sun Salt" => .18 / Scale,
            "Life Salt" => 1.24 / Scale,
            "Philosopher's Salt" => 2.84 / Scale,
            _ => gold
        };
    }

    public static double Display(double cost, bool useV3) => useV3 ? cost * Scale : cost;
    public static string Number(double cost, bool useV3) =>
        Display(cost, useV3).ToString(useV3 ? "0.00" : "0.##", CultureInfo.InvariantCulture);
    public static string Unit(bool useV3) => useV3 ? "分" : "金币";

    public static GameSnapshot ForSearch(GameSnapshot source, bool useV3)
    {
        InventoryEntry Reprice(InventoryEntry entry) =>
            entry.WithPrice(UnitCost(entry.Id, entry.GoldPrice, useV3));
        var b = source.Brew;
        if (b != null && b.UsedComponents.Any(e => Reprice(e) != e))
            b = new BrewSnapshot(b.Position, b.Angle, b.Health, b.Heat, b.RemainingPathCount, b.TouchingEffectId,
                b.LiveTier, b.MortarIngredientId, b.MortarGrind, b.UsedComponents.Select(Reprice), b.CollectedEffects, b.Motion);
        if (b == source.Brew && !source.Inventory.Any(e => Reprice(e) != e)) return source;
        return new GameSnapshot(source.Sequence, source.Availability, source.Message, source.BaseId, source.BaseName,
            source.Order, b, source.Inventory.Select(Reprice), source.Targets);
    }
}
