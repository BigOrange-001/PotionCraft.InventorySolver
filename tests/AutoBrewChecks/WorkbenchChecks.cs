using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;

internal static class WorkbenchChecks
{
    internal static void Run(Action<bool, string> check)
    {
        EffectTarget Target(string id) => new("Water/" + id, id, id, default, 0, EffectDiscovery.Known);
        var mana = Target("Mana");
        var frost = Target("Frost");
        var goals = new EffectSelection();
        var empty = Array.Empty<string>();
        check(!goals.Change(mana, false, empty), "no negative tiers");
        for (var i = 1; i <= 3; i++)
            check(goals.Change(mana, true, empty) && goals.Tier("Mana") == i, "click adds one tier");
        check(!goals.Change(mana, true, empty), "single effect cap");
        check(goals.Change(frost, true, empty) && goals.Change(frost, true, empty) &&
            !goals.Change(Target("Light"), true, empty), "all five slots in use");
        var collected = new[] { "Mana", "Mana", "Mana" };
        check(goals.Slots(collected).SequenceEqual(collected.Concat(new[] { "Frost", "Frost" })) &&
            !goals.Change(mana, false, collected), "locked slots counted exactly once");
        check(goals.Change(frost, false, collected) && goals.Change(frost, false, collected) &&
            goals.Items.Count == 1, "remove the last tier");
        goals.Clear();
        check(goals.Slots(collected).SequenceEqual(collected), "clear keeps the current pot");
        check(goals.Change(frost, true, collected) && goals.Change(frost, true, collected) &&
            !goals.Change(frost, true, collected), "locked slots also constrain new selections");
        goals.Clear();
        for (var i = 0; i < 5; i++) check(goals.Change(Target("E" + i), true, empty), "five distinct effects");
        check(goals.Items.Count == 5 && goals.Items.All(g => g.Tier == 1), "five single tiers");

        InventoryEntry Stock(string id, bool salt = false) =>
            new(id, id, salt ? "Salt" : "Ingredient", 7, !salt, 23, priceKnown: true);
        var pot = new BrewSnapshot(default, 0, 1, 0, 0, "", 0, "", 0, new[] { Stock("Crystal") },
            collected, new BrewMotion(5, pendingCrystals: 1, crystalTail: 2));
        var noSalt = new RequirementSnapshot("QuestRequirementNoSalts", "", false, true, "", 0);
        var order = new CustomerOrder("id", new[] { "Mana" }, new[] {
            new RequirementSnapshot("QuestRequirementNoParticularIngredient", "", true, true, "Red", 1),
            new RequirementSnapshot("QuestRequirementNeedOneParticularIngredient", "", true, true, "Blue", 1),
            noSalt });
        var stock = new[] { Stock("Red"), Stock("Blue"), Stock("Crystal"), Stock("Sun Salt", true), Stock("Moon Salt", true) };
        var source = new GameSnapshot(7, SnapshotAvailability.Ready, "", "Water", "", order, pot, stock, new[] { mana });
        var filter = new MaterialSelection();
        filter.Set("Blue", false);
        filter.Set("Crystal", false);
        filter.Set("Moon Salt", false);
        bool Has(params string[] ids) => filter.Filter(source).Inventory.Select(i => i.Id).SequenceEqual(ids);
        check(Has("Red", "Sun Salt"), "disable one rotation salt");
        filter.ApplyOrder(order, true, empty);
        check(Has("Blue", "Sun Salt") && filter.Required("Blue") && filter.Banned("Red", false),
            "order locks replace manual choices temporarily");
        filter.ApplyOrder(order, true, new[] { CustomerBonuses.Key(noSalt) });
        check(Has("Blue") && filter.NoSalts, "selected no-salt bonus");
        var filtered = filter.Filter(source);
        check(filtered.Inventory.Single().BasePrice == 23 && filtered.Inventory.Single().Count == 7 &&
            filtered.Brew == pot && filtered.Sequence == 7 && source.Inventory.Count == 5, "pot, price and live inventory preserved");
        filter.ApplyOrder(order, false, empty);
        check(Has("Red", "Sun Salt") && !filter.NoSalts, "restore previous selection");
        filter.Set("Red", false);
        filter.Set("Sun Salt", false);
        check(Has(), "empty selection does not restore everything");
    }
}
