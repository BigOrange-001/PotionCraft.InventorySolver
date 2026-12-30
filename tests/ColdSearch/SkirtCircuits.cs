using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using J=System.Text.Json.JsonElement;

// Enumerate complete trips. A reset may eliminate a lot of paid turns,
// but crossing a bone wall or leaving an unconsumed tail invalidates it.
// All selected combinations are replayed from the actual initial snapshot.
internal sealed partial class SkirtCircuits
{
    private readonly SearchRequest source;
    private readonly WorldSnapshot world;
    private readonly BrewingSimulator sim;
    private readonly string map;
    private readonly Dictionary<string,EffectGoal> goals=new();
    private readonly Dictionary<string,List<Leg>> legs=new();
    private readonly record struct Leg(RecipeStep[] Steps,RecipeStep[]? Closed,int Count,int Salt,bool Stable,float Score);
    public static void Run(string[] args)
    {
        if(args.Length<5) throw new ArgumentException("--skirt-circuits maps manifest output routeDirs...");
        var filters=args.Skip(4).Where(s=>s.StartsWith("--case=")).Select(s=>s[7..]).ToArray();
        var links=args.Skip(4).FirstOrDefault(s=>s.StartsWith("--links="));
        var approach=args.Skip(4).FirstOrDefault(s=>s.StartsWith("--approach="));
        var loops=args.Skip(4).FirstOrDefault(s=>s.StartsWith("--loops="));
        var chains=args.Skip(4).FirstOrDefault(s=>s.StartsWith("--chains="));
        var stitch=args.Skip(4).FirstOrDefault(s=>s.StartsWith("--stitch="));
        var returns=args.Skip(4).FirstOrDefault(s=>s.StartsWith("--returns="));
        var cases=JsonSerializer.Deserialize<J>(File.ReadAllBytes(args[2])).GetProperty("cases")
            .EnumerateObject().Select(row=>(id:row.Name,map:row.Value.GetProperty("map").GetString()!,
            goals:row.Value.GetProperty("targets").EnumerateArray().Select(x=>x.GetString()!).Order().ToArray()))
            .Where(c=>c.goals.Length>1 && (filters.Length==0 || filters.Contains(c.id)))
            .DistinctBy(x=>x.map+"/"+string.Join('+',x.goals)).ToArray();
        var inputs=args.Skip(4).Where(s=>!s.StartsWith("--")).SelectMany(d=>Directory.GetFiles(d,"*.json",SearchOption.AllDirectories))
            .Order().Select(f=>JsonSerializer.Deserialize<J>(File.ReadAllBytes(f)))
            .Where(x=>(x.TryGetProperty("plan",out var v) && v.TryGetProperty("steps",out _) ||
                (chains!=null || returns!=null || stitch!=null) && x.TryGetProperty("plans",out _) ||
                approach!=null && x.TryGetProperty("checkpoint",out _)) &&
                x.TryGetProperty("map",out _)).ToLookup(x=>x.GetProperty("map").GetString()!);
        Directory.CreateDirectory(args[3]);
        Parallel.ForEach(cases.GroupBy(c=>c.map),g=>{
            var h=new SkirtCircuits(args[1],g.Key,g.SelectMany(c=>c.goals).Distinct());
            h.steady=args.Contains("--steady");
            h.flexible=args.Contains("--flex");
            if(stitch!=null)
            {
                foreach(var row in inputs[g.Key]) h.ReadBlocks(row);
                foreach(var path in args.Skip(4).Where(s=>s.StartsWith("--library=")))
                    h.ReadLibrary(path.Substring(10),args.Contains("--retier"));
                foreach(var c in g) h.Stitch(args[3],c.id,c.goals,stitch.Substring(9));
                return;
            }
            if(returns!=null)
            {
                foreach(var row in inputs[g.Key]) h.Restore(row);
                if(args.Contains("--retier")) h.RebuildMiddle(inputs[g.Key]);
                h.FindExcursions(args[3],returns.Substring(10));
                return;
            }
            if(chains!=null)
            {
                foreach(var row in inputs[g.Key]) h.Restore(row);
                foreach(var c in g) h.Chains(args[3],c.id,c.goals,chains.Substring(9));
                return;
            }
            var plans=inputs[g.Key].Select(d=>d.TryGetProperty("plan",out var v) ? v : d.GetProperty("checkpoint")).OrderBy(d=>d.GetProperty("salt").GetInt32())
                .ThenByDescending(d=>d.GetProperty("robust").GetBoolean()).ToList();
            if(approach!=null)
            {
                h.Approach(plans,args[3],approach.Substring(11));
                return;
            }
            foreach(var plan in plans) h.Import(plan);
            if(h.steady) h.ScreenReturns();
            if(args.Contains("--steer")) h.ImproveReturns();
            if(loops!=null) h.ReduceLoops(loops.Substring(8));
            foreach(var (key,list) in h.legs.OrderBy(x=>x.Key))
            {
                var admissible=list.Where(x=>!h.steady || x.Stable);
                int oneWay=admissible.Select(x=>x.Salt).DefaultIfEmpty(-1).Min();
                int loop=admissible.Where(x=>x.Closed!=null).Select(x=>Price(x.Closed!)).DefaultIfEmpty(-1).Min();
                Console.WriteLine($"{g.Key} {key} {list.Count} ends, {list.Count(x=>x.Closed!=null)} returns, {oneWay}/{loop} grains");
            }
            if(links!=null)
            {
                h.SearchLinks(args[3],g.Select(c=>(c.id,c.goals)).ToArray(),links.Substring(8));
                return;
            }
            foreach(var c in g) h.Compose(args[3],c.id,c.goals,args.Contains("--cheapest"));
        });
    }
    private SkirtCircuits(string maps,string basis,IEnumerable<string> targets)
    {
        map=basis;
        var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(maps,map+".json"))).GetProperty("effects");
        var radii=effects.EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!,x=>x.GetProperty("radius").GetSingle());
        source=WorldData.Load(maps,map,radii.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
        world=source.World;
        sim=new BrewingSimulator(world.Map,world.Physics,allowVortex:true,useAtlas:false);
        foreach(var item in targets)
        {
            var pair=item.Split(':');
            goals[item]=new EffectGoal(source.Snapshot.Targets.Single(t=>t.EffectId==pair[0]),int.Parse(pair[1]),
                radii[pair[0]]+world.Physics.Radius);
            legs[item]=new List<Leg>();
        }
    }
    private SearchRequest Request(EffectGoal[] targets,int count) => new SearchRequest(world,source.Snapshot,
        targets[0].Target,targets[0].Radius,Polyline.Empty,true,false,map,allowRotationSalts:true,allowVortex:true,
        maxTargetTier:targets[0].Tier,safeOnly:true,compound:targets.Length==1 ? null : new CompoundSpec(targets),
        exactSkirts:count);
    private static RecipePlan Plan(SearchRequest r,RecipeStep[] steps,int salt,float hp=1) =>
        new RecipePlan(r.Snapshot.Sequence,r.Target.Id,steps,"",r.MaxTargetTier,hp,saltGrains:salt,rankBySalt:true,
            goalTier:r.MaxTargetTier,usesVortex:steps.Any(x=>x.Action is RecipeAction.Vortex or RecipeAction.VortexArc));
    internal static RecipeStep Parse(J s)
    {
        float F(string k)=>s.GetProperty(k).GetSingle();
        bool B(string k)=>s.GetProperty(k).GetBoolean();
        return new RecipeStep(s.GetProperty("id").GetString()!,"",F("grind"),"",
            s.GetProperty("x").ValueKind==JsonValueKind.Null ? null : new Point2(F("x"),F("y")),
            Enum.Parse<RecipeAction>(s.GetProperty("action").GetString()!),F("ExpectedAngle"),F("travel"),
            B("StirToEnd"),B("MinimumGrind"),B("IsTeleportation"),s.GetProperty("Amount").GetInt32(),F("TargetHeat"),
            s.GetProperty("ExpectedRemainingPathLength").ValueKind==JsonValueKind.Null ? null : F("ExpectedRemainingPathLength"),
            adaptiveStir:B("AdaptiveStir"),queueOnly:B("QueueOnly"));
    }
    private void Import(J data)
    {
        var script=data.GetProperty("steps");
        var picks=script.EnumerateArray().Where(s=>s.GetProperty("action").GetString()=="Collect").ToArray();
        if(picks.Length!=1) return;
        var id=picks[0].GetProperty("id").GetString()!.Substring(7);
        var original=picks[0].GetProperty("Amount").GetInt32();
        var item=id+":"+original;
        var steps=script.EnumerateArray().Select(Parse).ToArray();
        bool stable=data.TryGetProperty("robust",out var b) && b.GetBoolean();
        if(goals.ContainsKey(item)) Import(item,steps,stable);
        if(original!=3) return;
        foreach(int tier in new[]{2,1})
        {
            var key=id+":"+tier;
            if(!goals.TryGetValue(key,out var other)) continue;
            if(legs[key].Any(l=>l.Stable && l.Salt==0 && l.Closed!=null && l.Count<=data.GetProperty("count").GetInt32())) continue;
            foreach(var adjusted in LowerTier(other,steps)) Import(key,adjusted,stable);
        }
    }
    private void Import(string item,RecipeStep[] steps,bool stable)
    {
        var goal=goals[item];
        int count=steps.Count(x=>x.Action==RecipeAction.Ingredient);
        int salt=steps.Where(x=>x.Action==RecipeAction.Salt).Sum(x=>x.Amount);
        var req=Request([goal],count);
        var trace=new List<RecipeStep>();
        var test=Plan(req,steps,salt);
        var clearance=new SkirtClearance(req,test);
        float finish=0;
        Polyline tail=Polyline.Empty;
        var replay=RecipeReplay.Run(req,test,trace:trace,simulator:sim,correctFinalPour:false,
            observe:clearance.Observe,onCollect:(hp,left)=>{
                finish=hp;
                if(left.Length==1) tail=left[0].Path;
            });
        if(!replay.Success) return;
        var commands=RecipeReplay.BindCommands(steps,trace);
        bool margin=clearance.Meets(replay.MinimumHealth);
        float score=(margin ? 0 : 12)+1-replay.MinimumHealth+.007f*steps.Length;
        var back=Return(commands,replay,finish);
        if(back==null &&
            !legs[item].Any(l=>l.Closed!=null && l.Salt<=salt && (l.Stable || !stable) && l.Count<=count))
            back=Detour(commands,replay.Position,finish,tail);
        if(steady && (stable || goal.Tier<3))
            stable=margin && Quick(req,commands);
        legs[item].Add(new Leg(commands,back,count,salt,stable,score));
    }
    private RecipeStep[]? Return(RecipeStep[] script,RecipeReplayResult replay,float hp)
    {
        var pos=replay.Position;
        var origin=world.BasePosition;
        var angle=replay.Angle;
        var speed=world.PourDegreesPerUnit;
        var commands=new List<RecipeStep>(script);
        RecipeStep Reset()=>new RecipeStep("base:"+map,"",0,"",origin,RecipeAction.Pour,world.BaseAngle);
        bool CanPour(Point2 p,float a,float life)
        {
            float extra=speed>0 ? Math.Max(0,Math.Abs(TierRules.DeltaAngle(a,world.BaseAngle))/speed-p.DistanceTo(origin)) : 0;
            var r=sim.Pour(p,origin,origin,a,world.BaseAngle,speed,life,out var endAngle,extra);
            return r.Success && r.Minimum>=SkirtClearance.Health &&
                Math.Abs(TierRules.DeltaAngle(world.BaseAngle,endAngle))<.001f;
        }
        if(!CanPour(pos,angle,hp))
        {
            bool found=false;
            var direction=(origin-pos)/pos.DistanceTo(origin);
            for(float d=.12f;d<pos.DistanceTo(origin);d+=.15f)
            {
                var q=pos+direction*d;
                var move=sim.Pour(pos,q,origin,angle,world.BaseAngle,speed,hp,out var a);
                if(!move.Success) break;
                var gate=sim.TouchingVortex(q,a,.045f);
                if(gate==null) continue;
                var warp=sim.SimulateVortex(gate,q,a,move.Health,.45f,out _);
                if(!warp.Success || !CanPour(gate.ExitCenter,a,warp.Health)) continue;
                commands.Add(new RecipeStep("base:"+map,"",0,"",q,RecipeAction.Pour,a,d));
                commands.Add(new RecipeStep("vortex:"+gate.Id,"",0,"",gate.ExitCenter,RecipeAction.Vortex,
                    isTeleportation:true,targetHeat:.45f));
                found=true;
                break;
            }
            if(!found) return null;
        }
        commands.Add(Reset());
        float tail=script[^1].ExpectedRemainingPathLength??0;
        int pieces=(int)Math.Ceiling(tail/2.1f);
        for(int j=0;j<pieces;j++)
        {
            commands.Add(new RecipeStep(SearchPolicy.PhantomSkirtId,"",0,"",null,RecipeAction.Stir,
                travelDistance:tail/pieces,stirToEnd:j+1==pieces));
            commands.Add(Reset());
        }
        return commands.ToArray();
    }
    private sealed record Offer(int Cost,int Count,bool Stable,float Score,RecipeStep[] Steps);
    private void Compose(string folder,string id,string[] targets,bool cheapest)
    {
        var spec=targets.Select(k=>goals[k]).ToArray();
        var offers=new List<Offer>();
        // The last goal needs no return. Keep several alternatives at each
        // exact count so an optimistic leg cannot evict a replayable one.
        foreach(var last in targets)
        {
            var order=targets.Where(t=>t!=last).Append(last);
            var beam=new List<Offer>{new(0,0,true,0,[])};
            foreach(var t in order)
            {
                var parts=legs[t].Where(l=>(t==last || l.Closed!=null) && (!steady || l.Stable))
                    .Select(l=>t==last ? l : l with {
                        Count=l.Closed!.Count(s=>s.Action==RecipeAction.Ingredient),
                        Salt=l.Closed!.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)
                    })
                    .GroupBy(l=>(l.Count,l.Stable)).SelectMany(g=>g.OrderBy(l=>l.Salt).ThenBy(l=>l.Score).Take(2));
                var expanded=from prior in beam
                             from leg in parts
                             where prior.Count+leg.Count<=SearchPolicy.MaxSkirts
                             select (prior,leg,cost:prior.Cost+leg.Salt,score:prior.Score+leg.Score);
                beam=expanded.GroupBy(x=>(x.prior.Count+x.leg.Count,x.prior.Stable && x.leg.Stable))
                    .SelectMany(g=>g.OrderBy(x=>x.cost).ThenBy(x=>x.score).Take(3))
                    .Select(x=>new Offer(x.cost,x.prior.Count+x.leg.Count,x.prior.Stable && x.leg.Stable,
                        x.score,[..x.prior.Steps,..(t==last ? x.leg.Steps : x.leg.Closed!)]))
                    .ToList();
                if(beam.Count==0) break;
            }
            offers.AddRange(beam);
        }
        int lowest=int.MaxValue,stable=int.MaxValue;
        foreach(var group in offers.GroupBy(x=>x.Count).OrderBy(x=>cheapest ? x.Min(o=>o.Cost) : 0).ThenBy(x=>x.Key))
        {
            int n=group.Key;
            var r=Request(spec,n);
            if(r.SkirtViolation!=null) continue;
            int best=int.MaxValue,safe=int.MaxValue,attempts=0;
            foreach(var x in group.OrderBy(x=>x.Cost).ThenByDescending(x=>x.Stable).ThenBy(x=>x.Score))
            {
                if(x.Cost>=safe || x.Cost>=stable || !x.Stable && (x.Cost>=best || x.Cost>=lowest)) continue;
                if(attempts++>=(cheapest ? 3 : 6)) break;
                if(!r.AcceptsSkirts(x.Steps) || !r.Compound!.Matches(r,x.Steps)) continue;
                var rebound=SolverRoutes.Replay(r,x.Steps);
                if(rebound==null) continue;
                var test=Plan(r,rebound,x.Cost);
                var replay=RecipeReplay.Run(r,test,simulator:sim,correctFinalPour:false);
                if(!replay.Success || replay.MinimumHealth<SkirtClearance.Health) continue;
                var trial=Plan(r,rebound,x.Cost,replay.MinimumHealth);
                bool screened=ReachabilitySearch.ToleratesDrift(r,trial,()=>false);
                if(!screened && (x.Cost>=lowest || x.Cost>=best)) continue;
                var result=JsonSerializer.SerializeToElement(Stress.Evaluate(r,trial,spec[0].Tier,true,64));
                bool full=result.GetProperty("robust").GetBoolean() && screened;
                if(!full && x.Cost>=best) continue;
                if(full) { stable=Math.Min(stable,x.Cost); safe=x.Cost; }
                lowest=Math.Min(lowest,x.Cost);
                best=x.Cost;
                var floor=r.SkirtFloor(spec[0].Tier);
                if(x.Cost<floor.Grains || floor.Pieces>n) throw new InvalidDataException(id);
                var report=new { id,map,targets,n,salt=x.Cost,lower=floor.Grains,full,plans=new[]{result} };
                var name=Path.Combine(folder,$"{id}-{n}-{x.Cost}.json");
                File.WriteAllBytes(name,JsonSerializer.SerializeToUtf8Bytes(report));
                Console.WriteLine($"{id} x{n} {x.Cost}/{floor.Grains} full={full}");
            }
        }
    }
}
