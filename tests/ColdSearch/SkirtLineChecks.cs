using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

// Isolate the distance question from obstacles and whirlpools. Keep
// the exported herb, base, salt steps, health model and tier curves.
internal static class SkirtLineChecks
{
    public static void Run(string[] args)
    {
        if (args.Length is <3 or >4) throw new ArgumentException("--skirt-lines maps destination.json [extra]");
        float extra=args.Length==4 ? float.Parse(args[3]) : 0;
        var raw=WorldData.Load(args[1],"Water","Healing",3,"full",OptimizationMode.CostFirst,false);
        var w=raw.World;
        var def=w.Ingredients.Single(i=>i.Id==SearchPolicy.PhantomSkirtId);
        var world=new WorldSnapshot(new MapGeometry(1,new Bounds2(-100,-100,100,100),Array.Empty<ZoneShape>()),
            w.Physics,w.Tiers,new[]{def},w.BasePosition,w.BaseAngle,w.PourDegreesPerUnit,w.Salts);
        var length=IngredientPathProfile.For(def,1).Full.Length;
        var results=new List<object>();
        for (int direction=0;direction<360;direction+=30)
        {
            var axis=new Point2(1,0).Rotate(direction);
            var target=new EffectTarget("Line","Line","Line",w.BasePosition+axis*(length+extra),w.BaseAngle,EffectDiscovery.Known);
            var snap=new GameSnapshot(raw.Snapshot.Sequence,SnapshotAvailability.Ready,"","Water","Water",null,
                raw.Snapshot.Brew,raw.Snapshot.Inventory,new[]{target});
            var request=new SearchRequest(world,snap,target,raw.ContactRadius,Polyline.Empty,true,false,
                "straight",allowVortex:false,safeOnly:false,exactSkirts:1);
            float error=float.PositiveInfinity;
            object? best=null;
            SkirtStraightener.Search(request,1,()=>false,prefix=>
            {
                if (prefix.Count==0 || prefix.Any(s=>s.Action is not (RecipeAction.Ingredient or RecipeAction.Stir or RecipeAction.Salt))) return;
                var actions=prefix.ToList();
                float correction=TierRules.DeltaAngle(actions[^1].ExpectedAngle,w.BaseAngle);
                int dose=(int)MathF.Round(correction/w.Salts.MoonDeltaDegrees);
                string id=dose<0 ? w.Salts.SunId : w.Salts.MoonId;
                if (dose!=0) actions.Add(new RecipeStep(id,id,0,"",null,RecipeAction.Salt,amount:Math.Abs(dose)));
                actions.Add(new RecipeStep("effect:Line","",0,"",target.Position,RecipeAction.Collect,amount:3));
                if (!request.AcceptsSkirts(actions)) return;
                int salt=actions.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
                float offset=0,advance=0,backtrack=0;
                int vertices=0;
                var plan=new RecipePlan(snap.Sequence,"Line",actions,"",saltGrains:salt);
                var replay=RecipeReplay.RunObserved(request,plan,correctFinalPour:false,observeStroke:(_,pos,_,stroke)=>{
                    // Include vertices inside each stir, not just the two
                    // command endpoints. Linear pieces attain extrema here.
                    foreach (var p in stroke.Points)
                    {
                        var d=pos-w.BasePosition+(p-stroke.Points[0]);
                        float along=Point2.Dot(axis,d);
                        offset=Math.Max(offset,Math.Abs(Point2.Cross(axis,d)));
                        backtrack=Math.Max(backtrack,advance-along);
                        advance=Math.Max(advance,along);
                        vertices++;
                    }
                });
                if (!replay.Success || replay.Tier!=3 || offset>=error) return;
                error=offset;
                best=new { direction,length,extra,offset,advance,backtrack,vertices,
                    endpoint=replay.Position.DistanceTo(target.Position),steps=actions.Count,
                    turns=actions.Count(s=>s.Action==RecipeAction.Salt),stirs=actions.Count(s=>s.Action==RecipeAction.Stir),salt };
            });
            if (best==null) { Console.WriteLine($"No complete line at {direction} degrees"); continue; }
            results.Add(best);
        }
        File.WriteAllBytes(args[2],JsonSerializer.SerializeToUtf8Bytes(results));
        Console.WriteLine($"Replayed {results.Count}/12 headings on an empty map, nominal arc {length:F6}.");
    }
}
