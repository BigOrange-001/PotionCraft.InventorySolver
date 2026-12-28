using System;
using System.IO;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Replay;

internal static class RecipeStorageChecks
{
    internal static void Run(Action<bool,string> check)
    {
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
            check(steps[0].GrindFraction==.31234567f && steps[0].PositionTolerance==.041f &&
                steps[0].GrindInterval?.Maximum==.35f && steps[0].ExpectedPosition==null,"recipe precision");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir,true);
        }
    }
}
