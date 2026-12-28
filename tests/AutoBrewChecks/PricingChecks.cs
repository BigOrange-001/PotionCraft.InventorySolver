using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Replay;

internal static class PricingChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var target = new EffectTarget("Oil/Test", "Test", "测试", default, 0, EffectDiscovery.Known);
        InventoryEntry Salt(string id, int count) => new(id, id, "Salt", count, false, .1, 1.05, true);
        var herb = new InventoryEntry("plant", "草", "Herb", 3, true, 6, 1, true);
        var inventory = new[] { herb, Salt("Sun Salt", 2500), Salt("Moon Salt", 500) };
        GameSnapshot Snapshot(BrewSnapshot? brew = null) => new(1, SnapshotAvailability.Ready, "", "Oil", "油",
            null, brew, inventory, new[] { target });
        var raw = Snapshot();
        var v3 = RecipePricing.ForSearch(raw, true);
        var ledger = new MaterialCostLedger(v3);
        check(ReferenceEquals(RecipePricing.ForSearch(raw, false), raw) &&
            ReferenceEquals(RecipePricing.ForSearch(v3, true), v3) && raw.Inventory[1].BasePrice == .1,
            "switching prices preserves the native snapshot and does not apply twice");
        check(RecipePricing.Number(194.1, true) == "776.40" &&
            RecipePricing.Number(4 * 36 + 2017 * ledger.Price("Sun Salt") + 433 * ledger.Price("Moon Salt"), true) == "1038.65",
            "Tome V3 totals retain fractional points and distinct salt rates");
        check(RecipePricing.Number(RecipePricing.UnitCost("Void Salt", 99, true), true) == "0.09" &&
            RecipePricing.Number(RecipePricing.UnitCost("Life Salt", 99, true), true) == "1.24" &&
            RecipePricing.Number(RecipePricing.UnitCost("Philosopher's Salt", 99, true), true) == "2.84",
            "other salt point rates");
        var collect = new RecipeStep("effect:Test", "收效", 0, "", default, RecipeAction.Collect);
        var plant = new RecipeStep("plant", "草", 1, "", default);
        var salt = new RecipeStep("Sun Salt", "盐", 0, "", default, RecipeAction.Salt, amount: 100);
        RecipePlan Plan(GameSnapshot snap, params RecipeStep[] steps) =>
            new(1, target.Id, steps, "", saltGrains: steps.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
                materialCost: new MaterialCostLedger(snap).Estimate(steps));
        RecipePlan Best(GameSnapshot snap) => PlanAlternative.Select(new[]
        {
            new SearchCandidate(Plan(snap, plant, plant, collect), default, 0, 1),
            new SearchCandidate(Plan(snap, plant, salt, collect), default, 0, 1)
        }, false)[0].Plan;
        check(Best(raw).SaltGrains == 0 && Best(v3).SaltGrains == 100 &&
            PlanForecast.Cost(Best(v3), true).Contains("42.00"), "cost-first winner flips when V3 favors salt");

        var start = new BrewSnapshot(new Point2(1, 2), 10, 1, 0, 1, "", 0, "", 0,
            new[] { Salt("Moon Salt", 3) }, Array.Empty<string>(), new BrewMotion(4));
        var mid = RecipePricing.ForSearch(Snapshot(start), true);
        var plan = Plan(mid, plant, salt, collect);
        check(mid.Brew!.Motion == start.Motion && RecipePricing.Number(plan.MaterialCost!.AlreadyUsed, true) == "0.69" &&
            RecipePricing.Number(plan.MaterialCost.Added, true) == "42.00", "V3 includes both spent and planned materials");
        var tsv = ReplayStore.Encode("roundtrip", mid, plan, _ => default);
        var saved = new ReplayPreset(new StringReader(tsv));
        var costs = v3.Inventory.ToDictionary(i => i.Id, i => i.BasePrice);
        check(saved.Price == "16.3" && saved.V3Points(costs) == "42.69" && saved.StartKey == ReplayStore.StartKey(Snapshot(start)),
            "V3 continuation preserves native gold and start key, recalculates points with pre-paid salts");
        costs.Remove("plant");
        check(saved.V3Points(costs) == "?", "unavailable mod items never silently count as free");
    }
}
