using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal static class Five
{
    private static int Price(IEnumerable<RecipeStep> steps) =>
        steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);

    internal static void Run(SearchRequest r,string id,int n,string map,string[] targets,string output,
        string source,double seconds,int round)
    {
        if (targets.Length!=5) return;
        string key=Path.Combine(n.ToString(),id+".json");
        string file=Path.Combine(source,key);
        if (!File.Exists(file)) return;
        var input=JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(file));
        var entry=input.GetProperty("plans").EnumerateArray().FirstOrDefault(p=>p.GetProperty("Success").GetBoolean());
        if (entry.ValueKind!=JsonValueKind.Object) return;
        var steps=entry.GetProperty("steps").EnumerateArray().Select(Audit.Parse).ToArray();
        var timer=Stopwatch.StartNew();
        var sim=new BrewingSimulator(r.World.Map,r.World.Physics,allowVortex:true,useAtlas:false);
        if (!r.AcceptsSkirts(steps) || !r.Compound!.Matches(r,steps) || SolverRoutes.Replay(r,steps) is not {} seed)
            throw new InvalidDataException("invalid seed "+key);
        int floor=r.SkirtFloor(1).Grains;
        int old=Price(seed);
        bool strict=Environment.GetEnvironmentVariable("SKIRT_STRICT_EDITS")=="1";
        var work=new CompoundPlanner.SkirtCompression(r,seed,sim,floor,old+1559*round,strict);
        var trials=new List<RecipeStep[]>();
        bool Stop()=>timer.Elapsed.TotalSeconds>=seconds;
        for (int pass=0;pass<80 && !Stop();pass++)
        {
            work.Scan(Stop);
            if (work.Winner is {} winner && (trials.Count==0 || trials[^1]!=winner)) trials.Add(winner);
        }
        double elapsed=timer.Elapsed.TotalSeconds;
        Save(r,sim,id,n,map,targets,output,source,seconds,elapsed,trials,work.Trials,work.Accepted,old);
    }

    internal static void Save(SearchRequest r,BrewingSimulator sim,string id,int n,string map,string[] targets,string output,
        string source,double seconds,double elapsed,List<RecipeStep[]> trials,int tested,int accepted,int old)
    {
        string key=Path.Combine(n.ToString(),id+".json");
        int? salt=null;
        var failures=new List<string>();
        var plans=new List<JsonElement>();
        int screened=0;
        foreach (var raw in trials.OrderBy(Price))
        {
            if (SolverRoutes.Replay(r,raw) is not {} replay || !r.AcceptsSkirts(replay) ||
                !r.Compound!.Matches(r,replay)) continue;
            int grains=Price(replay);
            bool usesVortex=replay.Any(s=>s.Action is RecipeAction.Vortex or RecipeAction.VortexPulse or RecipeAction.VortexArc);
            var plan=new RecipePlan(r.Snapshot.Sequence,r.Target.Id,replay,"",1,saltGrains:grains,usesVortex:usesVortex,
                goalTier:1,materialCost:new MaterialCostLedger(r.PricingSnapshot).Estimate(replay),rankBySalt:true);
            if (r.SafeOnly)
            {
                if (++screened>4) break;
                void Miss(RecipeReplayResult f) => failures.Add(f.Failure+"@"+f.FailedAt);
                if (!ReachabilitySearch.ToleratesDrift(r,plan,()=>false,sim,rejected:Miss)) continue;
            }
            var z=JsonSerializer.SerializeToElement(Stress.Evaluate(r,plan,1,true,64));
            if (!z.GetProperty("Success").GetBoolean() || r.SafeOnly && !z.GetProperty("robust").GetBoolean())
            {
                failures.Add("stress");
                continue;
            }
            salt=grains;
            plans.Add(z);
            break;
        }
        var result=new { id,map,targets,n,safeOnly=r.SafeOnly,source,seconds,elapsed,salt,old,
            status=salt!=null?"OrderPlanReady":"NoQualifiedImprovement",tested,accepted,failures,plans };
        File.WriteAllBytes(Path.Combine(output,key),JsonSerializer.SerializeToUtf8Bytes(result));
        Console.WriteLine($"{n} {id} {old} -> {salt} ({accepted}/{tested}) {string.Join("/",failures.Take(5))}");
    }
}
