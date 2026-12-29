using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal static class SkirtStraightenerChecks
{
    internal static void Run(Action<bool,string> check)
    {
        const string skirt=SearchPolicy.PhantomSkirtId, sun="Sun Salt", moon="Moon Salt";
        SearchRequest Ask(Point2[] path,Point2 destination,float rotation,int count)
        {
            InventoryEntry Stock(string id,int n) =>
                new(id,id,id==skirt ? "Mushroom" : "Salt",n,id==skirt,1,priceKnown:true);
            var target=new EffectTarget("Test","Test","Test",destination,rotation,EffectDiscovery.Known);
            var brew=new BrewSnapshot(default,0,1,0,0,"",0,"",0,[],[]);
            var snap=new GameSnapshot(1,SnapshotAvailability.Ready,"","Water","",null,brew,
                [Stock(skirt,count),Stock(sun,100000),Stock(moon,100000)],[target]);
            var end=path[^1];
            var def=new IngredientDefinition(skirt,skirt,[new CubicSegment(default,end/3,end*(2f/3),end)],.1f,1,path);
            // Actual map power slopes give a tier-III radius of 1/18 when upright.
            var distance=new CurveModel([new CurveKey(0,.72f,-.36f,-.36f),new CurveKey(2,0,-.36f,-.36f)]);
            const float slope=-1f/600;
            var angle=new CurveModel([new CurveKey(0,.3f,slope,slope),new CurveKey(180,0,slope,slope)]);
            var world=new WorldSnapshot(new MapGeometry(1,new Bounds2(-90,-90,90,90),[]),
                new PhysicsSettings(.04f,default),new TierRules(distance,angle,.9f),[def],
                default,0,9,new RotationSaltSettings(sun,sun,-1,moon,moon,1));
            return new SearchRequest(world,snap,target,.4f,Polyline.Empty,true,false,"straighten",allowVortex:false,
                safeOnly:false,rainbowCap:RainbowCapMode.Salted,exactSkirts:count);
        }

        bool Closes(SearchRequest request,int salt,int minSteps)
        {
            bool accepted=false, offered=false;
            SkirtStraightener.Search(request,request.RemainingSkirts,()=>offered,prefix=>
            {
                offered=true;
                if (prefix.Count<minSteps || prefix.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)!=salt ||
                    !request.AcceptsSkirts(prefix)) return;
                var collect=new RecipeStep("effect:Test","",0,"",request.Target.Position,RecipeAction.Collect);
                var result=RecipeReplay.Run(request,new RecipePlan(1,"Test",prefix.Append(collect),""));
                accepted=result.Success && result.Tier==3;
                if (minSteps>=1200)
                    Console.WriteLine($"Skirt replay {prefix.Count+1} steps, error {result.Position.DistanceTo(request.Target.Position):F6}, tier {result.Tier}");
            });
            return accepted;
        }

        // Aiming each chord straight at the target costs 180 grains
        // here. The unused arc lets the first two strokes miss that
        // ray, then an inexpensive third stroke completes the approach.
        var bend=Ask([default,new(3,0),new(3,2),new(6,2)],new Point2(4.8f,0).Rotate(30),0,1);
        bool seen=false, affordable=false;
        SkirtStraightener.Search(bend,1,()=>seen,prefix=>
        {
            seen=true;
            var steps=prefix.ToList();
            int turn=(int)Math.Round(TierRules.DeltaAngle(prefix[^1].ExpectedAngle,0));
            if (turn!=0) steps.Add(new RecipeStep(turn>0 ? moon : sun,"",0,"",prefix[^1].ExpectedPosition,
                RecipeAction.Salt,expectedAngle:0,amount:Math.Abs(turn)));
            steps.Add(new RecipeStep("effect:Test","",0,"",bend.Target.Position,RecipeAction.Collect));
            int cost=steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
            var result=RecipeReplay.Run(bend,new RecipePlan(1,"Test",steps,"",saltGrains:cost));
            affordable=bend.AcceptsSkirts(steps) && cost<=40 && result.Success && result.Tier==3;
        });
        check(affordable,"order by total steering cost including the last correction, then replay");

        // To use every unit of arc, each copy must run at headings
        // +45, -45, 0. Queue the following copy during the middle turn:
        // it inherits the last +45 for free. Fresh throws would cost 540.
        var u=new Point2(1,1)/MathF.Sqrt(2);
        var three=Ask([default,new(1,0),new(1,1),new Point2(1,1)+u],u*9,-90,3);
        check(Closes(three,45+3*(90+45),1),"schedule three throws inside earlier salt turns and replay the capture");

        // These are all real changes of direction on one paid curve.
        // No bound on the number of ingredients may truncate the controls.
        var saw=new Point2[601];
        for (int i=1;i<saw.Length;i++) saw[i]=saw[i-1]+(i%2==1 ? new Point2(.125f,0) : new Point2(0,.125f));
        check(Closes(Ask(saw,u*75,-45,1),45+599*90,1200),"straighten and replay over 1200 generated controls");

        int n=SearchPolicy.MaxSkirts;
        check(Closes(Ask([default,new(1,0)],new Point2(n,0),0,n),0,n+1),
            "keep all paid curves at the maximum quota");
        int polls=0;
        bool unexpected=false;
        SkirtStraightener.Search(three,3,()=>++polls>=2,_=>unexpected=true);
        check(!unexpected && polls>=2,"an expired straightening pass cannot publish a partial route");
    }
}
