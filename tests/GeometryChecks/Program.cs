using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using TourStop = PotionCraftInventorySolver.Core.Planning.CompoundPlanner.EffectTour.Stop;
using CoupledStroke = PotionCraftInventorySolver.Core.Planning.CompoundPlanner.EffectTour.CoupledStroke;

// Independent process; no Unity references, save files, deployed DLLs or learned routes.
if (args.Contains("--path-cost"))
{
    var profile=IngredientPathProfile.For(Herb("sample",8,0,native:Enumerable.Range(0,241)
        .Select(i=>new Point2(i/30f,MathF.Sin(i*.079f))).ToArray()),100000);
    int threads=Environment.ProcessorCount;
    ThreadPool.GetMinThreads(out var minThreads,out var io);
    ThreadPool.SetMinThreads(Math.Max(threads,minThreads),io);
    for (int round=0;round<6;round++)
    {
        var fingerprints=new ulong[threads];
        long allocated=GC.GetTotalAllocatedBytes(true);
        var timer=Stopwatch.StartNew();
        Parallel.For(0,threads,lane=>
        {
            ulong digest=0;
            for (int i=0;i<2400;i++)
            {
                var path=profile.AtGrind(((i*1771+lane*73)%65521)/65521f);
                var stop=path.Length*.41f;
                var combined=path.Prefix(stop).Append(path.TailRelative(stop).Rotate(i*.36f));
                digest=unchecked(digest*31+combined.Signature);
            }
            fingerprints[lane]=digest;
        });
        timer.Stop();
        long bytes=GC.GetTotalAllocatedBytes(true)-allocated;
        Console.WriteLine($"{threads} threads {timer.Elapsed.TotalMilliseconds:F2} ms {bytes/(threads*2400)} B/op {fingerprints.Aggregate((x,y)=>x^y):X}");
    }
    return;
}
var passed = 0;
PhantomSkirtChecks.Run(Check);
SkirtFloorChecks.Run(Check);
SkirtCompoundFloorChecks.Run(Check);
SkirtStraightenerChecks.Run(Check);
if (args.Contains("--skirt-quota"))
{
    Console.WriteLine($"PASS {passed} PhantomSkirt checks.");
    return;
}
{
    var data=new Point2[]{default,new(.24f,0),new(.24f,0),new(1,2),new(-.15f,1),new(-.15f,1)};
    var raw=data.ToArray();
    var contour=new Polyline(raw);
    raw[0]=new(900,700);
    Check(contour.Points.SequenceEqual(data),"public contour does not alias the input array");
    int segment = 1;
    foreach (float d in new[]{-1f,0f,.24f,float.BitIncrement(.24f),1.23f,contour.Length,contour.Length+1})
    {
        var at=contour.AtDistance(d);
        Check(contour.Advance(Math.Max(0, d), ref segment).Equals(at), "arc cursor matches binary search including repeated vertices");
        var before=new List<Point2>{data[0]};
        var after=new List<Point2>{default};
        for (int i=1;i<data.Length;i++)
        {
            if (contour.ArcAt(i)<Math.Clamp(d,0,contour.Length)) before.Add(data[i]);
            if (contour.ArcAt(i)>d+1e-6f) after.Add(data[i]-at);
        }
        if (before[^1].DistanceTo(at)>1e-7f) before.Add(at);
        Check(contour.Prefix(d).Points.SequenceEqual(before) && contour.TailRelative(d).Points.SequenceEqual(after),
            "duplicate vertices and a one-ULP cut");
        var moved=after.Select(p=>p.Rotate(-86.7f)).ToArray();
        Check(contour.Prefix(d).Append(contour.TailRelative(d).Rotate(-86.7f)).Points
            .SequenceEqual(before.Concat(moved.Skip(1).Select(p=>before[^1]+p))),"exact rotated suffix join");
    }
}
void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    passed++;
}

{
    // Compare against the original first-seen cell ordering. In particular
    // two equal references at different input indices are distinct entries.
    var gridRandom=new Random(7301);
    float R(float d)=>(float)(gridRandom.NextDouble()*2-1)*d;
    var shapes=Enumerable.Range(0,127).Select(i=>ZoneShape.Circle((ZoneKind)(i%4),
        new(R(10),R(10)),Math.Abs(R(2)))).ToList();
    shapes.Add(ZoneShape.Circle(ZoneKind.Heal,new(-1,1),1));
    shapes.Add(shapes[0]);
    foreach (var sparse in new[]{false,true})
    {
        if (sparse) shapes.Add(ZoneShape.Circle(ZoneKind.Strong,new(40000,-40000),.25f));
        const float cell=.75f;
        int C(float x)=>(int)Math.Floor(x/cell);
        var grid=new SpatialHash(shapes,cell);
        var hits=new List<ZoneShape>();
        var scratch=new HashSet<int>();
        for (int j=0;j<256;j++)
        {
            var query=j switch {
                0=>new Bounds2(0,0,0,0),1=>new Bounds2(-2,-2,0,0),
                2=>new Bounds2(-12,-12,12,12),3=>new Bounds2(39999,-40001,40001,-39999),
                _=>Bounds2.Segment(new(R(12),R(12)),new(R(12),R(12))).Expand(Math.Abs(R(.1f)))
            };
            var reference=new List<ZoneShape>();
            var ids=new HashSet<int>();
            for (int x=C(query.MinX);x<=C(query.MaxX);x++)
            for (int y=C(query.MinY);y<=C(query.MaxY);y++)
            for (int i=0;i<shapes.Count;i++)
            {
                var b=shapes[i].Bounds;
                if (x<C(b.MinX) || x>C(b.MaxX) || y<C(b.MinY) || y>C(b.MaxY)) continue;
                if (ids.Add(i) && b.Overlaps(query)) reference.Add(shapes[i]);
            }
            grid.Query(query,hits,scratch);
            Check(hits.SequenceEqual(reference) && scratch.SetEquals(ids),"grid query preserves cell order and scratch ids");
            grid.Query(query,hits);
            Check(hits.SequenceEqual(reference) && grid.AnyOverlap(query)==(hits.Count!=0),
                "scratch-free collision query and early exit match the full scan");
        }
    }
    var empty=new SpatialHash(Array.Empty<ZoneShape>());
    var stale=new List<ZoneShape>{shapes[0]};
    empty.Query(default,stale);
    Check(stale.Count==0 && !empty.AnyOverlap(default),"empty grid clears previous results");
}

{
    // Start from continuous witnesses. The inverse may find an entirely
    // different pair of grinds, but it must reconstruct the same endpoint.
    var brng=new Random(8719);
    Point2 R2(float n=8)=>new(n*(brng.NextSingle()-.5f),n*(brng.NextSingle()-.5f));
    var axis=new Point2(1,0);
    PourRayTrack Curve(Point2 a,Point2 b)=>PourRayTrack.FromArc(new[]{
        new PourRayTrack.Vertex(a,axis,0),new PourRayTrack.Vertex(b,axis,1)});
    for (int k=0;k<1300;k++)
    {
        var start=R2(130);
        var a=R2();var b=R2();var da=R2();var db=R2();
        if(k%4==0) da=default;
        if(k%5==0) db=new(0,0);
        if(k%6==0) da=db=new(2,-4);
        float u=brng.NextSingle(),v=brng.NextSingle(),keep=.01f+.98f*brng.NextSingle();
        var aim=(start+a+da*u)*keep+b+db*v;
        bool found=Curve(a,a+da).VisitBridge(Curve(b,b+db),start,aim,(x,f,y)=>
            f>=0 && f<=1 && x>=0 && x<=1 && y>=0 && y<=1 &&
            ((start+a+da*x)*f+b+db*y).DistanceTo(aim)<.0001f);
        // With two fixed points a float-rounded witness need not be
        // exactly collinear. Those cases use exact dyadic data below.
        if(da.Length+db.Length>0) Check(found,"continuous water inverse at witness "+k);
    }
    var fixedA=Curve(new(5,2),new(5,2));
    var fixedB=Curve(new(-1,2),new(-1,2));
    Check(fixedA.VisitBridge(fixedB,new(3,2),new(2,3.5f),(_,f,_)=>Math.Abs(f-.375f)<1e-6f),
        "both grinds fixed with a unique interior pour");
    Check(!fixedA.VisitBridge(fixedB,new(3,2),new(3,3.5f),(_,_,_)=>true),
        "x and y cannot use different pour fractions");
    Check(Curve(new(2,1),new(4,3)).VisitBridge(Curve(new(0,1),new(2,3)),new(1,2),new(2,3),
        (x,f,y)=>Math.Abs((3+2*x)*f+2*y-2)<.0001f),"collinear strokes incident on the origin");
    Check(fixedA.VisitBridge(fixedB,new(3,2),new(-1,2),(_,f,_)=>f==0),
        "a complete radial reset is a valid endpoint");
    Check(fixedA.VisitBridge(fixedB,new(3,2),new(7,6),(_,f,_)=>f==1),
        "dry motion remains available");
}

static IngredientDefinition Herb(string id, float x, float y, float min = .1f, bool crystal = false,
    Point2[]? native = null)
{
    var end = new Point2(x, y);
    return new IngredientDefinition(id, id, new[] { new CubicSegment(default, end / 3, end * (2f / 3), end) },
        .08f, min, native ?? new Point2[] { default, end }, isTeleportation: crystal);
}

static SearchRequest Make(IngredientDefinition[] items, Point2 goal, int stock = 1, ZoneShape[]? walls = null,
    RequirementSnapshot[]? rules = null, int tier = 3, float rotation = 0, int salt = 0, bool allowSalt = true,
    Point2 start = default, Point2 origin = default, bool pending = false, VortexDefinition[]? portals = null,
    bool allowVortex = true, PhysicsSettings? settings=null, AuxiliarySaltSettings? extra=null, bool safeOnly=true,
    int sun=0, RainbowCapMode rainbowCap=RainbowCapMode.Avoid)
{
    var target = new EffectTarget("Water/Test", "Test", "Test", goal, rotation, EffectDiscovery.Known);
    var distance = new CurveModel(new[] { new CurveKey(0, .7f), new CurveKey(.015f, .7f), new CurveKey(.4f, 0) });
    var angle = new CurveModel(new[] { new CurveKey(0, .3f), new CurveKey(.25f, .3f), new CurveKey(5, 0) });
    var map = new MapGeometry(3, new Bounds2(-60, -60, 60, 60), walls ?? Array.Empty<ZoneShape>(), vortexes: portals);
    var world = new WorldSnapshot(map, settings ?? new PhysicsSettings(.04f, default), new TierRules(distance, angle, .62f),
        items, origin, 0, 5, new RotationSaltSettings("Sun", "Sun", -1, "Moon", "Moon", 1),extra);
    var inventory = items.Select((m, n) => new InventoryEntry(m.Id, m.Name, "Herb", stock, true, n + 1, priceKnown:true)).ToList();
    if (salt > 0) inventory.Add(new InventoryEntry("Moon", "Moon", "Salt", salt, false, .1, priceKnown:true));
    if (sun > 0) inventory.Add(new InventoryEntry("Sun", "Sun", "Salt", sun, false, .1, priceKnown:true));
    if (extra!=null)
    {
        inventory.Add(new InventoryEntry(extra.LifeId,extra.LifeId,"Salt",100,false,1,priceKnown:true));
        inventory.Add(new InventoryEntry(extra.VoidId,extra.VoidId,"Salt",151,false,.05,priceKnown:true));
    }
    var order = rules == null ? null : new CustomerOrder("q", new[] { "Test" }, rules);
    var brew = new BrewSnapshot(start, 0, 1, 0, 0, "", 0, "", 0, Array.Empty<InventoryEntry>(), Array.Empty<string>(),
        new BrewMotion(pending ? .2f : 0));
    var state = new GameSnapshot(1, SnapshotAvailability.Ready, "", "Water", "Water", order, brew, inventory, new[] { target });
    return new SearchRequest(world, state, target, .4f,
        pending ? new Polyline(new Point2[] { default, new(.2f,0) }) : Polyline.Empty, true, order != null, "fixture",
        allowSalt, allowVortex && portals != null, maxTargetTier: tier, safeOnly: safeOnly, rainbowCap:rainbowCap);
}

{
    var fixture=Make(new[]{Herb("line",5,0)},new(3,0),tier:1,
        walls:new[]{ZoneShape.Circle(ZoneKind.Strong,new(3,0),.71f)});
    var w=fixture.World;
    var memo=new CompoundPlanner.EffectTour.MotionCache(w,false,128);
    var item=new CompoundPlanner.EffectTour.Material(fixture.Snapshot.Inventory.First(),w.Ingredients.First());
    var machine=new BrewingSimulator(w.Map,w.Physics,useAtlas:false);
    var full=item.Profile.AtGrind(1);
    var step=new TourStop(default,1);
    var firstUnit=new Polyline.StrokeView(full,1);
    var a=memo.Stir(machine,step,item,firstUnit,1,1,out bool cold);
    var b=memo.Stir(machine,step,item,firstUnit,1,1,out bool motionHit);
    Check(!cold && motionHit && a.Success && a.Equals(b),"only identical deterministic stirs reuse a result");
    float otherCut=MathF.BitIncrement(1);
    memo.Stir(machine,step,item,new Polyline.StrokeView(full,otherCut),1,otherCut,out bool cutHit);
    memo.Stir(machine,new TourStop(default,.99f),item,firstUnit,1,1,out bool hpHit);
    memo.Stir(machine,new TourStop(new(.001f,0),1),item,firstUnit,1,1,out bool movedHit);
    memo.Stir(machine,new TourStop(default,1,angle:.01f),item,firstUnit,1,1,out bool angleHit);
    memo.Stir(machine,step,item,new Polyline.StrokeView(item.Profile.AtGrind(.98f),1),.98f,1,out bool grindHit);
    Check(!cutHit && !hpHit && !movedHit && !angleHit && !grindHit,
        "position, health, angle, grind and a one-ULP travel change are separate motions");
    var parallelCheck=Parallel.For(0,1200,new ParallelOptions{MaxDegreeOfParallelism=6},i=>
    {
        var sim=new BrewingSimulator(w.Map,w.Physics,useAtlas:false);
        var at=new TourStop(new((i%7)*.01f,(i%9)*.105f),1-(i%3)*.3f);
        float cut=i%2==0 ? 0 : 1;
        var stroke=cut==0 ? new Polyline.StrokeView(full) : new Polyline.StrokeView(full,cut);
        var step1=memo.Stir(sim,at,item,stroke,1,cut,out _);
        var step2=RecipeReplay.Stir(w.Physics,sim,at.At,cut==0?full:full.Prefix(cut),at.Angle,at.Health,null);
        if(!step1.Equals(step2)) throw new Exception("cross-worker motion mismatch");
    });
    Check(parallelCheck.IsCompleted,"parallel nominal motions preserve wall collisions and health");

    var winding=new Polyline(new Point2[] {default,new(0,0),new(1.7f,.1f),new(1.7f,.1f),
        new(2.56f,-.16f),new(4.13f,-.52f),new(4.13f,-.52f),new(2,0),new(-.1f,-.8f)});
    foreach(var path in new[]{winding,full,winding.Rotate(81.7f),Polyline.Empty})
    {
        var stops=Enumerable.Range(0,path.Points.Count).SelectMany(j=>new[]{
            MathF.BitDecrement(path.ArcAt(j)),path.ArcAt(j),MathF.BitIncrement(path.ArcAt(j))})
            .Concat(Enumerable.Range(1,150).Select(j=>path.Length*(j*.00663f)));
        foreach(var d in stops)
        {
            var copy=path.Prefix(d);
            var view=new Polyline.StrokeView(path,d);
            Check(view.Length==copy.Length && view.Bounds.Equals(copy.Bounds) &&
                view.Count==copy.Points.Count && view.End.Equals(copy.End),"cold prefix view matches the clipped polyline");
            int cursor=1,sourceCursor=1;
            for(int n=0;n<=25;n++)
            {
                float x=copy.Length*(n/25f);
                if(!view.Advance(x,ref cursor).Equals(copy.Advance(x,ref sourceCursor)))
                    throw new Exception("virtual clipped vertex changed the cold stirring arc");
            }
            var direct=RecipeReplay.Stir(w.Physics,machine,default,copy,0,.96f,null);
            var sliced=RecipeReplay.Stir(w.Physics,machine,default,view,0,.96f,null);
            Check(direct.Equals(sliced),"clipping a stroke preserves collision verdict, endpoint and reserve");
        }
    }
}

{
    var fixture=Make(new[]{Herb("long",6,0)},new(2.3f,0),tier:1,stock:1);
    var g1=new EffectGoal(fixture.Target,1,.4f);
    var g2=new EffectGoal(new EffectTarget("Water/end","end","end",new(4.3f,0),0,EffectDiscovery.Known),1,.4f);
    var req=new SearchRequest(fixture.World,fixture.Snapshot,fixture.Target,.4f,Polyline.Empty,true,false,
        "edge",maxTargetTier:1,compound:new CompoundSpec(new[]{g1,g2},fixedOrder:true));
    var edgeLine=new Polyline(new Point2[]{default,new(6,0)});
    float crossing=0;
    Check(CompoundPlanner.FirstStroke(req.World,g1,default,0,edgeLine,6,d=>{crossing=d;return true;}) &&
        Math.Abs(crossing-1.93f)<.0002f,"first grade I contact inside a long edge");
    Check(!CompoundPlanner.FirstStroke(req.World,new EffectGoal(fixture.Target,2,.4f),default,0,edgeLine,6,_=>true),
        "first contact cannot collect tier II");
    Check(CompoundPlanner.FirstPour(req.World,g1,new(5,0),0,4,out var edge,out _) &&
        Math.Abs(edge.X-2.67f)<.0002f,"inward water hits the far rim first");
    RecipeStep MarkAt(EffectGoal g,float x)=>new RecipeStep("effect:"+g.Target.EffectId,"",0,"",new(x,0),
        RecipeAction.Collect,amount:1);
    Check(CompoundPlanner.FirstStroke(req.World,g2,new(crossing,0),0,edgeLine,6-crossing,
        d=>Math.Abs(d-2)<.0002f),"the next collection uses the unused stroke after the first contact");
    var queueFixture=Make(new[]{Herb("A",3,0),Herb("B",3,0)},new(2.3f,0),tier:1);
    var twoQueued=new SearchRequest(queueFixture.World,queueFixture.Snapshot,queueFixture.Target,.4f,Polyline.Empty,true,false,
        "queued",maxTargetTier:1,compound:new CompoundSpec(new[]{new EffectGoal(queueFixture.Target,1,.4f),g2},fixedOrder:true));
    var queuePlan=new RecipePlan(1,queueFixture.Target.Id,new[]{
        new RecipeStep("A","A",1,"",new(0,0),queueOnly:true),
        new RecipeStep("B","B",1,"",new(0,0),queueOnly:true),
        new RecipeStep("","",0,"",new(2,0),RecipeAction.Stir,travelDistance:2,stirToEnd:false),MarkAt(g1,2),
        new RecipeStep("","",0,"",new(4,0),RecipeAction.Stir,travelDistance:2,stirToEnd:false),MarkAt(g2,4)
    },"",1);
    var queueTrace=new List<RecipeStep>();
    Check(RecipeReplay.Run(twoQueued,queuePlan,trace:queueTrace,correctFinalPour:false).Success &&
        queueTrace.Count(s=>s.QueueOnly)==2 &&
        queueTrace.Where(s=>s.Action==RecipeAction.Collect).Select(s=>s.ExpectedRemainingPathLength)
            .SequenceEqual(new float?[]{4,2}),"two queued ingredients retain their order and unused remainder");
}

{
    var fixture=Make(new[]{Herb("east",2,0),Herb("west",-1,0),Herb("north",0,2),Herb("south",0,-1),
        Herb("long",8,0)},new(8.35f,0),stock:7,tier:1);
    var goals=new[]{new EffectGoal(fixture.Target,1,.4f),new EffectGoal(
        new EffectTarget("Water/last","last","last",new(10.35f,0),0,EffectDiscovery.Known),1,.4f)};
    var ask=new SearchRequest(fixture.World,fixture.Snapshot,fixture.Target,.4f,Polyline.Empty,true,false,
        "two-sided",maxTargetTier:1,compound:new CompoundSpec(goals));
    var baseline=new[]{new RecipeStep("long","",1,"",new(8,0),travelDistance:8,expectedRemainingPathLength:0),
        new RecipeStep("effect:Test","",0,"",new(8,0),RecipeAction.Collect,expectedRemainingPathLength:0),
        new RecipeStep("east","",1,"",new(10,0),travelDistance:2,expectedRemainingPathLength:0),
        new RecipeStep("effect:last","",0,"",new(10,0),RecipeAction.Collect,expectedRemainingPathLength:0)};
    var ledger=new MaterialCostLedger(ask.Snapshot);
    var plan=new RecipePlan(1,ask.Target.Id,baseline,"",1,materialCost:ledger.Estimate(baseline));
    Check(RecipeReplay.Run(ask,plan).Success,"two-sided baseline");
    var cache=new CompoundPlanner.EffectTour.StrokeFailures();
    cache.Remember(baseline,1);
    var changed=(RecipeStep[])baseline.Clone();
    changed[2]=baseline[0];
    Check(cache.Contains(changed) && cache.FailedLength(changed)==1,
        "a later ingredient cannot fix a failed cold prefix");
    changed[0]=new RecipeStep("long","",MathF.BitDecrement(1),"",new(8,0),travelDistance:8,expectedRemainingPathLength:0);
    Check(!cache.Contains(changed),"one ULP of grinding cannot reuse a negative prefix");
    var signature=CompoundPlanner.EffectTour.Routes.Key(baseline);
    Check(signature==CompoundPlanner.EffectTour.Routes.Key(changed)
        && signature!=CompoundPlanner.EffectTour.Routes.Key(baseline.Reverse())
        && signature!=CompoundPlanner.EffectTour.Routes.Key(baseline.Append(
            new RecipeStep("vortex:x","",0,"",default,RecipeAction.Vortex))),
        "route topology ignores small controls and distinguishes order and crossings");
}

{
    // Use a complete synthetic tour for safety and remaining-path checks.
    var gates=Enumerable.Range(0,3).Select(i=>new VortexDefinition("g"+i,
        new(4+i*10,0),new(4+i*10,0),.5f,new(10+i*10,0),
        new Polyline(new Point2[]{default,new(6,0)}))).ToArray();
    var sample=Make(new[]{Herb("move",2,0)},new(2.35f,0),stock:7,tier:1,portals:gates);
    var goals=Enumerable.Range(0,4).Select(i=>new EffectGoal(i==0 ? sample.Target :
        new EffectTarget("Water/e"+i,"e"+i,"e"+i,new(2.35f+i*10,0),0,EffectDiscovery.Known),1,.4f)).ToArray();
    var ask=new SearchRequest(sample.World,sample.Snapshot,sample.Target,.4f,Polyline.Empty,true,false,
        "network",allowVortex:true,maxTargetTier:1,compound:new CompoundSpec(goals));
    var parallel=new ParallelOptions{MaxDegreeOfParallelism=4};
    var actions=new List<RecipeStep>();
    for (int i=0;i<goals.Length;i++)
    {
        var at=new Point2(10*i+2,0);
        actions.Add(new RecipeStep("move","",1,"",at,travelDistance:2));
        actions.Add(new RecipeStep("effect:"+goals[i].Target.EffectId,"",0,"",at,RecipeAction.Collect,amount:1));
        if (i==goals.Length-1) break;
        actions.Add(new RecipeStep("move","",1,"",gates[i].EntryCenter,travelDistance:2));
        actions.Add(new RecipeStep("vortex:g"+i,"",0,"",gates[i].ExitCenter,RecipeAction.Vortex,targetHeat:.45f));
    }
    var answer=new RecipePlan(1,ask.Target.Id,actions,"",1);
    Check(RecipeReplay.Run(ask,answer,correctFinalPour:false).Success,"four collections across three gates");
    foreach (int cycle in new[]{6,8})
        for (int i=32;i<32+cycle;i++)
            Check(ReachabilitySearch.MixedTiming(i,32,cycle)!=ReachabilitySearch.MixedTiming(i+cycle,32,cycle),
                "each fast spoon frequency exercises both orders of the cooling tick");
    float CheckHealth(ParallelOptions? opts)
    {
        float health=-1;
        var sim=new BrewingSimulator(ask.World.Map,ask.World.Physics,allowVortex:true,useAtlas:false);
        Check(ReachabilitySearch.ToleratesDrift(ask,answer!,()=>false,sim,parallel:opts,
            minimum:m=>health=m),"portal network replay tolerance");
        return health;
    }
    Check(CheckHealth(null)==CheckHealth(parallel),"parallel and serial perturbations agree");
    var duplicate=answer!.Steps.ToArray();
    var failures=new CompoundPlanner.EffectTour.Cache().Failures;
    failures.Add(duplicate);
    var changed=duplicate.ToArray();
    var original=changed[0];
    changed[0]=new RecipeStep(original.IngredientId,original.Name,original.GrindFraction-.00001f,
        original.Instruction,original.ExpectedPosition,travelDistance:original.TravelDistance);
    Check(failures.Contains(duplicate.ToArray()) && !failures.Contains(changed),
        "a nearby grind is not an identical rejected recipe");
    // Replace seven separate throws with one continuous path, split by three teleports.
    var longSample=Make(new[]{Herb("long",14,0)},new(2.35f,0),stock:1,tier:1,portals:gates);
    var carried=new SearchRequest(longSample.World,longSample.Snapshot,longSample.Target,.4f,
        Polyline.Empty,true,false,"active-queue",allowVortex:true,maxTargetTier:1,compound:new CompoundSpec(goals));
    var controls=answer.Steps.Select((s,i)=>s.Action!=RecipeAction.Ingredient ? s :
        new RecipeStep(i==0?"long":"","",i==0?1:0,"",s.ExpectedPosition,
            i==0?RecipeAction.Ingredient:RecipeAction.Stir,travelDistance:2,
            stirToEnd:i==answer.Steps.Count-2)).ToArray();
    var networkQueue=new RecipePlan(1,carried.Target.Id,controls,"",1);
    var carryTrace=new List<RecipeStep>();
    Check(RecipeReplay.Run(carried,networkQueue,trace:carryTrace,correctFinalPour:false).Success &&
        carryTrace.Where(s=>s.Action==RecipeAction.Vortex).Select(s=>s.ExpectedRemainingPathLength)
            .SequenceEqual(new float?[]{10,6,2}),"one paid path survives each teleport");
    // Solve, not just replay, the same three jumps with one purchase.
    // There are no intervening goals to make the next search leg restart.
    var farCase=Make(new[]{Herb("long",14,0)},new(32.35f,0),stock:1,tier:1,portals:gates);
    var farGoals=new[]{new EffectGoal(farCase.Target,1,.4f)};
    var farAsk=new SearchRequest(farCase.World,farCase.Snapshot,farCase.Target,.4f,Polyline.Empty,true,false,
        "carry-one",allowVortex:true,maxTargetTier:1,compound:new CompoundSpec(farGoals));
    var farCache=new CompoundPlanner.EffectTour.Cache();
    var farSearch=new CompoundPlanner.EffectTour(farAsk,new SearchOptions(2,maxIngredients:1,workers:1),
        new OrderConstraints(null,false),default,farCache);
    farCache.Prices=CompoundPlanner.EffectTour.Corridors.Build(farSearch,farGoals,parallel,()=>false);
    bool farHit=false;
    var farStats=new SearchDiagnostics();
    int farChecks=0;
    farSearch.Run(new(){farGoals},1,parallel,()=>farHit || ++farChecks>20000,()=>2,steps=>
    {
        var trial=new RecipePlan(1,farAsk.Target.Id,steps,"",1);
        return farHit=trial.IngredientCount==1 && steps.Count(s=>s.Action==RecipeAction.Vortex)==3 &&
            RecipeReplay.Run(farAsk,trial,correctFinalPour:false).Success;
    },farStats);
    Check(farHit,"follow a single unspent path through three jumps before collecting");
    // Two water-only transfers must leave the same unfinished herb on
    // the spoon. The detour back to the first exit is a zero-cost cycle.
    static VortexDefinition Pipe(string id,Point2 entry,Point2 exit) =>
        new(id,entry,entry,.5f,exit,new Polyline(new Point2[]{default,exit-entry}));
    var pipes=new[]{
        Pipe("north",new(4,0),new(0,16)),Pipe("back",new(0,13),new(0,16)),
        Pipe("west",new(0,8),new(-20,0)),Pipe("east",new(-12,0),new(12,20))
    };
    var relay=Make(new[]{Herb("only",8,0)},new(16.35f,20),stock:1,tier:1,portals:pipes);
    var relayGoals=new[]{new EffectGoal(relay.Target,1,.4f)};
    var relayAsk=new SearchRequest(relay.World,relay.Snapshot,relay.Target,.4f,Polyline.Empty,true,false,
        "water-relay",allowVortex:true,maxTargetTier:1,compound:new CompoundSpec(relayGoals));
    var relayCache=new CompoundPlanner.EffectTour.Cache();
    var relaySearch=new CompoundPlanner.EffectTour(relayAsk,new SearchOptions(2,maxIngredients:1,workers:1),
        new OrderConstraints(null,false),default,relayCache);
    relayCache.Prices=CompoundPlanner.EffectTour.Corridors.Build(relaySearch,relayGoals,parallel,()=>false);
    var relayStats=new SearchDiagnostics();
    bool relayHit=false;
    int calls=0;
    relaySearch.Run(new(){relayGoals},1,parallel,()=>relayHit || ++calls>=20000,()=>2,steps=>
    {
        var plan=new RecipePlan(1,relayAsk.Target.Id,steps,"",1);
        var hops=steps.Where(s=>s.Action==RecipeAction.Vortex).ToArray();
        return relayHit=plan.IngredientCount==1 && hops.Length==3 &&
            steps.Count(s=>s.Action==RecipeAction.Pour)==2 && hops[0].ExpectedRemainingPathLength>3.9f &&
            hops.All(s=>s.ExpectedRemainingPathLength==hops[0].ExpectedRemainingPathLength) &&
            RecipeReplay.Run(relayAsk,plan,correctFinalPour:false).Success;
    },relayStats);
    Check(relayHit && calls<20000,"two consecutive water-only transfers preserve the entire paid curve and reject cycles");
    // The cheapest solution arrives four paid layers after the first.
    var cheapStock=Enumerable.Range(0,8).Select(n=>Herb("span"+n,n==0?2:n==7?10:-1,0)).ToArray();
    var cheap=Make(cheapStock,new(10.35f,0),stock:8,tier:1);
    var cheapGoals=new[]{new EffectGoal(cheap.Target,1,.4f)};
    var cheapAsk=new SearchRequest(cheap.World,cheap.Snapshot,cheap.Target,.4f,Polyline.Empty,true,false,
        "cheaper-later",maxTargetTier:1,compound:new CompoundSpec(cheapGoals));
    var cheapCache=new CompoundPlanner.EffectTour.Cache();
    var cheapSearch=new CompoundPlanner.EffectTour(cheapAsk,new SearchOptions(2,maxIngredients:7,workers:1),
        new OrderConstraints(null,false),default,cheapCache);
    cheapCache.Prices=CompoundPlanner.EffectTour.Corridors.Build(cheapSearch,cheapGoals,parallel,()=>false);
    var cheapStats=new SearchDiagnostics();
    RecipeStep[]? least=null;
    var ledger=new MaterialCostLedger(cheapAsk.Snapshot);
    double bestCost=12;
    int cheapChecks=0;
    cheapSearch.Run(new(){cheapGoals},1,parallel,()=>++cheapChecks>20000 || bestCost<=5,()=>bestCost,steps=>
    {
        double price=ledger.Estimate(steps).Added;
        if (price>=bestCost) return false;
        bestCost=price;
        least=steps;
        return true;
    },cheapStats);
    Check(least!=null && least.Count(s=>s.Action==RecipeAction.Ingredient)==5 &&
        least.Where(s=>s.Action==RecipeAction.Ingredient).All(s=>s.IngredientId=="span0"),
        "finding a costly one-step solution does not terminate the five-step approach");
}

{
    static IngredientCostField Backward(SearchRequest req) => new(req,
        req.World.Ingredients.Select(h=>IngredientPathProfile.For(h,99)).ToArray(),
        new MaterialCostLedger(req.Snapshot),.008f,()=>false);
    // Control cases use artificial materials, no actions from any solution.
    var straight=Herb("line",6,0);
    var dearerLine=Herb("line2",6,0);
    var here=new Point2(.3f,.3f);
    var drawGoal=here+new Point2(6,0);
    var open=Backward(Make([straight,dearerLine],drawGoal,origin:here));
    Check(open.Guide(here,false).Herb?.Definition.Id=="line" && open.Cost(here)<2.1f,
        "reverse price selects cheaper of two equal ingredient paths");
    Check(open.Cost(here+new Point2(12,0))<open.Cost(here),
        "inward water is cheaper than the opposite paid displacement");
    var wall=Backward(Make([straight,dearerLine],drawGoal,origin:here,
        walls:[ZoneShape.Circle(ZoneKind.Excluded,new Point2(3.3f,.3f),1.55f)]));
    Check(wall.Cost(here)>open.Cost(here)+1 && !float.IsFinite(wall.Cost(new Point2(3.3f,.3f))),
        "reverse price checks the interior of a path across a forbidden wall");
    var paid=Backward(Make([],drawGoal,origin:here));
    var via=Backward(Make([],drawGoal,origin:here,portals:[new VortexDefinition("link",here,here,1.3f,drawGoal)]));
    Check(via.Cost(here)+3<paid.Cost(here) && via.Guide(here,false).Move==IngredientCostField.Kind.Portal,
        "reverse propagation across a portal stops at the entry region");
}
{
    // Arbitrary interior pour, with no sample exactly at the solution.
    var elbow=new Polyline(new Point2[]{ default,new(4,0),new(4,4) });
    var goal=new Point2(2.31f,2.55f);
    Check(FreeMotionAtlas.TryDraw(elbow,default,default,7.5f,goal,out var t,out var pour)
        && t>4 && t<7.5f,"invert a continuous draw before a partial stop");
    var at=elbow.AtDistance(t);
    Check((elbow.AtDistance(7.5f)-at*(pour/at.Length)).DistanceTo(goal)<.00001f,
        "replay of the analytic water witness");
    Check(!FreeMotionAtlas.TryDraw(elbow,default,default,8,new(3,2),out _,out _),
        "outside the filled triangle");
    // Generate witnesses in forward order, then give only the start, gate,
    // exit and goal to the inverse solver. It may find a different witness.
    {
        var rngChord=new Random(1729);
        float Unit() => (float)rngChord.NextDouble();
        for (int k=0;k<260;k++)
        {
            bool first=k%2==0;
            var origin=k%7==0 ? default : new Point2(-8+Unit()*11,Unit()*10);
            var landing=new Point2(2+Unit()*9,2+Unit()*10);
            var curve=new Polyline(new Point2[]{default,new(2,Unit()),new(-1,3),new(3,1),new(1,5)});
            var startArc=.2f+Unit()*(curve.Length-1);
            var endArc=k%3==0 ? curve.Length : startArc+.2f+Unit()*(curve.Length-startArc-.2f);
            var pre=k%7==0 ? 1 : .2f+.76f*Unit();
            var post=.35f+.63f*Unit();
            var gatePos=origin*pre+curve.AtDistance(startArc);
            var disp=curve.AtDistance(endArc)-curve.AtDistance(startArc);
            var rayEnd=first ? landing*post+disp : (landing+disp)*post;
            var minimum=k%3==0 ? endArc : endArc*.5f;
            Check(PortalChord.Visit(curve,origin,gatePos,.35f,landing,rayEnd,minimum,first,
                (u,v,before,after)=>
                {
                    var arc=curve.AtDistance(v)-curve.AtDistance(u);
                    var final=first ? landing*after+arc : (landing+arc)*after;
                    return u>=.0149f && v>=u+.0149f && v>=minimum-.0001f &&
                        before>=0 && before<=1 && after>=0 && after<=1 &&
                        (origin*before+curve.AtDistance(u)).DistanceTo(gatePos)<=.3501f &&
                        final.DistanceTo(rayEnd)<.0002f;
                },()=>false),"two water controls across a portal "+k);
        }
        var direct=new Polyline(new Point2[]{default,new(5,0)});
        Check(PortalChord.Visit(direct,default,new(2,0),.2f,new(5,0),new(7,0),5,false,
            (u,v,pre,post)=>Math.Abs((5+v-u)*post-7)<.0001f,()=>false),"parallel portal ray");
        Check(!PortalChord.Visit(direct,default,new(4,0),.2f,new(5,0),new(9,0),0,false,
            (_,_,_,_)=>true,()=>false),"the stroke cannot be spent twice");
    }
    // Independent witnesses on both halves of the water chord, including
    // a central chord, another winding and a translated origin.
    var axisHome=new Point2(-1,2);
    var hub=new Point2(7,2);
    var pump=new VortexDefinition("pump",hub,hub,2,default);
    int witnesses=0;
    foreach (var chordHeight in new[]{-1.3f,0,1.3f})
    foreach (var n in new[]{2.5f,3.36f,4.99f,5.54f})
    foreach (var theta in new[]{.5f,2.3f,6.8f})
    {
        var origin=axisHome+new Point2(12,chordHeight);
        var pivot=origin+(axisHome-origin)*(n/origin.DistanceTo(axisHome));
        if (pivot.DistanceTo(hub)>1.98f || !ReachabilitySearch.PredictArc(
            VortexSettings.Default,pivot,pump,theta,out var orbitAim,out float turn)) continue;
        witnesses++;
        Check(CompoundPlanner.EffectTour.InverseOrbit(VortexSettings.Default,pump,origin,axisHome,default,2,orbitAim,
            (water,spin)=>Math.Abs(water-n)<.002f && Math.Abs(spin-turn)<.005f),
            "inverse spiral recovers the original pull and arc");
    }
    Check(witnesses>=20 && !CompoundPlanner.EffectTour.InverseOrbit(VortexSettings.Default,pump,
        new(11,2),axisHome,default,2,new(10,2),(_,_)=>true),"outside the spiral cannot be reached");
    Check(!CompoundPlanner.EffectTour.InverseOrbit(VortexSettings.Default,pump,new(10,5),new(0,5),
        default,2,hub+new Point2(.4f,0),(_,_)=>true),"water chord misses the vortex");
    var miss=WaterEnvelope.NearestDraw(elbow,default,default,new(3,2),out float arc,out float draw);
    Check(Math.Abs(miss-MathF.Sqrt(.5f))<.00001f && Math.Abs(arc-8)<.00001f &&
        Math.Abs(draw-1.5f*MathF.Sqrt(2))<.00001f,"project to an edge of the one-pour region");
    var radial=new Polyline(new Point2[]{default,new(3,0),new(3,0),new(1,0)});
    Check(WaterEnvelope.NearestDraw(radial,new(-1,1),new(-1,1),new(-2,1),out _,out var length)<.00001f &&
        Math.Abs(length-2)<.00001f,"collinear and repeated points");
    // The segment never touches the effect and neither endpoint's
    // inward ray crosses it. Both chord crossings are interior controls.
    var vertical=new Polyline(new Point2[]{default,new(0,6)});
    var startRing=new Point2(10,-4);
    var homeRing=new Point2(2,-1);
    var seekRing=new Point2(7,-1);
    Check(WaterEnvelope.PullThrough(vertical,startRing,homeRing,seekRing,.4f,.02f,
            (at,rest)=>(at+rest).DistanceTo(new(6.6f,2)),out var cursorRing,out var pullRing) &&
        Math.Abs(cursorRing-3)<.0001f && Math.Abs(pullRing-3.4f)<.0001f,
        "clip an interior water chord and carry the remainder beyond collection");
    Check(WaterEnvelope.PullThrough(vertical,startRing,homeRing,seekRing,.4f,.02f,
            null,out cursorRing,out pullRing) && Math.Abs(pullRing-2.6f)<.0001f,
        "both ends of a radial collection chord can be useful");
    for (int degrees = 0; degrees < 360; degrees += 15)
    {
        Check(WaterEnvelope.PullThrough(vertical.Rotate(degrees), startRing.Rotate(degrees),
            homeRing.Rotate(degrees), seekRing.Rotate(degrees), .4f, .02f, null, out cursorRing, out pullRing)
            && Math.Abs(cursorRing - 3) < .001f && Math.Abs(pullRing - 2.6f) < .001f,
            "bounding box retains interior water contacts in every direction");
    }
    Check(!WaterEnvelope.PullThrough(vertical,startRing,homeRing,seekRing,.4f,5,
            null,out _,out _) && !WaterEnvelope.PullThrough(vertical,startRing,homeRing,
            new(15,-1),.4f,.02f,null,out _,out _),
        "a displaced origin, insufficient grind and an outward pull are respected");
    foreach (bool early in new[]{true,false})
    {
        var comeFrom=new Point2(12,-1);
        var expectAt=new Point2(6,3);
        bool ok=WaterEnvelope.BetweenRays(vertical,comeFrom,homeRing,expectAt,0,early,
            out float pre,out float sRay,out float post);
        var first=comeFrom+new Point2(-pre,0)+vertical.AtDistance(sRay);
        var dist=(homeRing-first).Length;
        Check(ok && pre>0 && post>0 && sRay>4 && sRay<6 &&
            (first+(homeRing-first)*(post/dist)).DistanceTo(expectAt)<.00001f,
            "two continuous pours meet at an interior cursor with the tail intact");
    }
    Check(!WaterEnvelope.BetweenRays(vertical,new(12,-1),homeRing,new(6,7),0,true,out _,out _,out _) &&
        !WaterEnvelope.BetweenRays(vertical,new(12,-1),homeRing,new(6,-1),0,true,out _,out _,out _),
        "reverse pour interval rejects outward pulls and handles parallel rays");
    var randomDraw=new Random(493);
    bool reconstructed=true;
    for(int i=0;i<512;i++)
    {
        Point2 Any()=>new(40*randomDraw.NextSingle()-20,40*randomDraw.NextSingle()-20);
        var path=new Polyline(new Point2[]{default,Any(),Any(),Any()});
        var start=Any();var home=Any();
        var cursor=randomDraw.NextSingle()*path.Length;
        var target=start+path.End-(start+path.AtDistance(cursor)-home)*randomDraw.NextSingle();
        var error=WaterEnvelope.NearestDraw(path,start,home,target,out var s,out var d);
        var radius=start+path.AtDistance(s)-home;
        var end=start+path.End-radius*(d/Math.Max(1e-8f,radius.Length));
        reconstructed&=error<.0001f && end.DistanceTo(target)<.0002f && d>=0 && d<=radius.Length+.0001f;
    }
    Check(reconstructed,"recover a physical single pour from 512 arbitrary translated trajectories");
    var petals=new Polyline(new Point2[]{default,new(4,0),default,new(0,4),new(0,2)});
    var petalsHull=new WaterEnvelope(petals);
    var wanted=new Point2(-1,1);
    Check(!FreeMotionAtlas.TryDraw(petals,default,default,petals.Length,wanted,out _,out _),
        "single draw cannot span disconnected material lobes");
    Check(petalsHull.Pair(default,default,wanted,out float firstArc,out float f1,out float secondArc,out float f2)
        && firstArc<secondArc && (petals.End-petals.AtDistance(firstArc)*(f1*(1-f2))-
            petals.AtDistance(secondArc)*f2).DistanceTo(wanted)<1e-5f,
        "two pours reconstruct a point in the filled hull between lobes");
    Check(!petalsHull.Pair(default,default,new(-3,-1),out _,out _,out _,out _),
        "a bounding rectangle cannot replace the water envelope");
    var h=FreeMotionAtlas.Support(elbow,new(5,0),new(1,0),6.7f,new(1,0),out var support);
    Check(Math.Abs(h-9)<.0001f && support.DistanceTo(new(9,2.7f))<.0001f,
        "same material, different start, fractional progress");
    Check(FreeMotionAtlas.Support(elbow,default,default,8,new(-1,1),out var north)==4 &&
        north.DistanceTo(new(0,4))<.0001f,"a complete draw at the corner suppresses the first edge");

    var gate=new VortexDefinition("arc",new(8,0),new(8,0),1.6f,new(30,5));
    var atlas=Make(Array.Empty<IngredientDefinition>(),default,portals:new[]{gate}).World.Motion;
    var other=Make(Array.Empty<IngredientDefinition>(),default,origin:new(16,0),portals:new[]{gate}).World.Motion;
    var a=atlas.Field(gate); var b=other.Field(gate);
    Check(a.CanTeleport && a.FreeCells>1 && a.ReachableCells>=a.FreeCells,
        "heat/water closure has a recurrent component and a separate flight");
    Check(a.Patches().Any(p=>a.At(p.point)!=b.At(p.point)) &&
        a.Patches().All(p=>a.At(p.point)==b.At(gate.EntryCenter*2-p.point)),
        "moving the base changes the accessible sector and rotates the field");
    var closedCore=Make(Array.Empty<IngredientDefinition>(),default,portals:new[]{gate},
        walls:new[]{ZoneShape.Circle(ZoneKind.Excluded,new(8,0),.45f)}).World.Motion;
    Check(closedCore.Field(gate).At(new(8,0))==VortexAccess.DeadEnd && !closedCore.Field(gate).CanTeleport &&
        !closedCore.Field(gate).CanLeave(new(8,0)),"entrance graph keeps an excluded hole");
    Check(closedCore.Trace(new(12,0),null)<4 && atlas.Trace(new(12,0),null)==12,
        "inward potential stops at the wall");
    Check(other.Pour(new(12,0),30,2,out float angle).DistanceTo(new(14,0))<1e-5 && Math.Abs(angle+10)<1e-5,
        "projected water and partial rotation use the actual base");
    Check(atlas.Closest(new(12,0),new(20,2)).DistanceTo(new(12,0))<1e-6,
        "no free outward motion");
    var suffix=new Polyline(new Point2[]{default,new(-14,0),new(-4,0)});
    Check(a.TrySuffix(suffix,0,0,new(17,0),out var lo,out var hi) && hi>lo && lo>10 &&
        a.CanLeave(new Point2(17,0)-suffix.End+suffix.AtDistance(.5f*(lo+hi))),
        "continuous exit interval after discarding a long reverse leg");
    Check(!a.TrySuffix(suffix,hi,90,new(17,0),out _,out _),
        "the cursor and the rotated paid tail remain coupled");
    var windows=new List<(float x,float y)>();
    var wave=new Polyline(new Point2[]{default,new(12,0),default,new(12,0)});
    Check(a.TrySuffix(wave,0,0,new(14,0),out var begin,out var finish,
        (x,y)=>windows.Add((x,y))) && windows.Count==3 && windows[0].y<windows[1].x &&
        windows[1].y<windows[2].x && finish>begin,
        "the same vortex can accept disjoint continuous suffix windows without filling the gaps");
    Check(atlas.WaterEdges(()=>true)==null,"cancellation does not publish an incomplete fan");
    Check(typeof(SearchRequest).Assembly.GetTypes().All(t=>t.Name!="RecipeRouteLibrary" && t.Name!="LearnedRouteStore"),
        "no stored recipe transport in the solver assembly");
}
{
    var normal = new StructureBudget(0);
    var pairEast = IngredientPathProfile.For(Herb("east",10,0),1);
    var pairNorth = IngredientPathProfile.For(Herb("north",0,10),1);
    var delta = new Point2(6.177f,3.24f);
    var northEnd = pairNorth.EndAtGrind(ReachabilitySearch.Project(pairNorth,delta));
    var firstGrind = ReachabilitySearch.Project(pairEast,delta - northEnd);
    Check((pairEast.EndAtGrind(firstGrind) + northEnd).DistanceTo(delta) < .001f &&
        ReachabilitySearch.Project(pairNorth,new(0,.1f)) < .0001f &&
        ReachabilitySearch.Project(pairEast,new(11,5)) > .9999f,
        "inverse placement of a second stroke respects continuous grind and both bounds");
    var plateau = new StructureBudget(4);
    var productive = new StructureBudget(4, productive:true);
    Check(new[]{normal,plateau,productive}.All(x => x.Explore > .5 && x.Explore < x.Rebuild &&
            x.Rebuild < x.Polish && x.Polish < 1) && plateau.Explore == normal.Explore &&
            plateau.Rebuild > normal.Rebuild && productive.Explore > plateau.Explore,
        "expanded rebuild slice on plateaus, retain a productive scout and time for verification");
    Check(CooperativeSearchEngine.CorridorShare(0)==0 &&
        CooperativeSearchEngine.CorridorShare(3)<CooperativeSearchEngine.CorridorShare(8) &&
        CooperativeSearchEngine.CorridorShare(8)<CooperativeSearchEngine.CorridorShare(20) &&
        CooperativeSearchEngine.CorridorShare(20)<80,"reserve capacity for the original search after a plateau");
    Check(ReachabilitySearch.CrossSegments(new(1,3),new(5,3),new(2,6),new(2,2),out var a,out var b) &&
        Math.Abs(a-.25f)<1e-6f && Math.Abs(b-.75f)<1e-6f,"independent forward and reverse cut fractions");
    Check(!ReachabilitySearch.CrossSegments(new(1,3),new(5,3),new(6,6),new(6,2),out _,out _) &&
        !ReachabilitySearch.CrossSegments(new(1,3),new(5,3),new(1,2),new(5,2),out _,out _),
        "a crossing of infinite lines or a parallel segment is not a join");
    var herbs=new[]{Herb("along",20,0),Herb("across",0,20),Herb("a",7,0),
        Herb("b",10.386f,0),Herb("c",0,13.42f)};
    var target=new Point2(17.386f,13.42f);
    var unused=new VortexDefinition("unused",new(-4,0),new(-4,0),.45f,new(-25,0),
        new Polyline(new Point2[]{default,new(-21,0)}));
    var q=Make(herbs,target,portals:new[]{unused});
    var seed=new RecipePlan(1,"Water/Test",new RecipeStep[]{
        new("a","",1,"",default(Point2),queueOnly:true),
        new("b","",1,"",default(Point2),queueOnly:true),
        new("c","",1,"",default(Point2),queueOnly:true),
        new("","",0,"",target,RecipeAction.Stir,stirToEnd:true),
        new("effect:Test","",0,"",target,RecipeAction.Collect)
    },"",materialCost:new MaterialCost(0,12));
    var pool2=new SharedParetoPool();
    Check(pool2.Publish(q,new SearchCandidate(seed,target,0,1)),"verified queued incumbent");
    var usage=new IngredientUsage(new Dictionary<string,int>(),herbs.Select(h=>h.Id).ToArray());
    var data=new ReachabilitySearch.Inputs { Pool=pool2,Materials=herbs.Select((h,i)=>
        new ReachabilitySearch.Material(h,q.Snapshot.Inventory[i],usage,target/target.Length)).ToArray() };
    var stat=new SearchDiagnostics();
    var lane=new ReachabilitySearch.Frontier(data,0,8){BridgeShare=36};
    ReachabilitySearch.RefitPool(q,new SearchOptions(3,workers:8,maxIngredients:3,memoryMiB:512),
        stat,new OrderConstraints(null,false),()=>pool2.At(2)!=null,default,lane);
    Check(stat.CorridorCrossings>0 && stat.CorridorWins==1 && pool2.At(2) is {} hit2 &&
        hit2.Plan.MaterialCost?.Added==3 && RecipeReplay.Run(q,hit2.Plan).Tier==3,
        "two off-template continuous cuts replace three ingredients after full replay");
}

{
    // The cheap lead misses the first disk. Rotate only this lead, then
    // carry an unrotated path through two jumps before finishing the stir.
    var herbs=new[]{Herb("cheap",6,0),Herb("held",9,0),Herb("end",4,0),Herb("old",6,.65f)};
    var firstGate=new VortexDefinition("one",new(8,.65f),new(8,.65f),.4f,new(11,0),
        new Polyline(new Point2[]{default,new(3,-.65f)}));
    var secondGate=new VortexDefinition("two",new(13,0),new(13,0),.5f,new(18,0),
        new Polyline(new Point2[]{default,new(5,0)}));
    var q=Make(herbs,new(26,0),portals:new[]{firstGate,secondGate},salt:12,sun:12);
    var steps=new RecipeStep[]{
        new("old","",1,"",new(6,.65f),expectedRemainingPathLength:0),
        new("held","",1,"",new(8,.65f),travelDistance:2,stirToEnd:false,expectedRemainingPathLength:7),
        new("vortex:one","",0,"",new(11,0),RecipeAction.Vortex,isTeleportation:true,targetHeat:.8f),
        new("held","",0,"",new(13,0),RecipeAction.Stir,travelDistance:2,stirToEnd:false),
        new("vortex:two","",0,"",new(18,0),RecipeAction.Vortex,isTeleportation:true,targetHeat:.8f),
        new("held","",0,"",new(23,0),RecipeAction.Stir,travelDistance:5,expectedRemainingPathLength:0),
        new("end","",1,"",new(27,0)),
        new("base:Water","",0,"",new(26,0),RecipeAction.Pour,travelDistance:1),
        new("effect:Test","",0,"",new(26,0),RecipeAction.Collect)
    };
    var pool2=new SharedParetoPool();
    Check(pool2.Publish(q,new SearchCandidate(new RecipePlan(1,"Water/Test",steps,"",
        usesVortex:true,materialCost:new MaterialCost(0,9)),new(26,0),0,1)),"pre-transfer seed replay");
    var usage=new IngredientUsage(new Dictionary<string,int>(),herbs.Select(h=>h.Id).ToArray());
    var data=new ReachabilitySearch.Inputs { Pool=pool2,Materials=herbs.Select((h,i)=>
        new ReachabilitySearch.Material(h,q.Snapshot.Inventory[i],usage,new(1,0))).ToArray() };
    var stat=new SearchDiagnostics();
    var lane=new ReachabilitySearch.Frontier(data,0,8){BridgeShare=CooperativeSearchEngine.MaxCorridorShare};
    ReachabilitySearch.RefitPool(q,new SearchOptions(3,workers:8,maxIngredients:3,memoryMiB:512),
        stat,new OrderConstraints(null,false),()=>pool2.GoalGold(3)<9,default,lane);
    var better=pool2.At(3)!.Plan;
    Check(stat.TransferFits>0 && stat.TransferWins>0 && better.SaltGrains>0 &&
        better.MaterialCost!.Added<9 && better.Steps.Count(s=>s.Action==RecipeAction.Vortex)==2 &&
        RecipeReplay.Run(q,better).Tier==3,"cheaper portal entry preserves paid tail, salt cost and tier");
}

{
    var p=new Point2(4,3);
    var dir=new Point2(-.8f,-.6f);
    var goal=new Point2(3,0);
    var axis=new Point2(1,0);
    Check(ReachabilitySearch.IntersectReturn(p,new Point2(2,-1.8f),goal,axis,dir,4,out var amount)
        && Math.Abs(amount-2)<.0001f,"pour before a stroke intersects the return ray");
    Check(!ReachabilitySearch.IntersectReturn(p,new Point2(-1,-1.8f),goal,axis,dir,4,out _)
        && !ReachabilitySearch.IntersectReturn(p,new Point2(2,-1.8f),goal,axis,dir,1,out _),
        "ignore inward intersection or excessive pre-pour");
    var rays=new Random(741);
    for(int i=0;i<100;i++)
    {
        var direction=axis.Rotate(360*rays.NextSingle());
        var radial=direction.Rotate(15+150*rays.NextSingle());
        var at=radial*25;
        float shift=.15f+4*rays.NextSingle();
        var aim=direction*24;
        var armToLine=aim+direction*rays.NextSingle()*3-(at-radial*shift);
        Check(ReachabilitySearch.IntersectReturn(at,armToLine,aim,direction,radial*(-1),5,out var inverse)
            && Math.Abs(inverse-shift)<.0001f,"recover pre-pour length for arbitrary target directions");
    }
    var arm=new Point2(7,0);
    foreach(float direction in new[]{-1f,1f})
    {
        var center=arm.Rotate(direction*1.4f);
        Check(ReachabilitySearch.ContactDoses(arm,center,.027f,.2f*direction,24,out int low,out int high)
            && low==6 && high==8,"quantized tangent interval on both sides");
        Check(!ReachabilitySearch.ContactDoses(arm,center,.027f,.2f*direction,5,out _,out _)
            && !ReachabilitySearch.ContactDoses(arm,center,.027f,-.2f*direction,24,out _,out _),
            "no rotation from the wrong salt or depleted stock");
    }
    var rnd=new Random(391);
    for(int j=0;j<250;j++)
    {
        float rate=(j%2==0?1:-1)*.37f;
        float radius=.03f+rnd.NextSingle();
        var center=arm.Rotate(rnd.NextSingle()*36-18)*(.9f+rnd.NextSingle()*.2f);
        var expected=Enumerable.Range(1,39).Where(i=>arm.Rotate(rate*i).DistanceTo(center)<=radius).ToArray();
        var match=ReachabilitySearch.ContactDoses(arm,center,radius,rate,39,out int min,out int max);
        Check(match==(expected.Length>0) && (!match || min==expected.First() && max==expected.Last()),
            "analytical doses match integral rotation");
    }
    var v=new VortexDefinition("sample",default,default,.95f,new Point2(0,3));
    var r=Make(new[]{Herb("leaf",4,1)},new(4,1),portals:new[]{v},settings:new PhysicsSettings(.05f,default));
    var grid=new ReachabilitySearch.TideMap(r.World,()=>{});
    var graze=new Point2(-.044f,.9997f);
    var chord=new Point2(.088f,0);
    Check(grid.Gate(graze)==null && grid.Gate(graze+chord,out var near)==null && near==v &&
        ReachabilitySearch.ClipsDisk(graze,chord,1) &&
        grid.Gate(graze+chord*ReachabilitySearch.DiskCut(graze,chord,1,true))==v &&
        !ReachabilitySearch.ClipsDisk(new Point2(-.044f,1.001f),chord,1),
        "both endpoints can miss a real contact");
    var delta=new Point2(.012f,0);
    foreach(bool entering in new[]{false,true})
    {
        var start=new Point2(entering?-1.008f:.996f,0);
        var cut=ReachabilitySearch.DiskCut(start,delta,1,entering);
        Check(cut is >0 and <1 && grid.Gate(start+delta*cut)==v,"entry and exit kept just inside disk");
    }
    Check(grid.Gate(new Point2(.9999f,0))==v && grid.Gate(new Point2(1.0001f,0))==null,
        "grid does not round the edge of the activation circle");
}

{
    // A single herb cannot reach this effect directly. A jump by itself
    // also falls short. The remaining stroke must survive the transfer.
    var leaf=Herb("tail",10,0);
    var gate=new VortexDefinition("carry",new(4,0),new(4,0),.45f,new(25,0),
        new Polyline(new Point2[]{default,new(21,0)}));
    var ask=Make(new[]{leaf},new(30,0),portals:new[]{gate});
    var held=new IngredientUsage(new Dictionary<string,int>(),new[]{leaf.Id});
    var tidePool=new SharedParetoPool();
    var data=new ReachabilitySearch.Inputs {Pool=tidePool,Materials=new[]{
        new ReachabilitySearch.Material(leaf,ask.Snapshot.Inventory[0],held,new(1,0))}};
    var stats=new SearchDiagnostics();
    var lane=new ReachabilitySearch.Frontier(data,1,4);
    ReachabilitySearch.RefitPool(ask,new SearchOptions(2,workers:4,maxIngredients:1,memoryMiB:512),
        stats,new OrderConstraints(null,false),()=>tidePool.At(1)!=null,default,lane);
    var result=tidePool.At(1)?.Plan;
    Check(stats.TideWins>0 && result!=null && result.IngredientCount==1 &&
        result.Steps.Any(a=>a.Action==RecipeAction.Vortex && a.ExpectedRemainingPathLength>4) &&
        result.Steps.Any(a=>a.Action==RecipeAction.Stir) && RecipeReplay.Run(ask,result).Success,
        "paid contour survives a jump and reaches tier III with no second throw");
    Check(new ReachabilitySearch.Inputs().TideBank.Read().Count==0 && data.TideBank.Read().Count>0,
        "vortex checkpoints cannot leak across requests");

    // The entire unturned stroke misses the disk by .04. One grain on
    // the paid suffix can reach a one-degree target. A short radial
    // pull only undoes a small fraction of the turn at this distance.
    var offsetGate=new VortexDefinition("offset",new(4,.53f),new(4,.53f),.45f,new(25,0),
        new Polyline(new Point2[]{default,new(21,-.53f)}));
    var offsetAsk=Make(new[]{leaf},new(30,.102f),portals:new[]{offsetGate},salt:1,rotation:1);
    var offsetPool=new SharedParetoPool();
    var offsetInputs=new ReachabilitySearch.Inputs{Pool=offsetPool,Materials=new[]{
        new ReachabilitySearch.Material(leaf,offsetAsk.Snapshot.Inventory[0],held,new(1,0))}};
    var offsetStats=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(offsetAsk,new SearchOptions(2,workers:4,maxIngredients:1,memoryMiB:512),
        offsetStats,new OrderConstraints(null,false),()=>offsetPool.At(1)!=null,default,
        new ReachabilitySearch.Frontier(offsetInputs,1,4));
    var offsetPlan=offsetPool.At(1)?.Plan;
    Check(offsetStats.TideTurns>0 && offsetStats.TideWins>0 && offsetPlan!=null &&
        offsetPlan.SaltGrains==1 && offsetPlan.Steps[0].Action==RecipeAction.Ingredient &&
        offsetPlan.Steps[0].TravelDistance>0 && offsetPlan.Steps.Any(a=>a.Action==RecipeAction.Vortex) &&
        RecipeReplay.Run(offsetAsk,offsetPlan).Success,"one grain recovers a missed gate mid-curve");
    var uprightGateTest=Make(new[]{leaf},new(30,.102f),portals:new[]{offsetGate},salt:1);
    Check(!RecipeReplay.Run(uprightGateTest,offsetPlan!).Success,
        "the same route does not match an upright target after a short pull");
}

{
    Check(ReachabilitySearch.CutRange(new(-2,0),new(2,0),new(-.999f,0),new(.999f,0),
        1,0,out float lo,out float hi) && lo<.5f && hi>.5f && hi-lo<.001f,
        "preserve a narrow intersection with both endpoints outside");
    Check(!ReachabilitySearch.CutRange(new(-2,0),new(2,0),new(-1.001f,0),new(1.001f,0),
        1,0,out _,out _) && !ReachabilitySearch.CutRange(new(-2,0),new(2,0),default,default,
        1,.8f,out _,out _),"reject disjoint windows and spent portions");

    var orbitRandom=new Random(532);
    var roots=new float[32];
    for(int i=0;i<150;i++)
    {
        var origin=new Point2(3,-5);
        var c=origin+new Point2(18,0).Rotate(orbitRandom.NextSingle()*360);
        var v=new Point2(1.8f,0).Rotate(orbitRandom.NextSingle()*360);
        float pitch=.7f+orbitRandom.NextSingle()*.35f;
        float theta=.35f+orbitRandom.NextSingle()*8;
        var end=c+v.Rotate(-theta*(180/MathF.PI))*(1-pitch*theta/(2*MathF.PI*v.Length));
        var desired=end+(origin-end)*(.02f+orbitRandom.NextSingle()*.07f);
        int count=ReachabilitySearch.SpiralDrawRoots(origin,c+v,c,desired,pitch,roots);
        Check(roots.Take(count).Any(a=>Math.Abs(a-theta)<.002f),"invert a known interior spiral and draw");
        for(int j=0;j<count;j++)
        {
            var p=c+v.Rotate(-roots[j]*(180/MathF.PI))*(1-pitch*roots[j]/(2*MathF.PI*v.Length));
            var ray=(desired-origin)/(desired-origin).Length;
            Check(Math.Abs(Point2.Cross(ray,p-origin))<.0001f && Point2.Dot(ray,p-desired)>=-.0002f,
                "every spiral root admits a forward pour");
        }
    }
    var one=new Polyline(new Point2[]{default,new(3,1),new(5,4)});
    var two=new Polyline(new Point2[]{default,new(-1,3),new(-2,4)});
    var three=new Polyline(new Point2[]{default,new(0,-1),new(2,-3)});
    var pieces=new[]{(one,one.Length),(two,two.Length),(three,three.Length)};
    float xcut=1.73f,ycut=one.Length-xcut+1.01f;
    foreach(float alpha in new[]{-3.6f,0f,37f})
    foreach(float beta in new[]{-45f,2.2f})
    {
        var next=ReachabilitySearch.AppendPaid(one,xcut,alpha,two);
        var final=ReachabilitySearch.AppendPaid(next,ycut,beta,three);
        var turns=new[]{0f,alpha,alpha+beta};
        var start=ReachabilitySearch.QueuePosition(pieces,3,xcut+ycut,turns);
        foreach(float f in new[]{.11f,.36f,.77f,1f})
        {
            float distance=f*final.Length;
            var refit=ReachabilitySearch.QueuePosition(pieces,3,xcut+ycut+distance,turns);
            Check((refit-start).Rotate(alpha+beta).DistanceTo(final.AtDistance(distance))<.00004f,
                "append after a turn and a cross-ingredient cut agrees with the refit model");
        }
    }
}
{
    // Two ordinary strokes and a synthetic gate. The target is offset by a
    // non-integral orbit and draw, and lies beyond a single throw's reach.
    var a=Herb("east",12,0);
    var b=Herb("diagonal",11,4);
    var c=new Point2(8,-1.35f);
    var v=new VortexDefinition("sweep",c,c,1.32f,new Point2(2,0),
        new Polyline(new Point2[]{default,new Point2(2,0)-c}));
    Check(ReachabilitySearch.PredictArc(VortexSettings.Default,new(8,0),v,1.087f,
        out var arcEnd,out _),"interior spiral");
    var start=new Point2(8,0);
    Check(ReachabilitySearch.PredictArc(VortexSettings.Default,start,v,6.7f,out var farEnd,out float distance),
        "spiral can exceed one full turn");
    var control=CompoundPlanner.EffectTour.ArcControl.From(VortexSettings.Default,v,start,farEnd,distance);
    Check(control!=null && Math.Abs(control.Theta-6.7f)<.0001f,
        "invert swept length without folding full turns");
    var shifted=start+new Point2(.12f,.08f);
    var predicted=control!.Advance(shifted,1.087f,out float paid,out float deficit);
    Check(ReachabilitySearch.PredictArc(VortexSettings.Default,shifted,v,1.087f,out var correct,out float arc) &&
        predicted.DistanceTo(correct)<.0001f && Math.Abs(paid-arc)<.0001f && deficit==0,
        "changing entry changes both the length and the end of a vortex arc");
    Check(CompoundPlanner.EffectTour.ArcControl.From(new VortexSettings(spiralThetaPower:2),v,
        start,farEnd,distance)==null && CompoundPlanner.EffectTour.ArcControl.From(
        VortexSettings.Default,v,start,start,distance)==null,
        "unknown spirals and inconsistent endpoints retain fixed-entry fitting");
    var aim=arcEnd-arcEnd*(.32f/arcEnd.Length)+new Point2(15,4);
    var req=Make(new[]{a,b},aim,portals:new[]{v});
    var held=new IngredientUsage(new Dictionary<string,int>(),new[]{a.Id,b.Id});
    var shared=new ReachabilitySearch.Inputs{Pool=new SharedParetoPool(), Materials=
        new[]{a,b}.Select((herb,i)=>new ReachabilitySearch.Material(herb,req.Snapshot.Inventory[i],held,
            aim/aim.Length)).ToArray()};
    var stats=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(req,new SearchOptions(3,workers:4,maxIngredients:2,memoryMiB:512),
        stats,new OrderConstraints(null,false),()=>shared.Pool.At(2)!=null,default,
        new ReachabilitySearch.Frontier(shared,1,4));
    var plan=shared.Pool.At(2)?.Plan;
    Check(stats.QueueAppends>0 && stats.MultiRegionFinishes>0 && plan is {IngredientCount:2} &&
        plan.Steps.Any(s=>s.QueueOnly) && plan.Steps.Any(s=>s.Action==RecipeAction.VortexArc) &&
        plan.Steps.Any(s=>s.Action==RecipeAction.Pour) && RecipeReplay.Run(req,plan).Success,
        $"joint queue and continuous gate solver: appended={stats.QueueAppends}, "+
        $"hits={stats.MultiRegionHits}, completed={stats.MultiRegionFinishes}, wins={stats.BundleWins}");
}
{
    // Each perturbation alone remains inside the disk. Their simultaneous
    // outward corner is just beyond the boundary. A slightly longer first
    // stroke moves the entry, but the jump preserves the entire paid tail.
    var first=Herb("lead",10,0);
    var second=Herb("carry-over",8,0);
    var hub=new Point2(12.49885f,0);
    var goal=new Point2(25,0);
    var gate=new VortexDefinition("narrow",hub,hub,.46f,goal,
        new Polyline(new Point2[]{default,goal-hub}));
    var req=Make(new[]{first,second},goal,portals:new[]{gate});
    RecipePlan PortalTest(float x,float travel)
    {
        var actions=new[]{
            new RecipeStep(first.Id,"",IngredientPathProfile.For(first,1).GrindAtArc(x),"",new(x,0),
                expectedRemainingPathLength:0),
            new RecipeStep(second.Id,"",1,"",new(x+travel,0),travelDistance:travel,stirToEnd:false,
                expectedRemainingPathLength:8-travel),
            new RecipeStep("vortex:narrow","",0,"",goal,RecipeAction.Vortex,isTeleportation:true,
                targetHeat:.45f,expectedRemainingPathLength:8-travel),
            new RecipeStep("effect:Test","",0,"",goal,RecipeAction.Collect)};
        return new RecipePlan(1,req.Target.Id,actions,"",3,1,usesVortex:true);
    }
    var shallow=PortalTest(9,3);
    var inside=PortalTest(9.012f,3);
    Check(RecipeReplay.Run(req,shallow).Success && RecipeReplay.Run(req,PortalTest(8.9991f,3)).Success &&
        RecipeReplay.Run(req,PortalTest(9,2.9995f)).Success &&
        !RecipeReplay.Run(req,PortalTest(8.9991f,2.9995f)).Success,
        "a grind and a partial stir can jointly lose a portal");
    Check(!ReachabilitySearch.ToleratesDrift(req,shallow,()=>false) &&
        ReachabilitySearch.ToleratesDrift(req,inside,()=>false),"recover a shallow portal without charging another throw");
    var tailAfterJump=Polyline.Empty;
    var ok=RecipeReplay.RunObserved(req,inside,observeTail:(i,_,_,_,path)=>
    {
        if(i==2)tailAfterJump=path;
    });
    Check(ok.Success && Math.Abs(tailAfterJump.Length-5)<.0001f &&
        tailAfterJump.End.DistanceTo(new(5,0))<.0001f,"a live portal checkpoint keeps exactly the paid remainder");
}
{
    var shortGoal = Make(new[] { Herb("east",5,0) },new(4,0),stock:20);
    var distantGoal = Make(new[] { Herb("east",5,0) },new(32,0),stock:20);
    var active = new SearchBudget(300);
    RecipePlan Plan(double cost, int n = 2, int tier = 3, OptimizationMode mode = OptimizationMode.CostFirst,
        bool complete = true, float health = .5f) =>
        new(1, "Water/Test", Enumerable.Repeat(new RecipeStep("east","east",1,"",null),n),"",tier,health,
            materialCost:new MaterialCost(0,cost,complete:complete), optimization:mode);
    var progress = new SearchConvergence();
    Check(!progress.Observe(active,shortGoal,null,2) && !progress.Observe(active,shortGoal,Plan(1,1,tier:2),4) &&
        !progress.Observe(active,shortGoal,Plan(1,1,complete:false),9), "no early stop for missing, fallback or unpriced plans");
    Check(!progress.Observe(new SearchBudget(300,adaptiveStop:false),shortGoal,Plan(1,1),10) &&
        !progress.Observe(new SearchBudget(300,segmented:false),shortGoal,Plan(1,1),12), "fixed searches stay fixed");
    Check(progress.Observe(active,shortGoal,Plan(1,1),15) && progress.Reason.Contains("下界"), "verified price floor stops");
    Check(!new SearchConvergence().Observe(active,shortGoal,Plan(1.02,1),2) &&
        new SearchConvergence().Observe(new SearchBudget(300,gapPercent:3),shortGoal,Plan(1.02,1),2),
        "near-bound stop requires explicit tolerance");
    Check(!new SearchConvergence().Observe(new SearchBudget(300,gapPercent:3),shortGoal,
        Plan(1.02,2,mode:OptimizationMode.CountFirst),2), "cost gap alone cannot finish count mode");
    Check(SearchConvergence.LowerBound(distantGoal).Pieces==7, "unobstructed optimistic reach bound");
    var shortcut = new VortexDefinition("short",new(2,0),new(2,0),.3f,new(32,0),
        new Polyline(new Point2[] {default,new(30,0)}));
    var free = Make(new[] { Herb("east",5,0) }, new(32,0), portals:new[]{shortcut});
    Check(SearchConvergence.LowerBound(free).Pieces==1 &&
        SearchConvergence.LowerBound(Make(new[]{ Herb("east",5,0) },new(32,0),pending:true)).Pieces==0,
        "do not charge for free jumps or a paid tail");
    var patience = new SearchConvergence();
    Check(!patience.Observe(active,distantGoal,Plan(15,9),30) &&
        !patience.Observe(active,distantGoal,Plan(14.99,9),40) &&
        !patience.Observe(active,distantGoal,Plan(14.99,8),50) &&
        !patience.Observe(active,distantGoal,Plan(14.99,8,health:.7f),60) &&
        !patience.Observe(active,distantGoal,Plan(14.99,8,health:.7f),65) &&
        !patience.Observe(active,distantGoal,Plan(14.99,8,health:.7f),70) &&
        !patience.Observe(active,distantGoal,Plan(14.99,8,health:.7f),75) &&
        patience.Observe(active,distantGoal,Plan(14.99,8,health:.7f),80) && patience.Reason.Contains("未改善"),
        "cost, count and safety improvements reset outer patience");
    Check(!patience.Observe(active,distantGoal,null,85) && !patience.Observe(active,distantGoal,Plan(14.99,8),90),
        "a rejected segment breaks the streak");
    var far = Make(new[] { Herb("east",5,0) },new(45,42),stock:20,rotation:255);
    Check(active.Options(0,0,shortGoal).BudgetSeconds == 2 && active.Options(1,2,shortGoal).BudgetSeconds == 2 &&
        active.Options(2,4,shortGoal).BudgetSeconds == 5 && active.Options(0,0,far).BudgetSeconds == 5 &&
        new SearchBudget(300,adaptiveStop:false).Options(0,0,shortGoal).BudgetSeconds == 5 &&
        new SearchBudget(300,segmented:false).Options(0,0,shortGoal).BudgetSeconds > 299,
        "only the first two adaptive inner slices are shortened");
    Check(new SearchConvergence().Observe(active,far,Plan(13,13),5),
        "even a distant goal can stop immediately at the proven material bound");
    var outer = new SearchConvergence();
    foreach (var t in new[]{ 5, 10, 15, 20, 40, 60, 84, 90, 100, 115, 120, 128 })
        Check(!outer.Observe(active,far,Plan(t < 84 ? 205.4 : 200.8,13),t),
            "outer search survives a long plateau and a late saving at second " + t);
    Check(outer.Observe(active,far,Plan(200.8,13),129), "outer search stops after both time windows");
    var limited = new SearchConvergence();
    foreach (var t in new[]{ 5, 10, 15, 20, 25 })
        Check(limited.Observe(new SearchBudget(32),far,Plan(150,12),t) == (t == 25),
            "a short player budget scales the outer search window");
}
{
    var settings = new ParallelOptions { MaxDegreeOfParallelism = 5 };
    int probes = 0, accepted = 0;
    bool swamp = false;
    (RecipeReplayResult, bool) ProbeCadence(int index)
    {
        Interlocked.Increment(ref probes);
        return (new RecipeReplayResult(true, new Point2(index, 0), 0, 1, 3), index == 47);
    }
    bool AcceptFrame(RecipeReplayResult result) => result.Position.X == accepted++;
    Check(!ReachabilitySearch.CheckCadences(settings, () => probes > 0, ProbeCadence, AcceptFrame, ref swamp) &&
        probes == 5 && accepted == 0, "deadline stops cadence checks after one worker batch");
    probes = 0;
    Check(ReachabilitySearch.CheckCadences(settings, () => false, ProbeCadence, AcceptFrame, ref swamp) &&
        probes == 48 && accepted == 48 && swamp, "last partial batch preserves all cadences and their order");
}

{
    var crossing = Herb("cross", 1, 0, 1);
    SearchRequest Cross(float damage, bool safe) => Make(new[] { crossing }, new(1, 0),
        walls: new[] { ZoneShape.Circle(ZoneKind.Strong, new(.5f, 0), 2) },
        settings: new PhysicsSettings(.04f, default, strong: -damage, coldStirArc: .1f), safeOnly: safe);
    var risk = Cross(.96f, false);
    var safe = Cross(.96f, true);
    var defaults = new SearchRequest(risk.World, risk.Snapshot, risk.Target, .4f, Polyline.Empty, true, false, "defaults");
    Check(defaults.AllowVortex && defaults.SafeOnly, "vortex and safe mode on by default");
    string Key(bool only) => SnapshotRevisionKey.Create(risk.Snapshot, risk.Target.Id, false, 3, Polyline.Empty, true, true, safeOnly: only);
    Check(Key(true) != Key(false), "safety changes invalidate a search");
    var options = new SearchOptions(.5, maxIngredients: 1, workers: 1);
    var crossingSolver = new CooperativeSearchEngine();
    var crossingRoute = crossingSolver.Search(risk, options).Candidates.FirstOrDefault();
    var plan = crossingRoute?.Plan;
    if (plan!=null)
    {
        var weak=BrewFramePlan.Analyze(risk,plan);
        var critical=BrewFramePlan.Analyze(Cross(.999f,false),plan);
        Check(!weak.HasLocks && critical.Verified && critical.At(0)>0 &&
            critical.LowestAt(0)<.002f && critical.At(1)==0,
            "a 0.1 percent bone crossing is locked without flagging the following collection");
    }
    Check(plan != null && RecipeReplay.Run(risk, plan).Success && plan.MinimumHealth > 0 &&
        plan.MinimumHealth < ReachabilitySearch.HealthReserve(risk.World.Physics),
        "risky mode can return a surviving crossing below the safety reserve");
    Check(crossingSolver.Search(safe, options).Candidates.Count == 0, "safe mode excludes the same crossing");
    Check(crossingSolver.Search(Cross(1.5f, false), options).Candidates.Count == 0, "risky mode still excludes fatal crossings");
}

{
    // Price by inventory index: two short strokes cost less than one
    // long stroke. A partial vertical stroke and a pour complete either.
    var sweep = Make(new[] { Herb("short", 3, 0), Herb("north", 0, 4), Herb("long", 6, 0) }, new(5, 3), stock: 2);
    var ledger = new MaterialCostLedger(sweep.Snapshot);
    var found = new List<(int Count, double Price)>();
    StrokeSweep.Find(sweep, new EffectGoal(sweep.Target, 3, sweep.ContactRadius),
        new SearchOptions(maxIngredients: 3), new BrewingSimulator(sweep.World.Map, sweep.World.Physics),
        () => false, (steps, end, stop) =>
        {
            var proposal = steps.Append(new RecipeStep("", "", 0, "", stop, RecipeAction.Pour, travelDistance: end.DistanceTo(stop)))
                .Append(new RecipeStep("effect:Test", "", 0, "", stop, RecipeAction.Collect));
            if (!RecipeReplay.Run(sweep, new RecipePlan(1, sweep.Target.Id, proposal, "")).Success) return false;
            found.Add((steps.Length, ledger.Estimate(steps).Added));
            return true;
        });
    Check(found.Contains((2, 5)) && found.Contains((3, 4)), "sweep keeps a cheaper longer chain after a short finish");
}

{
    var extra=new AuxiliarySaltSettings("Life",.004f,"Void",.01f);
    var start=Herb("east",5,0,.5f);
    var goal=new Point2(1,3);
    var r=Make(new[]{start,Herb("north",0,3)},goal,extra:extra);
    var held=new IngredientUsage(new Dictionary<string,int>(),new[]{"east","north"});
    var m=new ReachabilitySearch.Material(start,r.Snapshot.Inventory[0],held,new(1,0));
    var a=new ReachabilitySearch.Prefix(new(1,0),new[]{
        new RecipeStep("east","",1,"",new(1,0),travelDistance:1,stirToEnd:false)},held.Add("east"),1,1,0,1,new(m,0,1));
    var shorter=ReachabilitySearch.EraseTail(a,extra,r.Snapshot.Inventory.Single(i=>i.Id=="Void"))!;
    var steps=shorter.Steps.Concat(new[]{new RecipeStep("north","",1,"",goal),
        new RecipeStep("effect:Test","",0,"",goal,RecipeAction.Collect)}).ToArray();
    var price=new MaterialCostLedger(r.Snapshot).Estimate(steps);
    var plan=new RecipePlan(1,"Water/Test",steps,"",materialCost:price);
    Check(steps[0].GrindFraction==0 && steps[1].Amount==151 && Math.Abs(price.Added-10.55)<.00001 &&
        RecipeReplay.Run(r,plan).Success,"clear an ordinary unground remainder with separately priced void salt");
    foreach (int n in new[]{149,152})
    {
        steps[1]=new RecipeStep("Void","",0,"",new(1,0),RecipeAction.Salt,amount:n);
        Check(!RecipeReplay.Run(r,new RecipePlan(1,"Water/Test",steps,"")).Success,
            "cannot erase too little or exceed void stock");
    }
    var hot=Make(new[]{Herb("walk",3.2f,0)},new(3.2f,0),extra:extra,walls:new[]{
        ZoneShape.Box(ZoneKind.Strong,new(1.6f,0),new(1,0),new(0,1),new(4,1))});
    RecipePlan Dose(int n) => new(1,"Water/Test",new[]{
        new RecipeStep("walk","",1,"",new(1.6f,0),travelDistance:1.6f,stirToEnd:false),
        new RecipeStep("Life","",0,"",new(1.6f,0),RecipeAction.Salt,amount:n),
        new RecipeStep("walk","",0,"",new(3.2f,0),RecipeAction.Stir),
        new RecipeStep("effect:Test","",0,"",new(3.2f,0),RecipeAction.Collect)},"");
    var life=hot.Snapshot.Inventory.Single(i=>i.Id=="Life");
    Check(ReachabilitySearch.AvailableDose(life,Dose(10).Steps.ToArray())==90 &&
        ReachabilitySearch.AvailableDose(life,Dose(101).Steps.ToArray())==0,
        "terminal steering spends only the salt remaining after earlier turns");
    var ok=RecipeReplay.Run(hot,Dose(100));
    Check(ok.Success && ok.Angle==0 && ok.MinimumHealth>.1f && !RecipeReplay.Run(hot,Dose(10)).Success &&
        !RecipeReplay.Run(hot,Dose(101)).Success && extra.Refill(0,100)==0 && extra.Refill(.95f,100)==1,
        "life salt recharges health without rotating, exceeding stock or reviving");
    RecipeReplayResult? problem=null;
    Check(!ReachabilitySearch.ToleratesDrift(hot,Dose(10),()=>false,rejected:x=>problem=x) &&
        problem is { Success:false } && problem.Value.Failure!="Collect",
        "unsurvivable movement is not attributed to the terminal angle");
    var original=Make(new[]{Herb("walk",3.2f,0)},new(3.2f,0));
    Check(!RecipeReplay.Run(original,Dose(100)).Success,"rotation-only requests reject life salt");
}
{
    var q=Make(new[]{Herb("r",7,0)},new(7,0),walls:new[]{
        ZoneShape.Box(ZoneKind.Weak,default,new(1,0),new(0,1),new(40,40)),
        ZoneShape.Circle(ZoneKind.Heal,new(2,2),.82f)
    },settings:new PhysicsSettings(.04f,default,instantRegeneration:false));
    var fast=new PhysicsSettings(.74f,default,coldStirArc:.02f);
    var slow=new PhysicsSettings(.74f,default,coldStirArc:.02f,instantRegeneration:false);
    Check(Math.Abs(ReachabilitySearch.HealthReserve(fast)-.008f)<.000001f &&
        Math.Abs(ReachabilitySearch.HealthReserve(slow)-.016f)<.000001f &&
        ReachabilitySearch.HealthReserve(q.World.Physics)==0,
        "protect both sides of a crossing when contact errors accumulate");
    var guide=new ReachabilitySearch.HealthField(q.World,default,q.Target.Position,()=>{});
    var straight=guide.Distance(default,1);
    var safer=guide.Distance(default,.41f);
    Check(straight<7.2f && safer>straight+.2f && safer<10,
        "distinct safe continuations at the same position with different health");
    Check(guide.Waypoint(default,.41f,2.3f,default).Y>=1 &&
        guide.Waypoint(default,1,2.3f,default).Y==0,"only low health detours through healing");
    Check(!float.IsFinite(guide.Distance(default,.02f)) && !float.IsFinite(guide.Distance(new(-44,5),1)),
        "out of bounds or too weak for the coarse recovery field");
    Check(guide.Estimate(new(2,1.7f),new(2,2.3f),.4f)>.85f,"healing and danger can overlap");
}

SearchCandidate? Probe(SearchRequest r, int max = 15, double gold = double.PositiveInfinity, int workers = 1)
{
    var search = new SearchOptions(2, 48, max, goldLimit: gold, workers: workers);
    var stats = new SearchDiagnostics();
    var watch = Stopwatch.StartNew();
    var constraints = new OrderConstraints(r.Snapshot.Order, r.RespectOrder);
    var c = ReachabilitySearch.Find(r, search, stats, TargetTierPolicy.GoalTier(constraints.RequiredTier, r.MaxTargetTier),
        constraints, () => watch.Elapsed.TotalSeconds >= 2, default);
    if (c != null)
    {
        Check(RecipeReplay.Run(r, c.Plan).Success, "forward replay");
        Check(c.Plan.Steps.All(s => s.ExpectedPosition.HasValue && (s.Action != RecipeAction.Ingredient ||
            Math.Abs(GrindExecution.Target(s) - s.GrindFraction) <= .000001f)), "executable anchors");
        Check(GrindRobustness.VerifyBoundaryProduct(c, r), "joint grind bounds");
    }
    return c;
}

// Frontier compaction must preserve paid price and deterministic tie order.
{
    var lane=new ReachabilitySearch.Wave { Started=true };
    lane.Open.Push(default,1,1);
    Check(!lane.Stale(1,20,90,10) && !lane.Stale(1,20,90,9) &&
        !lane.Stale(1,20,85,9) && lane.Stale(1,20,85,9),"either improvement postpones a restart");
    Check(!lane.Stale(0,20,85,9) && !lane.Stale(2,20,85,9) && !lane.Stale(1,4,85,9),
        "preserve original lanes and small teams");
    var rng=new Random(42442);
    for (int n=1;n<=192;n++)
    {
        var heap=new MinPriorityQueue<int>();
        var keys=Enumerable.Range(0,n).Select(i=>(i,p:rng.Next(6),g:rng.Next(3))).ToArray();
        foreach (var key in keys) heap.Push(key.i,key.p,key.g);
        int keep=rng.Next(n+1);
        heap.KeepBest(keep);
        var actual=new List<int>();
        while (heap.TryPop(out var i,out var priority)) actual.Add(i);
        Check(actual.SequenceEqual(keys.OrderBy(k=>k.p).ThenBy(k=>k.g).Take(keep).Select(k=>k.i)),"stable bounded frontier");
    }
}

// Generate reachable turns on multi-segment paths without providing the
// turn position or the stop position to the intersection routine.
{
    var bends = new Random(98234);
    for (int i=0; i<128; i++)
    {
        var path = new Polyline(Enumerable.Range(0,22)
            .Select(x=>new Point2(x*.23f,MathF.Sin(x*.8f+i)*.52f)));
        var a = path.ArcAt(1+i%8)+.05f;
        var b = path.ArcAt(11+i%9)+.15f;
        var angle = (i%2==0 ? -1 : 1)*(3f+145f*bends.NextSingle());
        Point2 End(float s,float t) => path.AtDistance(s)+(path.AtDistance(t)-path.AtDistance(s)).Rotate(angle);
        var target = End(a,b);
        var axis=new Point2(1,0).Rotate(angle);
        var hull=new ReachabilitySearch.Support(path,axis,(a+b)*.5f,true);
        for (int j=0;j<=ReachabilitySearch.Support.Last;j++)
        {
            var normal=ReachabilitySearch.Support.Normal(axis,j);
            float projection=Point2.Dot(normal,path.AtDistance(a)+path.AtDistance(b));
            Check(projection<=2*hull.Max[j]+hull.Extra[j]+.0001f &&
                Math.Abs(Point2.Dot(normal,path.AtDistance(hull.Arc[j]))-hull.Max[j])<.0001f,
                "support contains the sum of a fully paid path and one partial path");
        }
        float keep=(i%13)/13f;
        Point2 AfterPour(float s,float t) => path.AtDistance(s)*keep+(path.AtDistance(t)-path.AtDistance(s)).Rotate(angle);
        var aimAfterPour=AfterPour(a,b);
        Check(ReachabilitySearch.Hinges(path,aimAfterPour,angle,(s,t)=>
            t>s && AfterPour(s,t).DistanceTo(aimAfterPour)<.0001f,keep),"pour before turn "+i);
        var firstAngle=angle*.41f;
        var r=i%2==0 ? 0 : a*.45f;
        var start=path.AtDistance(r);
        Point2 Split(float s,float t) => start+(path.AtDistance(s)-start).Rotate(firstAngle)
            +(path.AtDistance(t)-path.AtDistance(s)).Rotate(angle);
        var splitGoal=Split(a,b);
        foreach (bool rotates in new[]{false,true})
        {
            Point2 Undo(float s,float t)=>(start+(path.AtDistance(s)-start).Rotate(angle))*keep+
                (path.AtDistance(t)-path.AtDistance(s)).Rotate(rotates ? angle*keep : angle);
            var corrected=Undo(a,b);
            Check(ReachabilitySearch.DrawHinges(path,corrected,r,angle,keep,rotates,(s,t)=>
                s>r && t>s && Undo(s,t).DistanceTo(corrected)<.0001f),"turn then draw "+i);
        }
        var o=new Point2(-1.25f,1.75f);
        var z=new Point2(2.14f,3.5f);
        var initial=i%2==0 ? firstAngle : 0;
        var h=initial==0 ? keep : 1f;
        Point2 Batch(float s,float t)=>o+(z-o)*h+path.AtDistance(s).Rotate(initial)*h+
            (path.AtDistance(t)-path.AtDistance(s)).Rotate(initial+angle);
        var goal=Batch(a,b);
        Check(ReachabilitySearch.BatchHinges(path,z,o,goal,initial,angle,h,a+.1f,(s,t)=>
            t>a+.1f && Batch(s,t).DistanceTo(goal)<.0001f),"queued turn or draw after offset "+i);
        Check(ReachabilitySearch.SplitHinges(path,splitGoal,r,firstAngle,angle-firstAngle,(s,t)=>
            s>r && t>s && Split(s,t).DistanceTo(splitGoal)<.0001f),"split turn intersection "+i);
        Check(ReachabilitySearch.Hinges(path,target,angle,(s,t)=>
            t>s && End(s,t).DistanceTo(target)<.0001f), "continuous turn intersection "+i);
    }
    var bent=Make(new[]{Herb("joint",6,0)},new Point2(2,3),rotation:90,salt:90);
    var answer=new CooperativeSearchEngine().Search(bent,new SearchOptions(1,maxIngredients:1,workers:1,
        enableReachability:true,enableHybridAStar:false));
    Check(answer.Candidates.Any(c=>c.Plan.SaltGrains==90 && c.Plan.IngredientCount==1 &&
        c.Plan.Steps.Any(a=>a.Action==RecipeAction.Stir) && RecipeReplay.Run(bent,c.Plan).Success),
        "one material may turn halfway and stop with a non-empty tail");
}

{
    var plateau=new CurveModel(new[]{new CurveKey(0,.7f),new CurveKey(.015f,.7f)});
    Check(Enumerable.Range(0,10001).All(i=>plateau.Evaluate(.015f*i/10000)==.7f),
        "a constant curve preserves the exact grade threshold");
}

// Make the first and last stops strict interiors of their segments.
{
    var curve=new Polyline(new Point2[]{default,new(1,2),new(3,1),new(5,4)});
    for (int k=0;k<64;k++)
    {
        var origin=new Point2(2,1).Rotate(k*5.5f);
        var cursor=k%3*.17f;
        var start=origin+curve.AtDistance(cursor);
        var first=curve.ArcAt(1)*(.28f+.007f*k);
        var stop=curve.ArcAt(2)+.93f;
        var goal=origin+curve.AtDistance(stop)-(origin+curve.AtDistance(first))*(.21f+.004f*k);
        Check(ReachabilitySearch.InteriorDraws(curve,cursor,start,goal,(a,b,d)=>
        {
            var before=origin+curve.AtDistance(a);
            var end=origin+curve.AtDistance(b)-before*(d/before.Length);
            return cursor<a && a<b && d<=before.Length+.00001f && end.DistanceTo(goal)<.0001f;
        }),"continuous pull at two interior stops "+k);
    }
}

// The entrance may be between vertices, disconnected or reduced to a
// single admissible point when a herb cannot be partially ground.
{
    var contour=new Polyline(new Point2[]{new(-3,0),new(3,0),new(-3,0)});
    var hits=new List<float>();
    bool Record(float t) { hits.Add(t); return false; }
    ReachabilitySearch.InsideDisk(contour,default,1,0,12,Record);
    Check(hits.Contains(3) && hits.Contains(9) && hits.All(t=>contour.AtDistance(t).Length<=1.0001f),
        "reverse disk join retains disconnected entry windows");
    hits.Clear();
    ReachabilitySearch.InsideDisk(contour,default,1,9,9,Record);
    Check(hits.SequenceEqual(new[]{9f}),"reverse join with fixed grind");
    Check(!ReachabilitySearch.InsideDisk(contour,new(0,2),1,0,12,_=>true),"reject unreachable disk");
}

// Independent and common rotations. Test the exact two-variable intersection
// on arbitrary axes, including a fully constrained first grind.
{
    var pairRandom=new Random(3462);
    for (int k=0;k<160;k++)
    {
        var first=IngredientPathProfile.For(Herb("a"+k,4,1,k%7==0 ? 1 : .1f),1);
        var second=IngredientPathProfile.For(Herb("b"+k,2,6),1);
        var axis=new Point2(1,0).Rotate(k*19);
        var x=k*3.2f;
        var y=k%3==0 ? x : k*.6f;
        var a=first.Full.Length*(k%7==0 ? 1 : .2f+pairRandom.NextSingle()*.7f);
        var b=second.Full.Length*(.02f+pairRandom.NextSingle()*.97f);
        Point2 At(float i,float j) => first.Full.AtDistance(i).Rotate(x)+second.Full.AtDistance(j).Rotate(y);
        var target=At(a,b);
        var frame=axis.Rotate(x);
        var need=new Point2(Point2.Dot(frame,target),Point2.Cross(frame,target));
        Check(PourRayTrack.Build(first,axis).VisitPoint(PourRayTrack.Build(second,axis,true),need,
            new Point2(1,0).Rotate(y-x),(i,j)=>At(i,j).DistanceTo(target)<.0001f),"rotated pair "+k);
    }
}

{
    var state=Make(new[]{Herb("leaf",1,0)},new(3,0),salt:30).Snapshot;
    var supply=state.Inventory.Concat(new[]{
        new InventoryEntry("jump","jump","Crystal",1,true),
        new InventoryEntry("ore","ore","Mineral",1,true)});
    var original=new GameSnapshot(1,state.Availability,"","Water","Water",null,state.Brew,supply,state.Targets);
    var filtered=SearchPolicy.ForSearch(original,SearchPolicy.AllowMineralsByDefault);
    Check(filtered.Inventory.Select(i=>i.Id).SequenceEqual(new[]{"leaf","Moon"}) &&
        filtered.Brew==original.Brew && original.Inventory.Count==4,
        "default policy filters only new minerals and leaves the cauldron and salt intact");
    Check(SearchPolicy.ForSearch(original,true)==original,"mineral opt-in preserves full inventory");
}
{
    var setup=Make(new[]{Herb("leaf",0,1),Herb("RainbowCap",3,0)},new(3,0),stock:2,salt:60,rainbowCap:RainbowCapMode.Salted);
    var state=setup.Snapshot;
    var none=Array.Empty<RequirementSnapshot>();
    SearchRequest Request(RainbowCapMode mode,bool salts=true) => new(setup.World,state,setup.Target,setup.ContactRadius,
        Polyline.Empty,true,false,"rainbow",allowRotationSalts:salts,rainbowCap:mode);
    var initial=SearchPolicy.RainbowMode(state,none,SearchPolicy.AllowSaltedRainbowCapByDefault,false);
    var normal=Request(initial);
    Check(initial==RainbowCapMode.Avoid && normal.AllowRotationSalts &&
        normal.Snapshot.Inventory.Select(i=>i.Id).OrderBy(x=>x,StringComparer.Ordinal).SequenceEqual(new[]{"Moon","leaf"}) &&
        normal.Snapshot.Brew==state.Brew && state.Inventory.Count==3,"default avoids caps without removing other salt options");
    var plain=Request(SearchPolicy.RainbowMode(state,none,false,true));
    Check(plain.RainbowCap==RainbowCapMode.Plain && !plain.AllowRotationSalts && plain.Snapshot==state,
        "plain fallback brings caps back without enabling rotation");
    Check(plain.MatchesSaltSettings(true,false) && plain.MatchesSaltSettings(false,false) &&
        !plain.MatchesSaltSettings(true,true) && !normal.MatchesSaltSettings(false,false),
        "automation accepts the unsalted fallback even when the main salt option stays checked");
    var allow=SearchPolicy.RainbowMode(state,none,true,false);
    Check(allow==RainbowCapMode.Salted && Request(allow).Snapshot==state && Request(allow).AllowRotationSalts &&
        !Request(allow,false).AllowRotationSalts,"cap opt-in still respects rotation setting");
    var must=new RequirementSnapshot("QuestRequirementMainIngredient","",true,true,"RainbowCap",1);
    var ban=new RequirementSnapshot("QuestRequirementNoParticularIngredient","",true,true,"RainbowCap",1);
    Check(SearchPolicy.RainbowMode(state,new[]{must},false,false)==RainbowCapMode.Plain &&
        SearchPolicy.RainbowMode(state,new[]{ban},false,true)==RainbowCapMode.Avoid,"cap orders and exclusions");
    var only=Make(new[]{Herb("RainbowCap",3,0)},new(3,0),stock:1,salt:60,rainbowCap:RainbowCapMode.Salted).Snapshot;
    Check(SearchPolicy.RainbowMode(only,none,false,false)==RainbowCapMode.Plain,"cap-only inventory does not waste a search");
    var budget=new SearchBudget(20);
    Check(!SearchPolicy.TryPlainCapInRemainingTime(budget,5,true) && SearchPolicy.TryPlainCapInRemainingTime(budget,15,true) &&
        SearchPolicy.TryPlainCapInRemainingTime(budget,1,false) && !SearchPolicy.TryPlainCapInRemainingTime(budget,20,false),
        "plain retry uses the remaining search budget only");
    var options=new SearchOptions(1,maxIngredients:1,workers:1,enableReachability:true,enableHybridAStar:false);
    var answer=new BonusAwareSearch().Search(plain,options);
    Check(answer.Candidates.Any(c=>c.Plan.Steps.Any(s=>s.Action==RecipeAction.Ingredient && s.IngredientId=="RainbowCap") &&
        c.Plan.SaltGrains==0 && RecipeReplay.Run(plain,c.Plan,correctFinalPour:false).Success),"plain cap fallback can finish a brew");
}
{
    static VortexDefinition Portal(string id,float x,float y) =>
        new(id,new(x,0),new(x,0),.3f,new(y,0),new Polyline(new Point2[]{default,new(y-x,0)}));
    var lowerBoundGates=new[]{Portal("first",3,12),Portal("second",14,28)};
    var req=Make(new[]{Herb("short",2,0)},new(30,0),portals:lowerBoundGates);
    var offers=new[]{(1d,2f)};
    var testWave=new ReachabilitySearch.Wave{Started=true,Scout=true,Variant=1};
    testWave.Open.Push(default,10);
    testWave.Credit();
    for (int j=0;j<8;j++)
        Check(!testWave.Stale(3,8,100,7),"a price improvement keeps its own frontier alive");
    for (int j=0;j<8;j++) testWave.Stale(3,8,100-j,7);
    Check(testWave.Stale(3,8,91,7),"unrelated wins cannot lock a stalled scout");
    var restarted=testWave.Restart();
    Check(restarted.Open.Count==0 && !restarted.Started && restarted.Variant!=testWave.Variant &&
        restarted.ProductiveSlices==0 && restarted.SweepContacts,"restart discards speculative edges and changes strategy");

    var rayPath=new Polyline(new Point2[]{default,new(1,0),new(3,0)});
    var right=new Point2(1,0);
    var turn=ReachabilitySearch.FirstRayTurn(rayPath,1,new(4,-1),right,1);
    Check(Math.Abs(turn-30)<.001f && Math.Abs(ReachabilitySearch.FirstRayTurn(rayPath,1,new(4,1),right,-1)-turn)<.001f,
        "minimum turn acts about the stir cursor in either direction");
    Check(float.IsPositiveInfinity(ReachabilitySearch.FirstRayTurn(rayPath,2.1f,new(4,-1),right,1)),
        "even arbitrary rotation cannot stretch a short remainder");
    var rim=ReachabilitySearch.FirstRayTurn(rayPath,1,new(4,-1),right,1,.05f);
    Check(rim<turn && Math.Abs(2*MathF.Sin(rim*MathF.PI/180)-.95f)<.00001f,
        "turn to a grade margin still measures from the retained cursor");
    var priced=Make(new[]{Herb("short",2,0)},new(30,0),salt:180,rotation:90);
    var reserve=new ReachabilityFloor(priced,offers,requireTierThree:true);
    Check(reserve.RotationCost(0)>8.9 && reserve.RotationCost(0)<=9 &&
        reserve.RotationCost(90)==0 && reserve.RotationCost(126)==0,
        "lower bound charges only the unavoidable angular displacement");
    Check(reserve.RotationCost(-30)==reserve.RotationCost(30) &&
        reserve.RotationCost(30)>5.9 && reserve.RotationCost(30)<=6,
        "free pulls cannot increase displacement from the starting angle");
    Check(new ReachabilityFloor(priced,offers).RotationCost(0)==0,
        "do not apply tier three constraints to a relaxed search");
    var floor=new ReachabilityFloor(req,offers);
    Check(floor.From(default)==(3,3d) && floor.From(default,6).Pieces==0,
        "charge the full gate chain only once, net of paid arc length");
    Check(floor.From(new(35,0)).Pieces==0 && floor.From(new(12,0)).Pieces==2,
        "free pour from beyond goal and continuation after a teleport");
    var plain=Make(new[]{Herb("short",2,0)},new(30,0),portals:lowerBoundGates,allowVortex:false);
    Check(new ReachabilityFloor(plain,offers).From(default).Pieces==15 &&
        new ReachabilityFloor(req,new[]{(0d,2f)}).From(default).Pieces==0,
        "no phantom portal or invalid price pruning");
}
{
    var stroke=new Polyline(new Point2[]{default,new(10,0)});
    var windows=new List<(float lo,float cut,float hi)>();
    ReachabilitySearch.DepartureWindows(stroke,2,new(5,0),1,new(4.25f,1),
        (lo,cut,hi)=>windows.Add((lo,cut,hi)));
    Check(windows.Count==1 && Math.Abs(windows[0].lo-4)<.001f &&
        Math.Abs(windows[0].cut-4.25f)<.001f && Math.Abs(windows[0].hi-6)<.001f,
        "an interior vortex exit cursor need not be a sampled vertex");
    ReachabilitySearch.DepartureWindows(stroke,6.01f,new(5,0),1,default,(_,_,_)=>windows.Clear());
    Check(windows.Count==1,"already consumed intervals are excluded");
    var ordinary=BrewFramePlan.Select(3,(_,_,_,hp)=>{hp[1]=.011f; return true;});
    Check(!ordinary.HasLocks && ordinary.At(1)==0 && ordinary.At(-1)==0,"ordinary vortex steps do not pin the clock");
    var rateSensitive=BrewFramePlan.Select(3,(ambient,locked,pins,hp)=>{
        var hz=pins[1] ? locked : ambient;
        hp[1]=hz==120 ? .025f : hz==60 ? .0004f : 0;
        return hp[1]>0;
    });
    Check(rateSensitive.Verified && rateSensitive.At(1)==120 && rateSensitive.LowestAt(1)==0 &&
        rateSensitive.At(2)==0 && rateSensitive.At(0)==0,"only pin critical contact at the highest reserve cadence");
    var failedRates=BrewFramePlan.Select(2,(_,_,_,hp)=>{hp[1]=0; return false;});
    Check(!failedRates.Verified && !failedRates.HasLocks && failedRates.IsCritical(1),"no passing cadence is flagged without inventing a lock");
    var segment=new Polyline(new Point2[]{default,new(2.2f,0),new(2.6f,0),new(6,0)});
    var physics=new PhysicsSettings(.2f,default,strong:-1);
    static ZoneShape Bone(float x,float radius=.2f) => ZoneShape.Circle(ZoneKind.Strong,new(x,0),radius);
    var gapSweep=new ReachabilitySearch.BoneSweep(new SpatialHash(new[]{Bone(2),Bone(3)}),physics,0);
    Check(gapSweep.Limit(segment,default,0,6)==6, "clean gap resets two separate non-lethal contacts");
    var linked=new SpatialHash(new[]{Bone(2),Bone(2.6f)});
    var sweep=new ReachabilitySearch.BoneSweep(linked,physics,0);
    float end=sweep.Limit(segment,default,0,6);
    Check(Math.Abs(end-2.601f)<.002f && Math.Abs(sweep.Limit(segment,default,0,6,reverse:true)-1.999f)<.002f,
        "merged bone contact spans vertices and can clip a bridge from either end");
    Check(sweep.Limit(segment,new(0,.5f),0,6)==6 && sweep.Limit(segment,default,0,6,.15f)==6 &&
        sweep.Limit(segment,default,2.2f,6)==6, "translated, uncertain and consumed prefixes stay reachable");
    Check(new ReachabilitySearch.BoneSweep(linked,physics,.2f).Limit(segment,default,0,6)<end-.19f,
        "reserving health shortens the continuous interval");
    var healed=new SpatialHash(new[]{Bone(2,1),ZoneShape.Circle(ZoneKind.Heal,new(2,0),2)});
    Check(new ReachabilitySearch.BoneSweep(healed,physics,0).Limit(segment,default,0,6)==6,
        "healing overlap cannot be pruned as pure bone");
    windows.Clear();
    ReachabilitySearch.DepartureWindows(stroke,0,new(3,0),1,new(4,0),
        (lo,cut,hi)=>windows.Add((lo,cut,hi)),end);
    Check(windows.Count==1 && Math.Abs(windows[0].hi-end)<.0001f && Math.Abs(windows[0].cut-end)<.0001f,
        "clip a portal through a segment before projecting the ideal stop");
    var bent=new Polyline(new Point2[]{default,new(1,0),new(1,2)});
    var tight=ReachabilitySearch.TangentCut(bent,0,3);
    var slack=ReachabilitySearch.TangentCut(bent,0,1);
    Check(tight>=1 && tight<slack && slack<1.1f && ReachabilitySearch.TangentCut(bent,1,2)==3,
        "steering turns earlier with less spare arc length and finishes straight segments");
}
{
    var gate=new VortexDefinition("turn",new(9,0),new(9,0),1.9f,new(19,0),
        new Polyline(new Point2[]{default,new(10,0)}));
    var start=new Point2(10,0);
    var items=new[]{Herb("a",1,0),Herb("b",6,0)};
    SearchRequest Setup(Point2 goal)=>Make(items,goal,rotation:60,salt:90,start:start,portals:new[]{gate});
    var req=Setup(new(25,0));
    var probe=new ReachabilitySearch(req,new SearchOptions(3),new SearchDiagnostics(),3,
        new OrderConstraints(null,false),()=>false,default,
        new ReachabilitySearch.Frontier(new ReachabilitySearch.Inputs(),0,1));
    var used=new IngredientUsage(new Dictionary<string,int>(),new[]{"a","b"});
    var mat=new ReachabilitySearch.Material(items[1],req.Snapshot.Inventory[1],used,new(1,0));
    var queue=new[]{
        new RecipeStep("a","",1,"",start,queueOnly:true),
        new RecipeStep("Moon","",0,"",start,RecipeAction.Salt,90,amount:90),
        new RecipeStep("b","",1,"",start,expectedAngle:90,queueOnly:true)};
    var root=new ReachabilitySearch.Prefix(start,queue,used.Add("a").Add("b"),12,1,90,2,
        new ReachabilitySearch.Remainder(mat,2,0));
    var moved=probe.DrawInGate(root,gate,-30);
    Check(moved!=null && Math.Abs(moved.Angle-60)<.1f && moved.Tail!=null &&
        Math.Abs(moved.Tail.Rotation+30)<.1f && moved.Steps.Count(s=>s.Action==RecipeAction.Pour)>1 &&
        moved.Steps.Any(s=>s.Action==RecipeAction.VortexArc),
        $"repeated draws replenish travel and rotate the tail by the actual turn {moved?.Angle}");
    var end=moved!.Position+new Point2(1,0).Rotate(60)+new Point2(6,0).Rotate(-30);
    var steps=moved.Steps.Concat(new[]{
        new RecipeStep("b","",0,"",end,RecipeAction.Stir,60,travelDistance:7,stirToEnd:true),
        new RecipeStep("effect:Test","",0,"",end,RecipeAction.Collect,60,amount:3)}).ToArray();
    var replay=RecipeReplay.Run(Setup(end),new RecipePlan(1,"Water/Test",steps,"",saltGrains:90),correctFinalPour:false);
    Check(replay.Success,"one salt rotation and repeated draws turn both queued ingredients: "+replay.Failure);
}

{
    // The only water segment crosses a whirlpool, but neither endpoint
    // touches it. Two units of unused path remain after the last stir.
    var ribbon=Herb("ribbon",0,-14);
    var from=new Point2(12,0);
    var target=new Point2(6,0);
    void CheckReturn(float offset,bool allowed,bool turnAway)
    {
        var center=new Point2(9,offset);
        var gate=new VortexDefinition("return",center,center,1.9f,new(19,0));
        var request=Make(new[]{ribbon},target,rotation:turnAway ? 90 : 0,sun:60,salt:120,
            portals:new[]{gate},allowVortex:allowed,safeOnly:false);
        var actions=new[]{
            new RecipeStep("ribbon","",1,"",default(Point2),queueOnly:true),
            new RecipeStep("Moon","",0,"",default(Point2),RecipeAction.Salt,90,amount:90),
            new RecipeStep("ribbon","",0,"",from,RecipeAction.Stir,90,12,stirToEnd:false),
            new RecipeStep("base:Water","",0,"",target,RecipeAction.Pour,60,6),
            new RecipeStep(turnAway?"Moon":"Sun","",0,"",target,RecipeAction.Salt,
                request.Target.Rotation,amount:turnAway ? 30 : 60),
            new RecipeStep("effect:Test","",0,"",target,RecipeAction.Collect,request.Target.Rotation)
        };
        var seed=new RecipePlan(1,request.Target.Id,actions,"",saltGrains:turnAway ? 120 : 150,
            materialCost:new MaterialCostLedger(request.Snapshot).Estimate(actions));
        var pool=new SharedParetoPool();
        Check(pool.Publish(request,new SearchCandidate(seed,target,request.Target.Rotation,1)),"paid return fixture");
        var held=new IngredientUsage(new Dictionary<string,int>(),new[]{ribbon.Id});
        var input=new ReachabilitySearch.Inputs{Pool=pool,Materials=new[]{
            new ReachabilitySearch.Material(ribbon,request.Snapshot.Inventory[0],held,new(1,0))}};
        var stats=new SearchDiagnostics();
        ReachabilitySearch.RefineReturns(request,new SearchOptions(2,maxIngredients:1),stats,
            new OrderConstraints(null,false),()=>false,default,new ReachabilitySearch.Frontier(input,0,1));
        var best=pool.At(1)!.Plan;
        if (!allowed || turnAway || offset>2)
            Check(ReferenceEquals(seed,best) && stats.PumpTests==0,"retain a necessary final dose");
        else
            Check(best.SaltGrains==90 && best.MaterialCost!.Added<seed.MaterialCost!.Added &&
                best.Steps.Count(s=>s.Action==RecipeAction.VortexArc)>1 &&
                best.Steps.Count(s=>s.Action==RecipeAction.Stir)==1 &&
                best.Steps[^1].ExpectedRemainingPathLength is >1.99f and <2.01f &&
                RecipeReplay.Run(request,best,correctFinalPour:false).Success,
                "free terminal rotation preserves the paid turn, stir and unused path");
    }
    CheckReturn(.35f,true,false);
    CheckReturn(.35f,false,false);
    CheckReturn(.35f,true,true);
    CheckReturn(3,true,false);
}

{
    // Only a suffix is useful. Both tests need a positive turn followed by
    // a negative turn, even though the requested effect is upright.
    void CheckCounterTurns(IngredientDefinition item,Point2 goal,int grains,VortexDefinition? jump=null)
    {
        var request=Make(new[]{item},goal,sun:grains,salt:grains,safeOnly:false,
            portals:jump==null ? null : new[]{jump});
        var pool=new SharedParetoPool();
        var input=new ReachabilitySearch.Inputs{Pool=pool,LimitedSteering=true};
        var lane=new ReachabilitySearch.Frontier(input,jump==null ? 0 : 1,2);
        var timer=System.Diagnostics.Stopwatch.StartNew();
        ReachabilitySearch.Find(request,new SearchOptions(5,maxIngredients:1,enableHybridAStar:false),
            new SearchDiagnostics(),3,new OrderConstraints(null,false),
            ()=>pool.At(1)!=null || timer.Elapsed.TotalSeconds>2,default,lane);
        var best=pool.At(1)?.Plan;
        Check(lane.CounterBest.ContainsKey(item.Id) && best!=null && best.IngredientCount==1 &&
            best.Steps[1].Action==RecipeAction.Pour &&
            best.Steps.Where(s=>s.Action==RecipeAction.Salt).Select(s=>s.IngredientId).SequenceEqual(new[]{"Moon","Sun"}) &&
            best.UsesVortex==(jump!=null) && best.MaterialCost!.Added<=1+grains*.2+.00001 &&
            RecipeReplay.Run(request,best,correctFinalPour:false).Success,
            "independent opposite turns after a full return, jump="+(jump!=null));
    }
    var curve=Herb("fold",2,-5,native:new Point2[]{default,new(0,4),new(-2,-1),new(2,-5)});
    CheckCounterTurns(curve,new Point2(-2,-4.5f).Rotate(4)+new Point2(2,-2),4);
    var via=Herb("bent",4,-4,native:new Point2[]{default,new(0,3),new(0,-2),new(2,-4),new(4,-4)});
    var gateAt=new Point2(0,-4).Rotate(6);
    CheckCounterTurns(via,new Point2(1,-11.5f),6,
        new VortexDefinition("small",gateAt,gateAt,.055f,new(0,-10)));
}

{
    var longOne=Make(new[]{Herb("one",16,0)},new(8,6),rotation:90,salt:90);
    var steer=new SearchRequest(longOne.World,longOne.Snapshot,longOne.Target,longOne.ContactRadius,
        Polyline.Empty,true,false,"headings",optimization:OptimizationMode.CountFirst);
    var options=new SearchOptions(1,maxIngredients:1,workers:3,enableReachability:true,enableHybridAStar:false);
    var outcomeByCount=new CooperativeSearchEngine().Search(steer,options);
    Check(outcomeByCount.Diagnostics!.GeometryLanes==options.Workers &&
        outcomeByCount.Candidates.Any(c=>c.Plan.IngredientCount==1 && RecipeReplay.Run(steer,c.Plan).Success),
        "one ingredient can share the heading search across workers");
}
{
    var axis=new Point2(1,0);
    var segment=new Polyline(new Point2[]{default,new(5,5)});
    var a=new ReachabilitySearch.Support(segment,axis,0,true);
    var b=new ReachabilitySearch.Support(new Polyline(new Point2[]{default,new(-4,4)}),axis,5,true);
    Check(a.Separated(a,8,1,.1f),"diagonal separation even with overlapping x and y bounds");
    Check(!a.Separated(b,4.5f,5.5f,.01f),"a partly stirred terminal stroke remains admissible");
    for (int k=0;k<48;k++)
    {
        var left=segment.AtDistance(k*segment.Length/48);
        var right=new Point2(-4,4)*(k%7/7f);
        var at=left+right;
        Check(!a.Separated(b,at.X-.5f,at.Y,0),"a reachable point beyond the contact on a pouring ray");
    }
    var reverse=new Polyline(new Point2[]{default,new(-1,0),new(8,0)});
    var longest=0f;
    ReachabilitySearch.DepartureWindows(reverse,0,default,1.1f,new(-1,0),(_,s,_)=>
        longest=Math.Max(longest,reverse.End.DistanceTo(reverse.AtDistance(s))));
    Check(Math.Abs(longest-9)<.001f,"use up reverse travel in the gate and retain the whole forward stroke");
    foreach (float diff in new[]{-85f,15f,70f})
    {
        float wanted=diff*.4f;
        float draw=ReachabilitySearch.DrawForTurn(10,diff,wanted,5);
        Check(Math.Abs(BrewingSimulator.PourRotation(new(10,0),new(10-draw,0),default,-diff,0,5)-wanted)<.001f,
            "invert both capped and proportional pour laws");
    }
}

{
    // Two identical clockwise curves flatten to six units east. Each
    // new ingredient needs its own two turns and resets the path heading.
    var curve=Herb("curl",0,-1,native:new Point2[]{default,new(1,0),new(1,-1),new(0,-1)});
    var setup=Make(new[]{curve},new(6,0),stock:2,salt:360);
    var req=new SearchRequest(setup.World,setup.Snapshot,setup.Target,setup.ContactRadius,
        Polyline.Empty,true,false,"tangent-chain",optimization:OptimizationMode.CountFirst,rainbowCap:RainbowCapMode.Salted);
    var answer=new CooperativeSearchEngine().Search(req,new SearchOptions(1,maxIngredients:2,workers:1,
        enableReachability:true,enableHybridAStar:false));
    Check(answer.Diagnostics!.TangentPlans>0 && answer.Candidates.Any(c=>c.Plan.IngredientCount==2 &&
        RecipeReplay.Run(req,c.Plan,correctFinalPour:false).Success),"tangent control continues through a second ingredient");
}

// Many distinct ingredients can all reach the same gate. The exit must
// remain available, but a full queue of identical landings cannot replace
// all walks. This target requires three more strokes after the teleport.
{
    var gate = new VortexDefinition("jump", new(2,0), new(2,0), .35f, new(17,0),
        new Polyline(new Point2[]{default,new(15,0)}));
    var items = Enumerable.Range(0,12).Select(i=>Herb("line"+i,2,0,1)).ToArray();
    var query = Make(items,new(23.32f,0),stock:8,tier:1,portals:new[]{gate});
    var stats = new SearchDiagnostics();
    var order = new OrderConstraints(null,false);
    var lane = new ReachabilitySearch.Frontier(new ReachabilitySearch.Inputs(),0,1);
    var answer = ReachabilitySearch.Find(query,new SearchOptions(3,beamWidth:8,maxIngredients:4),
        stats,1,order,()=>false,default,lane);
    Check(answer!=null && answer.Plan.IngredientCount==4 && answer.Plan.Steps.Count(s=>s.Action==RecipeAction.Vortex)==1 &&
        RecipeReplay.Run(query,answer.Plan,correctFinalPour:false).Success,"one real portal and three strokes beyond it");
    Check(stats.SkippedLandings>0 && stats.BeamLandings>0 && lane.Nodes!.Count<=8,
        "redundant full-health portal simulations skipped without losing the exit");

    var used = new IngredientUsage(new Dictionary<string,int>(),items.Select(i=>i.Id).ToArray());
    var materials = items.Select((m,i)=>new ReachabilitySearch.Material(m,query.Snapshot.Inventory[i],used,new(1,0))).ToArray();
    ReachabilitySearch.Prefix Hit(string id,double price=1,float hp=1,float angle=0,ReachabilitySearch.Remainder? tail=null)
        => new(gate.ExitCenter,Array.Empty<RecipeStep>(),used.Add(id),price,hp,angle,1,tail);
    var low = Hit("line0");
    var high = Hit("line1",price:2);
    bool Covers(ReachabilitySearch.Prefix a,ReachabilitySearch.Prefix b,OrderConstraints? constraints=null)
        => ReachabilitySearch.CoversLanding(a,b,materials,4,constraints??order);
    Check(Covers(low,high) && !Covers(high,low),"cheaper equivalent exit can cover the expensive one");
    Check(!Covers(Hit("line0",hp:.6f),high) && !Covers(Hit("line0",angle:20),high) &&
        !Covers(low,Hit("line1",tail:new ReachabilitySearch.Remainder(materials[1],0,.5f))),
        "preserve health, angle and unspent stroke on exit");
    var mandatory = new CustomerOrder("need",new[]{"Test"},
        new[]{new RequirementSnapshot("QuestRequirementNeedOneParticularIngredient","",true,true,"line1",1)});
    Check(!Covers(low,high,new OrderConstraints(mandatory,true)),"same portal but different mandatory ingredient");
    var scarce = Make(items,new(23.32f,0),stock:1);
    materials[0] = new ReachabilitySearch.Material(items[0],scarce.Snapshot.Inventory[0],used,new(1,0));
    Check(!Covers(low,high),"cheaper arrival already spent the only remaining copy");
}
{
    // A motion away from the target makes no radial progress. Continuation
    // must retain the history and must not equate a stall with success.
    var away = Make(new[]{Herb("east",1,0,1)},new(-20,0),stock:10,tier:1);
    var lane = new ReachabilitySearch.Frontier(new ReachabilitySearch.Inputs(),0,1);
    var stats = new SearchDiagnostics();
    foreach (var cap in new[]{5,9})
        Check(ReachabilitySearch.Find(away,new SearchOptions(2,maxIngredients:cap),stats,1,
            new OrderConstraints(null,false),()=>false,default,lane)==null,"stall keeps physical checks "+cap);
    Check(stats.StagnantLayers>=6 && lane.Depth==8 && stats.BestRayGap==20,"stall persists across checkpoints");
}

{
    var goal=new Point2(2.88f,0)+new Point2(2.74f,0).Rotate(20);
    var r=Make(new[]{Herb("short",3,0,.91f)},goal,stock:2,rotation:90,salt:90);
    var memory=new SharedParetoPool();
    var diagnostics=new SearchDiagnostics();
    var timer=Stopwatch.StartNew();
    ReachabilitySearch.Find(r,new SearchOptions(1,maxIngredients:3),diagnostics,3,new OrderConstraints(null,false),
        ()=>timer.Elapsed.TotalSeconds>1 || memory.At(2)!=null,default,
        new ReachabilitySearch.Frontier(new ReachabilitySearch.Inputs{Pool=memory},0,1));
    Check(diagnostics.RotatedPairWins==1 && memory.At(2) is { } pair &&
        pair.Plan.SaltGrains==90 && pair.Plan.Steps[^2].Action==RecipeAction.Salt &&
        pair.Plan.Steps[^2].Amount>50 && RecipeReplay.Run(r,pair.Plan).Success,
        "slight course change and a large terminal dose share the mandatory salt");
}

// Verify exact ray clips against constructed witnesses, including rotated axes,
// antiparallel pairs and zero-width end tracks. No timer or solver involved.
var random = new Random(739);
for (var i = 0; i < 512; i++)
{
    float Next() => (float)random.NextDouble();
    var axis = new Point2(1, 0).Rotate(i % 5 == 0 ? 0 : Next() * 360);
    var p = new Point2(Next() * 4 + .5f, i % 5 == 0 ? 0 : 4 * Next() - 2);
    var q = i % 7 == 0 ? p * -1 : new Point2(3 * Next() - 1, i % 5 == 0 ? 0 : Next() * 3 - 1);
    var a = IngredientPathProfile.For(Herb("a", p.X, p.Y, i % 11 == 0 ? 1 : .2f), 1);
    var b = IngredientPathProfile.For(Herb("b", q.X, q.Y), 1);
    var target = a.EndAtGrind(Next()) + b.EndAtGrind(Next()) - axis * Next();
    var ok = PourRayTrack.Build(a, axis).Visit(PourRayTrack.Build(b, axis), Point2.Dot(axis, target),
        Point2.Cross(axis, target), 0, (s,t) =>
        {
            var end = a.Full.AtDistance(s) + b.Full.AtDistance(t);
            return Point2.Dot(axis, end-target) >= -.0001f && Math.Abs(Point2.Cross(axis, end-target)) < .0001f;
        }, () => false);
    Check(ok, "missed constructed ray witness " + i);
}

var east = Herb("east", 4, 0);
{
    // A mod registers its own namespaced ID after the vanilla materials. Only the last
    // entry can reach this target, even with the rest of the inventory available.
    const string id = "BigOrangeOrchard.STAR_ANISE";
    var items = Enumerable.Range(0, 97).Select(i => Herb("away" + i, -2, 0))
        .Append(Herb(id, 6, 0, .178f)).ToArray();
    var request = Make(items, new(6, 0));
    var candidate = Probe(request, 1);
    Check(candidate?.Plan.Steps.Single(s => s.Action == RecipeAction.Ingredient).IngredientId == id,
        "late namespaced ingredient survives search and replay");
    var used = new IngredientUsage(new Dictionary<string,int>(), items.Select(i => i.Id).ToArray());
    var added = used.Add(id);
    Check(!used.ContainsKey(id) && added[id] == 1 && added.AddedKinds == 1 && !added.ContainsKey("away0"),
        "modded stock use is isolated from the parent and other ingredients");
}
{
    foreach (var size in new[] { 72, 73, 98, 126, 127 })
    {
        var initial = new PackedInventory(Enumerable.Repeat(40, size).ToArray());
        var branch = initial;
        for (var i = 0; i < size; ++i)
            for (var use = 0; use < i % 37; ++use) branch = branch.Take(i);
        Check(Enumerable.Range(0, size).All(i => initial[i] == 40 && branch[i] == 40 - i % 37),
            "inline and overflow stock retain exact independent counts at size " + size);
    }
}
{
    var far=Make(new[]{Herb("tiny",1,0)},new(36,0),stock:36);
    var opt=new SearchBudget(2).Options(0,0);
    var plan=Probe(far,opt.MaxIngredients);
    Check(plan?.Plan.IngredientCount==36 && new SharedParetoPool().Publish(far,plan),
        "limited inventory may need more than 31 of the same ingredient");
    var counts=new IngredientUsage(new Dictionary<string,int>{{"a",2}},new[]{"a"});
    for (int j=0;j<64;j++) counts=counts.Add("a");
    Check(counts["a"]==66,"overflow count includes ingredients already in the pot");
}
{
    var query=Make(new[]{Herb("short",3,0),Herb("wrong",0,-2),Herb("back",-2,0),
        Herb("expensive",9,0)},new(7.5f,0),stock:3);
    var expensive=Probe(query,1)!;
    var memory=new SharedParetoPool();
    Check(memory.Publish(query,expensive),"verified high-cost seed in support unit test");
    var used=new IngredientUsage(new Dictionary<string,int>(),query.World.Ingredients.Select(m=>m.Id).ToArray());
    var inputs=new ReachabilitySearch.Inputs { Pool=memory,Materials=query.World.Ingredients.Select((m,i)=>
        new ReachabilitySearch.Material(m,query.Snapshot.Inventory[i],used,new(1,0))).ToArray() };
    var diagnostics=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(query,new SearchOptions(2,maxIngredients:4),diagnostics,
        new OrderConstraints(null,false),()=>false,default,new ReachabilitySearch.Frontier(inputs,0,1));
    Check(diagnostics.HullWins>0 && memory.GoalGold(3)==3 && RecipeReplay.Run(query,memory.At(3)!.Plan).Success,
        "support functions find a cheaper three-material family");
    var rotatingLane=new ReachabilitySearch.Frontier(inputs,0,1);
    int clockChecks=0;
    for (int slice=0;slice<4;slice++)
    {
        clockChecks=0;
        ReachabilitySearch.RefitPool(query,new SearchOptions(2,maxIngredients:4),new SearchDiagnostics(),
            new OrderConstraints(null,false),()=>++clockChecks>1,default,rotatingLane);
    }
    Check(rotatingLane.Round==4,"a short slice advances even when it ends before the last refiner");
}
{
    var query=Make(new[]{Herb("east",3,0),Herb("up",0,3)},new(6,3),stock:2,
        settings:new PhysicsSettings(.04f,default,instantRegeneration:false,regeneration:.075f),
        walls:new[]{ZoneShape.Circle(ZoneKind.Excluded,new Point2(1.5f,0),.8f)});
    var memory=new SharedParetoPool();
    var used=new IngredientUsage(new Dictionary<string,int>(),query.World.Ingredients.Select(m=>m.Id).ToArray());
    var axis=new Point2(6,3)/MathF.Sqrt(45);
    var inputs=new ReachabilitySearch.Inputs { Pool=memory,Materials=query.World.Ingredients.Select((m,i)=>
        new ReachabilitySearch.Material(m,query.Snapshot.Inventory[i],used,axis)).ToArray() };
    var diagnostics=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(query,new SearchOptions(5,maxIngredients:3,memoryMiB:512,goldLimit:4),
        diagnostics,new OrderConstraints(null,false),()=>false,default,new ReachabilitySearch.Frontier(inputs,0,1));
    Check(diagnostics.MixtureWins==1 && memory.GoalGold(3)==4 && memory.At(3)!.Plan.Steps[0].IngredientId=="up" &&
        RecipeReplay.Run(query,memory.At(3)!.Plan).Success,"cost family orders repeated materials around a wall");
}
{
    var query=Make(new[]{Herb("east",3,0),Herb("up",0,3)},new(9,3),stock:3,
        settings:new PhysicsSettings(.04f,default,instantRegeneration:false,regeneration:.075f),
        walls:new[]{ZoneShape.Circle(ZoneKind.Excluded,new Point2(1.5f,0),.8f)});
    var memory=new SharedParetoPool();
    var used=new IngredientUsage(new Dictionary<string,int>(),query.World.Ingredients.Select(m=>m.Id).ToArray());
    var axis=new Point2(9,3)/MathF.Sqrt(90);
    var inputs=new ReachabilitySearch.Inputs { Pool=memory,Materials=query.World.Ingredients.Select((m,i)=>
        new ReachabilitySearch.Material(m,query.Snapshot.Inventory[i],used,axis)).ToArray() };
    var diagnostics=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(query,new SearchOptions(5,maxIngredients:4,memoryMiB:512,goldLimit:5),
        diagnostics,new OrderConstraints(null,false),()=>false,default,new ReachabilitySearch.Frontier(inputs,2,4));
    Check(diagnostics.MeetMixWins==1 && memory.GoalGold(3)==5 && memory.At(4)!.Plan.Steps[0].IngredientId=="up" &&
        RecipeReplay.Run(query,memory.At(4)!.Plan).Success,"two interior grinds connect repeated forward and reverse moves");
}
{
    foreach (float shortfall in new[]{.004f,.04f})
    {
        var query=Make(new[]{Herb("short",3,0)},new(9+shortfall,0),stock:3,
            settings:new PhysicsSettings(.04f,default,instantRegeneration:false,regeneration:.075f));
        var memory=new SharedParetoPool();
        var used=new IngredientUsage(new Dictionary<string,int>(),new[]{"short"});
        var material=new ReachabilitySearch.Material(query.World.Ingredients[0],query.Snapshot.Inventory[0],
            used,new Point2(1,0));
        var inputs=new ReachabilitySearch.Inputs{Pool=memory,Materials=new[]{material}};
        var diagnostics=new SearchDiagnostics();
        ReachabilitySearch.RefitPool(query,new SearchOptions(5,maxIngredients:3,memoryMiB:512,goldLimit:3),
            diagnostics,new OrderConstraints(null,false),()=>false,default,new ReachabilitySearch.Frontier(inputs,0,1));
        if (shortfall<.01f)
            Check(diagnostics.MixtureWins==1 && memory.At(3) is {} found &&
                RecipeReplay.Run(query,found.Plan).Tier==3,"three full strokes stop inside the grade disk short of its centre");
        else Check(memory.At(3)==null,"broadening the proposals must not change the grade boundary");
    }
}
{
    var r=Make(new[]{Herb("bargain",5,0),Herb("lift",0,3),Herb("costly",3,0)},new(3,3));
    var pieces=new[]{
        new RecipeStep("costly","",1,"",new(3,0),expectedRemainingPathLength:0),
        new RecipeStep("lift","",1,"",new(3,3),expectedRemainingPathLength:0),
        new RecipeStep("effect:Test","",0,"",new(3,3),RecipeAction.Collect)
    };
    var old=new RecipePlan(1,"Water/Test",pieces,"",materialCost:new MaterialCost(0,5));
    var offers=new SharedParetoPool();
    Check(offers.Publish(r,new SearchCandidate(old,new(3,3),0,1)),"paid approach before prefix exchange");
    var bank=new ReachabilitySearch.Approaches(128);
    var held=new IngredientUsage(new Dictionary<string,int>(),r.World.Ingredients.Select(m=>m.Id).ToArray());
    var input=new ReachabilitySearch.Inputs { Pool=offers, Samples=bank,
        Materials=r.World.Ingredients.Select((m,i)=>new ReachabilitySearch.Material(m,r.Snapshot.Inventory[i],held,
            new(.70710678f,.70710678f))).ToArray() };
    bank.Record(new ReachabilitySearch.Prefix(new(5,0),new[]{input.Materials[0].Step(1)},held.Add("bargain"),1,1,0,1));
    var diagnostics=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(r,new SearchOptions(2,maxIngredients:2),diagnostics,new OrderConstraints(null,false),
        ()=>false,default,new ReachabilitySearch.Frontier(input,2,4));
    Check(diagnostics.ExchangeWins==1 && offers.GoalGold(3)==3 && offers.At(2) is { } improved &&
        improved.Plan.Steps[1].Action==RecipeAction.Pour && RecipeReplay.Run(r,improved.Plan).Success,
        "exchange a cheaper approach on the radial extension of a different worker's stop");
    Check(new ReachabilitySearch.Approaches(128).At(ReachabilitySearch.Approaches.Bin(5),0)==null,
        "new search cannot read the prior request's approaches");
    input.Samples=null;
    input.Pool=new SharedParetoPool();
    Check(input.Pool.Publish(r,new SearchCandidate(old,r.Target.Position,0,1)),"interval search fixture");
    var sub=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(r,new SearchOptions(5,maxIngredients:2),sub,new OrderConstraints(null,false),
        ()=>false,default,new ReachabilitySearch.Frontier(input,1,4));
    Check(sub.WindowFinishes>0 && sub.WindowStates>0 && input.Pool.At(2) is { } whole &&
        whole.Plan.Steps[^2].IngredientId=="lift" && whole.Plan.MaterialCost!.Added==3 &&
        input.Pool.At(1)==null && RecipeReplay.Run(r,whole.Plan).Success,
        "local geometry is only accepted after the remaining path and real goal replay successfully");
    var scarce=Make(new[]{Herb("needed",5,0),Herb("start",3,0)},new(8,0));
    var original=new RecipePlan(1,"Water/Test",new[]{
        new RecipeStep("start","",1,"",new(3,0),expectedRemainingPathLength:0),
        new RecipeStep("needed","",1,"",new(8,0),expectedRemainingPathLength:0),
        new RecipeStep("effect:Test","",0,"",scarce.Target.Position,RecipeAction.Collect)
    },"",materialCost:new MaterialCost(0,3));
    var only=new SharedParetoPool();
    Check(only.Publish(scarce,new SearchCandidate(original,scarce.Target.Position,0,1)),"one remaining unit in suffix");
    var unused=new IngredientUsage(new Dictionary<string,int>(),scarce.World.Ingredients.Select(m=>m.Id).ToArray());
    var limited=new ReachabilitySearch.Inputs{Pool=only,Materials=scarce.World.Ingredients.Select((m,i)=>
        new ReachabilitySearch.Material(m,scarce.Snapshot.Inventory[i],unused,new(1,0))).ToArray()};
    var missing=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(scarce,new SearchOptions(2,maxIngredients:2),missing,new OrderConstraints(null,false),
        ()=>false,default,new ReachabilitySearch.Frontier(limited,1,4));
    Check(missing.WindowSearches>0 && missing.WindowTrials==0 && missing.WindowFinishes==0 && only.GoalGold(3)==3 && only.At(1)==null,
        "a cheap prefix that consumes the suffix's only herb never replaces the full solution");
}
var up = Herb("up", 0, 4);
{
    var l=Herb("turn",6,4,native:new Point2[]{default,new(6,0),new(6,4)});
    var r=Make(new[]{l,Herb("exit",0,6,.98f),Herb("diagonal",3,4,.98f)},new(3,10));
    var pieces=new[]{
        new RecipeStep("diagonal","",1,"",new(3,4),expectedRemainingPathLength:0),
        new RecipeStep("exit","",1,"",new(3,10),expectedRemainingPathLength:0),
        new RecipeStep("effect:Test","",0,"",r.Target.Position,RecipeAction.Collect)
    };
    var old=new RecipePlan(1,"Water/Test",pieces,"",materialCost:new MaterialCost(0,5));
    var offers=new SharedParetoPool();
    Check(offers.Publish(r,new SearchCandidate(old,r.Target.Position,0,1)),"paid diagonal before interior repair");
    var held=new IngredientUsage(new Dictionary<string,int>(),r.World.Ingredients.Select(m=>m.Id).ToArray());
    var input=new ReachabilitySearch.Inputs { Pool=offers,
        Materials=r.World.Ingredients.Select((m,i)=>new ReachabilitySearch.Material(m,r.Snapshot.Inventory[i],held,
            r.Target.Position/r.Target.Position.Length)).ToArray() };
    var diagnostics=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(r,new SearchOptions(3,maxIngredients:2),diagnostics,new OrderConstraints(null,false),
        ()=>false,default,new ReachabilitySearch.Frontier(input,0,4));
    Check(diagnostics.DetourWins>0 && diagnostics.LocalFinishes>0 && offers.GoalGold(3)==3 &&
        offers.At(2) is { } repaired && repaired.Plan.Steps[1].Action==RecipeAction.Pour &&
        repaired.Plan.Steps.Where(s=>s.Action==RecipeAction.Ingredient).All(s=>s.GrindFraction>=0 && s.GrindFraction<=1) &&
        RecipeReplay.Run(r,repaired.Plan).Success,"repair an interior stop without copying stir distance into grind");
}
{
    var a=new VortexDefinition("in",new(.53f,0),new(.53f,0),.48f,new(6,0),
        new Polyline(new Point2[]{default,new(5.47f,0)}));
    var b=new VortexDefinition("rim",new(8,-1.4f),new(8,-1.4f),1.8f,new(4,-10),
        new Polyline(new Point2[]{default,new(-4,-8.6f)}));
    var r=Make(new[]{Herb("short",8,0),Herb("costly",12,-1.25f)},new(12,-1.25f),portals:new[]{a,b});
    var pieces=new[]{
        new RecipeStep("costly","",1,"",r.Target.Position,expectedRemainingPathLength:0),
        new RecipeStep("effect:Test","",0,"",r.Target.Position,RecipeAction.Collect)
    };
    var old=new RecipePlan(1,"Water/Test",pieces,"",materialCost:new MaterialCost(0,2));
    var offers=new SharedParetoPool();
    Check(offers.Publish(r,new SearchCandidate(old,r.Target.Position,0,1)),"long material for linked spirals");
    var held=new IngredientUsage(new Dictionary<string,int>(),r.World.Ingredients.Select(m=>m.Id).ToArray());
    var input=new ReachabilitySearch.Inputs { Pool=offers,
        Materials=r.World.Ingredients.Select((m,i)=>new ReachabilitySearch.Material(m,r.Snapshot.Inventory[i],held,
            r.Target.Position/r.Target.Position.Length)).ToArray() };
    var diagnostics=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(r,new SearchOptions(5,maxIngredients:3),diagnostics,new OrderConstraints(null,false),
        ()=>false,default,new ReachabilitySearch.Frontier(input,2,4));
    Check(diagnostics.LinkFinishes>0 && offers.GoalGold(3)==1 && offers.At(1) is { } reduced &&
        reduced.Plan.Steps.Any(s=>s.Action==RecipeAction.Vortex) &&
        reduced.Plan.Steps.Any(s=>s.Action==RecipeAction.VortexArc) && RecipeReplay.Run(r,reduced.Plan).Success,
        "one ingredient pays for a flight, a second spiral and the terminal crossing");
}
var diagonal = Make(new[] { east, up }, new(2.31f, 2.79f));
var hit = Probe(diagonal, 2);
Check(hit != null && hit.Plan.IngredientCount == 2 && hit.Plan.Steps.Any(s=>s.Action==RecipeAction.Pour),
    "joint interior solution then pour");
Check(hit!.Plan.Steps.Take(2).All(s => Math.Abs(s.GrindFraction * 4 - Math.Round(s.GrindFraction * 4)) > .002),
    "two non-template grind values");
var obstacle = ZoneShape.Circle(ZoneKind.Excluded, new Point2(1.2f, 0), .45f);
{
    // East/north/east. Move the corner sideways while keeping the sum of
    // both eastward grinds fixed. Both moves have to be physically legal.
    var wall=ZoneShape.Circle(ZoneKind.Excluded,new(2.1f,1),.4f);
    var world=Make(new[]{east,up},new(4,2),stock:2,walls:new[]{wall}).World;
    var sim=new BrewingSimulator(world.Map,world.Physics,useAtlas:false);
    bool Walk(float x,float y,float dx) =>
        sim.Move(default,new(x,0),0,1).Success && sim.Move(new(x,0),new(x,y),0,1).Success &&
        sim.Move(new(x,y),new(x+dx,y),0,1).Success;
    var motion=new float[3];
    Check(!Walk(2,2,2) && ReachabilitySearch.Slide(new Point2[]{new(1,0),new(0,1),new(1,0)},
        new[]{-1f,0,0},motion,.6f) && Walk(2+motion[0],2+motion[1],2+motion[2]) &&
        Math.Abs(motion[0]+motion[2])<.001f && Math.Abs(motion[1])<.001f,
        "null-space grind correction clears wall and preserves endpoint");
    Check(!ReachabilitySearch.Slide(new Point2[]{new(1,0),new(0,1)},new[]{1f,0},new float[2],.1f),
        "no spurious correction when the endpoint fixes every control");
}
var cornerSpin=Make(new[]{Herb("rail",3,0)},new(3,3),2,walls:new[]{obstacle},rotation:90,salt:90);
var steeredAround=new CooperativeSearchEngine().Search(cornerSpin,new SearchOptions(1,maxIngredients:3,
    workers:1,enableReachability:true,enableHybridAStar:false));
Check(steeredAround.Candidates.Any(c=>c.Plan.IngredientCount==2 && c.Plan.SaltGrains==90 &&
    c.Plan.Steps[0].QueueOnly && c.Plan.Steps[1].Action==RecipeAction.Salt &&
    RecipeReplay.Run(cornerSpin,c.Plan).Success), "pay target salt on first material to turn a corner");
var bundle=Make(new[]{Herb("rail",3,0)},new(0,8.3f),3,rotation:90,salt:90);
var bundled=new CooperativeSearchEngine().Search(bundle,new SearchOptions(1,maxIngredients:3,
    workers:1,enableReachability:true,enableHybridAStar:false));
Check(bundled.Candidates.Any(c=>c.Plan.IngredientCount==3 && c.Plan.SaltGrains==90 &&
    c.Plan.Steps.Take(3).All(s=>s.QueueOnly) && c.Plan.Steps[3].Action==RecipeAction.Salt &&
    RecipeReplay.Run(bundle,c.Plan).Success),"one purchase of rotation steers three queued ingredients");
var upright=Make(new[]{Herb("rail",3,0)},new(0,8.3f),3,salt:360);
var restored=new CooperativeSearchEngine().Search(upright,new SearchOptions(1,maxIngredients:3,
    workers:1,enableReachability:true,enableHybridAStar:false));
// The half-turn can be followed by a radial pull that also restores
// part of the angle. Charge the salt actually spent and verify the pose.
Check(restored.Candidates.Any(c=>c.Plan.IngredientCount==3 && c.Plan.SaltGrains is >0 and <=360 &&
    c.Plan.Steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)==c.Plan.SaltGrains &&
    c.Plan.Steps.Any(s=>s.Action==RecipeAction.Stir && s.ExpectedAngle>=89) &&
    Math.Abs(TierRules.DeltaAngle(c.Plan.Steps[^1].ExpectedAngle,0))<.26f &&
    RecipeReplay.Run(upright,c.Plan).Success),"count lane steers and restores an upright target");
var detour = Make(new[] { east, up }, new(2.31f, 2.79f), walls:new[] { obstacle });
{
    var reverseQuery=Make(new[]{Herb("e",3,0),Herb("n",0,3)},new(5.8f,3),stock:2);
    var found=new CooperativeSearchEngine().Search(reverseQuery,new SearchOptions(2,maxIngredients:4,workers:1));
    Check(found.Diagnostics?.BridgeWins>0 && found.Candidates.Any(c=>c.Plan.IngredientCount==3 &&
        RecipeReplay.Run(reverseQuery,c.Plan).Success),"translated reverse suffix joins through a continuous grind");
    var jump=new VortexDefinition("jump",new(2,0),new(2,0),.5f,new(4,4),
        new Polyline(new Point2[]{default,new(2,4)}));
    var jumpAndTail=Make(new[]{Herb("arc",4,0),Herb("raise",0,3)},new(6,7),portals:new[]{jump});
    var joined=new CooperativeSearchEngine().Search(jumpAndTail,new SearchOptions(2,maxIngredients:3,workers:1));
    Check(joined.Diagnostics?.BridgeWins>0 && joined.Candidates.Any(c=>c.Plan.IngredientCount==2 &&
        c.Plan.Steps.Any(s=>s.Action==RecipeAction.Vortex) && RecipeReplay.Run(jumpAndTail,c.Plan).Success),
        "finish the current path after flight and append a reverse suffix");
}
Check(Probe(detour, 2)?.Plan.Steps[0].IngredientId == "up", "same endpoint, blocked first order");
var teeth = new[] { 0,2,3,4 }.Select(x=>ZoneShape.Circle(ZoneKind.Excluded,new(x,1),.12f)).ToArray();
var gap = Probe(Make(new[]{east,up},new(2,2),walls:teeth),2);
Check(gap != null && gap.Plan.Steps[0].ExpectedPosition!.Value.X is > 2.2f and < 3.8f,
    "same two herbs, blocked endpoints and midpoint, interior reaches the ray");
Check(Probe(Make(new[] { east }, new(5, 0))) == null, "target beyond maximum reach");
Check(Probe(Make(new[] { east }, new(-2, 0))) == null, "negative ray");
Check(Probe(Make(new[] { east }, new(2, 0), walls: new[] { obstacle })) == null, "wall invalidates geometric hit");
Check(Probe(Make(new[] { east }, new(1.5f, 0), start: new(3,0), origin:new(-1,0)))?.Plan.IngredientCount==0,
    "shifted base and zero ingredients");
Check(Probe(Make(new[] { east }, new(6,0))) == null, "no double spending");
Check(Probe(Make(new[] { east }, new(6,0), stock:2))?.Plan.IngredientCount==2, "two copies");
Check(Probe(Make(new[] { east }, new(6,0), stock:2, rules:new[]{
    new RequirementSnapshot("QuestRequirementNoRepeatIngredients","",true,true,"",0) }))==null, "no repeat order");
Check(Probe(Make(new[] { east,up }, new(3,3), rules:new[]{
    new RequirementSnapshot("QuestRequirementMaxIngredients","",true,true,"",1) }))==null, "kind cap");
Check(Probe(diagonal, 1) == null && Probe(diagonal, gold:2.99) == null, "piece and gold caps");
Check(Probe(Make(new[] { east },new(2,0), pending:true))==null, "geometry rejects a pending queue");
Check(Probe(Make(new[] { east },new(2,0),rotation:20,salt:20))?.Plan.SaltGrains == 20,"salt correction");
Check(Probe(Make(new[] { east },new(2,0),rotation:20,salt:20,allowSalt:false))==null,"salt forbidden");
Check(Probe(Make(new[] { east },new(2,0),tier:2))?.Plan.PredictedTier==2, "tier two");
Check(Probe(Make(new[] { east },new(2,0),tier:1))?.Plan.PredictedTier==1, "tier one");
var crystal = Herb("crystal", 4, 0, crystal:true);
Check(Probe(Make(new[] { crystal },new(3,0), walls:new[]{obstacle}))?.Plan.Steps[0].IsTeleportation==true, "crystal flight");
{
    var gate=new VortexDefinition("rim",new(10.3f,0),new(10.3f,0),1.9f,new(1,-10),
        new Polyline(new Point2[]{default,new(-9.3f,-10)}));
    var query=Make(new[]{Herb("tilt",5,2),Herb("fall",5,-2),Herb("east",4,0)},new(14.5f,0),
        portals:new[]{gate});
    var memory=new SharedParetoPool();
    var used=new IngredientUsage(new Dictionary<string,int>(),query.World.Ingredients.Select(m=>m.Id).ToArray());
    var inputs=new ReachabilitySearch.Inputs{Pool=memory,Materials=query.World.Ingredients.Select((m,i)=>
        new ReachabilitySearch.Material(m,query.Snapshot.Inventory[i],used,new Point2(1,0))).ToArray()};
    var diagnostics=new SearchDiagnostics();
    ReachabilitySearch.RefitPool(query,new SearchOptions(5,maxIngredients:3,goldLimit:6),diagnostics,
        new OrderConstraints(null,false),()=>false,default,new ReachabilitySearch.Frontier(inputs,1,3));
    Check(diagnostics.SweepOriginWins==1 && memory.At(3) is {} full && full.Plan.UsesVortex &&
        RecipeReplay.Run(query,full.Plan).Success,"inverse spiral links two grinds to a free final stop");
}
{
    // Neither 32.123 nor 6.234 is a sampled grind. At least one horizontal
    // and one vertical control must be solved together between the fronts.
    foreach (int stock in new[] { 2, 3 })
    {
        var query = Make(new[]{ Herb("across",11.5f,0), Herb("above",0,10) },new(32.123f,6.234f),stock);
        var joinPool = new SharedParetoPool();
        var lane = new ReachabilitySearch.Frontier(new ReachabilitySearch.Inputs { Pool=joinPool },1,4);
        var d = new SearchDiagnostics();
        ReachabilitySearch.Find(query,new SearchOptions(4,maxIngredients:4),d,3,
            new OrderConstraints(null,false),()=>d.JoinHits>0 || lane.ControlsChecked,default,lane);
        if (stock==2)
            Check(d.JoinHits==0 && joinPool.At(4)==null,"joining fronts shares inventory between both sides");
        else
            Check(d.JoinOffers>0 && d.JoinHits==1 && joinPool.At(4) is { } found &&
                found.Plan.Steps.Count(s=>s.Action==RecipeAction.Ingredient && s.GrindFraction is > 0 and < 1)>=2 &&
                RecipeReplay.Run(query,found.Plan).Success,"two continuous grinds join forward and reverse approaches");
    }
}
{
    // The entry is two units into the path, well before the shortest
    // grind (5.6). The exit alone misses the target, as does the full tail.
    var gate = new VortexDefinition("split", new(2,0), new(2,0), .35f, new(28,10),
        new Polyline(new Point2[] { default, new(26,10) }));
    foreach (var isCrystal in new[] { false, true })
    {
        var query = Make(new[] { Herb("one",8,0,.7f,isCrystal) }, new(32,10), portals:new[] { gate });
        var splitPool = new SharedParetoPool();
        var lane = new ReachabilitySearch.Frontier(new ReachabilitySearch.Inputs { Pool=splitPool },3,4);
        var d = new SearchDiagnostics();
        ReachabilitySearch.Find(query,new SearchOptions(4,maxIngredients:4),d,3,
            new OrderConstraints(null,false),()=>d.JoinHits>0 || lane.ControlsChecked,default,lane);
        if (isCrystal)
            Check(d.JoinHits==0 && splitPool.At(1)==null,"crystal flight cannot stop in the middle to enter a portal");
        else
            Check(d.JoinHits==1 && splitPool.At(1) is { } found && found.Plan.IngredientCount==1 &&
                found.Plan.Steps[0] is { StirToEnd:false, GrindFraction: > .1f and < .3f, TravelDistance: > 1.9f and < 2.1f } &&
                found.Plan.Steps[1] is { Action: RecipeAction.Vortex, ExpectedRemainingPathLength: > 3.9f and < 4.1f } &&
                found.Plan.Steps[2] is { Action: RecipeAction.Stir, StirToEnd:true } &&
                RecipeReplay.Run(query,found.Plan).Success,"one partial grind survives a mid-path portal with paid tail intact");
    }
}
var portal = new VortexDefinition("one", new(2.27f,0), new(2.27f,0), .25f, new(11,0),
    new Polyline(new Point2[] { default, new(8.73f,0) }));
Check(Probe(Make(new[]{east}, new(10,0), portals:new[]{portal}), 1)?.Plan.UsesVortex == true,
    "one-ingredient portal exit and pour");
{
    var gate=new VortexDefinition("rim",new(6,0),new(6,0),1.9f,new(18,-4),
        new Polyline(new Point2[]{default,new(12,-4)}));
    var wall=ZoneShape.Box(ZoneKind.Excluded,new(7.3f,1.1f),new(1,0),new(0,1),new(.68f,1.1f));
    var r=Make(new[]{Herb("over",6,1.7f,.999f,true)},gate.ExitCenter,walls:new[]{wall},portals:new[]{gate});
    var sim=new BrewingSimulator(r.World.Map,r.World.Physics,allowVortex:true,useAtlas:false);
    Check(!sim.SimulateVortex(gate,new(6,1.7f),0,1,.45f,out _).Success,"rim blocks uninterrupted heating");
    var via=Probe(r,1);
    Check(via?.Plan.Steps.Count(s=>s.Action==RecipeAction.VortexArc)>=2 &&
        via.Plan.Steps.Count(s=>s.Action==RecipeAction.Pour)>=2 && via.Plan.IngredientCount==1,
        "alternate heating and radial pulls around a blocked rim for one ingredient");
    var free=new VortexDefinition("free",new(6,0),new(6,0),1.9f,new(1,-10),
        new Polyline(new Point2[]{default,new(-5,-10)}));
    var curve=Make(new[]{Herb("up",0,4)},new(7.32f,4.25f),start:new(6,1.7f),portals:new[]{free});
    var memory=new SharedParetoPool();
    var diagnostics=new SearchDiagnostics();
    var timer=Stopwatch.StartNew();
    ReachabilitySearch.Find(curve,new SearchOptions(1,maxIngredients:3),diagnostics,3,new OrderConstraints(null,false),
        ()=>timer.Elapsed.TotalSeconds>1 || memory.At(1)!=null,default,
        new ReachabilitySearch.Frontier(new ReachabilitySearch.Inputs{Pool=memory},0,1));
    Check(diagnostics.SweepWins>0 && memory.At(1) is { } bent && bent.Plan.Steps[0].Action==RecipeAction.VortexArc &&
        RecipeReplay.Run(curve,bent.Plan).Success,"solve a free spiral stop and next paid contour jointly");
}
{
    var gates=new[]{
        new VortexDefinition("first",new(.8f,0),new(.8f,0),.21f,new(9,5),
            new Polyline(new Point2[]{default,new(8.2f,5)})),
        new VortexDefinition("last",new(10.2f,5),new(10.2f,5),.21f,new(20,10),
            new Polyline(new Point2[]{default,new(9.8f,5)}))
    };
    var chain=Make(new[]{Herb("line",6,0)},new(22,10),portals:gates);
    var answer=new CooperativeSearchEngine().Search(chain,new SearchOptions(1,maxIngredients:1,workers:1,
        enableReachability:true,enableHybridAStar:false));
    Check(answer.Candidates.Any(c=>c.Plan.IngredientCount==1 &&
        c.Plan.Steps.Count(s=>s.Action==RecipeAction.Vortex)==2 && RecipeReplay.Run(chain,c.Plan).Success),
        "one paid stroke traverses two portals and stops mid-suffix");
}
{
    // A Stay belongs to one collider, even in a cluster. Once one
    // shape registers its kind, other kinds and hard hits still count.
    var ticks=new PhysicsSettings(.01f,default,heal:.2f,clearance:0,
        coldStirArc:.015f,fixedDeltaTime:.005f,useTriggerUpdates:true);
    var danger=ZoneShape.Circle(ZoneKind.Strong,default,3);
    var recovery=ZoneShape.Circle(ZoneKind.Heal,default,3);
    var edge=ZoneShape.Circle(ZoneKind.Excluded,new(.75f,0),.04f);
    var stroke=new Polyline(new Point2[]{default,new(1,0)});
    StirResult Run(params ZoneShape[] zones)
    {
        var test=new MapGeometry(3,new Bounds2(-4,-4,4,4),zones);
        return new BrewingSimulator(test,ticks,useAtlas:false).StirPhysical(default,stroke,0,1);
    }
    var one=Run(danger);
    var twins=Run(danger,ZoneShape.Circle(ZoneKind.Strong,new(.2f,0),2));
    var withRecovery=Run(danger,danger,recovery);
    Check(one.Success && one.Health==twins.Health && withRecovery.Success &&
        withRecovery.Health>one.Health && withRecovery.Health<1 && Run(recovery,danger).Health==withRecovery.Health,
        "clustered impacts are idempotent per kind and preserve healing");
    Check(!Run(danger,recovery,edge).Success && !Run(edge,danger,danger).Success,
        "matching all active trigger kinds cannot bypass a hard edge");
    var delayed=Run(ZoneShape.Circle(ZoneKind.Strong,new(0,.38f),.03f),danger);
    Check(delayed.Health==one.Health,"an inactive first shape cannot hide a later collider");
}
{
    var splitWall=new MapGeometry(3,new Bounds2(-10,-10,10,10),new[]{
        ZoneShape.Box(ZoneKind.Strong,new(.8f,0),new(1,0),new(0,1),new(.8f,.5f)),
        ZoneShape.Box(ZoneKind.Strong,new(2.46f,0),new(1,0),new(0,1),new(.8f,.5f))});
    var settings=new PhysicsSettings(.005f,default,clearance:0,coldStirArc:.02f,
        fixedDeltaTime:.005f,useTriggerUpdates:true);
    var sim=new BrewingSimulator(splitWall,settings,useAtlas:false);
    var stroke=new Polyline(new Point2[]{default,new(5,0)});
    var ok=sim.StirPhysical(new(-1,0),stroke,0,1);
    var delayed=sim.WithRenderCadence(30).StirPhysical(new(-1,0),stroke,0,1);
    var repeat=sim.StirPhysical(new(-1,0),stroke,0,1);
    float firstStep=0;
    var batch=sim.WithSpoonFrames(30,brakeAtWalls:false).StirPhysical(new(-1,0),stroke,0,1,observe:(d,_,_)=>
    {
        if (firstStep==0) firstStep=d;
    });
    Check(Math.Abs(firstStep-4f/30*(1-MathF.Pow(.9f,6)))<.00001f,
        "one spoon input is drained by six fixed ticks before the first render");
    float firstMove=-1;
    var quick=sim.WithSpoonFrames(400).StirPhysical(new(-1,3),stroke,0,1,observe:(arc,_,_)=>
    {
        if (firstMove<0) firstMove=arc;
    });
    Check(quick.Success && Math.Abs(firstMove-.002f)<.0000001f &&
        quick.EndPosition.DistanceTo(new(4,3))<.00001f,
        "two render inputs queue before the first physics tick at 400 Hz");
    Check(!batch.Success,"the driver cannot assume a regeneration frame in a narrow gap");
    var close=new Point2(-1,.506f);
    var normal=sim.WithSpoonFrames(60).StirPhysical(close,stroke,0,1);
    var margin=sim.WithBoneMargin(60,0,.003f).StirPhysical(close,stroke,0,1);
    Check(normal.Minimum==1 && margin.Minimum<.8f &&
        sim.WithSpoonFrames(60).StirPhysical(close,stroke,0,1).Minimum==1,
        "an expanded wall probe does not alter live collision radii");
    Check(sim.SpoonScale(new(-.08f,0),0,1f/30)<sim.SpoonScale(new(-.2f,0),0,1f/30),
        "narrower input around the actual wall edge");
    foreach (int hz in new[]{30,60,90,120,144,165,240})
        Check(sim.WithSpoonFrames(hz,.3f).StirPhysical(new(-1,0),stroke,0,1).Success,
            "resolve safe gap with different spoon frame rates");
    Check(sim.SpoonScale(new(-1,0),0,1f/30)==1 && sim.SpoonScale(new(-.2f,0),0,1f/30)<.16f,
        "precision is localized to the approach to the bone wall");
    foreach (var rate in new[]{30,60,90,120,144,165,200,210,240,300,360})
    foreach (var phase in new[]{0f,.35f,.7f})
    {
        var clean=sim.WithSpoonFrames(rate,phase).StirPhysical(new(-1,3),stroke,0,1);
        Check(clean.Success && clean.Health==1 && clean.EndPosition.DistanceTo(new(4,3))<.00001f,
            "frame aggregation conserves residual stroke length");
    }
    Check(ok.Success && !delayed.Success && repeat.Success && ok.Minimum==repeat.Minimum,
        "a safe gap shorter than the render batch cannot heal between walls");
}
{
    var patch=new MapGeometry(4,new Bounds2(-10,-10,10,10),new[]{ZoneShape.Circle(ZoneKind.Swamp,new(0,0),2)});
    var settings=new PhysicsSettings(.74f,default,clearance:0,swampPathDeletion:.33f,swampSpeed:.68f,
        coldStirArc:.02f,fixedDeltaTime:.005f,useTriggerUpdates:true);
    var sim=new BrewingSimulator(patch,settings,useAtlas:false);
    Check(sim.SpoonScale(new(4,0),0,1f/30)==1 && sim.SpoonScale(default,0,1f/30)==1 &&
        Math.Abs(sim.SpoonScale(new(3.1f,0),0,1f/30)-.15f)<.000001f,
        "brake by one tick on approach only");
    foreach (int hz in new[]{30,60,90,120,144,165,200,240})
        Check(Math.Abs(sim.SpoonScale(new(2.7f,0),0,1f/hz)*4/hz-.0064f)<.000001f &&
            Math.Abs(sim.SpoonScale(new(2.85f,0),0,1f/hz)*4/hz-.0064f)<.000001f,
            "same short input on both sides of a swamp at "+hz);
    var stroke=new Polyline(new Point2[]{default,new(7,0)});
    var nominal=sim.StirPhysical(new(-4,0),stroke,0,1);
    foreach (int hz in new[]{30,60,90,120,144,165})
    foreach (var phase in new[]{0f,.35f,.7f})
    {
        var alternate=sim.WithSpoonFrames(hz,phase).StirPhysical(new(-4,0),stroke,0,1);
        Check(alternate.Success && alternate.EndPosition.DistanceTo(nominal.EndPosition)<.02f,
            "swamp inlet in replay "+hz);
    }
}
{
    var herbs=new[]{Herb("first",6,0,.5f),Herb("second",6,0,.5f)};
    var request=Make(herbs,new(12,0));
    RecipeStep[] steps={
        new("first","",1,"",default,queueOnly:true),
        new("second","",1,"",default,queueOnly:true),
        new("second","",0,"",new(11.9992f,0),RecipeAction.Stir,0,11.9992f,false,expectedRemainingPathLength:.0008f),
        new("effect:Test","",0,"",new(11.9992f,0),RecipeAction.Collect)
    };
    var nominal=new RecipePlan(1,"Water/Test",steps,"");
    var worst=new[]{.9999f,.9999f,0,0};
    Check(RecipeReplay.Run(request,nominal).Success && RecipeReplay.Run(request,nominal,worst).Success &&
        !ReachabilitySearch.ToleratesDrift(request,nominal,()=>false),
        "shorter grinds and a longer stir can jointly exhaust a queue that passes single errors");
    var relaxed = Make(herbs, new(12, 0), safeOnly: false);
    Check(RecipeReplay.Run(relaxed, nominal).Success &&
        ReachabilitySearch.ToleratesDrift(relaxed, nominal, () => false), "allow a nominally valid fragile stir when requested");
    var stopped=ReachabilitySearch.FinishTinyTail(steps)!;
    var fixedPlan=new RecipePlan(1,"Water/Test",stopped,"");
    Check(!steps[2].StirToEnd && stopped[2].StirToEnd && RecipeReplay.Run(request,fixedPlan,worst).Success &&
        ReachabilitySearch.ToleratesDrift(request,fixedPlan,()=>false),"stable physical stop at the end of a short queue");
    Check(ReachabilitySearch.FinishTinyTail(steps[..3].Append(steps[0]).ToArray())==null,
        "do not consume a pending curve before a later addition");
}
{
    var herbs=new[]{Herb("one",2,0),Herb("two",2,0)};
    var profiles=herbs.Select(d=>IngredientPathProfile.For(d,1)).ToArray();
    var q=Make(herbs,new(0,3),rotation:180,salt:180);
    var joinedStrokes=new RecipeStep[]{
        new("one","",1,"",default,queueOnly:true),
        new("two","",1,"",default,queueOnly:true),
        new("Moon","",0,"",default,RecipeAction.Salt,90,amount:90),
        new("one","",0,"",new(0,1),RecipeAction.Stir,90,1,false),
        new("one","",0,"",new(0,3),RecipeAction.Stir,90,2,false)
    };
    var shortPath=ReachabilitySearch.TrimQueue(joinedStrokes[..^1],0,profiles,1,out var paid);
    Check(shortPath!=null && paid==1 && shortPath.Length==3 && shortPath[^1].StirToEnd &&
        Math.Abs(profiles[0].AtGrind(shortPath[0].GrindFraction).Length-1)<.0001f,
        "cut at the real cursor before a crystal and discard the unpaid tail");
    var mid=ReachabilitySearch.TrimQueue(joinedStrokes,0,profiles,3,out paid);
    Check(mid!=null && paid==2 && mid[0].GrindFraction==1 && mid[^1].StirToEnd &&
        Math.Abs(profiles[1].AtGrind(mid[1].GrindFraction).Length-1)<.0001f,
        "keep full first item and cut inside the second");
    Check(ReachabilitySearch.TrimQueue(joinedStrokes,0,profiles,2.01f,out _)==null &&
        ReachabilitySearch.TrimQueue(joinedStrokes,0,profiles,4.1f,out _)==null,
        "cannot trim below minimum grind or past end");
    var separate=ReachabilitySearch.SeparateStrokes(q,joinedStrokes,0,0,profiles)!;
    Check(separate.Length==7 && separate[3].StirToEnd && separate[4].IngredientId=="two" &&
        separate[5].Amount==90 && separate[6].TravelDistance==1,
        "split an interior stir across two paid materials and rebuy the second turn");
    var steps=separate.Append(new RecipeStep("effect:Test","",0,"",new(0,3),RecipeAction.Collect,180)).ToArray();
    var plan=new RecipePlan(1,"Water/Test",steps,"");
    var actual=RecipeReplay.Run(q,plan);
    var shifts=steps.Select(s=>s.GrindFraction).ToArray();
    shifts[0]=.9999f;
    var shifted=RecipeReplay.Run(q,plan,shifts);
    Check(actual.Success && shifted.Success && shifted.Position.DistanceTo(actual.Position)<.00021f &&
        Math.Abs(actual.Angle-180)<.0001f,"fresh stroke does not inherit the first grind error");
    var shortSalt=Make(herbs,new(0,3),rotation:180,salt:179);
    Check(!RecipeReplay.Run(shortSalt,plan).Success,"the second material needs a separate paid turn");
}
var portalRequest = Make(new[]{east}, new(10,0), portals:new[]{portal});
var bend = new VortexDefinition("bend", new(-10,-15), new(-10,-15), 2, new(-18,-19),
    new Polyline(new Point2[] { default, new(-8,-4) }));
var bendWorld = Make(new[]{east}, new(-20,-19), portals:new[]{bend}).World;
var bendSim = new BrewingSimulator(bendWorld.Map, bendWorld.Physics, allowVortex:true, useAtlas:false);
foreach (var rate in new[]{30,60,90,120,144,165,240})
{
    int frames=0;
    var result=bendSim.SimulateVortex(bend,bend.EntryCenter+new Point2(1.96f,0),0,1,.45f,
        out var spiral,i=>{frames++;return (1+.1f*MathF.Sin(i*1.43f))/rate;});
    Check(result.Success && frames>rate && spiral>3,"full spiral before flight "+rate);
}

// A point on a paid path may be spent either side of a vortex. A
// crossing before the portal cannot be reused by the outgoing chord.
{
    var paidPath=new Polyline(new Point2[] {default,new(1,2),new(2,0),new(3,2)});
    Check(ReachabilitySearch.TailCrossing(paidPath,1,new(1,0),1,out var stop) &&
        paidPath.AtDistance(stop).DistanceTo(new(1.5f,1))<.00001f,"first future crossing");
    Check(ReachabilitySearch.TailCrossing(paidPath,2,new(1,0),1,out stop) &&
        paidPath.AtDistance(stop).DistanceTo(new(2.5f,1))<.00001f,"consume earlier crossing");
    Check(!ReachabilitySearch.TailCrossing(paidPath,3,new(1,0),1,out _) &&
        !ReachabilitySearch.TailCrossing(paidPath,0,new(1,0),3,out _),"no usable suffix");
    const float pitch=.17f;
    Check(!ReachabilitySearch.BridgeResidual(default,new(1,0),pitch,out _,out _) &&
        !ReachabilitySearch.BridgeResidual(new(1,0),default,pitch,out _,out _),"reject singular spiral");
    for (int i=1;i<=60;i++)
    {
        float theta=i*.102f;
        var entry=new Point2(1.97f,0).Rotate(i*37);
        var exit=entry.Rotate(-theta*180/MathF.PI)*(1-pitch*theta/entry.Length);
        Check(ReachabilitySearch.BridgeResidual(entry,exit,pitch,out var sweep,out var residual) &&
            Math.Abs(sweep-theta)<.00001f && Math.Abs(residual)<.00001f,"recover clockwise turn across angle wrap");
        Check(ReachabilitySearch.BridgeResidual(entry,exit*.95f,pitch,out _,out residual) &&
            residual>0,"missed radial target");
    }
}

// Invert a point anywhere on an Archimedean turn. Translate the
// incoming line by a paid tail, then intersect in the target frame.
{
    var k=1/(MathF.PI*2);
    var origin=new Point2(8,-11);
    var lead=new Point2(1.73f,-1.4f);
    Check(ReachabilitySearch.ReverseBend(default,k,2,new(1,0))==null &&
        ReachabilitySearch.ReverseBend(new(2,0),k,2,new(1,0))==null,
        "no radial inverse at a point singularity or outside the disk");
    var brush=new Polyline(new Point2[]{default,new(-4,1),new(-6,-3),new(-2,-6)});
    var settledAt=origin+new Point2(2,-5);
    Check(ReachabilitySearch.SlideAcross(brush,settledAt,origin,1.5f,(s,end)=>
        end.DistanceTo(origin)<1.5f && s>.01f && s<brush.Length-.01f &&
        (end+brush.End-brush.AtDistance(s)).DistanceTo(settledAt)<.00001f),
        "changing a cursor inside a turn preserves the following settled stop");
    for (int j=0;j<96;j++)
    {
        var direction=new Point2(1,0).Rotate(j*53);
        var axis=new Point2(1,0).Rotate(j*7);
        var radius=1.22f+.11f*(j%10);
        var theta=.04f+j*.064f;
        var entry=direction*radius;
        var relative=direction.Rotate(-theta*180/MathF.PI)*(radius-k*theta);
        var curve=ReachabilitySearch.ReverseBend(relative,k,2.3f,axis)!;
        Check(ReachabilitySearch.InverseSpiral(relative,k,theta).DistanceTo(entry)<.00001f,
            "reverse spiral on the same angular branch "+j);
        var start=origin+entry-lead-direction*1.5f;
        var draw=PourRayTrack.FromArc(new PourRayTrack.Vertex[]{
            new(default,axis,0),new(direction*3,axis,3)});
        var diff=origin-lead-start;
        var local=new Point2(Point2.Dot(axis,diff),Point2.Cross(axis,diff));
        Check(draw.VisitPoint(curve,local,new(1,0),(s,t)=>
            Math.Abs(s-1.5f)<.001f && Math.Abs(t-theta)<.001f &&
            (start+direction*s+lead).DistanceTo(origin+ReachabilitySearch.InverseSpiral(relative,k,t))<.001f),
            "shifted entry family intersects the approach "+j);
    }
}
{
    var rng3=new Random(71873);
    var axis3=new Point2(1,0);
    for (int k=0;k<300;k++)
    {
        Point2 Point() => new(rng3.NextSingle()*8-4,k%7==0 ? 0 : rng3.NextSingle()*8-4);
        var a=Point(); var b=Point(); var c=Point();
        if (k%5==0) c=default;
        if (k%11==0) b=a;
        PourRayTrack Line(Point2 v) => PourRayTrack.FromArc(new PourRayTrack.Vertex[]{
            new(default,axis3,0),new(v*.7f,axis3,.7f),new(v,axis3,1)});
        var goal3=a*rng3.NextSingle()+b*rng3.NextSingle()+c*rng3.NextSingle();
        if (k%2==0) goal3-=axis3*rng3.NextSingle();
        Check(Line(a).VisitTriple(Line(b),Line(c),goal3.X,goal3.Y,(i,j,h)=>
        {
            var pt=a*i+b*j+c*h;
            return pt.X>=goal3.X-.0001f && Math.Abs(pt.Y-goal3.Y)<.0001f;
        },()=>false),"three independent controls intersect a known ray "+k);
        Check(!Line(a).VisitTriple(Line(b),Line(c),18,0,(_,_,_)=>true,()=>false),
            "reject a ray beyond triple reach "+k);
    }
}
var arcDrift = 0f;
foreach (var r in new[]{.6f,1.05f,1.65f,2f})
foreach (var d in new[]{.18f,.86f,1.54f,3.07f,5.58f})
{
    if (d > r*r*2.8f) continue;
    var startArc = bend.EntryCenter + new Point2(r,0);
    var prediction = bendSim.FollowArc(bend,startArc,0,1,d,coolBeforeMotion:true);
    Check(prediction.Success,"vortex arc reference");
    foreach (int hz in new[] { 30, 60, 90, 120, 144, 165, 240 })
    foreach (var before in new[]{true,false})
    {
        var replay = bendSim.FollowArc(bend,startArc,0,1,d, _ => 1f/hz,coolBeforeMotion:before);
        arcDrift = Math.Max(arcDrift,replay.EndPosition.DistanceTo(prediction.EndPosition));
        Check(replay.Success && replay.EndPosition.DistanceTo(prediction.EndPosition) < .02f,
            $"closed-loop arc drift radius={r} distance={d} Hz={hz} cool={before} max={arcDrift}");
    }
}
Console.WriteLine($"Arc control worst drift {arcDrift:F6}");
{
    var nominal=bend.EntryCenter+new Point2(1.7f,0);
    var stop=bendSim.FollowArc(bend,nominal,0,1,5.4f,coolBeforeMotion:true);
    Check(stop.Success,"nominal marker");
    foreach (float dr in new[]{-.006f,.006f})
    foreach (int hz in new[]{30,60,90,120,144,165,240})
    foreach (bool before in new[]{true,false})
    {
        float Dt(int frame)=>(1+.13f*MathF.Sin(frame*1.34f))/hz;
        var start=nominal+new Point2(dr,0);
        var old=bendSim.FollowArc(bend,start,0,1,5.4f,Dt,coolBeforeMotion:before);
        var corrected=bendSim.FollowArc(bend,start,0,1,5.4f,Dt,coolBeforeMotion:before,marker:stop.EndPosition);
        Check(corrected.Success && corrected.EndPosition.DistanceTo(stop.EndPosition)<.01f &&
            corrected.EndPosition.DistanceTo(stop.EndPosition)<.65f*old.EndPosition.DistanceTo(stop.EndPosition),
            "close the arc on the marker despite drift in entry radius");
    }
    Check(VortexArcControl.ToMarker(default,new(1,0),new Point2(1.2f,0),-.11f)<0,
        "a noisy marker cannot extend the turn indefinitely");
}
Check(!bendSim.FollowArc(bend,default,0,1,1).Success,"arc must start inside the named vortex");
{
    var segment=new Polyline(new Point2[]{default,new(0,8)});
    Check(ReachabilitySearch.TailReachesRay(segment,1,new(4,-3),new(3,0),new(1,0),.2f),
        "interior of long remaining segment reaches beyond ray origin");
    Check(ReachabilitySearch.TailReachesRay(segment,1,new(2.9f,-3),new(3,0),new(1,0),.2f),
        "entry disk touches cap of ray even before crossing it");
    Check(!ReachabilitySearch.TailReachesRay(segment,1,new(2.7f,-3),new(3,0),new(1,0),.2f),
        "radius cannot rescue a suffix falling short");
}
{
    // A,B and B,A end at the same point. Only B,A can pay for the
    // final crossing, even though both prefixes survive.
    float Transit(int mask,int item,float hp) => item switch
    {
        2=>hp-.65f,
        0 when mask==0=>hp-.5f,
        _=>hp-.08f
    };
    Check(ReachabilitySearch.FindOrder(3,1,2,Transit,
        order=>order.SequenceEqual(new[]{1,0,2}),()=>false),
        "a healthier permutation reopens the same subset with a fixed final item");
    Check(!ReachabilitySearch.FindOrder(3,1,2,Transit,_=>true,()=>true),
        "permutation search obeys its parent's deadline");
}
{
    Check(ReachabilitySearch.PullInterval(new(4,0),new(8,0),2,out float lo,out float hi) &&
        Math.Abs(lo-.25f)<.0001f && Math.Abs(hi-.75f)<.0001f,
        "water can enter and leave a distant vortex before the dose is exhausted");
    Check(ReachabilitySearch.PullInterval(new(1,0),new(2,0),2,out lo,out hi) &&
        lo==0 && hi==1,"full pull segment inside the entry disk");
    Check(!ReachabilitySearch.PullInterval(new(3,3),new(4,0),2,out _,out _) &&
        !ReachabilitySearch.PullInterval(new(-3,0),new(4,0),2,out _,out _) &&
        !ReachabilitySearch.PullInterval(new(3,0),new(0,0),2,out _,out _),
        "missed, behind or zero-distance entry");
}
{
    var pivot=new Point2(10,0);
    var start=new Point2(10,-1.6f);
    var finish=new Point2(10,1.45f);
    float decay=1/(2*MathF.PI);
    Point2 Rotate(Point2 p,float theta)
    {
        var d=p-pivot;
        return pivot+d.Rotate(-theta*180/MathF.PI)*(1-decay*theta/d.Length);
    }
    Check(ReachabilitySearch.WaterJoint(start,finish,pivot,default,1.94f,decay,(a,d,b)=>
    {
        var x=Rotate(start,a);
        var y=x*(1-d/x.Length);
        return a>.1f && b>.1f && d>.1f && y.DistanceTo(pivot)<1.95f &&
            Rotate(y,b).DistanceTo(finish)<.0002f;
    },()=>false),"an intermediate pour restores radius and reaches an otherwise missed spiral exit");
    Check(!ReachabilitySearch.WaterJoint(start,finish,pivot,default,1.94f,decay,
        (_,_,_)=>true,()=>true),"spiral inverse honours cancellation");
    Check(!ReachabilitySearch.WaterJoint(start,start,pivot,default,1.94f,decay,
        (_,_,_)=>true,()=>false),"a zero-progress spiral loop is rejected");
}
{
    var dose=new RecipeStep("Sun","",0,"",default,RecipeAction.Salt,amount:5);
    var throwIn=new RecipeStep("herb","",1,"",default);
    RecipeStep Portal(float left) => new("vortex:1","",0,"",default,RecipeAction.Vortex,expectedRemainingPathLength:left);
    int Start(params RecipeStep[] sequence) => ReachabilitySearch.DriftStart(new RecipePlan(1,"Water/Test",sequence,""));
    Check(Start(throwIn,Portal(0),throwIn)==2,"a settled portal resets the position");
    Check(Start(throwIn,Portal(.25f),throwIn)==0,"a portal retains earlier grind error in the paid tail");
    Check(Start(dose,Portal(0),throwIn)==0,"teleportation cannot clear a prior rotation");
}
{
    var run=Make(new[]{Herb("run",10,0)},new(10,0),walls:new[]{
        ZoneShape.Circle(ZoneKind.Strong,new(3,0),2)
    },settings:new PhysicsSettings(.04f,default,instantRegeneration:false,regeneration:.075f));
    var damage=new ReachabilitySearch.Exposure(run.World);
    float hp=1,low=1;
    damage.Accumulate(default,new Polyline(new Point2[]{default,new(10,0)}),10,ref hp,ref low);
    Check(low<-.5f && hp>low && hp<0,"negative survival margin ranks failing proposals without declaring success");
    Check(damage.At(new(3,0))<-.39f && Math.Abs(damage.At(new(8,0))-.075f)<.0001f,
        "strong zone and natural regeneration use the world rates");
    hp=low=1;
    damage.Accumulate(new(0,4),new Polyline(new Point2[]{default,new(10,0)}),10,ref hp,ref low);
    Check(hp==1 && low==1,"translated safe stroke never exceeds full health");
    hp=low=.30f;
    damage.Accumulate(default,new Polyline(new Point2[]{default,new(10,0)}),10,ref hp,ref low,6);
    Check(Math.Abs(hp-.6f)<.0001f && low>=.299f,"a resumed stroke excludes all damage before its cut");
    damage.Line(new(8,0),new(6,0),2,ref hp,ref low);
    Check(Math.Abs(hp-.75f)<.0001f,"interior pour uses its actual length for recovery");
    var eastward=new Polyline(new Point2[]{default,new(10,0)});
    Check(damage.Demand(default,eastward,10,.04f,.02f)>1 &&
        Math.Abs(damage.Demand(new(0,4),eastward,5,.7f,.02f)-.325f)<.001f,
        "backwards demand rejects a lethal interval and subtracts actual healing");
    var safeBefore=Make(new[]{Herb("late",10,0)},new(10,0),walls:new[]{
        ZoneShape.Circle(ZoneKind.Heal,new(2,0),1.7f),
        ZoneShape.Circle(ZoneKind.Strong,new(7,0),1.8f)
    },settings:new PhysicsSettings(.04f,default,instantRegeneration:false,regeneration:.075f));
    var earlyHealing=new ReachabilitySearch.Exposure(safeBefore.World);
    Check(earlyHealing.Demand(default,eastward,10,.1f,.015f)>1,
        "early healing cannot be banked beyond full health for a late crossing");
}
var hooked = Herb("hook",4,2,native:new Point2[]{default,new(4,0),new(4,2)});
var midway = Make(new[]{hooked},new(2,2));
var split = new CooperativeSearchEngine().Search(midway,new SearchOptions(1,maxIngredients:1,workers:1));
Check(split.Candidates.Any(c=>c.Plan.Steps.Any(s=>s.Action==RecipeAction.Stir) &&
    c.Plan.Steps.Any(s=>s.Action==RecipeAction.Pour) && RecipeReplay.Run(midway,c.Plan).Success),
    "a mid-ingredient pull can reach a ray missed by every end grind");
{
    var back=Herb("backswing",2,0,native:new Point2[]{default,new(-2,0),new(2,0)});
    var next=Herb("forward",3,0);
    var pair=Make(new[]{back,next},new(6.75f,0));
    var pulled=new CooperativeSearchEngine().Search(pair,
        new SearchOptions(2,maxIngredients:2,workers:1,enableReachability:true,enableHybridAStar:false));
    Check(pulled.Candidates.Any(c=>c.Plan.IngredientCount==2 &&
        c.Plan.Steps[0].IngredientId=="backswing" && c.Plan.Steps[1].Action==RecipeAction.Pour &&
        RecipeReplay.Run(pair,c.Plan).Success),"mid-first draw translates both paid paths through the goal");
    var north=Herb("up",0,4,1);
    var zig=Herb("bent",4,4,native:new Point2[]{default,new(4,0),new(4,4)});
    var mixed=Make(new[]{north,zig},new(2,5.5f));
    var second=new CooperativeSearchEngine().Search(mixed,
        new SearchOptions(2,maxIngredients:2,workers:1,enableReachability:true,enableHybridAStar:false));
    Check(second.Candidates.Any(c=>c.Plan.IngredientCount==2 &&
        c.Plan.Steps.Any(step=>step.Action==RecipeAction.Pour) && RecipeReplay.Run(mixed,c.Plan).Success),
        "pull after the second ingredient can reach a ray missed by the unmodified pair");
}
var zShape=Herb("elbows",8,4,native:Enumerable.Range(0,121).Select(i=>i<40 ? new Point2(.1f*i,0) :
    i<80 ? new Point2(4,.1f*(i-40)) : new Point2(4+.1f*(i-80),4)).ToArray());
var twoDraws=Make(new[]{zShape},new(5.8f,3.2f),walls:new[]{
    ZoneShape.Circle(ZoneKind.Excluded,new(4,.7f),.48f),
    ZoneShape.Circle(ZoneKind.Excluded,new(5,4),.5f)});
var zigzag=new CooperativeSearchEngine().Search(twoDraws,new SearchOptions(1,maxIngredients:1,workers:1));
Check(zigzag.Candidates.Any(c=>c.Plan.Steps.Count(s=>s.Action==RecipeAction.Pour)==2 &&
    RecipeReplay.Run(twoDraws,c.Plan).Success),"two radial pulls on one ingredient avoid both walls");
var fixedAngle=Make(new[]{east},new(3,0),rotation:90);
var needsSalt=new CooperativeSearchEngine().Search(fixedAngle,
    new SearchOptions(1,workers:1,enableReachability:true,enableHybridAStar:false));
Check(needsSalt.Status==SolverStatus.KnownImpossible && needsSalt.Expanded==0 &&
    needsSalt.Detail.Contains("90"),"fixed orientation proves tier III impossible without necessary salt");
var rotating = Make(new[]{east},new(0,3),rotation:90,salt:90);
var spun = new CooperativeSearchEngine().Search(rotating,new SearchOptions(1,maxIngredients:1,workers:1));
Check(spun.Candidates.Any(c=>c.Plan.Steps[0].QueueOnly && c.Plan.SaltGrains==90 &&
    RecipeReplay.Run(rotating,c.Plan).Success),"a queued path rotates before stirring");
var line = Herb("line",6,0,native:Enumerable.Range(0,61).Select(i => new Point2(i*.1f,0)).ToArray());
var hops = new[]{0,1}.Select(i => {
    var entry = new Point2(2+2*i,6*i);
    return new VortexDefinition("gate"+i,entry,entry,.31f,entry+new Point2(0,6),
        new Polyline(new Point2[]{default,new(0,6)}));
}).ToArray();
var twice = Make(new[]{line},new(5.3f,12),portals:hops);
var twiceResult = new CooperativeSearchEngine().Search(twice,new SearchOptions(1,maxIngredients:1,workers:1));
Check(twiceResult.Candidates.Any(c => c.Plan.IngredientCount==1 &&
    c.Plan.Steps.Count(s=>s.Action==RecipeAction.Vortex)==2 && RecipeReplay.Run(twice,c.Plan).Success),
    "one material can be paused across two portal transfers");
// Every endpoint lies on y=0 or x=4. Move the vertical branch left
// before entering the disk and keep enough path after teleportation.
var lifted=Herb("corner",4,5,native:Enumerable.Range(0,91)
    .Select(i=>i<40 ? new Point2(.1f*i,0) : new Point2(4,(i-40)*.1f)).ToArray());
var lift=new VortexDefinition("lift",new(2,2),new(2,2),.46f,new(11,2),
    new Polyline(new Point2[]{default,new(9,0)}));
var bridge=Make(new[]{lifted},new(11,3.7f),portals:new[]{lift});
var bridgeAnswer=new CooperativeSearchEngine().Search(bridge,new SearchOptions(2,maxIngredients:1,
    workers:1,enableHybridAStar:false,enableReachability:true));
Check(bridgeAnswer.Candidates.Any(c=>
    c.Plan.Steps.Select(s=>s.Action).Take(5).SequenceEqual(new[]{RecipeAction.Ingredient,RecipeAction.Pour,
        RecipeAction.Stir,RecipeAction.Vortex,RecipeAction.Stir}) &&
    RecipeReplay.Run(bridge,c.Plan).Success),"translate the remaining contour into a vortex before reusing it");
var pool = new SharedParetoPool();
Check(pool.Publish(portalRequest,Probe(portalRequest,1)!) && pool.CoversVortex(3,1,1,0,1),
    "verified solution covers equivalent portal attempts");
Check(double.IsPositiveInfinity(pool.GoalGold(3,0)) && pool.GoalGold(3,1)==1 &&
    pool.GoalGold(3,24)==1 && double.IsPositiveInfinity(pool.GoalGold(3,1,false)) &&
    double.IsPositiveInfinity(new SharedParetoPool().GoalGold(3,1)),
    "published price bound respects count, vortex policy and request isolation");
Check(!pool.CoversVortex(3,1,.5,0,1) && !pool.CoversVortex(3,0,1,0,1) && !pool.CoversVortex(2,1,1,0,1),
    "do not prune cheaper, shorter or different tier portal approaches");
Check(!pool.HasShorterGoal(3,2,false) && pool.HasShorterGoal(3,2,true), "retain the portal-free route");
var route = Make(new[] { east,up,Herb("west",-4,0),Herb("south",0,-4) },new(16.25f,9.15f),stock:10,
    walls:new[]{ZoneShape.Box(ZoneKind.Excluded,new(6,2),new(1,0),new(0,1),new(.8f,4))});
Check(Probe(route)?.Plan.IngredientCount >= 8, "long route around a wall");
var engine = new CooperativeSearchEngine();
var outcome = engine.Search(diagonal, new SearchOptions(.6, maxIngredients:2, workers:2));
Check(outcome.Diagnostics?.GeometrySolved==true && outcome.Candidates.Any(c=>RecipeReplay.Run(diagonal,c.Plan).Success),
    "first geometric solution reaches the candidate list");
Check(outcome.Diagnostics is { HybridLanes:0, GeneratedNodes:0, ImprovementProbes:0 } &&
    outcome.Diagnostics.GeometryLanes == Math.Min(2,Environment.ProcessorCount), "default uses only disjoint opening groups");
var around = new CooperativeSearchEngine().Search(detour,new SearchOptions(.45,maxIngredients:2,workers:4));
Check(around.Candidates.Any(c=>c.Plan.Steps[0].IngredientId=="up" && RecipeReplay.Run(detour,c.Plan).Success),
    "opening groups retain the only safe ordering");
var longRoute = new CooperativeSearchEngine().Search(route, new SearchOptions(2, workers:4));
Check(longRoute.Diagnostics is { HybridLanes:0, GeometryDepth: > 1 } &&
    longRoute.Candidates.Any(c=>RecipeReplay.Run(route,c.Plan).Success), "long wall route without legacy lanes");
var continuation = engine.Continue(new SearchOptions(.15,maxIngredients:3,workers:2,checkpoint:true));
Check(continuation.Candidates.Any(c=>RecipeReplay.Run(diagonal,c.Plan).Success) &&
    continuation.Diagnostics!.GeometryReplays==0,"do not rerun a solved geometric search");
var blocked = new CooperativeSearchEngine();
var missed = blocked.Search(diagonal,new SearchOptions(.15,maxIngredients:1,workers:2));
Check(missed.Candidates.Count == 0 && missed.Diagnostics is { HybridLanes:0, GeneratedNodes:0 },
    "no silent fallback when the cap is too low");
var widened = blocked.Continue(new SearchOptions(.45,maxIngredients:2,workers:2,checkpoint:true));
Check(widened.Diagnostics!.GeometrySolved && widened.Candidates.Any(c=>RecipeReplay.Run(diagonal,c.Plan).Success),
    "raise the ingredient cap and retry geometry on a continuation");
Check(widened.Diagnostics is { CheckpointStates: > 0, HybridLanes: 0 }, "preserve only the geometric frontier");
var side = new EffectTarget("Water/Side", "Side", "Side", new(3.75f, 2.79f), 0, EffectDiscovery.Known);
var mixBase = Make(new[] { east,up }, diagonal.Target.Position, stock:4);
var compound = new SearchRequest(mixBase.World,mixBase.Snapshot,diagonal.Target,.4f,Polyline.Empty,true,false,"mix",
    compound:new CompoundSpec(new[]{ new EffectGoal(diagonal.Target,3,.4f), new EffectGoal(side,2,.4f) }));
var multi = new BonusAwareSearch().Search(compound, new SearchOptions(.45,workers:2));
Check(multi.Diagnostics is { GeometryLanes: > 0, HybridLanes:0, GeometryReplays: > 0 } &&
    multi.Diagnostics.GeometryLanes == Math.Min(2, new SearchOptions(workers: 2).Workers),
    "compound planner uses geometric segments");
Check(multi.Candidates.Any(c=>c.Plan.Steps.Count(s=>s.Action==RecipeAction.Collect)==2 &&
    RecipeReplay.Run(compound,c.Plan).Success), "both effects replay in geometry-only mode");
{
    SearchRequest OneStroke(SearchRequest source, params Point2[] points)
    {
        var goals = new[]{new EffectGoal(source.Target,1,.4f)}.Concat(points.Select((p,i) => new EffectGoal(
            new EffectTarget("Water/q"+i,"q"+i,"q"+i,p,0,EffectDiscovery.Known),1,.4f)));
        return new SearchRequest(source.World,source.Snapshot,source.Target,.4f,Polyline.Empty,true,false,"control",
            allowVortex:source.AllowVortex,maxTargetTier:1,compound:new CompoundSpec(goals));
    }
    // One L-shaped stroke. Only a mid-stroke pull can move the vertical
    // segment onto the ray shared by the three targets.
    var corner = Herb("corner",8,8,1,native:new Point2[]{default,new(8,0),new(8,8)});
    var offset = OneStroke(Make(new[]{corner},new(4,8),tier:1),new(2,4),new(1,2));
    var shifted = CompoundPlanner.Solve(offset,new SearchOptions(.55,maxIngredients:1,workers:2,goldLimit:1));
    Check(shifted.Diagnostics is { OrdinaryTours: >0, FreeMoves: >0 } &&
        shifted.Candidates.Any(c => c.Plan.IngredientCount==1 &&
        c.Plan.Steps.Any(s => s.Action==RecipeAction.Pour && s.ExpectedRemainingPathLength>1) &&
        RecipeReplay.Run(offset,c.Plan,correctFinalPour:false).Success),
        "a radial pull translates an already paid stroke across three annuli");

    var ring = new VortexDefinition("bend",new(6,0),new(6,0),1.9f,new(18,-4),
        new Polyline(new Point2[]{default,new(12,-4)}));
    var block = ZoneShape.Box(ZoneKind.Excluded,new(7.3f,1.1f),new(1,0),new(0,1),new(.68f,1.1f));
    var rim = OneStroke(Make(new[]{Herb("exit",12,0,1)},new(20,-4),walls:new[]{block},tier:1,
        start:new(6,1.7f),portals:new[]{ring}),new(23,-4),new(26,-4));
    var bypass = CompoundPlanner.Solve(rim,new SearchOptions(.7,maxIngredients:1,workers:2,goldLimit:1));
    Check(bypass.Candidates.Any(c => c.Plan.IngredientCount==1 &&
        c.Plan.Steps.Count(s=>s.Action==RecipeAction.VortexArc)>=2 &&
        c.Plan.Steps.Count(s=>s.Action==RecipeAction.Pour)>=2 &&
        c.Plan.Steps.Any(s=>s.Action==RecipeAction.Vortex) &&
        RecipeReplay.Run(rim,c.Plan,correctFinalPour:false).Success),
        "multiple partial turns and pours before teleporting on a compound tour");
    // Spending 12 units on the first two legs cannot exhaust the
    // next leg's local depth. The actual global cap still applies.
    var far = OneStroke(Make(new[]{Herb("cheap",1.5f,0,1)},new(9,0),stock:18,tier:1),new(18,0),new(27,0));
    var longTour = CompoundPlanner.Solve(far,new SearchOptions(.7,maxIngredients:18,workers:2,goldLimit:18));
    Check(longTour.Diagnostics?.TourDepths?[3]>0 && longTour.Candidates.Any(c=>c.Plan.IngredientCount==18 &&
        RecipeReplay.Run(far,c.Plan,correctFinalPour:false).Success),"whole pot count is not the depth of a single leg");
    Check(CompoundPlanner.Solve(far,new SearchOptions(.15,maxIngredients:17,workers:2)).Candidates.Count==0,
        "local depth cannot bypass whole-pot material cap");

    {
        var scene = Make(new[]{Herb("test",4,0)},new(0,3), start:new(28,0));
        var w = scene.World;
        var grid = ObstaclePotentialCache.GetOrBuildGrid(w,broadClearance:true);
        ObstaclePotential Guide(bool pull) => ObstaclePotential.Build(w.Map,w.Physics,
            scene.Snapshot.Brew!.Position,scene.Target.Position,w.BasePosition,w.SpatialIndex,true,
            ()=>{},cachedGrid:grid,discountPour:pull);
        var walking=Guide(false);
        var inward=Guide(true);
        Check(inward.DistanceAt(new Point2(28,0))<walking.DistanceAt(new Point2(28,0))*.6f &&
            inward.DistanceAt(default)>1.5f,"inward pours discount the return but cannot propel the bottle out");
    }
    // There is no counter-salt or second ingredient. The first collection
    // must carry the turned half-stroke north into the next effect.
    // In the second case even reaching the first effect needs an early turn.
    foreach (bool early in new[]{false,true})
    {
        float x = early ? 0 : 2.5f;
        var basis = Make(new[]{ Herb("cornerTurn",5,0,1) },new(x,early ? 2.5f : 0),rotation:90,salt:90);
        var north = new EffectTarget("Water/North","North","North",new(x,early ? 5 : 2.5f),92,EffectDiscovery.Known);
        var cornerGoals = new[]{new EffectGoal(basis.Target,3,.4f),new EffectGoal(north,2,.4f)};
        var ask = new SearchRequest(basis.World,basis.Snapshot,basis.Target,.4f,Polyline.Empty,true,false,"corner",
            allowRotationSalts:true,allowVortex:false,compound:new CompoundSpec(cornerGoals));
        var cornerEngine = new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:1,workers:1),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
        RecipePlan? answer=null;
        int calls=0;
        cornerEngine.Run(new List<EffectGoal[]>{cornerGoals},0,new ParallelOptions{MaxDegreeOfParallelism=1},
            ()=>answer!=null || ++calls>600,()=>double.PositiveInfinity,
            s=>{ answer=new RecipePlan(1,ask.Target.Id,s,"",3); return true; },new SearchDiagnostics());
        Check(answer!=null && answer.Steps.Count(s=>s.Action==RecipeAction.Ingredient)==1 &&
            answer.Steps.Single(s=>s.Action==RecipeAction.Salt).Amount==90 && answer.Steps[0].QueueOnly==early &&
            answer.Steps.Where(s=>s.Action==RecipeAction.Collect).Select(s=>s.Amount).SequenceEqual(new[]{3,2}) &&
            RecipeReplay.Run(ask,answer,correctFinalPour:false).Success,
            "carry the turned tail without an undo, early turn="+early);
    }
    // The second interaction needs rotation. Verify availability, the
    // exact requested grade, and integer consumption at the stock limit.
    foreach (var supply in new[] { 90, 89, 0 })
    {
        var basis = Make(new[]{ Herb("stride",5,0,1) },new(5,0),rotation:90,salt:supply);
        var middle = new EffectTarget("Water/Mid","Mid","Mid",new(2.5f,0),0,EffectDiscovery.Known);
        var goalsForTurn = new[]{new EffectGoal(middle,2,.4f),new EffectGoal(basis.Target,3,.4f)};
        var ask = new SearchRequest(basis.World,basis.Snapshot,basis.Target,.4f,Polyline.Empty,true,false,"grade",
            allowRotationSalts:true,allowVortex:false,compound:new CompoundSpec(goalsForTurn.Reverse()));
        var engineForTurn = new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:1,workers:1),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
        RecipePlan? answerForTurn=null;
        int calls=0;
        engineForTurn.Run(new List<EffectGoal[]>{goalsForTurn},0,new ParallelOptions{MaxDegreeOfParallelism=1},
            ()=>answerForTurn!=null || ++calls>500,()=>double.PositiveInfinity,
            s=>{ answerForTurn=new RecipePlan(1,ask.Target.Id,s,"",3); return true; },new SearchDiagnostics());
        Check(supply==90 ? answerForTurn!=null && answerForTurn.Steps.Single(s=>s.Action==RecipeAction.Salt).Amount==90 &&
            answerForTurn.Steps.Where(s=>s.Action==RecipeAction.Collect).Select(s=>s.Amount).SequenceEqual(new[]{2,3}) &&
            RecipeReplay.Run(ask,answerForTurn,correctFinalPour:false).Success : answerForTurn==null,
            "tour grades and salt stock "+supply);
    }
    // A single paid path visits five distinct grade-I annuli. The input
    // order deliberately zigzags. A center hit would be grade III.
    var row = Make(new[]{Herb("sweep",12,0,1)},new(2,0),tier:1);
    var goals = new[]{new EffectGoal(row.Target,1,.4f)}.Concat(new[]{10,4,8,6}.Select(x =>
        new EffectGoal(new EffectTarget("Water/e"+x,"e"+x,"e"+x,new(x,0),0,EffectDiscovery.Known),1,.4f))).ToArray();
    var tour = new SearchRequest(row.World,row.Snapshot,row.Target,.4f,Polyline.Empty,true,false,"sweep",
        maxTargetTier:1,compound:new CompoundSpec(goals));
    var tourEngine = new BonusAwareSearch();
    var result = tourEngine.Search(tour,new SearchOptions(.6,maxIngredients:1,workers:2,goldLimit:1));
    var plan = result.Candidates.FirstOrDefault()?.Plan;
    Check(plan != null && result.Diagnostics?.TourDepths?[5] > 0 && plan.IngredientCount==1 &&
        plan.Steps.Count(s=>s.Action==RecipeAction.Collect && s.Amount==1)==5 &&
        plan.Steps.Any(s=>s.Action==RecipeAction.Collect && s.ExpectedRemainingPathLength>1) &&
        RecipeReplay.Run(tour,plan,correctFinalPour:false).Success,"five exact grades share one paid path");
    var follow = tourEngine.Continue(new SearchOptions(.15,maxIngredients:1,workers:2,checkpoint:true,goldLimit:1));
    Check(follow.Candidates.Any(c=>c.Plan.MaterialCost?.Added==1 && RecipeReplay.Run(tour,c.Plan).Success),
        "segmented search keeps the complete tour");
    var capped = CompoundPlanner.Solve(tour,new SearchOptions(.12,maxIngredients:1,workers:1,goldLimit:.99));
    Check(capped.Candidates.Count==0,"annulus sweep respects gold across all collects");
    // The entry lies on the suffix after collecting the first effect.
    // Neither collecting nor heating should discard or rebuy the tail.
    var carryPortal = new VortexDefinition("carry",new(4,0),new(4,0),.35f,new(30,10),
        new Polyline(new Point2[]{default,new(26,10)}));
    {
        var basis = Make(new[]{Herb("cheap",1.92f,.12f,1),Herb("lead",2,0,1),Herb("line",5,0,1)},
            new(31.5f,10),portals:new[]{carryPortal});
        var end = new EffectTarget("Water/End","End","End",new(33,10),2,EffectDiscovery.Known);
        var ask = new SearchRequest(basis.World,basis.Snapshot,basis.Target,.4f,Polyline.Empty,true,false,"disk",
            allowVortex:true,compound:new CompoundSpec(new[]{new EffectGoal(basis.Target,3,.4f),new EffectGoal(end,2,.4f)}));
        var diskPrices = new MaterialCostLedger(ask.Snapshot);
        RecipePlan Quote(IEnumerable<RecipeStep> ss) => new(1,ask.Target.Id,ss,"",3,materialCost:diskPrices.Estimate(ss));
        var whole = Quote(new RecipeStep[]{new("lead","",1,"",null),
            new("line","",1,"",null,travelDistance:2,stirToEnd:false),
            new("vortex:carry","",0,"",null,RecipeAction.Vortex,targetHeat:.45f),
            new("","",0,"",null,RecipeAction.Stir,travelDistance:1.5f,stirToEnd:false),
            new("effect:Test","",0,"",null,RecipeAction.Collect,amount:3),
            new("","",0,"",null,RecipeAction.Stir,stirToEnd:true),
            new("effect:End","",0,"",null,RecipeAction.Collect,amount:2)});
        var diskTrace = new List<RecipeStep>();
        Check(RecipeReplay.Run(ask,whole,trace:diskTrace,correctFinalPour:false).Success,"entry disk fixture");
        Check(diskTrace.Single(s=>s.Action==RecipeAction.Vortex).ExpectedRemainingPathLength==3,
            "the portal preserves the unspent portion of the ingredient");
    }
    // A pour from (8,0) crosses the entry for free. From the origin
    // a paid line must stop two units beyond the exit so the next herb
    // can head north. Neither case has a spare copy of either herb.
    // With an off-axis gate, the line must be shifted by 3.3 first.
    foreach (var (pull,slide) in new[]{(false,false),(true,false),(true,true)})
    {
        var start = pull ? new Point2(8,0) : default;
        var gate = slide ? new VortexDefinition("shift",new(4.7f,3),new(4.7f,3),.35f,new(30,10),
            new Polyline(new Point2[]{default,new(25.3f,7)})) : carryPortal;
        var stock = slide ? new[]{Herb("north",0,8,1)} : pull ? new[]{Herb("east",5,0,1)} : new[]{Herb("east",12,0),Herb("north",0,5,1)};
        var basis = Make(stock,slide ? new(30,12) : new(32,10),start:start,portals:new[]{gate});
        var end = new EffectTarget("Water/End","End","End",slide ? new(30,15) : pull ? new(35,10) : new(32,15),2,EffectDiscovery.Known);
        var transferGoals = new[]{new EffectGoal(basis.Target,3,.4f),new EffectGoal(end,2,.4f)};
        var ask = new SearchRequest(basis.World,basis.Snapshot,basis.Target,.4f,Polyline.Empty,true,false,"entry",
            allowVortex:true,compound:new CompoundSpec(transferGoals));
        var cache = new CompoundPlanner.EffectTour.Cache();
        cache.Inward[transferGoals[0]] = ObstaclePotential.Build(basis.World.Map,basis.World.Physics,start,
            basis.Target.Position,default,basis.World.SpatialIndex,false,()=>{},discountPour:true);
        var transfer = new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:stock.Length,workers:1),
            new OrderConstraints(null,false),default,cache);
        RecipePlan? answer=null;
        int calls=0;
        var stats=new SearchDiagnostics();
        transfer.Run(new List<EffectGoal[]>{transferGoals},0,new ParallelOptions{MaxDegreeOfParallelism=1},
            ()=>answer!=null || ++calls>2000,()=>double.PositiveInfinity,
            s=>{answer=new RecipePlan(1,ask.Target.Id,s,"",3);return true;},stats);
        Check(answer!=null && answer.Steps.Any(s=>s.Action==RecipeAction.Vortex) &&
            (slide ? stats.SlideTransfers>0 && Math.Abs(answer.Steps[0].TravelDistance-3.3f)<.001f :
                pull ? stats.DrawTransfers>0 && answer.Steps[0].Action==RecipeAction.Pour :
                stats.ExitOptions>0 && Math.Abs(answer.Steps[0].ExpectedRemainingPathLength!.Value-2)<.02f) &&
            RecipeReplay.Run(ask,answer,correctFinalPour:false).Success,
            "portal with limited stock, pull="+pull+", slide="+slide);
    }
    {
        var pot=Make(new[]{Herb("line",5,0,1),Herb("premium",5,0,1)},new(5.32f,0),stock:3,tier:1);
        EffectGoal Goal(string id,int x)=>new(new EffectTarget("Water/"+id,id,id,new(x+.32f,0),0,EffectDiscovery.Known),1,.4f);
        var joinGoals=new[]{new EffectGoal(pot.Target,1,.4f),Goal("B",10),Goal("C",15)};
        var request=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"join",
            compound:new CompoundSpec(joinGoals));
        var race=new CompoundPlanner.EffectTour.Competition();
        var orderTour=new CompoundPlanner.EffectTour(request,new SearchOptions(1,maxIngredients:3,workers:2),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache { Race=race });
        TourStop Step(TourStop s,int x)=>new(new(x,0),1,s,new RecipeStep("line","line",1,"",new(x,0)),1);
        TourStop Collect(TourStop s,string id)=>new(s.At,1,s,new RecipeStep("effect:"+id,id,0,"",s.At,RecipeAction.Collect,amount:1));
        var root=new TourStop(default,1);
        var actual=Collect(Step(Collect(Step(root,5),"Test"),10),"B");
        int abc=orderTour.OrderKey(joinGoals);
        int bac=orderTour.OrderKey(new[]{joinGoals[1],joinGoals[0],joinGoals[2]});
        var complete=Collect(Step(actual,15),"C");
        orderTour.ShareArrival(race,complete);
        Check(race.Prefixes[abc][0]==complete && race.Verified.Count==0,
            "a screened prefix retains its own order and is not a verified solution");
        Check(abc!=bac && !race.Prefixes.ContainsKey(bac),"equal masks and last effects do not merge order-specific arrivals");
        var donorOrigin=Collect(new TourStop(new(10,0),1),"B");
        orderTour.ShareArrival(race,Collect(Step(new TourStop(new(10,0),1,null,donorOrigin.Step),15),"C"));
        Check(race.Prefixes.Count==1,"a marked synthetic boundary never becomes a screened route");
        var lowStock=new CompoundPlanner.EffectTour(request,new SearchOptions(1,maxIngredients:6,workers:2),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
        var stockRace=new CompoundPlanner.EffectTour.Competition();
        var paidInstead=new TourStop(new(5,0),1,root,new RecipeStep("premium","premium",1,"",new(5,0)),2);
        var saveLine=Collect(Step(Collect(paidInstead,"Test"),10),"B");
        lowStock.ShareArrival(stockRace,actual);
        lowStock.ShareArrival(stockRace,saveLine);
        lowStock.ShareArrival(stockRace,saveLine);
        Check(stockRace.Prefixes.Values.Single().Count==2,
            "a dearer prefix preserving a scarce ingredient stays available at an identical landing");
        orderTour.ShareArrival(race,actual);
        double withoutTail=orderTour.Estimate(joinGoals);
        var carried=new TourStop(actual.At,1,actual.Parent,actual.Step,1,
            new Polyline(new Point2[]{default,new(5,0)}));
        orderTour.ShareArrival(race,carried);
        double withTail=orderTour.Estimate(joinGoals);
        Check(withTail < withoutTail && withTail >= carried.Cost &&
            withTail==orderTour.Estimate(joinGoals,carried,2),
            "the next leg can favor a dearer real prefix without mixing its tail with a cheaper prefix");
        Check(orderTour.Estimate(joinGoals,actual,2)==withoutTail && race.Verified.Count==0,
            "a committed continuation retains its own state and a quote cannot verify a route");
        orderTour.ShareArrival(race,actual.Parent!.Parent!);
        var offers = orderTour.Departures(new List<EffectGoal[]> { joinGoals }, race, 10, 4);
        Check(offers.Any(o => o.Next == 2 && o.State == carried && o.State.Parent == actual.Parent)
            && offers.All(o => o.Order == joinGoals && o.Next < joinGoals.Length),
            "competition schedules a complete physical prefix, keeping its original history");
        Check(orderTour.Departures(new List<EffectGoal[]> { joinGoals }, race, actual.Cost, 4)
            .Any(o => o.Next == 2 && o.State == actual),
            "the price ceiling applies to the actual prefix before considering future savings");
        Check(orderTour.Departures(new List<EffectGoal[]> { joinGoals }, race, 0, 4).Length == 0 &&
            orderTour.Departures(new List<EffectGoal[]> { joinGoals }, race, 10, 0).Length == 0,
            "no handoff without a worker slot or affordable prefix");
        var selected = orderTour.Departures(new List<EffectGoal[]> { joinGoals }, race, 10, 8, focus:true);
        Check(selected.Length == 8 && selected.Count(x => x.Next == 2 && x.State == carried) == 4 &&
            selected.Count(x => x.Next == 1 && x.State == actual.Parent!.Parent) == 4,
            "each depth gets attempts on its own actual prefix when revisiting a complete order");
        var log = new SearchDiagnostics();
        var openCosts=new CompoundPlanner.EffectTour.PaidFront(2);
        var direct=new TourStop(new(5,0),1,root,actual.Parent!.Step,5);
        var inexpensive=new TourStop(new(5,0),1,root,actual.Parent.Step,1);
        Check(openCosts.Offer(direct,0) && openCosts.Offer(inexpensive,0) && !openCosts.Offer(carried,0),
            "the paid queue reopens a cheaper cell and leaves unsettled tails to the carry pool");
        Check(openCosts.Take(2)==inexpensive && openCosts.Take(6)==null,
            "stale offers and the second heap cannot expand a paid cell twice");
        Check(openCosts.Offer(actual,3) && openCosts.Take(1)==null,
            "a tighter actual cost ceiling applies to previously queued work");
        var stocked=new CompoundPlanner.EffectTour.PaidFront(2);
        Check(stocked.Offer(direct,0,1) && stocked.Offer(inexpensive,0,2)
            && stocked.Take(10)==inexpensive && stocked.Take(10)==direct,
            "identical positions with different remaining supplies stay in competition");
        var schedule = new CompoundPlanner.EffectTour.RaceStarts();
        var workerPool=new CompoundPlanner.EffectTour.RaceStarts();
        var jobs=new List<EffectGoal[]>{joinGoals};
        var seen=new SearchDiagnostics();
        workerPool.Observe(orderTour,actual,jobs,seen);
        var workerBid=workerPool.Take(orderTour,1,100,seen).Single();
        double openingBid=workerBid.Priority(6);
        workerBid.Visits++;
        workerPool.NoteWork(workerBid,500);
        double spent=workerBid.Priority(6);
        workerPool.Observe(orderTour,complete,jobs,seen);
        Check(workerPool.Take(orderTour,4,100,seen).Contains(workerBid) && workerBid.Priority(6)==spent,
            "a screened arrival, even a final one, cannot credit a branch before admission");
        double bill=workerBid.Start.Score+3;
        workerBid.Delivered(bill);
        var credited=workerBid.Priority(6);
        workerPool.NoteWork(workerBid,1000);
        workerBid.Delivered(bill);
        var stalled=workerBid.Priority(6);
        workerBid.Delivered(bill-1);
        Check(openingBid<credited && credited<stalled && workerBid.Priority(6)<credited,
            "charge idle work by branch and restore priority when its own completed price improves");
        var options = new List<EffectGoal[]> { new[]{joinGoals[1],joinGoals[0],joinGoals[2]}, joinGoals };
        race.Attempts[abc]=30;
        race.Attempts[bac]=1;
        var entries=orderTour.OrderTrials(options.ToArray(),race,2);
        Check(entries.Length==2 && entries[0]==options[0] && entries[1]==joinGoals,
            "an underexplored visiting order still competes with the mature route");
        race.Attempts.Clear();
        var effort=new CompoundPlanner.EffectTour.Competition.Effort();
        effort.Record(30,10);
        effort.Record(31,123);
        Check(effort.SinceImprovement==123 && effort.Best==30,"measure wasted expansions within a route");
        effort.Record(27,40);
        Check(effort.SinceImprovement==0 && effort.Best==27,"a real price improvement earns another search");
        var exit = new TourStop(new(12,0),.73f,actual,
            new RecipeStep("vortex:exit","",0,"",new(12,0),RecipeAction.Vortex,expectedAngle:33),
            tail:new Polyline(new Point2[]{default,new(1,2)}));
        schedule.Observe(orderTour,Collect(Step(exit,15),"C"),options,log);
        var restarts=schedule.Take(orderTour,4,3,log);
        Check(restarts.Length==2 && restarts.Any(t=>t.Start.State==actual) &&
            restarts.Any(t=>t.Start.State==exit && t.Start.Next==2 && t.Start.Order==joinGoals &&
                t.Start.State.Tail!.End.Y==2 && t.Start.State.Angle==33 && t.Start.State.Health==.73f),
            "restart from the real paid crossing with its mask, tail, angle and health");
        Check(schedule.Take(orderTour,4,1,log).Length==0 &&
            schedule.Take(orderTour,0,10,log).Length==0,
            "restart slots cannot bypass cost or worker limits");
        var quotedCache=new CompoundPlanner.EffectTour.Cache();
        quotedCache.Paid[joinGoals[2]]=new IngredientCostField(request,
            request.World.Ingredients.Select(m=>IngredientPathProfile.For(m,3)).ToArray(),
            new MaterialCostLedger(request.Snapshot),.008f,()=>false,joinGoals[2]);
        var quoted=new CompoundPlanner.EffectTour(request,new SearchOptions(1,maxIngredients:5,workers:2),
            new OrderConstraints(null,false),default,quotedCache);
        var beforePayment=new TourStop(new(9,0),1,actual,
            new RecipeStep("base:Water","",0,"",new(9,0),RecipeAction.Pour,travelDistance:1));
        var costly=new TourStop(new(15,0),1,beforePayment,
            new RecipeStep("premium","",1,"",new(15,0)),75);
        var directedStarts=new CompoundPlanner.EffectTour.RaceStarts();
        directedStarts.Observe(quoted,Collect(costly,"C"),options,log);
        var bid=directedStarts.Take(quoted,1,5,log).Single();
        Check(bid.Start.State==beforePayment && bid.Start.Next==2 && bid.Opportunity>10,
            "an expensive action reopens the exact pre-purchase state including intervening pours");
        var warnings=new CompoundPlanner.EffectTour.WeakBranches();
        var failedPlan=costly.Steps();
        warnings.Note(failedPlan,failedPlan.Length-1);
        Check(!warnings.Flag(actual,actual.Steps()) && warnings.Flag(costly,failedPlan)
            && costly.Warnings==1 && beforePayment.Warnings==1 && actual.Warnings==0 &&
            !warnings.Flag(costly,failedPlan),
            "drift feedback affects the failed branch once, without poisoning its parent or siblings");
        var book=new CompoundPlanner.EffectTour.Connections();
        var premium=Collect(new TourStop(new(5,0),1,root,new RecipeStep("premium","",1,"",new(5,0)),2),"Test");
        var longWay=Collect(Step(Collect(Step(premium,10),"B"),15),"C");
        book.Record(orderTour,longWay,true,4);
        book.Record(orderTour,actual.Parent.Parent!,false,4);
        RecipeStep[]? connected=null;
        orderTour.TryConnections(book,0,()=>4,()=>false,raw=>{connected=raw;return true;},log);
        Check(connected!=null && log.SeamWins==1 && connected.Length==6 &&
            connected.All(s=>s.IngredientId!="premium") &&
            new MaterialCostLedger(request.Snapshot).Estimate(connected).Added==3,
            "a cheaper prefix and an independent suffix join only after exact full replay");
        var demands=new CompoundPlanner.EffectTour.Connections();
        demands.Demand(orderTour,longWay,4);
        RecipeStep[]? saving=null;
        orderTour.TryConnections(demands,1,()=>4,()=>false,raw=>{saving=raw;return true;},log);
        Check(saving!=null && log.PaymentWins>0 && saving.Length==6 &&
            saving[0].IngredientId=="line" && new MaterialCostLedger(request.Snapshot).Estimate(saving).Added==3,
            "replace a costly purchase under a known suffix demand with a replayed, cheaper choice");
        var unavailable=Make(new[]{Herb("line",5,0,1),Herb("premium",5,0,1)},new(5.32f,0),stock:2,tier:1);
        var limitedRequest=new SearchRequest(unavailable.World,unavailable.Snapshot,unavailable.Target,.4f,
            Polyline.Empty,true,false,"short",compound:new CompoundSpec(joinGoals));
        var limitedTour=new CompoundPlanner.EffectTour(limitedRequest,new SearchOptions(1,maxIngredients:3),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
        var shortBook=new CompoundPlanner.EffectTour.Connections();
        shortBook.Record(limitedTour,longWay,true,4);
        shortBook.Record(limitedTour,actual.Parent.Parent!,false,4);
        var shortLog=new SearchDiagnostics();
        limitedTour.TryConnections(shortBook,0,()=>4,()=>false,raw=>true,shortLog);
        Check(shortLog.SeamProbes>0 && shortLog.SeamWins==0,
            "two individually legal fragments cannot spend shared stock twice");

        // The cheaper route has not collected anything. It merely crossed
        // the same radial passage with a different water dose.
        var waterPot=Make(new[]{Herb("line",5,0,1),Herb("premium",5,0,1)},new(2.32f,0),stock:3,tier:1);
        var waterGoals=new[]{new EffectGoal(waterPot.Target,1,.4f),Goal("B",7),Goal("C",12)};
        var waterRequest=new SearchRequest(waterPot.World,waterPot.Snapshot,waterPot.Target,.4f,
            Polyline.Empty,true,false,"radial-crossing",compound:new CompoundSpec(waterGoals));
        var waterRace=new CompoundPlanner.EffectTour.Competition();
        var waterTour=new CompoundPlanner.EffectTour(waterRequest,new SearchOptions(1,maxIngredients:3),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache {Race=waterRace});
        TourStop Inward(TourStop from,float x)=>new(new(x,0),1,from,
            new RecipeStep("base:Water","",0,"",new(x,0),RecipeAction.Pour,0,5-x,false));
        var wide=Collect(Inward(premium.Parent!,2),"Test");
        var waterEnd=Collect(Step(Collect(Step(wide,7),"B"),12),"C");
        var waterBook=new CompoundPlanner.EffectTour.Connections();
        var waterLog=new SearchDiagnostics();
        waterBook.Record(waterTour,waterEnd,true,4);
        waterBook.Record(waterTour,Step(Inward(Step(root,5),1.5f),7),false,4);
        double cap=4;
        waterTour.TryConnections(waterBook,0,()=>cap,()=>false,raw=>{
            cap=new MaterialCostLedger(waterPot.Snapshot).Estimate(raw).Added;
            return true;
        },waterLog);
        Check(waterLog.WaterJoinWins==1 && cap==3 && waterLog.ReusedJoins==1 &&
            waterRace.Prefixes.Values.Any(list=>list.Any(p=>p.At.DistanceTo(new(2,0))<.001f && p.Cost==1)),
            "reuse an observed water crossing only after a cheaper pour and its known suffix replay");
        Check(waterTour.FromReplay(new[]{new RecipeStep("line","line",1,"",new(2,0),
                expectedRemainingPathLength:3)},new (float,Polyline?)[]{(1,null)})==null,
            "a missing queued path cannot be published as a free departure");
        var farPot=Make(new[]{Herb("line",5,0,1),Herb("premium",5.64f,0,1)},new(5.32f,0),stock:3,tier:1);
        var farRequest=new SearchRequest(farPot.World,farPot.Snapshot,farPot.Target,.4f,
            Polyline.Empty,true,false,"last-rim",compound:new CompoundSpec(joinGoals));
        var farTour=new CompoundPlanner.EffectTour(farRequest,new SearchOptions(1,maxIngredients:3),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
        var paidEnd=Collect(new TourStop(new(15.64f,0),1,actual,
            new RecipeStep("premium","",1,"",new(15.64f,0)),2),"C");
        var lastBook=new CompoundPlanner.EffectTour.Connections();
        lastBook.Demand(farTour,paidEnd,4);
        var lastLog=new SearchDiagnostics();
        RecipeStep[]? closer=null;
        farTour.TryConnections(lastBook,0,()=>4,()=>false,s=>{closer=s;return true;},lastLog);
        Check(closer!=null && closer[^1].ExpectedPosition!.Value.X<=15.001f &&
            new MaterialCostLedger(farPot.Snapshot).Estimate(closer).Added==3,
            "a cheaper herb need only reach the near side of the final legal contact disk");
        for(int n=0;n<24;n++) lastBook.BidResult(false);
        for(int n=0;n<8;n++) lastBook.Demand(farTour,paidEnd,4);
        Check(lastBook.Take(12,4).Count()==1,"stalled local replacements leave time for competing tours");
        lastBook.BidResult(true);
        Check(lastBook.Take(12,4).Count()>1,"a real replacement saving reopens the bid allowance");
        race.Report(log);
        Check(log.EdgeCosts!["effect:B>effect:C"] == 1 && log.EdgeCosts["effect:Test>effect:B"] == 1 &&
            !log.EdgeCosts.ContainsKey("effect:C>effect:B") && race.Verified.Count == 0,
            "directed marginal prices cannot certify a combination or create a reverse edge");
    }
    // Queue angles act on prefixes. The second throw starts in map space
    // even when the first stroke has already been turned.
    {
        var ikPot = Make(new[] { Herb("east",6,0), Herb("up",0,5) },new(3,4));
        var links = ikPot.World.Ingredients.Select((d,i) =>
            new CompoundPlanner.EffectTour.Material(ikPot.Snapshot.Inventory[i],d)).ToArray();
        var grind = new[]{1f,1f};
        var spins = new float[2];
        var fitted = CompoundPlanner.EffectTour.FitChain(links,grind,spins,new(3,4),0,0,()=>false);
        Check(fitted.DistanceTo(new(3,4)) < .05f && spins.All(v => v==0) && grind.All(v => v is > 0 and < 1),
            "joint continuous grind with no salt in inventory");
        var expected = (new Point2(6,0).Rotate(24)+new Point2(0,5)).Rotate(-72);
        fitted = CompoundPlanner.EffectTour.FitChain(links,new[]{1f,1f},new[]{24f,-72f},expected,-180,180,()=>false);
        Check(fitted.DistanceTo(expected)<.0001f,"per-throw rotation then a global turn");
        var paid=new Point2(3,-2);
        var continued=expected+paid.Rotate(-48);
        fitted=CompoundPlanner.EffectTour.FitChain(links,new[]{1f,1f},new[]{24f,-72f},continued,-180,180,()=>false,paid);
        Check(fitted.DistanceTo(continued)<.0001f,"existing paid geometry turns with every later throw");
        var rigid = Make(new[]{Herb("r",5,0,1),Herb("s",4,0,1)},new(7,4));
        var rods = rigid.World.Ingredients.Select((d,i) =>
            new CompoundPlanner.EffectTour.Material(rigid.Snapshot.Inventory[i],d)).ToArray();
        var angular = new float[2];
        var aim = new Point2(9,0).Rotate(18);
        fitted = CompoundPlanner.EffectTour.FitChain(rods,new[]{1f,1f},angular,aim,0,30,()=>false);
        Check(angular.All(v => v is >= 0 and <= 30) && fitted.DistanceTo(aim)<.08f,
            "one-direction joint steering with fixed grinds");
    }
    {
        var jump = new VortexDefinition("cut",new(4,0),new(4,0),.75f,new(16,3));
        var pot = Make(new[]{ Herb("rod",2,0,1), Herb("north",0,5), Herb("east",7,0) },
            new(17,6),stock:10,portals:new[]{jump});
        var links = pot.World.Ingredients.Select((m,i)=>
            new CompoundPlanner.EffectTour.Material(pot.Snapshot.Inventory[i],m)).ToArray();
        var start = new TourStop(default,1);
        var rods = Enumerable.Repeat(links[0],8).ToArray();
        var full = Enumerable.Repeat(1f,8).ToArray();
        var point = new Point2(16,0).Rotate(17);
        var shared = new CoupledStroke(pot,start,rods,full,3,1,null,point);
        var miss=shared.Fit(0,35,()=>false);
        Check(miss.Tip.Length<.04f && Enumerable.Range(0,7).All(i=>shared.TurnAt(i)==0) &&
            Math.Abs(shared.TurnAt(7)-17)<.2f,"one shared paid rotation aligns eight identical throws");
        // Explicit forward construction, independent of the fit's backward scan.
        var old = new Polyline(new Point2[]{default,new(0,-3)});
        var from = new TourStop(new(12,0),1,tail:old,angle:3);
        var raw = old.Append(links[0].Profile.Full).Rotate(18)
            .Append(links[0].Profile.Full).Rotate(-7).Append(links[0].Profile.Full).Rotate(10);
        var cut=old.Length+3;
        var before=from.At+raw.AtDistance(cut);
        var after=before*.8f;
        var correction=BrewingSimulator.PourRotation(before,after,default,24,0,5);
        var tip=after+raw.TailRelative(cut).Rotate(correction).End;
        var drawn = new CoupledStroke(pot,from,rods.Take(3).ToArray(),full.Take(3).ToArray(),1,.5f,null,tip);
        drawn.SetTurn(0,18); drawn.SetTurn(1,-7); drawn.SetTurn(2,10);
        drawn.SetDraw(.2f);
        Check(drawn.Forecast(out float distance).Norm2<1e-8f && Math.Abs(distance-cut)<.0001f,
            "interleaved rotations honor paid tail, partial stir and the reorientation during a pour");
        var span=new CoupledStroke(pot,start,new[]{links[2],links[1]},new[]{1f,1f},0,.35f,
            jump,new(17,6));
        var fittedSpan=span.Fit(0,0,()=>false);
        Check(fittedSpan.Norm2<.0025f && span.TurnAt(0)==0 && span.TurnAt(1)==0,
            "fit both sides of a jump with free controls");
        var wrong=new CoupledStroke(pot,start,new[]{links[2]},new[]{1f},0,.1f,jump,new(22.3f,3));
        var bad=wrong.Forecast(out _);
        Check(bad.Tip.Length<.0001f && bad.Entrance.Length>2,
            "a matching exit tip cannot certify a missed vortex");
        var stopped=wrong.Fit(-60,60,()=>true);
        Check(stopped.Norm2==bad.Norm2,"honor expiration before opening any controls");
        var flex=new CoupledStroke(pot,start,new[]{links[2],links[2]},new[]{1f,1f},1,1,null,new(14,0));
        flex.Guard(6.5f,false,new(0,1),new(6.5f,.7f));
        var beforeGuard=flex.Forecast(out _);
        var guarded=flex.Fit(-30,30,()=>false);
        Check(beforeGuard.Clearance>.65f && guarded.Clearance<.12f &&
            guarded.Tip.Length<.17f && flex.TurnAt(0)>0 && flex.TurnAt(1)<0,
            "open opposed turns at the blocking link while preserving the intended endpoint");
    }
    {
        // The long middle edge can touch the effect, but both endpoints
        // miss. The last edge returns the material to the origin.
        var loop=new Polyline(new Point2[]{default,new(6,0),new(6,5),new(1,4),default});
        int Brute(Point2 delta,Point2 offset,float unit,int cap)
        {
            for (int n=0;n<=cap;n++)
            {
                var pt=delta.Rotate(-unit*n)-offset;
                for (int j=1;j<loop.Points.Count;j++)
                {
                    var a=loop.Points[j-1];
                    var edge=loop.Points[j]-a;
                    var foot=a+edge*Math.Clamp(Point2.Dot(pt-a,edge)/Point2.Dot(edge,edge),0,1);
                    if (pt.DistanceTo(foot)<=.65f) return n;
                }
            }
            return 0;
        }
        int reachable=0;
        foreach (var unit in new[]{-.36f,.36f})
        for (int k=0;k<60;k++)
        {
            var delta=new Point2(4.3f+k%14*.25f,0).Rotate(17*k+3);
            var rimOffset=k%3==0 ? new Point2(.13f,-.26f) : default;
            int grains=CompoundPlanner.RimGrains(loop,rimOffset,delta,.65f,unit,250);
            if (grains>0) reachable++;
            Check(grains==Brute(delta,rimOffset,unit,250),"integer rim contact on a returning curve");
        }
        Check(reachable>=20,"rim test exercises reachable and out-of-stock cases");
    }
    // A short sideways move to a gate beats going straight. Only a
    // forward traversal can use the free jump. Disabling gates removes it.
    {
        var gate = new VortexDefinition("hub",new(0,5),new(0,5),1.1f,new(22,0));
        var origin = Make(new[]{Herb("a",5,0), Herb("b",0,5), Herb("c",-5,0), Herb("d",0,-5)},
            new(23,0),portals:new[]{gate},tier:1);
        var chain = new[]{new EffectGoal(origin.Target,1,.4f),
            new EffectGoal(new EffectTarget("Water/test2","test2","test2",new(0,5),0,EffectDiscovery.Known),1,.4f)};
        CompoundPlanner.EffectTour.Corridors? Map(bool allow,bool stop)
        {
            var ask = new SearchRequest(origin.World,origin.Snapshot,origin.Target,.4f,Polyline.Empty,true,false,"grid",
                allowVortex:allow,maxTargetTier:1,compound:new CompoundSpec(chain));
            var search = new CompoundPlanner.EffectTour(ask,new SearchOptions(3,workers:2),
                new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
            return CompoundPlanner.EffectTour.Corridors.Build(search,chain,new ParallelOptions{MaxDegreeOfParallelism=2},()=>stop);
        }
        var via = Map(true,false)!;
        var plain = Map(false,false)!;
        Check(Map(true,true)==null,"cancelled price map never published");
        Check(via.Price(0,default)<plain.Price(0,default) &&
            Math.Abs(via.Through(via.Source(default),0,0)-via.Price(0,default))<.001f,
            "forward plus reverse cost finds off-axis gate");
        Check(via.Price(0,new(0,5))<via.Price(1,new(22,0)) &&
            plain.Price(1,new(0,18)) < plain.Price(1,default),
            "directional portal and one-way pour discount");
        Check(via.Aim(0,default,15).DistanceTo(gate.ColliderCenter)<.01f,
            "approach targets the entrance rather than steering across a jump");
        Check(plain.Price(1,new(0,55))==0 && plain.Aim(1,new(0,55),15).DistanceTo(new(0,5))<1,
            "a long, unobstructed inward draw counts as one waypoint on the heatmap");
        var farDrawPoint = new Point2(0,55);
        Check(plain.TryDraw(1,farDrawPoint,out var landing) && landing.DistanceTo(new(0,5)) < 1 &&
            plain.Price(1,farDrawPoint) == plain.Price(1,landing) && Math.Abs(landing.X) < 1e-5,
            "a zero-price reverse edge retains its actual radial draw even on a flat potential");
        Check(!plain.TryDraw(1,default,out _) && !plain.TryDraw(1,new Point2(250,300),out _),
            "no reverse draw from the origin or beyond the price grid");
        foreach (var (kind, width, safe) in new[] {
            (ZoneKind.Strong, .65f, true), (ZoneKind.Strong, 2f, false), (ZoneKind.Excluded, .65f, false) })
        {
            var start = new Point2(0, 25);
            var pot = Make(new[]{ Herb("up",0,5), Herb("left",-5,0) }, new(0,5), tier:1, start:start,
                walls:new[]{ ZoneShape.Circle(kind, new(0,15), width) });
            var drawGoals = new[]{ new EffectGoal(pot.Target,1,.4f) }.Concat(new[]{10,20,30}.Select(y =>
                new EffectGoal(new EffectTarget("Water/y"+y, "y"+y, "y"+y, new(3,y), 0, EffectDiscovery.Known), 1,.4f))).ToArray();
            var ask = new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"water",
                allowVortex:false,maxTargetTier:1,compound:new CompoundSpec(drawGoals));
            var stock = pot.World.Ingredients.Select(m => IngredientPathProfile.For(m,1)).ToArray();
            var prices = new IngredientCostField(ask,stock,new MaterialCostLedger(pot.Snapshot),.008f,()=>false,drawGoals[0]);
            // A long free edge can be returned in several successive guide windows.
            // Apply only decreasing radial draws. No paid move can satisfy this check.
            var landingY = start.Y;
            while (landingY > 10)
            {
                var guide = prices.Guide(new Point2(0,landingY),false);
                if (guide.Move != IngredientCostField.Kind.Draw || guide.At.Y >= landingY - .01f) break;
                landingY = guide.At.Y;
            }
            Check(prices.Complete && (landingY <= 10) == safe,
                $"reverse water ray across {kind} radius {width} requires survivable exposure, reached {landingY}");
            if (safe)
            {
                var cancelled = new IngredientCostField(ask,stock,new MaterialCostLedger(pot.Snapshot),.008f,()=>true,drawGoals[1]);
                Check(!cancelled.Complete, "cancelled ingredient price field is not publishable");
                var other = new IngredientCostField(ask,stock,new MaterialCostLedger(pot.Snapshot),.008f,()=>false,drawGoals[1]);
                Check(other.Complete && other.Cost(drawGoals[1].Target.Position) < other.Cost(pot.Target.Position),
                    "each target on the tour has its own reverse field");
            }
        }
    }
    // Free closure from one portal's fixed exit, along a return ray and
    // through a second portal. A wall in the middle must break the free link.
    {
        var gates=new[]{
            new VortexDefinition("outer",new(0,6),new(0,6),1.3f,new(23,0)),
            new VortexDefinition("inner",new(6,0),new(6,0),1.3f,new(0,29))};
        float Transfer(bool withWall,bool allow)
        {
            var herbs=new[]{Herb("e",4,0),Herb("w",-4,0),Herb("n",0,4),Herb("s",0,-4)};
            var walls=withWall?new[]{ZoneShape.Circle(ZoneKind.Excluded,new(14,0),1.6f)}:null;
            var origin=Make(herbs,new(0,29),walls:walls,portals:gates,tier:1);
            var chain=new[]{new EffectGoal(origin.Target,1,.4f),
                new EffectGoal(new EffectTarget("Water/other","other","other",new(6,0),0,EffectDiscovery.Known),1,.4f)};
            var ask=new SearchRequest(origin.World,origin.Snapshot,origin.Target,.4f,Polyline.Empty,true,false,"fan",
                allowVortex:allow,maxTargetTier:1,compound:new CompoundSpec(chain));
            var tour=new CompoundPlanner.EffectTour(ask,new SearchOptions(3,workers:2),
                new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
            var field=CompoundPlanner.EffectTour.Corridors.Build(tour,chain,new ParallelOptions{MaxDegreeOfParallelism=2},()=>false)!;
            return field.Price(0,new(0,6));
        }
        Check(Transfer(false,true)==0,"free closure composes two directed flights and an intervening draw");
        Check(Transfer(true,true)>0,"blocked return ray cannot silently cross an excluded wall");
        Check(Transfer(false,false)>0,"no gate edges in the water-only field");
    }
    // Two paths have the same end and length but opposite lateral bends.
    // They can touch different gates. An empty state cannot evict either one.
    {
        var paidPool=new CompoundPlanner.EffectTour.CarryPool(new(10,0),p=>p.DistanceTo(new(10,0)),3);
        var left=new Polyline(new Point2[]{default,new(2,3),new(4,0)});
        var right=new Polyline(new Point2[]{default,new(2,-3),new(4,0)});
        paidPool.Remember(new TourStop(default,1,tail:left,price:4));
        paidPool.Remember(new TourStop(default,1,tail:right,price:5));
        paidPool.Remember(new TourStop(default,1,tail:left,price:3));
        paidPool.Remember(new TourStop(default,1));
        Check(paidPool.Count==2 && paidPool.Take(1)?.Cost==3 && paidPool.Take(1)?.Tail==right && paidPool.Count==0,
            "paid curve diversity and cheaper duplicate replacement");
        var prefixes=new List<TourStop>{new(default,1,price:2),new(default,1,price:3)};
        CompoundPlanner.EffectTour.KeepPrefix(prefixes,new(default,1,tail:left,price:4),2);
        Check(prefixes.Count==2 && prefixes[0].Cost==2 && prefixes[1].Tail==left,
            "screened handoff protects one paid curve without losing the cheapest empty state");
        Check(CompoundPlanner.EffectTour.CoursePull(new(4,3),default,new(1,3),new(1,0))==0 &&
            CompoundPlanner.EffectTour.CoursePull(new(4,3),default,new(1,3),new(4,3))==0,
            "parallel and already aligned curves do not create water cycles");
    }
    // Each throw adds a lateral offset. A homeward correction between
    // successive cuts keeps x constant. All six throws are paid up front.
    {
        float y=20;
        for (int i=0;i<6;i++) y=(y-1)*10/11;
        foreach (var (stock,wall) in new[]{(6,false),(5,false),(6,true)})
        {
            var pot=Make(new[]{Herb("diagonal",1,-1,1)},new(10,y),stock:stock,start:new(10,20),
                settings:new PhysicsSettings(.04f,default,strong:-1),
                walls:wall ? new[]{ZoneShape.Circle(ZoneKind.Strong,new(10,13),3)} : null);
            var chain=new[]{new EffectGoal(pot.Target,3,.4f)};
            var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"guide",
                allowVortex:false,compound:new CompoundSpec(chain));
            var cache=new CompoundPlanner.EffectTour.Cache();
            var search=new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:6,workers:1),
                new OrderConstraints(null,false),default,cache);
            var para=new ParallelOptions{MaxDegreeOfParallelism=1};
            cache.Prices=CompoundPlanner.EffectTour.Corridors.Build(search,chain,para,()=>false);
            RecipePlan? found=null;
            int ticks=0;
            search.Run(new List<EffectGoal[]>{chain},0,para,()=>found!=null || ++ticks>5500,()=>6,
                steps=>{
                    if (steps.Length<6 || !steps.Take(6).All(a=>a.QueueOnly) ||
                        steps.Count(a=>a.Action==RecipeAction.Pour)<6) return false;
                    found=new RecipePlan(1,ask.Target.Id,steps,"",3);
                    return true;
                },new SearchDiagnostics());
            var totals=cache.Chains.Snapshot();
            Check(stock==5 || wall ? found==null : found?.IngredientCount==6 && totals["LongQueue"]>0 &&
                totals["Guided"]>0 && RecipeReplay.Run(ask,found,correctFinalPour:false).Success,
                $"guided long queue honors stock={stock}, wall={wall} and replays; proposals={totals["LongQueue"]} guided={totals["Guided"]}");
        }
    }
    // The first effect is mid-stroke. Allow the second throw immediately
    // after collection while the paid horizontal segment is still present.
    {
        var pot=Make(new[]{Herb("to-east",5,0,1),Herb("to-north",0,4,1)},new(2,0));
        var upper=new EffectTarget("Water/Bend","Bend","Bend",new(5,4),0,EffectDiscovery.Known);
        var chain=new[]{new EffectGoal(pot.Target,3,.4f),new EffectGoal(upper,2,.4f)};
        var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"handoff",
            allowVortex:false,compound:new CompoundSpec(chain,fixedOrder:true));
        var cache=new CompoundPlanner.EffectTour.Cache();
        var search=new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:2,workers:1),
            new OrderConstraints(null,false),default,cache);
        RecipePlan? found=null;
        int ticks=0;
        search.Run(new List<EffectGoal[]>{chain},0,new ParallelOptions{MaxDegreeOfParallelism=1},
            ()=>found!=null || ++ticks>4000,()=>3,steps=>{
                int i=Array.FindIndex(steps,s=>s.Action==RecipeAction.Collect);
                if (i<0 || i+1>=steps.Length || !steps[i+1].QueueOnly || steps[i].ExpectedRemainingPathLength is not > 2)
                    return false;
                found=new RecipePlan(1,ask.Target.Id,steps,"",3);
                return true;
            },new SearchDiagnostics());
        var totals=cache.Chains.Snapshot();
        Check(found?.IngredientCount==2 && totals["Extended"]>0 &&
            RecipeReplay.Run(ask,found,correctFinalPour:false).Success &&
            new MaterialCostLedger(ask.Snapshot).Estimate(found.Steps).Added==3,
            $"append across collection without charging twice; extended={totals["Extended"]}, accepted={totals["Accepted"]}");
    }
    // Accept only a real two-throw queue. A numerical endpoint or a
    // conventional throw-stir-throw route cannot satisfy this check.
    {
        var pot = Make(new[]{Herb("across",6,0,1),Herb("rise",0,5,1)},new(6,5));
        var chain = new[]{new EffectGoal(pot.Target,3,.4f)};
        var ask = new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"queued",
            allowVortex:false,compound:new CompoundSpec(chain));
        var cache = new CompoundPlanner.EffectTour.Cache();
        var search = new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:2,workers:1),
            new OrderConstraints(null,false),default,cache);
        var para = new ParallelOptions{MaxDegreeOfParallelism=1};
        cache.Prices = CompoundPlanner.EffectTour.Corridors.Build(search,chain,para,()=>false);
        var stats = new SearchDiagnostics();
        RecipePlan? found = null;
        int ticks = 0;
        search.Run(new List<EffectGoal[]>{chain},0,para,()=>found!=null || ++ticks>2500,()=>3,
            s=>{
                if (s.Count(step=>step.QueueOnly)!=2) return false;
                found=new RecipePlan(1,ask.Target.Id,s,"",3);
                return true;
            },stats);
        Check(stats.CorridorLinks>0 && found?.IngredientCount==2 &&
            RecipeReplay.Run(ask,found,correctFinalPour:false).Success,"guided preloaded chain survives full replay");
        var flow=cache.Chains.Snapshot();
        Check(flow["Built"]==stats.CorridorLinks && flow["Hit"]>=flow["Kept"] &&
            flow["Kept"]>=flow["Complete"] && flow["Complete"]>=flow["Tried"] &&
            flow["Tried"]>=flow["Replayed"] && flow["Replayed"]>=flow["Accepted"] &&
            flow["Accepted"]==1 && flow["SaltBuilt"]==0,
            "count each accepted preloaded chain once across all of its descendants");
        var materials=pot.World.Ingredients.Select((d,i)=>
            new CompoundPlanner.EffectTour.Material(pot.Snapshot.Inventory[i],d)).ToArray();
        var pairTable=CompoundPlanner.EffectTour.PairIndex.Build(materials,()=>false)!;
        Check(pairTable.Buckets[(6,5)].Count==2 && pairTable.Buckets[(6,5)].All(x=>x.Price==3) &&
            !pairTable.Buckets.ContainsKey((12,0)) && !pairTable.Buckets.ContainsKey((0,10)) &&
            CompoundPlanner.EffectTour.PairIndex.Build(materials,()=>true)==null,
            "price both orders, respect single-copy stock and abandon interrupted pair builds");
        var counts=new CompoundPlanner.EffectTour.ChainCounts();
        var firstLink=new CompoundPlanner.EffectTour.ChainTrace(counts,null,false,2);
        var laterLink=new CompoundPlanner.EffectTour.ChainTrace(counts,firstLink,true,4);
        Parallel.For(0,64,_=>laterLink.Mark(CompoundPlanner.EffectTour.Stage.Hit));
        var sums=counts.Snapshot();
        Check(sums["Built"]==2 && sums["Hit"]==2 && sums["SaltHit"]==1,
            "shared history receives one milestone despite parallel reuse");
    }
    // A longer prefix must compete independently from short combinations,
    // retain its real tail and get only a bounded number of restart slots.
    {
        var pot=Make(new[]{Herb("paid",1,0,1)},new(5,0),stock:5);
        var paidGoals=new[]{new EffectGoal(pot.Target,3,.4f)};
        var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"protected",
            allowVortex:false,compound:new CompoundSpec(paidGoals,fixedOrder:true));
        var bank=new CompoundPlanner.EffectTour.LongChainBank();
        var cache=new CompoundPlanner.EffectTour.Cache{LongPaths=bank};
        var shortLink=new CompoundPlanner.EffectTour.ChainTrace(cache.Chains,null,false,6,2);
        var longLink=new CompoundPlanner.EffectTour.ChainTrace(cache.Chains,null,false,5,5);
        var shortStop=new TourStop(default,1){Trace=shortLink};
        bank.Save(new CompoundPlanner.EffectTour.Checkpoint(shortStop,paidGoals,0,1));
        Check(bank.Count==0,"a high total ingredient count does not qualify as a long queue");
        var start=new TourStop(default,1);
        var queueStep=new RecipeStep("paid","",1,"",default(Point2),queueOnly:true);
        for (int i=1;i<=5;i++)
            start=new TourStop(default,1,start,queueStep,1,new Polyline(new Point2[]{default,new(i,0)}));
        start.Trace=longLink;
        var paidPrefix=new CompoundPlanner.EffectTour.Checkpoint(start,paidGoals,0,6);
        bank.Save(paidPrefix);
        bank.Save(paidPrefix);
        Check(bank.Count==1 && bank.Take(3).Single().State==start && bank.Take(3).Single().State.Tail!.Length==5 &&
            bank.Count==0,"bounded independent restarts retain the exact paid prefix");
        var lateSlot=new CompoundPlanner.EffectTour.Checkpoint(start,paidGoals,0,6);
        bank.Save(lateSlot);
        bank.Defer(bank.Take(3).Single());
        Check(lateSlot.Visits==0 && bank.Take(3).Single().Visits==1,
            "the slice deadline cannot spend an unstarted continuation");
        bank.Defer(bank.Take(3).Single());
        Check(lateSlot.Visits==1 && bank.Take(3).Single().Visits==2 && bank.Count==0,
            "the second reserved attempt also survives a missed batch");
        var failedEdit=new CompoundPlanner.EffectTour.Checkpoint(start,paidGoals,0,6,fromRepair:true);
        bank.Save(failedEdit);
        Check(bank.Take(1).Single()==failedEdit && bank.Count==1,
            "an unfinished interval can compete with a different continuation before another pickup");
        Check(bank.Take(1).Single()==failedEdit && bank.Count==0,
            "unverified continuations have a bounded number of attempts");
        var suffixGoals=new[]{new EffectGoal(pot.Target,1,.4f)}.Concat(new[]{6,8,13}.Select(x =>
            new EffectGoal(new EffectTarget("Water/a"+x,"a"+x,"a"+x,new(x,0),0,EffectDiscovery.Known),1,.4f))).ToArray();
        var keepPrefix=new CompoundPlanner.EffectTour.Checkpoint(start,suffixGoals,1,0){Visits=2};
        var alternativesPaid=new List<EffectGoal[]>{
            new[]{suffixGoals[1],suffixGoals[0],suffixGoals[2],suffixGoals[3]},
            new[]{suffixGoals[0],suffixGoals[3],suffixGoals[1],suffixGoals[2]},
            new[]{suffixGoals[0],suffixGoals[2],suffixGoals[3],suffixGoals[1]}};
        foreach (bool fixedPaid in new[]{false,true})
        {
            var requestPaid=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"suffix",
                allowVortex:false,compound:new CompoundSpec(suffixGoals,fixedOrder:fixedPaid));
            var priceTour=new CompoundPlanner.EffectTour(requestPaid,new SearchOptions(1,workers:1),
                new OrderConstraints(null,false),default,cache);
            Check(priceTour.ContinuationOrder(keepPrefix,alternativesPaid)==(fixedPaid?suffixGoals:alternativesPaid[2]),
                "only free orders can reprice the uncollected suffix using the remaining paid path");
        }
        var dropped=new CompoundPlanner.EffectTour.ChainTrace(cache.Chains,longLink,false,7,2);
        dropped.Mark(CompoundPlanner.EffectTour.Stage.Complete);
        Check(dropped.HasLong && cache.Chains.Snapshot()["LongOnlyComplete"]==1,
            "a long ancestor is counted once when its continuation completes");
    }
    // The suffix after the pickup needs a tier-I contact, not the old
    // bottle centre. Two draws can change together while all paid inventory
    // after the second draw remains part of the same replay.
    {
        var pot=Make(new[]{Herb("long",1.25f,0,1),Herb("short",1,0,1)},
            new(5.8f,0),start:new(1,0),stock:6,tier:1);
        var targets=new[]{new EffectGoal(pot.Target,1,.4f),
            new EffectGoal(new EffectTarget("Water/Back","Back","Back",new(4.8f,0),0,EffectDiscovery.Known),1,.4f)};
        var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"pickup",
            allowVortex:false,maxTargetTier:1,compound:new CompoundSpec(targets,fixedOrder:true));
        var raw=new List<RecipeStep>{new("base:Water","",0,"",new(.5f,0),RecipeAction.Pour,0,.5f,false)};
        for (int i=1;i<=5;i++) raw.Add(new RecipeStep("short","",1,"",new(.5f+i,0)));
        raw.Add(new RecipeStep("effect:Test","",0,"",new(5.5f,0),RecipeAction.Collect,0,amount:1));
        raw.Add(new RecipeStep("base:Water","",0,"",new(3.5f,0),RecipeAction.Pour,0,2,false));
        raw.Add(new RecipeStep("short","",1,"",new(4.5f,0)));
        raw.Add(new RecipeStep("effect:Back","",0,"",new(4.5f,0),RecipeAction.Collect,0,amount:1));
        RecipePlan PlanFor(IReadOnlyList<RecipeStep> steps) => new(1,ask.Target.Id,steps,"",1,
            materialCost:new MaterialCostLedger(pot.Snapshot).Estimate(steps));
        var cache=new CompoundPlanner.EffectTour.Cache();
        var drawTour=new CompoundPlanner.EffectTour(ask,new SearchOptions(2,maxIngredients:6,workers:1),
            new OrderConstraints(null,false),default,cache);
        var old=PlanFor(raw);
        Check(RecipeReplay.Run(ask,old,correctFinalPour:false).Success,"two draws around a paid pickup");
        cache.Refits.Note(old);
        var task=cache.Refits.Take(drawTour,64,12,()=>false)
            .Single(q=>q.Span.Begin==1 && q.Span.End==8 && CompoundPlanner.EffectTour.OpenPickup(q.Span));
        var drawResult=drawTour.Refit(task,()=>false,12);
        Check(drawResult.TriedPickup && drawResult.Changes.Any(c=>c.Pickup && c.Before==5 && c.After==4 &&
            c.Steps[^2].IngredientId=="short" && c.Cost==PlanFor(c.Steps).MaterialCost!.Added &&
            RecipeReplay.Run(ask,PlanFor(c.Steps),correctFinalPour:false).Success),
            "a variable pickup replaces five purchases with four and verifies the fixed suffix");
        Check(!drawTour.Refit(task,()=>false,6).TriedPickup &&
            !drawTour.Refit(task,()=>true,12).TriedPickup,
            "skip the two-pair search when there is no price or time margin");
    }
    // Two tight pairs on opposite sides of the pot. The graph should
    // prioritize neighbors, not exhaust every permutation before refining.
    {
        var pot=Make(new[]{Herb("one",1,0)},new(18,7),stock:50,tier:1);
        var list=new List<EffectGoal>{new(pot.Target,1,.4f)};
        foreach (var xy in new[]{new Point2(18,8),new(-17,8),new(-17,7),new(0,-16)})
        {
            string id="near"+list.Count;
            list.Add(new EffectGoal(new EffectTarget("Water/"+id,id,id,xy,0,EffectDiscovery.Known),1,.4f));
        }
        var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"neighbors",
            allowVortex:false,maxTargetTier:1,compound:new CompoundSpec(list));
        var ordering=new CompoundPlanner.EffectTour(ask,new SearchOptions(5,maxIngredients:50,workers:4),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
        var valid=new List<EffectGoal[]>();
        void Arrange(EffectGoal[] prefix)
        {
            if (prefix.Length==list.Count) valid.Add(prefix);
            else foreach (var g in list) if (!prefix.Contains(g)) Arrange(prefix.Append(g).ToArray());
        }
        Arrange(Array.Empty<EffectGoal>());
        var shortlist=new CompoundPlanner.EffectTour.OrderSelection();
        var initial=shortlist.Choose(ordering,valid);
        bool Both(EffectGoal[] v) =>
            Math.Abs(Array.IndexOf(v,list[0])-Array.IndexOf(v,list[1]))==1 &&
            Math.Abs(Array.IndexOf(v,list[2])-Array.IndexOf(v,list[3]))==1;
        Check(valid.Count==120 && initial.Count==10 && initial.Take(3).All(Both) &&
            initial.Select(o=>o[0]).Distinct().Count()>1,
            "prioritize neighboring pairs while opening several different approaches");
        var outsider=valid.First(v=>!initial.Contains(v));
        shortlist.Complete(ordering.OrderKey(outsider),80);
        Check(shortlist.Choose(ordering,valid).Contains(outsider),
            "an unseeded route can enter on evidence from a complete bottle");
        for (int i=0;i<24;i++) shortlist.Choose(ordering,valid);
        Check(shortlist.Count>initial.Count && shortlist.Count<24 && shortlist.Revisions>0,
            "stagnation widens the shortlist without forcing a full permutation sweep");
        var report=new SearchDiagnostics();
        shortlist.Started(ordering.OrderKey(initial[0]));
        shortlist.Started(ordering.OrderKey(initial[0]));
        shortlist.Complete(0,1);
        shortlist.Complete(ordering.OrderKey(outsider),99);
        shortlist.Report(ask.Compound!,valid,report);
        Check(report.OrderExplored==1 && report.OrderVerified!.Count==1 &&
            report.OrderVerified!.Single().Value==80 && report.OrderActive==shortlist.Count &&
            ask.Compound!.OrderKey(new EffectGoal?[]{list[1],null})==0 &&
            valid.All(v=>ask.Compound!.OrderKey(v)==ordering.OrderKey(v)),
            "separate attempted and actual completed orders in the mixed-tier report");
        var four=valid.Where(v=>v[4]==list[4]).Select(v=>v.Take(4).ToArray()).ToList();
        var quartet=new CompoundPlanner.EffectTour.OrderSelection();
        Check(four.Count==24 && quartet.Choose(ordering,four).Count==6,
            "a four-effect request starts with six competing approaches");
        var shortOrders=new List<EffectGoal[]>{list.Take(2).ToArray(),list.Take(2).Reverse().ToArray()};
        Check(new CompoundPlanner.EffectTour.OrderSelection().Choose(ordering,shortOrders)==shortOrders,
            "short orders keep all legal alternatives");
        var dry=new CompoundPlanner.EffectTour.OrderSelection();
        for (int i=0;i<42;i++) dry.Choose(ordering,valid);
        Check(dry.Count==120,"a failed prior cannot make a feasible order permanently unreachable");
    }
    // Effect order differs from the input list. Buy once, keep the same
    // curve through all four contacts and stop before consuming the tail.
    {
        var pot=Make(new[]{Herb("path",10,0,1)},new(6,0),stock:1,tier:1);
        var askGoals=new[]{new EffectGoal(pot.Target,1,.4f)}.Concat(new[]{2,8,4}.Select(x=>
            new EffectGoal(new EffectTarget("Water/k"+x,"k"+x,"k"+x,new(x,0),0,
                EffectDiscovery.Known),1,.4f))).ToArray();
        var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"course",
            allowVortex:false,maxTargetTier:1,compound:new CompoundSpec(askGoals));
        var cache=new CompoundPlanner.EffectTour.Cache();
        var explorer=new CompoundPlanner.EffectTour(ask,new SearchOptions(5,maxIngredients:1,workers:3,
            memoryMiB:1024),new OrderConstraints(null,false),default,cache);
        var counts=new SearchDiagnostics();
        RecipePlan? full=null;
        int ticks=0;
        explorer.Run(new List<EffectGoal[]>{askGoals},1,new ParallelOptions { MaxDegreeOfParallelism=3 },
            ()=>full!=null || System.Threading.Interlocked.Increment(ref ticks)>30000,()=>1,
            s=>{full=new RecipePlan(1,ask.Target.Id,s,"",1); return true;},counts);
        Check(counts.CourseContacts>=4 && counts.CourseFinishes>0 && counts.CourseAccepted>0 &&
            full?.IngredientCount==1 && full.Steps[^1].ExpectedRemainingPathLength>1 &&
            RecipeReplay.Run(ask,full,correctFinalPour:false).Success,
            "a single purchase can satisfy an unordered set of four constraints across time slices");
    }
    // A cheap edit needs *two* control changes across the same pickup:
    // extend a partial stir within one herb and grow the following grind.
    {
        var pot=Make(new[]{Herb("flex",4,0,0),Herb("unit",1,0,1)},new(3.3f,0),stock:4,tier:1);
        var flexGoals=new[]{new EffectGoal(pot.Target,1,.4f),
            new EffectGoal(new EffectTarget("Water/End","End","End",new(6.3f,0),0,EffectDiscovery.Known),1,.4f)};
        var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"joint",
            allowVortex:false,maxTargetTier:1,compound:new CompoundSpec(flexGoals,fixedOrder:true));
        var steps=new[]{
            new RecipeStep("unit","",1,"",default(Point2),queueOnly:true),
            new RecipeStep("flex","",.875f,"",default(Point2),queueOnly:true),
            new RecipeStep("flex","",.375f,"",default(Point2),queueOnly:true),
            new RecipeStep("","",0,"",new(3,0),RecipeAction.Stir,0,3,false),
            new RecipeStep("effect:Test","",0,"",new(3,0),RecipeAction.Collect),
            new RecipeStep("","",0,"",new(6,0),RecipeAction.Stir,0,3),
            new RecipeStep("effect:End","",0,"",new(6,0),RecipeAction.Collect)};
        var cache=new CompoundPlanner.EffectTour.Cache();
        var fitTour=new CompoundPlanner.EffectTour(ask,new SearchOptions(1,maxIngredients:4,workers:2),
            new OrderConstraints(null,false),default,cache);
        RecipePlan Bottle(RecipeStep[] a)=>new(1,ask.Target.Id,a,"",1,
            materialCost:new MaterialCostLedger(pot.Snapshot).Estimate(a));
        var path=fitTour.Index(Bottle(steps));
        Check(path!=null && path[^1].Cost==4,"retuning starts with a valid paid queue");
        cache.Tuning.Add(fitTour,path!,()=>false);
        var jobs=cache.Tuning.Take(8,4).SelectMany(a=>a).Where(a=>a.Index==1 &&
            a.Substitute==null && a.Remove==0).ToArray();
        Check(jobs.Length==1 && jobs[0].Program.Until[4]==2 && jobs[0].Program.Until[6]==3,
            "stir cuts retain their ingredient coordinates");
        var fit=fitTour.Retune(jobs,4,()=>false);
        Check(fit.Steps!=null && fit.Cost==2 && fit.Steps.Count(s=>s.Action==RecipeAction.Ingredient)==2 &&
            fit.Steps.Any(s=>s.GrindFraction>.39f && s.GrindFraction<.8f) &&
            RecipeReplay.Run(ask,Bottle(fit.Steps),correctFinalPour:false).Success,
            "remove a throw and fit the entire two-pickup bottle without refunding material");
        Check(fitTour.Retune(jobs,2,()=>false).Steps==null && fitTour.Retune(jobs,4,()=>true).Tried==0,
            "a joint fit obeys the price cap and cancellation");
    }
    // Both purchases precede the first effect. Neither of the cheaper
    // replacements can reach the second target on its own.
    {
        var pot=Make(new[]{Herb("small",3,0,1),Herb("costly",3,0,1),Herb("left",-1,0,1),
            Herb("down",0,-1,1),Herb("jump",3,0,1,true)},new(3.3f,0),stock:2,tier:1);
        var pairedGoals=new[]{new EffectGoal(pot.Target,1,.4f),
            new EffectGoal(new EffectTarget("Water/End","End","End",new(6.3f,0),0,EffectDiscovery.Known),1,.4f)};
        var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"pair",
            allowVortex:false,maxTargetTier:1,compound:new CompoundSpec(pairedGoals,fixedOrder:true));
        var steps=new[]{
            new RecipeStep("costly","",1,"",default(Point2),queueOnly:true),
            new RecipeStep("costly","",1,"",default(Point2),queueOnly:true),
            new RecipeStep("","",0,"",new(3,0),RecipeAction.Stir,0,3,false),
            new RecipeStep("effect:Test","",0,"",new(3,0),RecipeAction.Collect),
            new RecipeStep("","",0,"",new(6,0),RecipeAction.Stir,0,3),
            new RecipeStep("effect:End","",0,"",new(6,0),RecipeAction.Collect)};
        var cache=new CompoundPlanner.EffectTour.Cache();
        var pairedTour=new CompoundPlanner.EffectTour(ask,new SearchOptions(1,maxIngredients:2,workers:2),
            new OrderConstraints(null,false),default,cache);
        RecipePlan Bottle(RecipeStep[] a)=>new(1,ask.Target.Id,a,"",1,
            materialCost:new MaterialCostLedger(pot.Snapshot).Estimate(a));
        var pairedRoute=pairedTour.Index(Bottle(steps));
        Check(pairedRoute!=null && pairedRoute[^1].Cost==4,"pair trade starts with a valid route");
        cache.Tuning.Add(pairedTour,pairedRoute!,()=>false);
        var jobs=cache.Tuning.Take(8,4).SelectMany(a=>a).Where(a=>a.Index==1 &&
            a.Second?.Item.Id=="small" && a.Substitute?.Item.Id=="small").ToArray();
        var fit=pairedTour.Retune(jobs,4,()=>false);
        Check(fit.Steps!=null && fit.Cost==2 && fit.Steps.Count(s=>s.IngredientId=="small")==2 &&
            RecipeReplay.Run(ask,Bottle(fit.Steps),correctFinalPour:false).Success,
            "two replacement curves retain the intervening pickup and both units of stock");

        var across=pairedTour.Index(Bottle(new[]{steps[0],steps[2],steps[3],steps[1],steps[4],steps[5]}));
        Check(across!=null,"valid second purchase after collection");
        var trials=new CompoundPlanner.EffectTour.Retuning();
        trials.Add(pairedTour,across!,()=>false);
        var swapped=trials.Take(8,4).SelectMany(a=>a).Where(a=>a.Index==1 && a.Remove==4 &&
            a.Substitute?.Item.Id=="small" && a.Second?.Item.Id=="small").ToArray();
        var acrossFit=pairedTour.Retune(swapped,4,()=>false);
        Check(acrossFit.Steps!=null && acrossFit.Cost==2 &&
            RecipeReplay.Run(ask,Bottle(acrossFit.Steps),correctFinalPour:false).Success,
            "two replacements can straddle a pickup without losing its constraint");

        var crystalRoute=pairedTour.Index(Bottle(new[]{
            new RecipeStep("jump","",1,"",new(3,0),RecipeAction.Ingredient,0,3,true,isTeleportation:true),
            steps[3],new RecipeStep("small","",1,"",new(6,0),RecipeAction.Ingredient,0,3),steps[5]}));
        Check(crystalRoute!=null && crystalRoute[^1].Cost==6,"valid route with an early crystal");
        cache.Starts.RecordBottle(pairedTour,crystalRoute!);
        var detourTrial=cache.Starts.Take(pairedTour,2,6,new SearchDiagnostics()).FirstOrDefault(t=>t.Detour);
        Check(detourTrial!=null && detourTrial.Start.State==crystalRoute![0] && detourTrial.Start.Next==0 &&
            detourTrial.Start.Order.SequenceEqual(pairedGoals),"retry a crystal before the first purchase");
        Check(!cache.Starts.Take(pairedTour,0,6,new SearchDiagnostics()).Any(),
            "no retry can spend a zero slot allocation");

        var holds=new CompoundPlanner.EffectTour.RaceStarts();
        var originalTrial=new CompoundPlanner.EffectTour.Trial(
            new CompoundPlanner.EffectTour.Checkpoint(pairedRoute![0],pairedGoals,0,0));
        var purchase=new CompoundPlanner.EffectTour.Checkpoint(pairedRoute[1],pairedGoals,0,2);
        holds.Suspend(pairedTour,originalTrial,originalTrial.Start);
        holds.Suspend(pairedTour,originalTrial,purchase);
        var continued=holds.Take(pairedTour,3,4,new SearchDiagnostics());
        Check(continued.Length==1 && continued[0].Start==purchase && continued[0].Resumptions==1 &&
            continued[0].Start.State.Tail!=null,"suspended trial retains the actual paid path");
        Check(!holds.Take(pairedTour,3,4,new SearchDiagnostics()).Any(),
            "resuming consumes one entry and ignores a no-progress suspension");
    }
    // A first-tier pickup in the middle of a six-purchase interval. Three
    // longer throws can cross it without emptying the cauldron at the effect.
    {
        var pot=Make(new[]{ Herb("stride",2,0,1), Herb("unit",1,0,1) },new(3.3f,0),stock:6,tier:1);
        var stopGoals=new[]{new EffectGoal(pot.Target,1,.4f),
            new EffectGoal(new EffectTarget("Water/Exit","Exit","Exit",new(6.3f,0),0,EffectDiscovery.Known),1,.4f)};
        var ask=new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"refit",
            allowVortex:false,maxTargetTier:1,compound:new CompoundSpec(stopGoals,fixedOrder:true));
        var raw=new List<RecipeStep>();
        for (int i=1;i<=6;++i)
        {
            raw.Add(new RecipeStep("unit","",1,"",new(i,0)));
            if (i%3==0) raw.Add(new RecipeStep("effect:"+stopGoals[i/3-1].Target.EffectId,"",0,"",new(i,0),
                RecipeAction.Collect,0,amount:1));
        }
        RecipePlan PlanFor(IReadOnlyList<RecipeStep> steps) => new(1,ask.Target.Id,steps,"",1,
            materialCost:new MaterialCostLedger(pot.Snapshot).Estimate(steps));
        var old=PlanFor(raw);
        var book=new CompoundPlanner.EffectTour.Cache();
        var refitter=new CompoundPlanner.EffectTour(ask,new SearchOptions(2,maxIngredients:6,workers:1),
            new OrderConstraints(null,false),default,book);
        Check(RecipeReplay.Run(ask,old,correctFinalPour:false).Success,"six-purchase fixture");
        book.Refits.Note(old);
        var tasks=book.Refits.Take(refitter,64,12,()=>false);
        var request=tasks.Single(q=>q.Span.Count==6 && q.Span.Target.Goal==stopGoals[1]);
        Check(request.Span.Target.Via==stopGoals[0],"interval can enclose a pickup");
        Check(refitter.Refit(request,()=>true,12).Changes.Count==0,"expired refit does no work");
        var proposal=refitter.Refit(request,()=>false,12).Changes.Single();
        var edited=PlanFor(proposal.Steps);
        var indexed=refitter.Index(edited);
        Check(edited.MaterialCost!.Added==3 && proposal.Before==6 && proposal.After==3 &&
            edited.Steps.Take(3).All(s=>s.QueueOnly && s.IngredientId=="stride") &&
            indexed!=null && indexed[1].Tail?.Length==2 && indexed[2].Tail?.Length==4 &&
            indexed.First(p=>p.Step?.Action==RecipeAction.Collect).Tail!.Length>2.8 &&
            RecipeReplay.Run(ask,edited,correctFinalPour:false).Success,"refit retains queued tail across a pickup");
        Check(refitter.Refit(request,()=>false,3).Changes.Count==0,"refit must beat the whole bottle");
        var stop=indexed!.First(p=>p.Step?.Action==RecipeAction.Collect);
        var laterPurchase=CompoundPlanner.EffectTour.HoldBack(stop,out double saved);
        Check(laterPurchase!=null && Math.Abs(saved-1)<.0001 && laterPurchase.Count(s=>s.QueueOnly)==2 &&
            stop.Steps().Count(s=>s.QueueOnly)==3 && stop.Cost==3,
            "defer the untouched throw without discounting the paid alternative");
        var delayed=PlanFor(laterPurchase!.Append(indexed![3].Step!).Concat(indexed.SkipWhile(p=>p!=stop)
            .Skip(1).Select(p=>p.Step!)).ToArray());
        var delayedEnd=refitter.Index(delayed);
        Check(delayedEnd!=null && delayedEnd[^1].At.DistanceTo(indexed[^1].At)<.0001f &&
            delayedEnd[^1].Cost==indexed[^1].Cost && delayedEnd.First(p=>p.Step?.Action==RecipeAction.Collect).Cost==2,
            "changing when an untouched throw is bought preserves the finished pot after replay");
        var turn=new TourStop(stop.At,stop.Health,stop,new RecipeStep("sun","",0,"",stop.At,
            RecipeAction.Salt,10),.1,stop.Tail!.Rotate(10));
        var draw=new TourStop(stop.At,stop.Health,turn,new RecipeStep("water","",0,"",stop.At,
            RecipeAction.Pour,0),0,stop.Tail);
        Check(CompoundPlanner.EffectTour.HoldBack(turn,out _)==null &&
            CompoundPlanner.EffectTour.HoldBack(draw,out _)==null &&
            CompoundPlanner.EffectTour.HoldBack(indexed[^1],out _)==null,
            "do not move purchases past turns, counter-rotating draws, or the end of a consumed queue");
        // Two complete plans with identical prices. One paid less to
        // enter the middle, the other has a cheaper suffix. The useful
        // exchange is at a purchase, before either plan has an effect.
        var market=new CompoundPlanner.EffectTour.RecipeExchange();
        var left=PlanFor(new[]{new RecipeStep("stride","",1,"",new(2,0))}
            .Concat(raw.Skip(2)).ToArray());
        var right=PlanFor(raw.Take(4).Append(new RecipeStep("stride","",1,"",new(5,0)))
            .Concat(raw.Skip(6)).ToArray());
        Check(left.MaterialCost!.Added==9 && right.MaterialCost!.Added==9 &&
            RecipeReplay.Run(ask,left).Success && RecipeReplay.Run(ask,right).Success,
            "both full-priced donor programs are independently valid");
        market.Note(left);
        market.Note(right);
        Check(market.Take(refitter,10,9,()=>true).Length==0,
            "an expired exchange cannot index or consume an offer");
        _=market.Take(refitter,64,9,()=>false);
        var transfer=market.Take(refitter,256,9,()=>false).First(s=>s.Crossing &&
            s.From.At.DistanceTo(new(2,0))<.0001f && s.Suffix.At.At.DistanceTo(new(2,0))<.0001f && s.From.Cost==1);
        var swapped=refitter.Exchange(transfer,0,()=>false,9);
        Check(swapped.Steps!=null && swapped.Price==6 && transfer.From.Collected==0 &&
            RecipeReplay.Run(ask,PlanFor(swapped.Steps),correctFinalPour:false).Success,
            "reduce full cost before any pickup by recombining completed programs");
        Check(refitter.Exchange(transfer,0,()=>false,6).Steps==null &&
            refitter.Exchange(transfer,0,()=>true,9).Steps==null,
            "no exchange may exceed the remaining budget or need a refund");
        var staggered=refitter.DeferPurchases(indexed!);
        Check(staggered!=null && staggered[^1].Cost==indexed![^1].Cost &&
            staggered[^1].At.DistanceTo(indexed[^1].At)<.001f &&
            staggered.Count(p=>p.Step?.Action==RecipeAction.Ingredient && p.Parent!.Tail==null)==3 &&
            staggered.First(p=>p.Step?.Action==RecipeAction.Collect).Tail!.Length<2,
            "a second index exposes three real purchase cuts without stopping at the pickup");
        var entry=CompoundPlanner.EffectTour.Repairs.Approach(refitter,refitter.Index(old)!,1);
        Check(entry.at.DistanceTo(new(1.3f,0))<.0001f && entry.radius>.1f,
            "a preserved straight suffix translates the next effect disk backwards");
        Check(CompoundPlanner.EffectTour.Repairs.BeforeDraw(new(1,-1),new(4,3),5).DistanceTo(new(7,7))<.0001f &&
            CompoundPlanner.EffectTour.Repairs.BeforeDraw(new(1,-1),new(1,-1),5).DistanceTo(new(1,-1))<.0001f,
            "inverse water projection uses the real home and handles the central disk");
        Check(book.Refits.BatchSize(20,2) is >=5 and <=14 && book.Refits.BatchSize(3,.1)==1,
            "refits cannot reserve all workers while global routes are still competing");
        // Arrive at the first effect with a cheaper two-throw prefix
        // and one unit of unspent curve. Blindly copying the original
        // suffix overshoots. Rebuild the middle from this exact bottle.
        var donor=refitter.Index(old)!;
        var cheap=refitter.Index(PlanFor(new RecipeStep[]{
            new("stride","",1,"",new(2,0)),
            new("stride","",1,"",new(2,0),queueOnly:true),
            new("","",0,"",new(3,0),RecipeAction.Stir,0,1,false),
            raw[3],
            new("stride","",1,"",new(6,0)),
            raw[7]
        }));
        Check(cheap!=null && cheap[4].Tail?.Length==1,"real alternate arrival retains one unit");
        book.Joins.Record(refitter,cheap![4],false,6);
        var interval=new CompoundPlanner.EffectTour.Interval(donor,4,7,
            new CompoundPlanner.EffectTour.Landing(stopGoals[1].Target.Position,goal:stopGoals[1]));
        var retarget=refitter.Refit(new CompoundPlanner.EffectTour.Repairs.Request(interval,0){Visits=2},
            ()=>false,6);
        Check(retarget.Borrowed && retarget.Changes.Any(change=>change.Span.Start==cheap[4] &&
            change.Span.OutsideCount==2 && change.Cost==3 &&
            RecipeReplay.Run(ask,PlanFor(change.Steps),correctFinalPour:false).Success),
            "an alternate prefix can reconstruct the next interval without double charging its tail");
        foreach (int bendSign in new[]{-1,1})
        {
            Point2 a=new(3,1), b=new(3,1), to=new(-2,4);
            Check(CompoundPlanner.EffectTour.SplitAngles(a,b,to,bendSign,out float u,out float v) &&
                (a.Rotate(u)+b).Rotate(v).DistanceTo(to)<.0001f && u*bendSign>0,
                "same ingredient can be turned between throws and again as a pair");
        }
        Check(!CompoundPlanner.EffectTour.SplitAngles(new(5,0),new(1,0),new(3,0),1,out _,out _) &&
            !CompoundPlanner.EffectTour.SplitAngles(new(5,0),new(1,0),new(7,0),1,out _,out _) &&
            CompoundPlanner.EffectTour.SplitAngles(new(5,0),new(1,0),new(0,6),1,out float early,out float late) &&
            Math.Abs(early)<.001f && Math.Abs(late-90)<.001f,"split reach annulus includes tangency");
        Check(CompoundPlanner.EffectTour.RadialMiss(new(5,0),new(0,5),new(2,4))<.0001f &&
            CompoundPlanner.EffectTour.RadialMiss(new(5,0),new(0,5),new(4,2))>1 &&
            CompoundPlanner.EffectTour.RadialMiss(new(5,0),new(3,0),new(4,0))==0,
            "convex draw envelope includes interior and parallel controls");
    }
    // The paid stroke goes too far east. Spend the surplus in the gate by
    // repeatedly pulling and stirring, then teleport with its north leg.
    {
        var gate = new VortexDefinition("loop",new(12,0),new(12,0),1.5f,new(30,0),
            new Polyline(new Point2[]{default,new(18,0)}));
        var hookHerb = Herb("bent",6,10,1,native:new Point2[]{default,new(6,0),new(6,10)});
        var pot = Make(new[]{hookHerb},new(30,10),start:new(10,0),portals:new[]{gate});
        var chain = new[]{new EffectGoal(pot.Target,3,.4f)};
        var ask = new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"rim",
            allowVortex:true,compound:new CompoundSpec(chain));
        var cache = new CompoundPlanner.EffectTour.Cache();
        var search = new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:1,workers:1),
            new OrderConstraints(null,false),default,cache);
        var para = new ParallelOptions{MaxDegreeOfParallelism=1};
        cache.Prices=CompoundPlanner.EffectTour.Corridors.Build(search,chain,para,()=>false);
        var stats = new SearchDiagnostics();
        RecipePlan? found = null;
        int ticks=0;
        search.Run(new List<EffectGoal[]>{chain},0,para,()=>found!=null || ++ticks>2500,()=>1,
            s=>{found=new RecipePlan(1,ask.Target.Id,s,"",3);return true;},stats);
        Check(stats.TailCycles>1 && found?.IngredientCount==1 &&
            found.Steps.Count(s=>s.Action==RecipeAction.Pour)>1 &&
            found.Steps.Any(s=>s.Action==RecipeAction.Vortex && s.ExpectedRemainingPathLength>9) &&
            RecipeReplay.Run(ask,found,correctFinalPour:false).Success,"spend surplus in a gate, preserve the remaining paid path");
    }
    // One copy of each plant. The first must stop between the standard
    // grind samples so the paid vertical stroke can collect all four effects.
    {
        const float x = 6.177f;
        var pot = Make(new[]{Herb("across",10,0),Herb("up",0,10)},new(x,5.5f),tier:1);
        var chain = new[]{new EffectGoal(pot.Target,1,.4f)}.Concat(new[]{7,8,9}.Select(y =>
            new EffectGoal(new EffectTarget("Water/y"+y,"y"+y,"y"+y,new(x,y),0,EffectDiscovery.Known),1,.4f))).ToArray();
        var ask = new SearchRequest(pot.World,pot.Snapshot,pot.Target,.4f,Polyline.Empty,true,false,"pair",
            maxTargetTier:1,compound:new CompoundSpec(chain,fixedOrder:true));
        foreach (int cap in new[]{1,2})
        {
            var pairTour = new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:cap,workers:1),
                new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
            var diagnostics = new SearchDiagnostics();
            int ticks = 0;
            RecipePlan? found = null;
            pairTour.Run(new List<EffectGoal[]>{chain},0,new ParallelOptions{MaxDegreeOfParallelism=1},
                ()=>found!=null || ++ticks>1500,()=>3,
                s=>{found=new RecipePlan(1,ask.Target.Id,s,"",1);return true;},diagnostics);
            Check(cap == 1 ? found == null && diagnostics.PairProbes == 0 :
                diagnostics.PairProbes > 0 && found?.IngredientCount == 2 &&
                found.Steps.Where(s => s.Action==RecipeAction.Ingredient).Select(s => s.IngredientId)
                    .SequenceEqual(new[]{"across","up"}) &&
                RecipeReplay.Run(ask,found,correctFinalPour:false).Success,
                "continuous two-ingredient approach respects stock, cap and tail, cap="+cap);
        }
    }
    // One plant is stirred partway, pulled radially into a portal, then
    // consumed over four ordered effects. No second ingredient is available.
    foreach (float x in new[]{4.7f,6.7f})
    {
        var gate = new VortexDefinition("draw",new(x,3),new(x,3),.35f,new(30,10),
            new Polyline(new Point2[]{default,new(30-x,7)}));
        var plant = Make(new[]{Herb("north",0,15,1)},new(30,12),start:new(8,0),tier:1,portals:new[]{gate});
        var chain = new[]{new EffectGoal(plant.Target,1,.4f)}.Concat(new[]{14,16,18}.Select(y =>
            new EffectGoal(new EffectTarget("Water/t"+y,"t"+y,"t"+y,new(30,y),0,EffectDiscovery.Known),1,.4f))).ToArray();
        var fixedSpec = new CompoundSpec(chain,fixedOrder:true);
        var ask = new SearchRequest(plant.World,plant.Snapshot,plant.Target,.4f,Polyline.Empty,true,false,"stir-pour",
            allowVortex:true,maxTargetTier:1,compound:fixedSpec);
        var search = new CompoundPlanner.EffectTour(ask,new SearchOptions(.25,maxIngredients:1,workers:1),
            new OrderConstraints(null,false),default,new CompoundPlanner.EffectTour.Cache());
        var stats = new SearchDiagnostics();
        int ticks = 0;
        RecipePlan? found = null;
        search.Run(new List<EffectGoal[]>{chain},0,new ParallelOptions{MaxDegreeOfParallelism=1},
            ()=>found!=null || ++ticks>2000,()=>1,
            s=>{found=new RecipePlan(1,ask.Target.Id,s,"",1);return true;},stats);
        Check(found!=null && stats.StirTransfers>0 && found.IngredientCount==1 &&
            found.Steps.Take(3).Select(s=>s.Action).SequenceEqual(new[]{RecipeAction.Ingredient,RecipeAction.Pour,RecipeAction.Vortex}) &&
            Math.Abs(found.Steps[2].ExpectedRemainingPathLength!.Value - (15-24/x)) < .005f &&
            RecipeReplay.Run(ask,found,correctFinalPour:false).Success,"stir to return ray, pour into gate, spend tail once");
        var swap = found!.Steps.Where(s=>s.Action==RecipeAction.Collect).ToArray();
        (swap[1],swap[2]) = (swap[2],swap[1]);
        Check(!fixedSpec.Matches(ask,swap) && new CompoundSpec(chain).Matches(ask,swap),
            "explicit collection order only constrains ordered requests");
    }
    SearchRequest Cross(bool crystal, bool allow)
    {
        var start = Make(new[]{Herb("path",12,0,1,crystal)},new(2,0),tier:1,portals:new[]{carryPortal});
        var extra = new[]{32,35}.Select(x=>new EffectGoal(
            new EffectTarget("Water/t"+x,"t"+x,"t"+x,new(x,10),0,EffectDiscovery.Known),1,.4f));
        return new SearchRequest(start.World,start.Snapshot,start.Target,.4f,Polyline.Empty,true,false,"midflight",
            allowVortex:allow,maxTargetTier:1,compound:new CompoundSpec(new[]{new EffectGoal(start.Target,1,.4f)}.Concat(extra)));
    }
    var crossing = Cross(false,true);
    var jumped = CompoundPlanner.Solve(crossing,new SearchOptions(.45,maxIngredients:1,workers:2,goldLimit:1));
    Check(jumped.Candidates.Any(c=>c.Plan.IngredientCount==1 && c.Plan.UsesVortex &&
        c.Plan.Steps.Count(s=>s.Action==RecipeAction.Collect)==3 &&
        c.Plan.Steps.First(s=>s.Action==RecipeAction.Vortex).ExpectedRemainingPathLength > 7 &&
        RecipeReplay.Run(crossing,c.Plan,correctFinalPour:false).Success),"one stroke collects, jumps and collects twice");
    foreach (var impossible in new[]{Cross(true,true),Cross(false,false)})
        Check(CompoundPlanner.Solve(impossible,new SearchOptions(.1,maxIngredients:1,workers:1)).Candidates.Count==0,
            "no mid-flight crystal stop or disabled portal on a tour");
}
{
    var stroke = Make(new[]{Herb("long",10,0,1)}, new(4,0));
    var beyond = new EffectTarget("Water/Beyond", "Beyond", "Beyond", new(8,0), 0, EffectDiscovery.Known);
    var pair = new SearchRequest(stroke.World, stroke.Snapshot, stroke.Target, .4f, Polyline.Empty, true, false, "carry",
        compound:new CompoundSpec(new[]{new EffectGoal(stroke.Target,3,.4f),new EffectGoal(beyond,2,.4f)}));
    var planner = new BonusAwareSearch();
    int previews = 0;
    planner.FirstSolution = (validation, c) =>
    {
        Check(RecipeReplay.Run(validation, c.Plan).Success && c.Plan.Steps.Count(s=>s.Action==RecipeAction.Collect)==2,
            "only preview a complete multi-effect pot");
        previews++;
    };
    var result = planner.Search(pair, new SearchOptions(.55, workers:2, maxIngredients:1, goldLimit:1));
    var bestPair = result.Candidates.FirstOrDefault()?.Plan;
    Check(bestPair != null && bestPair.IngredientCount==1 && bestPair.Steps.All(s=>s.Action!=RecipeAction.Pour) &&
        bestPair.Steps.First(s=>s.Action==RecipeAction.Collect).ExpectedRemainingPathLength > 5 &&
        bestPair.Steps.Last().Amount==2 && RecipeReplay.Run(pair,bestPair).Success,
        "collect on a stroke and use its tail without buying a second item");
    Check(previews==1 && result.Diagnostics?.FirstGoalSeconds != null, "single complete preview");
    var tight = CompoundPlanner.Solve(pair,new SearchOptions(.15,workers:1,maxIngredients:1,goldLimit:.5));
    Check(tight.Candidates.Count==0,"the cost cap covers the whole chain");
    var way = Make(new[]{Herb("ahead",4,0),Herb("upward",0,4)}, new(2,0));
    var upper = new EffectTarget("Water/Upper", "Upper", "Upper", new(4,4),0,EffectDiscovery.Known);
    var carry = new SearchRequest(way.World,way.Snapshot,way.Target,.4f,Polyline.Empty,true,false,"next",
        compound:new CompoundSpec(new[]{new EffectGoal(way.Target,3,.4f),new EffectGoal(upper,2,.4f)}));
    var turn = CompoundPlanner.Solve(carry,new SearchOptions(.6,workers:2,maxIngredients:2));
    Check(turn.Candidates.Any(c => c.Plan.IngredientCount==2 && RecipeReplay.Run(carry,c.Plan).Success &&
        c.Plan.Steps.Any(s=>s.Action==RecipeAction.Stir) && !c.Plan.Steps.Any(s=>s.Action==RecipeAction.Pour &&
            s.ExpectedPosition?.DistanceTo(default)<.001f)), "restart geometry at the drained tail, not at home");
    Check(CompoundPlanner.Solve(carry,new SearchOptions(.2,workers:2,maxIngredients:1)).Candidates.Count==0,
        "material limit spans both goals");

    // The potion is east of the target and can only move north. Stirring through
    // the entire remainder misses it, and a full reset loses the x offset.
    var fromEast = Make(new[]{Herb("spare",0,1)}, new(3,2),stock:0,start:new(4,0));
    var slide = new SearchRequest(fromEast.World,fromEast.Snapshot,fromEast.Target,.4f,
        new Polyline(new Point2[]{default,new(0,4)}),true,false,"slide",
        compound:new CompoundSpec(new[] {new EffectGoal(fromEast.Target,3,.4f)}));
    var slideResult = CompoundPlanner.Solve(slide,new SearchOptions(.4,workers:2));
    Check(slideResult.Candidates.Any(c=>c.Plan.IngredientCount==0 && RecipeReplay.Run(slide,c.Plan).Success &&
        c.Plan.Steps.Any(s=>s.Action==RecipeAction.Pour && Math.Abs(s.TravelDistance-1)<.001f) &&
        c.Plan.Steps.Any(s=>s.Action==RecipeAction.Stir && !s.StirToEnd)),
        "partial pour followed by a partial stir closes the next goal with empty inventory");
}
using (var session = new SearchSession())
{
    session.Start(diagonal, new SearchOptions(.5, maxIngredients:2, workers:2));
    CompletedSearch? preview = null;
    Check(SpinWait.SpinUntil(() => (preview=session.PollFirst())!=null, 2000), "first solution notification");
    Check(RecipeReplay.Run(diagonal, preview!.Outcome.Candidates[0].Plan).Success && session.PollFirst()==null,
        "immutable first result delivered once");
    session.Cancel();
    Check(session.PollFirst()==null, "cancel discards pending answer");
}
{
    var herb=Herb("eastward",8,0,.5f);
    var r=Make(new[]{herb,Herb("northward",0,4)},new(4,4));
    var held=new IngredientUsage(new Dictionary<string,int>(),new[]{herb.Id,"northward"});
    var m=new ReachabilitySearch.Material(herb,r.Snapshot.Inventory[0],held,new Point2(1,0));
    var trace=new[]{
        new RecipeStep(herb.Id,"",1,"",new(2,0),travelDistance:2,stirToEnd:false),
        new RecipeStep("base:Water","",0,"",new(1,0),RecipeAction.Pour,travelDistance:1),
        new RecipeStep(herb.Id,"",0,"",new(5,0),RecipeAction.Stir,travelDistance:4,stirToEnd:false),
        new RecipeStep("base:Water","",0,"",new(4,0),RecipeAction.Pour,travelDistance:1)
    };
    ReachabilitySearch.Prefix At(float s) => new(new(4,0),trace,held.Add(herb.Id),1,1,0,1,new(m,0,s));
    var rest=ReachabilitySearch.SettleTail(At(6));
    Check(rest!=null && rest.Tail==null && rest.Steps[0].GrindFraction==.5f &&
        !rest.Steps[0].StirToEnd && rest.Steps[2].StirToEnd && trace[0].GrindFraction==1 && !trace[2].StirToEnd,
        "change an earlier grind across pours without altering the uncut branch");
    Check(ReachabilitySearch.SettleTail(At(3.99f))==null,"never discard a mandatory unground suffix");
    var plan=new RecipePlan(1,"Water/Test",rest!.Steps.Concat(new[]{
        new RecipeStep("northward","",1,"",new(4,4)),new RecipeStep("Test","",0,"",new(4,4),RecipeAction.Collect)
    }),"");
    Check(RecipeReplay.Run(r,plan).Success,"next ingredient starts with the earlier stroke exhausted");
}
{
    var gate=new VortexDefinition("carry",new(0,2.18f),new(0,2.18f),.36f,new(5,5),
        new Polyline(new Point2[]{default,new(5,2.82f)}));
    var first=Herb("east1",2,0);
    var second=Herb("east2",4,0,.5f);
    var request=Make(new[]{first,second},new(5,8),salt:90,rotation:90,portals:new[]{gate});
    var held=new IngredientUsage(new Dictionary<string,int>(),new[]{first.Id,second.Id});
    var item=new ReachabilitySearch.Material(second,request.Snapshot.Inventory[1],held,new(0,1));
    var before=new ReachabilitySearch.Prefix(new(5,5),new[]{
        new RecipeStep(first.Id,"",1,"",default(Point2),queueOnly:true),
        new RecipeStep("Moon","",0,"",default(Point2),RecipeAction.Salt,90,amount:90),
        new RecipeStep(first.Id,"",0,"",new(0,2),RecipeAction.Stir,90,2),
        new RecipeStep("vortex:carry","",0,"",new(5,5),RecipeAction.Vortex,90,isTeleportation:true,targetHeat:.8f)
    },held.Add(first.Id),10,1,90,1);
    RecipeStep BatchItem() => new(first.Id,"",1,"",default(Point2),queueOnly:true);
    RecipeStep Stroke(float amount) => new(first.Id,"",0,"",default(Point2),RecipeAction.Stir,90,amount,false);
    var parts=new[]{new Polyline(new Point2[]{default,new(100.312f,-1.5f)}), Polyline.Empty,
        new Polyline(new Point2[]{default,new(.38f,.042f),new(4.7f,-7.8f)}),
        new Polyline(new Point2[]{default,new(-99.91f,8.4f)})};
    var sequential=parts.Aggregate((p,q)=>p.Append(q));
    var queueEnd=parts[0].End;
    var queueArc=parts[0].Length;
    for (int i=1;i<parts.Length;i++)
    {
        parts[i].MeasureAppend(ref queueEnd,ref queueArc);
        var check=parts.Take(i+1).Aggregate((p,q)=>p.Append(q));
        Check(queueArc==check.Length && queueEnd.Equals(check.End),
            "deferred replay exposes exact remaining arc after every ingredient");
    }
    var samples=new Random(6205);
    var trail=new Polyline(Enumerable.Range(0,401).Select(i=>new Point2(.04f*i,MathF.Sin(.18f*i))));
    for (int j=0;j<600;j++)
    {
        var start=samples.NextSingle()*trail.Length;
        var suffix=trail.TailRelative(start);
        var length=j%3==0 ? suffix.Length : j%3==1 ? samples.NextSingle()*suffix.Length :
            suffix.ArcAt(samples.Next(suffix.Points.Count));
        var turn=j%2==0 ? 0 : samples.NextSingle()*340-170;
        var direct=trail.Stroke(start,length,turn);
        var old=suffix.Prefix(length);
        if (turn!=0) old=old.Rotate(turn);
        Check(direct.Points.SequenceEqual(old.Points) && direct.Length==old.Length,
            "single-allocation rotated suffix agrees at continuous and vertex stops");
    }
    // The helper must never use a point behind the cursor, or run
    // backwards from a later minimum to an earlier maximum.
    var paid=new Polyline(new Point2[]{default,new(5,0),new(-3,0),new(-1,0),new(-4,0)});
    Check(ReachabilitySearch.PaidAdvance(paid,3,new(1,0))==2 &&
        ReachabilitySearch.PaidAdvance(paid,6,new(-1,0))==8 &&
        ReachabilitySearch.PaidAdvance(paid,paid.Length,new(-1,0))==0,
        "ordered progress can drop a reverse leg but cannot reverse the paid curve");
    for (var k=0;k<80;k++)
    {
        var from=trail.Length*(float)(k/80d);
        var unit=new Point2(1,0).Rotate(k*39);
        var dots=trail.Points.Where((_,i)=>trail.ArcAt(i)>from).Prepend(trail.AtDistance(from))
            .Select(p=>Point2.Dot(p,unit)).ToArray();
        float expected=0;
        for (var i=0;i<dots.Length;i++)
            for (var j=i+1;j<dots.Length;j++)
                expected=Math.Max(expected,dots[j]-dots[i]);
        Check(Math.Abs(ReachabilitySearch.PaidAdvance(trail,from,unit)-expected)<1e-5f,
            "directed range agrees with exhaustive ordered vertex pairs from a partial segment");
    }
    var joined=Polyline.JoinQueued(parts);
    Check(joined.Points.SequenceEqual(sequential.Points) && joined.Length==sequential.Length &&
        joined.Signature==sequential.Signature && joined.Bounds.Equals(sequential.Bounds) &&
        joined.Rotate(88.4f).Signature==sequential.Rotate(88.4f).Signature,
        "batching queue strokes keeps bitwise positions and rotated geometry");
    var testQueue=new[]{BatchItem(),BatchItem(),BatchItem(),before.Steps[1],Stroke(1),Stroke(2),Stroke(2),Stroke(.6f)};
    var replaced=ReachabilitySearch.UpdateQueue(testQueue,1,3,2,2,item,1)!;
    Check(replaced[1].IngredientId==item.Id && testQueue[1].IngredientId==first.Id && replaced[4].TravelDistance==1 &&
        replaced[5].TravelDistance==3 && replaced[6].TravelDistance==3 && Math.Abs(replaced[7].TravelDistance-.6f)<.00001f,
        "replacing the middle of three herbs retimes only the covered part of crossing stirs");
    var early=ReachabilitySearch.UpdateQueue(testQueue,0,3,0,2,item,1)!;
    Check(early[4].TravelDistance==2 && early[5].TravelDistance==3 && early[6].TravelDistance==2 &&
        early[4].IngredientId==item.Id && early[3].Action==RecipeAction.Salt,
        "the first queued herb is replaceable without repeating the salt");
    var expanded=ReachabilitySearch.EnlargeQueue(before,item,1,3,new(5,8),false);
    var heldTail=new ReachabilitySearch.Prefix(new(5,8),expanded,before.Used.Add(second.Id),12,1,90,2,new(item,1,3,90));
    var done=ReachabilitySearch.SettleTail(heldTail)!;
    var shared=new ReachabilitySearch.Inputs();
    ReachabilitySearch.RecordTransfer(shared.Transfers,heldTail,false);
    Check(shared.Transfers.All(slot=>slot==null),"never restart with a partially consumed curve");
    ReachabilitySearch.RecordTransfer(shared.Transfers,done,false);
    ReachabilitySearch.RecordTransfer(shared.Transfers,done,true);
    var worse=new ReachabilitySearch.Prefix(done.Position,done.Steps,done.Used,21,.8f,90,done.Depth);
    ReachabilitySearch.RecordTransfer(shared.Transfers,worse,true);
    Check(shared.Transfers.Count(p=>ReferenceEquals(p,done))==2 && !shared.Transfers.Contains(worse),
        "settled approaches and exits remain separate and keep a cheaper healthy prefix");
    Check(new ReachabilitySearch.Inputs().Transfers.All(p=>p==null),"no transfer across queries");
    Check(ReachabilitySearch.QueueSalt(heldTail)<0 && ReachabilitySearch.QueueSalt(done)==2 &&
        !done.Steps[3].StirToEnd && done.Steps[3].TravelDistance==2 && done.Steps[1].QueueOnly &&
        done.Steps[1].GrindFraction==.5f && done.Steps[^1].StirToEnd && before.Steps[2].StirToEnd,
        "one shared turn can carry the next ingredient past a vortex without consuming the next hint");
    var carriedPlan=new RecipePlan(1,"Water/Test",done.Steps.Append(
        new RecipeStep("Test","",0,"",new(5,8),RecipeAction.Collect,90)),"");
    Check(RecipeReplay.Run(request,carriedPlan).Success,"regrind a queued herb behind a portal and replay both halves");
    var wet=new ReachabilitySearch.Prefix(new(5,5),before.Steps.Append(
        new RecipeStep("base:Water","",0,"",new(4,4),RecipeAction.Pour,82)).ToArray(),before.Used,10,1,82,1);
    var wetSalt=ReachabilitySearch.QueueSalt(wet);
    Check(wetSalt==1 && ReachabilitySearch.QueueRotation(wet,wetSalt)==82,
        "a pull changes the appended stroke to the remaining rotation, not the old 90 degrees");
    var extraTurn=new ReachabilitySearch.Prefix(wet.Position,wet.Steps.Append(before.Steps[1]).ToArray(),
        wet.Used,19,1,172,1);
    Check(ReachabilitySearch.QueueSalt(extraTurn)<0,"do not extend a queue across an independent second turn");
}
{
    var directions=new Random(23822);
    foreach (int bins in new[]{8,25,50,100,200})
    for (int test=0;test<6;test++)
    {
        var source=Enumerable.Range(0,bins).Select(i=>test==0 && i!=bins-1 ?
            float.NegativeInfinity : 9*directions.NextSingle()).ToArray();
        float plus=directions.NextSingle(), minus=directions.NextSingle();
        var score=source.ToArray();
        var from=new int[bins];
        ReachabilitySearch.PropagateAngles(score,from,plus,minus);
        for (int i=0;i<bins;i++)
        {
            float Via(int j)=>source[j]-Math.Min(((i+bins-j)%bins)*plus,((j+bins-i)%bins)*minus);
            float expected=Enumerable.Range(0,bins).Max(Via);
            Check(Math.Abs(score[i]-expected)<.0002f && Math.Abs(Via(from[i])-expected)<.0002f,
                "cyclic turn prices agree with all pairs including wraparound and asymmetric salts");
        }
    }
}
{
    var span=new Polyline(new Point2[]{default,new(10,0)});
    foreach (var deg in new[]{0f,13f,-30f,52f})
    {
        var radial=new Point2(1,5);
        var offset=new Point2(-1.4f,-.5f);
        var target=radial*.68f+(offset+span.AtDistance(2.768f)).Rotate(deg);
        bool Solved(float min,Point2 at) => ReachabilitySearch.FanPull(span,offset,min,at,radial,deg,
            (t,d)=>Math.Abs(t-2.768f)<.0001f && Math.Abs(d-radial.Length*.32f)<.0001f);
        Check(Solved(.1f,target) && !Solved(2.8f,target),"solve the interior pour and final stroke in a rotated queue");
        Check(!ReachabilitySearch.FanPull(span,offset,.1f,target+radial,radial,deg,(_,_)=>true),
            "a pour may not move away from the origin");
    }
    var answers=new List<(float stop,float heading)>();
    bool CollectHit(float t,float a) { answers.Add((t,a)); return false; }
    ReachabilitySearch.FanAngles(span,new(-5,0),0,new(0,2),CollectHit);
    Check(answers.Count==2 && answers.Any(a=>Math.Abs(a.stop-7)<.0001f && Math.Abs(a.heading-90)<.001f)
        && answers.Any(a=>Math.Abs(a.stop-3)<.0001f && Math.Abs(a.heading+90)<.001f),
        "both intersections can be inside one segment even when both ends lie outside the circle");
    answers.Clear();
    ReachabilitySearch.FanAngles(span,new(-5,0),4,new(0,2),CollectHit);
    Check(answers.Count==1 && Math.Abs(answers[0].stop-7)<.0001f,"a turn cannot stir backwards");
    answers.Clear();
    ReachabilitySearch.FanAngles(span,new(-5,2),0,new(0,2),CollectHit);
    Check(answers.Count==1 && Math.Abs(answers[0].stop-5)<.0001f,"a tangent contact is one solution");
}
{
    var first=Herb("bendA",5,0,.5f);
    var second=Herb("bendB",0,6,.5f);
    var request=Make(new[]{first,second},new(3,2),salt:90);
    var held=new IngredientUsage(new Dictionary<string,int>(),new[]{first.Id,second.Id});
    var axis=new Point2(.6f,.8f);
    var a=new ReachabilitySearch.Material(first,request.Snapshot.Inventory[0],held,axis);
    var b=new ReachabilitySearch.Material(second,request.Snapshot.Inventory[1],held,axis);
    foreach (float angle in new[]{-73.44f,0f,15.12f,90f})
    {
        var advance=new Point2(8,1);
        var cut=1.125f;
        var stop=2.177f;
        var aim=(advance-a.Path.Full.AtDistance(cut)+b.Path.Full.AtDistance(stop)).Rotate(angle);
        Check(ReachabilitySearch.TransitCuts(a,b,axis,advance,aim,angle,
            (x,y)=>Math.Abs(x-cut)<.00005f && Math.Abs(y-stop)<.00005f),
            "a portal consumes no stir and the remaining queue retains its rotation");
        var pivot=a.Path.Full.AtDistance(.43f);
        var entry=pivot+(a.Path.Full.AtDistance(cut)-pivot).Rotate(angle);
        Check(ReachabilitySearch.TransitPivots(a.Path.Full,cut,angle,entry,.01f,u=>{
            var p=a.Path.Full.AtDistance(u);
            var reached=p+(a.Path.Full.AtDistance(cut)-p).Rotate(angle);
            return u<cut && reached.DistanceTo(entry)<.0101f;
        }),"invert the opening rotation through a small portal disk");
        Check(!ReachabilitySearch.TransitPivots(a.Path.Full,cut,angle,new(50,0),.03f,_=>true),
            "an unreachable portal does not accept a geometrically valid tail");
    }
    foreach (var (alpha,beta) in new[]{(2.16f,0f),(0f,-3.6f),(-24.12f,-24.12f),(45f,72f)})
    {
        var need=new Point2(3.2345f,0).Rotate(alpha)+new Point2(0,1.211f).Rotate(beta);
        Check(ReachabilitySearch.DoseIntersection(a,b,axis,need,alpha,beta,
            (u,v)=>Math.Abs(u-3.2345f)<.00002f && Math.Abs(v-1.211f)<.00002f),
            "two variable distances remain continuous in a rotated frame");
    }
    foreach (var g in new[] {0f,.01f,.32f,.3312345f,.99f,1f})
    {
        var stack=new[]{a.Path.PrefixAt(g),b.Path.PrefixAt(.6f),a.Path.PrefixAt(.5f)};
        var shape=a.Path.AtGrind(g).Append(b.Path.AtGrind(.6f)).Append(a.Path.AtGrind(.5f));
        foreach (var x in new[]{0f,2.5f,stack[0].Length,stack[0].Length+.001f,5.2f,8f,shape.Length})
            Check(ReachabilitySearch.QueuePosition(stack,3,x).DistanceTo(shape.AtDistance(x))<.00005f,
                "an earlier grind moves every later queued curve and its stir boundary");
    }
    Check(!ReachabilitySearch.DoseIntersection(a,b,axis,new(1,1),0,0,(u,v)=>true),
        "a partial final stir does not unlock a sub-minimum initial grind");
}
{
    RecipeStep WaterStep(float amount,float x) => new("base:Water","",0,"",new(x,0),RecipeAction.Pour,0,amount);
    var start=new RecipeStep("a","",1,"",new(5,0));
    var end=new RecipeStep("Test","",0,"",new(3,0),RecipeAction.Collect);
    var input=new[]{start,WaterStep(.75f,4.25f),WaterStep(1.25f,3),end};
    var collapsed=ReachabilitySearch.CoalescePours(input)!;
    Check(collapsed.Count==3 && collapsed[1].TravelDistance==2 && collapsed[1].ExpectedPosition!.Value.X==3 &&
        input[1].TravelDistance==.75f,"coalesced water keeps the last stop and original input unmodified");
    Check(ReachabilitySearch.CoalescePours(new[]{start,WaterStep(.001f,4.999f),end})!.SequenceEqual(new[]{start,end}) &&
        ReachabilitySearch.CoalescePours(new[]{start,WaterStep(.005f,4.995f),end})==null,
        "only propose omitting a tiny pull before independent physical replay");
}
{
    var herb=Herb("east-passage",5,0);
    var id=herb.Id;
    float CrossBelt(float halfWidth,bool allow)
    {
        var gate=new VortexDefinition("bypass",new(2,0),new(2,0),.54f,new(10,0),
            new Polyline(new Point2[]{default,new(8,0)}));
        var wall=ZoneShape.Box(ZoneKind.Strong,new(6,0),new(1,0),new(0,1),new(halfWidth,8));
        var req=Make(new[]{herb},new(12,0),walls:new[]{wall},portals:new[]{gate});
        var used=new IngredientUsage(new Dictionary<string,int>(),new[]{id});
        var item=new ReachabilitySearch.Material(herb,req.Snapshot.Inventory[0],used,new(1,0));
        var field=new ReachabilitySearch.PassageField(req.World,req.Target.Position,allow,new[]{item},()=>{});
        return field.At(default);
    }
    var narrow=CrossBelt(.52f,false);
    var thickBelt=CrossBelt(1.9f,false);
    var flown=CrossBelt(1.9f,true);
    Check(float.IsFinite(thickBelt) && thickBelt>narrow+2 && flown<narrow,
        "price the safe detour around a lethal belt and the cheaper portal shortcut");
}
var firstCount = new RecipePlan(1, "Water/Test", new[] { new RecipeStep("a","",1,"",default(Point2)) },
    "", materialCost:new MaterialCost(0,8), optimization:OptimizationMode.CountFirst);
var firstMoney = new RecipePlan(1, "Water/Test", new[] { new RecipeStep("b","",1,"",default(Point2)),
    new RecipeStep("c","",1,"",default(Point2)) }, "", materialCost:new MaterialCost(0,4), optimization:OptimizationMode.CountFirst);
{
    var exact=new RecipePlan(1,"Water/Test",firstCount.Steps,"",
        grindCertificate:new GrindCertificate(0,0,0,0,0,1,true),materialCost:firstCount.MaterialCost,
        optimization:OptimizationMode.CountFirst);
    var broad=new RecipePlan(1,"Water/Test",firstMoney.Steps,"",
        grindCertificate:new GrindCertificate(0,0,0,0,.4f,1,true),materialCost:firstMoney.MaterialCost,
        optimization:OptimizationMode.CountFirst);
    var one=new SearchCandidate(exact,default,0,1);
    foreach (var p in new[]{firstMoney,broad})
    {
        var two=new SearchCandidate(p,default,0,1);
        Check(CandidateVerification.Compare(one,two)<0 && CandidateVerification.Compare(two,one)>0,
            "count preference before certificate representation on valid candidates");
    }
}
Check(PlanAlternative.Select(new[] { new SearchCandidate(firstMoney,default,0,1), new SearchCandidate(firstCount,default,0,1) })
    .First().Plan == firstCount, "respect count preference for execution");
{
    SearchCandidate Variant(string sequence,double price)
    {
        var steps=sequence.Select(id=>new RecipeStep((id=='!'?"vortex:":"effect:")+id,"",0,"",null,
            id=='!' ? RecipeAction.Vortex : RecipeAction.Collect)).Prepend(new RecipeStep("same","",1,"",null));
        var plan=new RecipePlan(1,"A",steps,"",1,meetsOrder:true,
            materialCost:new MaterialCost(0,price),optimization:OptimizationMode.CostFirst);
        return new SearchCandidate(plan,default,0,1);
    }
    var first=Variant("ABCD",100);
    var other=Variant("BACD",110);
    var later=Variant("ABC!D",102);
    var early=Variant("A!BCD",104);
    var heavy=Variant("ACBD",116);
    var variants=new CompoundPlanner.EffectTour.Routes();
    foreach (var item in new[]{first,later,other,early,heavy}) variants.Add(item);
    var ranked=variants.WithAlternatives(new List<SearchCandidate>{first}).ToArray();
    Check(ranked.Length==4 && ranked[0]==first && ranked[1]==other && !ranked.Contains(heavy),
        "cost winner remains first and distinct affordable tours survive dominated counts");
    var alternatives=PlanAlternative.Select(new[]{later,first,early,heavy});
    Check(alternatives[0].Candidate==first && alternatives.Any(a=>a.Label=="换路线" && a.Candidate==early),
        "choose a different early crossing even if the same materials are used");
    SearchCandidate Basket(string purchases,double price)
    {
        var steps=purchases.Select(id=>new RecipeStep(id.ToString(),"",1,"",default(Point2)))
            .Concat(first.Plan.Steps.Where(s=>s.Action==RecipeAction.Collect)).ToArray();
        return new SearchCandidate(new RecipePlan(1,"Water/Test",steps,"",1,1,true,
            materialCost:new MaterialCost(0,price)),default,0,1);
    }
    var simple=Basket("AAAABBBB",100);
    var padding=Basket("AAAABBBBC",101);
    var replacement=Basket("AABBBBCC",105);
    var tiny=Basket("AAABBBBC",102);
    var groceries=new CompoundPlanner.EffectTour.Routes();
    foreach(var recipe in new[]{replacement,simple,tiny,padding}) groceries.Add(recipe);
    var shortlist=groceries.WithAlternatives(new List<SearchCandidate>{simple}).ToArray();
    Check(shortlist.Length==2 && shortlist[0]==simple && shortlist[1]==replacement &&
        groceries.Count==1 && PlanAlternative.Select(shortlist).Any(a=>a.Label=="换用料"),
        "one route can support a genuinely different material mix without rewarding padded recipes");
    var reduced=Basket("AABBBBCC",98);
    groceries.Add(reduced);
    Check(groceries.WithAlternatives(new List<SearchCandidate>{reduced}).SequenceEqual(new[]{reduced,simple}),
        "a cheaper mix becomes primary without losing a different affordable recipe");
}
{
    var stockUsed = new IngredientUsage(new Dictionary<string,int>{{"a",2},{"b",1}},new[]{"a","b","c"});
    var after = stockUsed.Add("a").Add("a").Add("c");
    Check(stockUsed.Count==2 && stockUsed.AddedKinds==0 && after.Count==3 && after.AddedKinds==2,
        "rank newly added kinds separately from existing order ingredients");
}
foreach (var mode in new[] { OptimizationMode.CountFirst, OptimizationMode.CostFirst })
{
    SearchCandidate Ranked(string ingredients, double gold, int pours=0, float grind=1, bool complete=true,
        int grade=3, bool meets=true)
    {
        var steps = ingredients.Select(id => new RecipeStep(id.ToString(),"",grind,"",null))
            .Concat(Enumerable.Repeat(new RecipeStep("water","",0,"",null,RecipeAction.Pour),pours));
        var recipe = new RecipePlan(1,"Water/Levitation",steps,"",grade,meetsOrder:meets,
            materialCost:new MaterialCost(0,gold,complete:complete),optimization:mode);
        return new SearchCandidate(recipe,default,0,1);
    }
    void Prefer(SearchCandidate winner, SearchCandidate other, string reason)
    {
        Check(CandidateVerification.Compare(winner,other)<0 && CandidateVerification.Compare(other,winner)>0 &&
            PlanAlternative.Select(new[]{other,winner},false).First().Candidate==winner &&
            PlanAlternative.Select(new[]{winner,other},true).First().Candidate==winner, mode+" "+reason);
    }
    var levitation = Ranked("aabcd",98.8,1);
    Prefer(levitation,Ranked("aaabb",302),"five ingredients: price before number of kinds");
    Prefer(Ranked("ab",10,2),Ranked("aaa",10),"count before kinds and actions at equal cost");
    Prefer(Ranked("aaa",10,2),Ranked("abc",10),"kinds before actions at equal count and price");
    var simple = Ranked("ab",10);
    var precise = new SearchCandidate(new RecipePlan(1,"Water/Levitation",Ranked("ab",10,8,.6f).Plan.Steps,"",
        usesVortex:true,grindCertificate:new GrindCertificate(0,0,0,0,.001f,1,true),
        materialCost:simple.Plan.MaterialCost,optimization:mode),default,0,1);
    Check(CandidateVerification.Compare(simple,precise)==0 && CandidateVerification.Compare(precise,simple)==0 &&
        PlanAlternative.Select(new[]{precise,simple},false).First().Candidate==precise &&
        PlanAlternative.Select(new[]{simple,precise},false).First().Candidate==simple,
        "no manual difficulty tiebreak for extra actions, vortex or precision");
    Prefer(Ranked("ab",10),Ranked("aa",1,complete:false),"do not rank incomplete prices as bargains");
    Prefer(Ranked("ab",10),Ranked("a",1,grade:2),"preserve highest grade");
    Prefer(Ranked("ab",10),Ranked("a",1,meets:false),"preserve mandatory requirements");
    var cheaper = Ranked("abc",9);
    var fewer = Ranked("ab",10);
    var countMode = mode == OptimizationMode.CountFirst;
    Prefer(countMode ? fewer : cheaper,countMode ? cheaper : fewer,"selected objective first");
    var choices = PlanAlternative.Select(new[]{cheaper,fewer});
    Check(choices.Count==2 && choices.Single(x=>x.Label=="省钱").Candidate==cheaper &&
        choices.Single(x=>x.Label=="少料").Candidate==fewer,"preserve both alternative objectives");
    var convergence = new SearchConvergence();
    var budget = new SearchBudget(300);
    var nearby = Make(new[] {Herb("east",5,0)},new(4,0), stock:20);
    Check(!convergence.Observe(budget,nearby,Ranked("ab",10,grind:.6f).Plan,2) &&
        !convergence.Observe(budget,nearby,Ranked("aa",10,grind:.6f).Plan,4) &&
        convergence.Observe(budget,nearby,Ranked("aa",10).Plan,9),"fewer kinds reset patience, easier grinds do not");
}
var queued = Make(new[]{east},new(5,0), pending:true, stock:2);
var selector = new CooperativeSearchEngine();
var noFallback = selector.Search(queued,new SearchOptions(.6,maxIngredients:2,workers:2));
Check(noFallback.Status==SolverStatus.Unsupported && noFallback.Candidates.Count==0 &&
    noFallback.Detail.Contains("Hybrid A*") && noFallback.Diagnostics is { SearchLanes:0, HybridLanes:0 },
    "pending path prompts for permission instead of using the old solver");
var legacy = new SearchOptions(.6, maxIngredients:2,workers:2,enableHybridAStar:true);
var fallback = selector.Continue(legacy);
Check(fallback.Diagnostics is { GeometrySolved:false, HybridLanes: > 0 } && fallback.Candidates.Any(c => c.Plan.PredictedTier == 3),
    "opt-in hybrid handles existing queue");
var disabled = selector.Continue(new SearchOptions(.6,maxIngredients:2,workers:2));
Check(disabled.Candidates.Count==0 && disabled.Diagnostics!.HybridLanes==0, "switch off discards old results");
var both = new CooperativeSearchEngine().Search(diagonal, legacy);
Check(both.Diagnostics is { GeometrySolved:true, HybridLanes: > 0 } && both.Candidates.Count>0, "opt-in keeps geometry");
using (var session = new SearchSession())
{
    session.Start(diagonal, new SearchOptions(.5, maxIngredients:2,workers:2));
    Check(SpinWait.SpinUntil(()=>session.Poll()!=null,2000) && !session.TryContinue(diagonal,legacy),
        "mode change cannot reuse the previous session");
}
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try { new CooperativeSearchEngine().Search(route,cancellation:cancelled.Token); Check(false,"ignored cancellation"); }
    catch (OperationCanceledException) { passed++; }
}
var coldAgain = new CooperativeSearchEngine().Search(diagonal,new SearchOptions(.5,workers:2));
Check(coldAgain.Diagnostics is { GeometrySolved:true, HybridLanes:0 } &&
    coldAgain.Candidates.Any(c=>RecipeReplay.Run(diagonal,c.Plan).Success), "fresh geometry search succeeds without a stored route");
var checkpoint = new ReachabilitySearch.Frontier(new ReachabilitySearch.Inputs(),0,1);
var interrupted = new SearchDiagnostics();
var rules = new OrderConstraints(null,false);
var interruptedHit = ReachabilitySearch.Find(route,new SearchOptions(),interrupted,3,rules,
    ()=>interrupted.GeometryDepth >= 2,default,checkpoint);
Check(interruptedHit==null && interrupted.GeometryTimedOut && checkpoint.Depth==2,
    "cut a geometric search part way through a route");
var resumedStats = new SearchDiagnostics();
var resumedHit = ReachabilitySearch.Find(route,new SearchOptions(),resumedStats,3,rules,
    ()=>false,default,checkpoint);
Check(resumedStats.CheckpointStates>0 && resumedHit!=null && RecipeReplay.Run(route,resumedHit.Plan).Success,
    "resume a timed-out search with a fresh deadline");

if (args.Contains("--bench"))
{
    Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
    foreach (var fixture in new[]{("pair",diagonal),("wall",route)})
        Bench(fixture.Item1, fixture.Item2);
}

if (args.Contains("--vortex"))
{
    Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
    var entry = new Point2(3.73f,0);
    var exit = new Point2(14,8);
    var shortcut = new VortexDefinition("shortcut",entry,entry,.34f,exit,
        new Polyline(new Point2[] { default, exit-entry }));
    var samples = new List<(bool Portals,bool Geometry,double First,double Total,int Pieces,long Sim,long Skipped,long Nodes)>();
    for (var run=0;run<4;run++)
    foreach (var on in new[] {false,true})
    foreach (var geometry in new[]{ run%2==0,run%2!=0 })
    {
        var map = Make(new[]{east,up,Herb("south",0,-4),Herb("west",-4,0)}, new(14,8),stock:8,
            walls:new[]{ZoneShape.Circle(ZoneKind.Excluded,new(7,3),1.5f)},
            portals:new[]{shortcut}, allowVortex:on);
        map.World.PrepareStaticGeometry();
        var first=double.PositiveInfinity;
        var clock=Stopwatch.StartNew();
        var solver = new CooperativeSearchEngine { FirstSolution=(_,_)=>first=clock.Elapsed.TotalMilliseconds };
        var answer=solver.Search(map,new SearchOptions(.35,workers:4,enableReachability:geometry,enableHybridAStar:!geometry));
        var best=answer.Candidates.FirstOrDefault(c=>c.Plan.PredictedTier==3 && RecipeReplay.Run(map,c.Plan).Success);
        var d=answer.Diagnostics!;
        if(run>0) samples.Add((on,geometry,first,answer.Seconds*1000,best?.Plan.IngredientCount ?? -1,d.VortexSimulations,d.VortexPruned,d.GeneratedNodes));
        Thread.Sleep(80);
    }
    foreach(var group in samples.GroupBy(s=>(s.Portals,s.Geometry)))
    {
        var s=group.OrderBy(v=>v.First).ElementAt(1);
        Console.WriteLine($"vortex={s.Portals} geometry={s.Geometry} valid={group.Count(v=>v.Pieces>=0)}/3 medianFirst={s.First:F2}ms total={s.Total:F1}ms pieces={s.Pieces} vortexSim={s.Sim} skipped={s.Skipped} nodes={s.Nodes}");
    }
}

// Optional local path export. Only the four herb curves are read. All targets,
// collision maps, prices and tier rules here are artificial.
var index = Array.IndexOf(args, "--curves");
if (index >= 0)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(args[index+1]));
    static Point2 ReadPoint(JsonElement p) => new(p.GetProperty("x").GetSingle(),p.GetProperty("y").GetSingle());
    var herbs = doc.RootElement.EnumerateArray().Select(row =>
    {
        var path = row.GetProperty("path");
        var name = row.GetProperty("name").GetString()!;
        var curves = path.GetProperty("path").EnumerateArray().Select(c => new CubicSegment(
            ReadPoint(c.GetProperty("PFirst")), ReadPoint(c.GetProperty("P1")), ReadPoint(c.GetProperty("P2")),
            ReadPoint(c.GetProperty("PLast")), c.GetProperty("_length").GetSingle()));
        return new IngredientDefinition(name, name, curves, .05f, path.GetProperty("grindedPathStartsFrom").GetSingle());
    }).ToArray();
    var longTrip = Make(herbs, new(17.3f,-14.1f), stock:10, walls:new[]{
        ZoneShape.Box(ZoneKind.Excluded,new(7,-4),new(1,0),new(0,1),new(.6f,6)),
        ZoneShape.Circle(ZoneKind.Excluded,new(13,-10),1.8f)});
    var sample = Probe(longTrip);
    Console.WriteLine($"Curves: {herbs.Length} herbs, geometry route={sample?.Plan.IngredientCount}, replay={sample!=null}");
    var defaultResult = new CooperativeSearchEngine().Search(longTrip, new SearchBudget().Options(0,0));
    Check(defaultResult.Diagnostics is { HybridLanes:0, GeometrySolved:true } &&
        defaultResult.Candidates.Any(c=>RecipeReplay.Run(longTrip,c.Plan).Success), "default search on exported curves");
    Console.WriteLine($"Default: pieces={defaultResult.Candidates[0].Plan.IngredientCount}, " +
        $"geometry={defaultResult.Diagnostics!.GeometryLanes}, hybrid={defaultResult.Diagnostics.HybridLanes}, " +
        $"first={defaultResult.Diagnostics.FirstGoalSeconds*1000:F2}ms, total={defaultResult.Seconds*1000:F2}ms");
    if (args.Contains("--bench")) Bench("curves",longTrip);
}

{
    var near=new Polyline(new Point2[]{default,new(0,2)});
    var center=ReachabilitySearch.ClosestPour(near,new(3.97f,-1),new(4,0),0);
    Check(Math.Abs(center.arc-1)<1e-5 && Math.Abs(center.gap-.03f)<1e-5,"portal tail stops just short of ray");
    var crossing=ReachabilitySearch.ClosestPour(near,new(5,-1),new(4,0),0);
    Check(Math.Abs(crossing.arc-1)<1e-5 && crossing.gap<1e-5,"interior pour triangle");
    var clipped=ReachabilitySearch.ClosestPour(near,new(5,-1),new(4,0),1.04f);
    Check(Math.Abs(clipped.arc-1.04f)<1e-5 && Math.Abs(clipped.gap-.032f)<1e-5,"clip consumed stroke");
    var end=ReachabilitySearch.ClosestPour(near,new(5,-2.04f),new(4,0),0);
    Check(end.arc==2 && Math.Abs(end.gap-.032f)<1e-5,"last point on a tangent contour");
    Check(ReachabilitySearch.ClosestPour(near,default,new(1,1),2).arc<0,"exhausted contour");
}

{
    var track=new Polyline(new Point2[]{default,new(-1,0),new(-1,1),new(1,1),new(0,0)});
    Check(ReachabilitySearch.GateChord(track,2,new(2,1),.01f,out var x,out var y)
        && Math.Abs(x-1)<.0001f && Math.Abs(y-4)<.0001f,"full reset exposes a longer chord");
    Check(!ReachabilitySearch.GateChord(track,2,new(-2,-1),.01f,out _,out _),"ordered chord cannot run backwards");
    Check(!ReachabilitySearch.GateChord(track,5,new(2,1),.01f,out _,out _),"respect minimum grind after reset");
}

{
    var path=new Polyline(new Point2[]{default,new(2,0),new(2,3)});
    var verts=path.Points.Select((p,i)=>new PourRayTrack.Vertex(p,new(1,0),path.ArcAt(i))).ToList();
    var tree=PourRayTrack.FromArc(verts);
    Check(ReachabilitySearch.ResetChords(tree,tree,new(1.2f,2.3f),
        (u,v)=>Math.Abs(u-4.3f)<.00001f && Math.Abs(v-.8f)<.00001f),"two independent interior cuts on source contour");
    Check(!ReachabilitySearch.ResetChords(tree,tree,new(-1.2f,-2.3f),(_,_)=>true),"reset must precede the final grind");
}

{
    var scouting=new ReachabilitySearch.Wave { Started=true, BestDistance=20 };
    scouting.Open.Push(default,1,1);
    Check(!scouting.ChangeApproach(0,8) && !scouting.ChangeApproach(2,8) &&
        !scouting.ChangeApproach(1,2),"preserve search queues on small or reserved lanes");
    Check(scouting.ChangeApproach(1,8),"try a new approach on a fast scout");
    var searching=new ReachabilitySearch.Wave { Started=true, BestDistance=10 };
    searching.Open.Push(default,1,1);
    Check(!searching.ChangeApproach(3,8),"preserve unexplored continuation");
    searching.BestDistance=8;
    Check(!searching.ChangeApproach(3,8) && searching.ChangeApproach(3,8),"change ranking on stagnation");
}

{
    var x=new Point2(1,0);
    var edgePair=PourRayTrack.FromArc(new List<PourRayTrack.Vertex>{new(default,x,0),new(new(3,0),x,3)});
    Check(edgePair.NearestPair(edgePair,new(1.2f,2.4f),new(0,1),0,3,.001f,out var t,out var r)
        && Math.Abs(t-1.2f)<1e-5f && Math.Abs(r-2.4f)<1e-5f,"interior of rotated parallelogram");
    Check(edgePair.NearestPair(edgePair,new(.97f,1.02f),new(0,1),1,1,.037f,out t,out r)
        && t==1 && r==1,"nearest clipped corner");
    Check(!edgePair.NearestPair(edgePair,new(.97f,1.02f),new(0,1),1,1,.035f,out _,out _),"exclude point outside rounded corner");
    Check(edgePair.NearestPair(edgePair,new(.1f,.01f),new(-1,0),2,2,.02f,out t,out r)
        && Math.Abs(t-r-.1f)<1e-5f,"collinear reset and final controls");
    Check(edgePair.NearestPair(PourRayTrack.Zero,new(2.2f,.03f),x,0,0,.04f,out t,out r)
        && Math.Abs(t-2.2f)<1e-5f && r==0,"degenerate pair");
}

Console.WriteLine($"PASS {passed} geometry and search checks.");

void Bench(string label, SearchRequest request)
{
    var settings = new List<(int Workers, bool Enabled)> { (4,false),(4,true) };
    if (args.Contains("--scale") && label != "pair") settings.AddRange(new[]{(8,true),(16,true)});
    var samples = settings.ToDictionary(k=>k,_=>new List<(double First,double Total,long Nodes,int Peak,bool Ready,bool Geometry,int Pieces)>());
    // Warm both paths and interleave runs. A timed-out first solution stays
    // in the median as infinity rather than being silently skipped.
    for (var round = 0; round < 4; round++)
    foreach (var (workers,enabled) in round % 2 == 0 ? settings.AsEnumerable() : settings.AsEnumerable().Reverse())
    {
        var clock=Stopwatch.StartNew();
        var first=double.PositiveInfinity;
        var solver = new CooperativeSearchEngine { FirstSolution = (_, _) => first=clock.Elapsed.TotalMilliseconds };
        var result=solver.Search(request,new SearchOptions(.35,workers:workers,enableReachability:enabled,enableHybridAStar:!enabled));
        var d=result.Diagnostics!;
        var valid=result.Candidates.FirstOrDefault(c=>c.Plan.PredictedTier==3 && RecipeReplay.Run(request,c.Plan).Success);
        Check(d.PeakWorkers <= workers && d.FrontierBytes <= 512L * 1048576,"CPU or memory budget");
        if (round != 0) samples[(workers,enabled)].Add((first,result.Seconds * 1000,d.GeneratedNodes,d.PeakWorkers,
            valid!=null,d.GeometrySolved,valid?.Plan.IngredientCount ?? 0));
        Thread.Sleep(70);
    }
    foreach (var (key,runs) in samples)
    {
        var first=runs.OrderBy(r=>r.First).ElementAt(1).First;
        var total=runs.OrderBy(r=>r.Total).ElementAt(1).Total;
        var nodes=runs.OrderBy(r=>r.Nodes).ElementAt(1).Nodes;
        Console.WriteLine($"{label} workers={key.Workers} geometry={key.Enabled} ready={runs.Count(r=>r.Ready)}/3 first={first:F2}ms total={total:F1}ms peak={runs.Max(r=>r.Peak)} nodes={nodes} geometric={runs.Count(r=>r.Geometry)} pieces={string.Join(",",runs.Select(r=>r.Pieces))}");
    }
}
