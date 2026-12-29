using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal static class SkirtFloorChecks
{
    internal static void Run(Action<bool,string> check)
    {
        const string skirt="PhantomSkirt",sun="Sun Salt",moon="Moon Salt";
        var east=new Point2(6,0);
        var straight=new Point2[]{default,east};
        var tiers=new TierRules(new CurveModel(new[]{new CurveKey(0,.7f),new CurveKey(.02f,.7f),new CurveKey(.4f,0)}),
            new CurveModel(new[]{new CurveKey(0,.3f),new CurveKey(.25f,.3f),new CurveKey(5,0)}),.62f);
        var stock=new[]{new InventoryEntry(skirt,skirt,"Mushroom",32,true,25,priceKnown:true),
            new InventoryEntry(sun,sun,"Salt",10000,false,1,priceKnown:true),new InventoryEntry(moon,moon,"Salt",10000,false,1,priceKnown:true)};
        IngredientDefinition Herb(Point2[] path,PathSamplingCache[]? caches=null) =>
            new(skirt,skirt,new[]{new CubicSegment(default,east/3,east*2/3,east)},.05f,0,path,caches:caches);
        WorldSnapshot World(IngredientDefinition material,VortexDefinition[]? gates=null,PhysicsSettings? physics=null,
            ZoneShape[]? zones=null,float step=1) => new(new MapGeometry(2,new Bounds2(-80,-80,80,80),
                zones??Array.Empty<ZoneShape>(),vortexes:gates),physics??new PhysicsSettings(.04f,default),tiers,
                new[]{material},default,0,20,new RotationSaltSettings(sun,sun,-step,moon,moon,step));
        var line=World(Herb(straight));
        SearchRequest Ask(WorldSnapshot world,Point2 p,float angle=0,int n=1,bool fresh=true,CompoundSpec? spec=null)
        {
            var target=spec?.Goals[0].Target ?? new EffectTarget("Water/Test","Test","Test",p,angle,EffectDiscovery.Known);
            var brew=new BrewSnapshot(fresh?default:new Point2(.1f,0),0,1,0,0,"",0,"",0,
                Array.Empty<InventoryEntry>(),Array.Empty<string>());
            var state=new GameSnapshot(1,SnapshotAvailability.Ready,"","Water","Water",null,brew,stock,new[]{target});
            return new SearchRequest(world,state,target,.4f,Polyline.Empty,true,false,"floor",allowVortex:true,
                compound:spec,safeOnly:false,exactSkirts:n);
        }
        RecipeStep Throw(float grind=1)=>new(skirt,skirt,grind,"",null,queueOnly:true);
        RecipeStep Stir(float length)=>new(skirt,"",0,"",null,RecipeAction.Stir,travelDistance:length,stirToEnd:false);
        RecipeStep Salt(int grains)=>new(grains<0?sun:moon,"",0,"",null,RecipeAction.Salt,amount:Math.Abs(grains));
        RecipeStep Portal(string id)=>new("vortex:"+id,"",0,"",null,RecipeAction.Vortex,targetHeat:.5f);
        var collect=new RecipeStep("effect:Test","",0,"",null,RecipeAction.Collect,amount:3);
        int Floor(SearchRequest r)=>SkirtGeometryFloor.Grains(r,3);
        void Bound(SearchRequest r,string name,params RecipeStep[] steps)
        {
            var plan=new RecipePlan(1,r.Target.Id,steps.Append(collect),"");
            var replay=RecipeReplay.Run(r,plan);
            int grains=steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
            check(replay.Success && Floor(r)<=grains && r.SkirtFloor(3).Grains<=grains,
                "skirt geometry bound covers "+name+" "+replay.Failure);
        }

        check(Floor(Ask(line,new Point2(0,5)))>45,"east-only skirt needs a geometric turn even for an upright target");
        var lateral=Ask(line,new Point2(0,5),90);
        check(lateral.SkirtFloor(3).Grains==90 && lateral.SkirtFloor(3).Geometry<=90,
            "the same 90 grains can steer and align, so the bounds must not be added");
        var cut=Ask(line,new Point2(2.5f,0).Rotate(30)+new Point2(2.5f,0).Rotate(-15),-15);
        Bound(cut,"partial terminal edge with an opposite turn",Throw(),Salt(30),Stir(2.5f),Salt(-45),Stir(2.5f));
        check(SkirtGeometryFloor.TerminalGrains(Ask(line,new(0,5),fresh:false),3,0)==0 &&
            SkirtGeometryFloor.TerminalGrains(Ask(line,new(0,5),n:2),3,0)==0,
            "single-tail bounds skip a resumed or multi-throw potion");
        check(Floor(Ask(line,new Point2(0,5),n:0))==0 && Floor(Ask(line,new Point2(0,5),fresh:false))==0,
            "normal and partial pot have no fresh-skirt geometry assumption");
        Bound(Ask(line,new Point2(2,0)),"arbitrary shorter prefix",Throw(.5f),Stir(2));
        foreach (int a in new[]{-175,-91,-45,-12,13,30,135,179})
            Bound(Ask(line,new Point2(5,0).Rotate(a),a),"continuous cone "+a,Throw(),Salt(a),Stir(5));
        Bound(Ask(line,new Point2(10,0).Rotate(43),43,2),"one turn rotates two prepaid paths",
            Throw(),Throw(),Salt(43),Stir(10));
        Bound(Ask(line,east.Rotate(55)+east.Rotate(20)+east,55,3),"throws straddling both turns",
            Throw(),Salt(35),Throw(),Salt(20),Throw(),Stir(18));
        Bound(Ask(line,east.Rotate(-60)+east.Rotate(-30)+east+east,-60,4),"mirrored queue with four throws",
            Throw(),Salt(-30),Throw(),Salt(-30),Throw(),Throw(),Stir(24));
        Bound(Ask(line,east.Rotate(40)+new Point2(3,0).Rotate(-20),-20,2),"signed reversal inside a queue",
            Throw(),Throw(),Salt(40),Stir(6),Salt(-60),Stir(3));
        var pull=new RecipeStep("base:Water","",0,"",new Point2(1,0).Rotate(60),RecipeAction.Pour,travelDistance:2);
        Bound(Ask(line,new Point2(1,0).Rotate(60)+new Point2(8,0).Rotate(20),20,2),
            "one partial pour turns the entire queue",Throw(),Throw(),Salt(60),Stir(3),pull,Stir(8));
        check(SkirtGeometryFloor.SharedTurnGrains(Ask(line,new(0,10),n:2),3,0)>60,
            "a shared turn budget cannot cover a distant lateral target with two upright throws");
        var folded=World(Herb(new Point2[]{default,new(2,0),default,new(2,0),default,new(2,0)}));
        var far=Ask(folded,new(10,0));
        check(Floor(far)>500,"a far target allows little water to help straighten repeated folds");
        Bound(far,"more turning than a half circle",Throw(),Stir(2),Salt(180),Stir(2),Salt(180),
            Stir(2),Salt(180),Stir(2),Salt(180),Stir(2));
        check(Floor(Ask(line,new(0,-5),60))>120,"clockwise path conflicts with counterclockwise final heading");
        Bound(Ask(line,new(0,-5),60),"turn one way, collect the other way",Throw(),Salt(-90),Stir(5),Salt(150));
        var home=new RecipeStep("base:Water","",0,"",default(Point2),RecipeAction.Pour,travelDistance:4);
        Bound(Ask(World(Herb(new Point2[]{default,new(-4,0),new(2,0)})),new(6,0)),"discarded adverse prefix",Throw(),Stir(4),home,Stir(6));
        Bound(Ask(line,new Point2(8,0),n:2),"water resets then rethrow",Throw(),Salt(50),Stir(4),home,Stir(2),Throw(),Stir(6));
        var alt=World(Herb(straight,new[]{new PathSamplingCache(10000,new Point2[]{default,new(0,6)})}));
        Bound(Ask(alt,new Point2(0,5)),"native grind cache differs from default",Throw(),Stir(5));
        var gates=new[]{new VortexDefinition("one",new(2,0),new(2,0),.2f,new(0,7)),
            new VortexDefinition("two",new(1,7),new(1,7),.2f,new(0,18))};
        var jumps=World(Herb(straight),gates);
        var arc=new SolverRoutes.Entry("arc",false,Array.Empty<string>(),"VortexArc,0/7,0,,,0,1.5,,1,0,");
        var resolved=arc.Resolve(Ask(jumps,new(1,18)));
        check(resolved is [{ Action:RecipeAction.VortexArc, IngredientId:"vortex:one",
            ExpectedPosition:null, TravelDistance:1.5f }],"distance-only arc keeps its null feedback marker");
        check(SkirtGeometryFloor.SharedTurnGrains(Ask(jumps,new(0,18),n:2),3,0)==0,
            "shared turn support must not rule out a portal jump");
        Bound(Ask(jumps,new Point2(1,18)),"two free portals in the same raw edge",
            Throw(),Stir(2),Portal("one"),Stir(1),Portal("two"),Stir(1));
        check(Floor(Ask(World(Herb(straight),gates,new PhysicsSettings(.04f,default,
            vortex:new VortexSettings(spiralThetaPower:2))),new(0,5)))==0,"unknown spiral has no assumed contraction");
        var bog=World(Herb(straight),physics:new PhysicsSettings(.04f,default,swampPathDeletion:.4f,
            coldStirArc:.02f,useTriggerUpdates:true),zones:new[]{ZoneShape.Circle(ZoneKind.Swamp,new(2,0),1)});
        var probe=Ask(bog,default);
        check(SkirtGeometryFloor.SharedTurnGrains(Ask(bog,new(0,10),n:2),3,0)==0,
            "shared turn support is disabled for path deletion");
        var mud=new[]{Throw(),Stir(5),collect};
        var end=RecipeReplay.Run(probe,new RecipePlan(1,probe.Target.Id,mud,""));
        check(end.Position.X<5 && end.Position.X>2,"swamp fixture consumes real path");
        Bound(Ask(bog,end.Position),"partly deleted stroke",Throw(),Stir(5));
        var two=new CompoundSpec(new[]{new EffectGoal(Ask(line,new(2,0)).Target,3,.4f),
            new EffectGoal(new EffectTarget("Water/Side","Side","Side",new(0,5),0,EffectDiscovery.Known),2,.4f)});
        check(Floor(Ask(line,default,spec:two))>0,"a secondary pickup is also a necessary position");
        var automatic=new CompoundSpec(two.Goals.Take(1),two.Goals.Skip(1));
        check(Floor(Ask(line,default,spec:automatic))==0,"an open pickup list does not imply a fixed tour");
    }
}
