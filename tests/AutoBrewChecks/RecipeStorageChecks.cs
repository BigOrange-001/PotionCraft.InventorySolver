using System;
using System.IO;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Planning;
using PotionCraftInventorySolver.Replay;

internal static class RecipeStorageChecks
{
    internal static void Run(Action<bool,string> check)
    {
        LongSaltRoute(check);
        var dir = Path.Combine(Path.GetTempPath(), "RecipeTests-" + Guid.NewGuid().ToString("N"));
        var target = new EffectTarget("Water/Test","Test","治疗", default,0,EffectDiscovery.Known);
        var snap = new GameSnapshot(1, SnapshotAvailability.Ready, "", "Water","水",null,null,
            Array.Empty<InventoryEntry>(),new[]{target});
        var plan = new RecipePlan(1,target.Id,new[]{
            new RecipeStep("plant","花",.31234567f,"研磨",null,grindInterval:new GrindInterval(.3f,.35f),positionTolerance:.041f),
            new RecipeStep("vortex:old","旋转",0,"",default(Point2),RecipeAction.VortexArc),
            new RecipeStep("effect:Test","收效",0,"",default(Point2),RecipeAction.Collect)
        },"",3,materialCost:new MaterialCost(0,12.5));
        try
        {
            var name = ReplayStore.Suggest(snap,plan);
            check(name.Contains("治疗") && name.Contains("Ⅲ"),"auto recipe title");
            var data = ReplayStore.Encode(name,snap,plan,_=>new Point2(1,2));
            var first = ReplayStore.Save(dir,data);
            var second = ReplayStore.Save(dir,data);
            check(first.FilePath != second.FilePath,"duplicate recipe titles");
            ReplayStore.Rename(dir,second,"自定义 / 治疗");
            File.WriteAllText(Path.Combine(dir,"broken.tsv"),"broken");
            var warnings = 0;
            var users = ReplayStore.Load(dir,_=>warnings++).Where(p=>p.FilePath!=null).ToArray();
            check(users.Length==2 && warnings==1,"reload and isolate broken file");
            var saved = users.Single(p=>p.Title=="自定义 / 治疗");
            check(saved.Slots.SequenceEqual(Enumerable.Repeat("effect:Test", 3)) && saved.IngredientCount == 1 &&
                saved.Price.Contains("12.5"), "saved row repeats icons and counts ingredients only");
            var steps = saved.Resolve(v => v.X==1 && v.Y==2 ? "new" : "wrong");
            check(saved.Label.Contains("12.5") && steps[2].Amount==3,"real single effect tier and cost");
            check(steps[1].IngredientId=="vortex:new","resolve session vortex");
            var secondary = new RecipePlan(1, "Water/Main", new[] {
                new RecipeStep("effect:Test","",0,"",default(Point2),RecipeAction.Collect,amount:1)
            },"",predictedTier:3);
            var subtitle = ReplayStore.Suggest(snap, secondary);
            var remainder = ReplayStore.Save(dir,ReplayStore.Encode(subtitle,snap,secondary,_=>default));
            check(subtitle.Contains(" Ⅰ ") && remainder.Resolve(_=>"")[0].Amount==1 &&
                remainder.Slots.SequenceEqual(new[] { "effect:Test" }), "save actual tier of the last secondary pickup");
            check(steps[0].GrindFraction==.31234567f && steps[0].PositionTolerance==.041f &&
                steps[0].GrindInterval?.Maximum==.35f && steps[0].ExpectedPosition==null,"recipe precision");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir,true);
        }
    }

    private static void LongSaltRoute(Action<bool, string> check)
    {
        const string skirt = SearchPolicy.PhantomSkirtId, sun = "Sun Salt", moon = "Moon Salt";
        InventoryEntry Item(string id, int n) => new(id, id, id == skirt ? "Herb" : "Salt", n, id == skirt,
            id == skirt ? 25 : .5, priceKnown: true);
        var stock = new[] { Item(skirt, 1), Item(sun, 4000), Item(moon, 4000) };
        BrewSnapshot Brew(int n, int day, int night) => new(default, 0, 1, 0, 0, "Test", 3, "", 0,
            new[] { Item(skirt, n), Item(sun, day), Item(moon, night) }.Where(i => i.Count > 0),
            Array.Empty<string>(), new BrewMotion(0));
        var baseline = new GameSnapshot(1, SnapshotAvailability.Ready, "", "Water", "", null, Brew(0, 0, 0),
            stock, Array.Empty<EffectTarget>());
        var priced = RecipePricing.ForSearch(baseline, true);
        var steps = new[] { new RecipeStep(skirt, skirt, 1, "", default(Point2)) }
            .Concat(Enumerable.Range(0, 1200).Select(i => new RecipeStep(i % 2 == 0 ? moon : sun, "salt", 0, "",
                default(Point2), RecipeAction.Salt, amount: i % 7 + 1)))
            .Append(new RecipeStep("effect:Test", "", 0, "", default(Point2), RecipeAction.Collect, amount: 3)).ToArray();
        int total = steps.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount);
        var plan = new RecipePlan(1, "Water/Test", steps, "", saltGrains: total, rankBySalt: true,
            materialCost: new MaterialCostLedger(priced).Estimate(steps));
        var data = ReplayStore.Encode("long", priced, plan, _ => default);
        var saved = new ReplayPreset(new StringReader(data));
        var loaded = saved.Resolve(_ => "");
        check(saved.Price == RecipePricing.Number(25 + total * .5, false) && saved.Label.Contains($"盐{total}粒"),
            "long V3 route saves native gold and both salts combined");
        check(loaded.Select(s => (s.Action, s.IngredientId, s.Amount)).SequenceEqual(
            steps.Select(s => (s.Action, s.IngredientId, s.Amount))), "round trip keeps every dose in its original position");
        var guard = new AutoBrewGuard(plan, baseline.Brew!, 0);
        int day = 0, night = 0;
        for (int i = 1; i < loaded.Length; ++i)
        {
            guard.Check(Brew(1, day, night), i, true);
            var step = loaded[i];
            if (step.IngredientId == moon) night += step.Amount;
            if (step.IngredientId == sun) day += step.Amount;
        }
        check(day + night == total, "all 1200 salt prefixes match the execution guard");
        bool rejected = false;
        try { guard.Check(Brew(1, day + 1, night - 1), loaded.Length - 1, true); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected, "same total with wrong salt types is rejected");
        int first = 0;
        while (first < loaded.Length)
        {
            var range = StepProgress.VisibleRange(plan, first);
            if (range.First != first || range.End <= first || range.End - first > 64) throw new Exception("page gap");
            first = range.End;
        }
        check(first == loaded.Length && StepProgress.VisibleRange(plan, -1).End == first &&
            StepProgress.VisibleRange(plan, 1000) == (960, 1024), "pagination covers every step once, including four-digit indices");
    }
}
