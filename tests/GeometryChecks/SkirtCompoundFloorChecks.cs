using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal static class SkirtCompoundFloorChecks
{
    internal static void Run(Action<bool,string> check)
    {
        const string skirt="PhantomSkirt",sun="Sun Salt",moon="Moon Salt";
        var east=new Point2(6,0);
        var herb=new IngredientDefinition(skirt,skirt,
            new[]{new CubicSegment(default,east/3,east*2/3,east)},.05f,0);
        var stock=new[]{new InventoryEntry(skirt,skirt,"Mushroom",64,true,25,priceKnown:true),
            new InventoryEntry(sun,sun,"Salt",10000,false,1,priceKnown:true),
            new InventoryEntry(moon,moon,"Salt",10000,false,1,priceKnown:true)};
        var tiers=new TierRules(new CurveModel(new[]{new CurveKey(0,.3f)}),
            new CurveModel(new[]{new CurveKey(0,0)}),.62f);
        var ports=Enumerable.Range(0,13).Select(i=>new VortexDefinition("p"+i,
            new(-40,i*4),new(-40,i*4),.2f,new(-45,i*4))).ToList();
        ports.Add(new VortexDefinition("jump",new(2,0),new(2,0),.2f,new(0,15)));
        WorldSnapshot World(bool portal)=>new(new MapGeometry(2,new Bounds2(-80,-80,80,80),
            Array.Empty<ZoneShape>(),vortexes:portal ? ports : null),new PhysicsSettings(.04f,default),tiers,
            new[]{herb},default,0,20,new RotationSaltSettings(sun,sun,-1,moon,moon,1));

        SearchRequest Fixture(int count,int turn,bool portal=false,bool ordered=false,bool partial=false)
        {
            var world=World(portal);
            var steps=new List<RecipeStep>();
            for (int i=0;i<count;i++) steps.Add(new(skirt,skirt,count>7 ? .1f : 1,"",null,queueOnly:true));
            if (turn!=0) steps.Add(new(turn>0 ? moon : sun,"",0,"",null,RecipeAction.Salt,amount:Math.Abs(turn)));
            void Stir(float arc)=>steps.Add(new(skirt,"",0,"",null,RecipeAction.Stir,travelDistance:arc,stirToEnd:false));
            if (portal)
            {
                Stir(2);
                steps.Add(new("vortex:jump","",0,"",null,RecipeAction.Vortex,targetHeat:.5f));
            }
            var goals=new List<EffectGoal>();
            float end=count>7 ? count*.6f-.25f : count*6-2.5f;
            for (int k=1;k<=5;k++)
            {
                string name="E"+k;
                var at=new Point2(end*k/5,0).Rotate(turn)+(portal ? new Point2(0,15) : default);
                goals.Add(new EffectGoal(new EffectTarget("Water/"+name,name,name,at,0,EffectDiscovery.Known),1,.25f));
                Stir(end/5);
                steps.Add(new("effect:"+name,"",0,"",null,RecipeAction.Collect,amount:1));
            }
            var brew=new BrewSnapshot(default,0,1,0,0,"",0,"",0,Array.Empty<InventoryEntry>(),
                partial ? new[]{"E1"} : Array.Empty<string>());
            var snapshot=new GameSnapshot(1,SnapshotAvailability.Ready,"","Water","Water",null,brew,stock,goals.Select(g=>g.Target));
            var r=new SearchRequest(world,snapshot,goals[0].Target,.25f,Polyline.Empty,true,false,"five",
                allowVortex:true,compound:new CompoundSpec(goals,fixedOrder:ordered),safeOnly:false,exactSkirts:count);
            if (!partial)
            {
                var replay=RecipeReplay.Run(r,new RecipePlan(1,r.Target.Id,steps,"",1));
                var f=SkirtCompoundFloor.For(r);
                check(replay.Success && !f.InsufficientArc && f.GrainsFromTravel<=Math.Abs(turn),
                    $"five real pickups, {count} prepaid throws, turn {turn}, gate {portal}, order {ordered} {replay.Failure}");
            }
            return r;
        }
        var seven=Fixture(7,90);
        check(SkirtCompoundFloor.For(seven).GrainsFromTravel>45,"seven skirts still need a turn on a straight path");
        check(ReferenceEquals(SkirtCompoundFloor.For(seven),SkirtCompoundFloor.For(seven)),"five-effect bounds are cached");
        Fixture(2,-45,ordered:true);
        Fixture(7,0,portal:true);
        Fixture(7,0,portal:true,ordered:true);
        Fixture(16,0);
        Fixture(32,0);
        Fixture(64,0);
        check(SkirtCompoundFloor.For(Fixture(7,90,partial:true)).GrainsFromTravel==0,
            "a collected effect disables the fresh five-effect bound");
    }
}
