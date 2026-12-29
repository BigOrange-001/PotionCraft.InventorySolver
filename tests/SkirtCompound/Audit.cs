using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

static class Audit
{
    internal static RecipeStep Parse(JsonElement s)
    {
        float F(string key) => s.GetProperty(key).GetSingle();
        bool B(string key) => s.GetProperty(key).GetBoolean();
        return new RecipeStep(s.GetProperty("id").GetString()!,"",F("grind"),"",new Point2(F("x"),F("y")),
            Enum.Parse<RecipeAction>(s.GetProperty("action").GetString()!),F("ExpectedAngle"),F("travel"),
            B("StirToEnd"),B("MinimumGrind"),B("IsTeleportation"),s.GetProperty("Amount").GetInt32(),F("TargetHeat"),
            s.GetProperty("ExpectedRemainingPathLength").ValueKind==JsonValueKind.Null ? null : F("ExpectedRemainingPathLength"),
            adaptiveStir:B("AdaptiveStir"),queueOnly:B("QueueOnly"));
    }

    internal static void Check(SearchRequest r,string id,int n,string map,string[] targets,string output,IEnumerable<string> dirs,bool align)
    {
        string key=Path.Combine(n.ToString(),id+".json");
        var sources=dirs.Where(dir=>File.Exists(Path.Combine(dir,key)))
            .Select(dir=>(source:Path.GetFileName(dir), data:JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(dir,key)))))
            .Where(x=>x.data.GetProperty("id").GetString()==id && x.data.GetProperty("n").GetInt32()==n).ToArray();
        if (sources.Length==0) return;
        var offers=sources.SelectMany(x=>x.data.GetProperty("plans").EnumerateArray().Select(p=>(x.source,x.data,plan:p)))
            .Where(x=>x.plan.GetProperty(r.SafeOnly && !align?"robust":"Success").GetBoolean())
            .Select(x=>{
                var steps=x.plan.GetProperty("steps").EnumerateArray().Select(Parse).ToArray();
                if (steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)!=x.plan.GetProperty("salt").GetInt32())
                    throw new InvalidDataException("salt mismatch "+id);
                return (x.source,x.data,x.plan,steps:align?CompoundPlanner.CenterFinish(r,steps):steps);
            })
            .Where(x=>x.steps!=null)
            .OrderBy(x=>x.steps!.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount))
            .ThenByDescending(x=>x.plan.GetProperty("robust").GetBoolean());
        var failures=new List<string>();
        var chosen=sources[0];
        var plans=new List<JsonElement>();
        int? salt=null;
        float? nominalMinimum=null;
        foreach (var x in offers)
        {
            var steps=x.steps!;
            int grains=steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
            if (!r.AcceptsSkirts(steps) || !r.Compound!.Matches(r,steps))
                throw new InvalidDataException("recipe mismatch "+id);
            int tier=r.Compound.Goals[0].Tier;
            var v=steps.Any(s=>s.Action is RecipeAction.Vortex or RecipeAction.VortexArc or RecipeAction.VortexPulse);
            var cost=new MaterialCostLedger(r.PricingSnapshot).Estimate(steps);
            RecipePlan Plan(float hp) => new RecipePlan(r.Snapshot.Sequence,r.Target.Id,steps,"",tier,hp,
                saltGrains:grains,usesVortex:v,goalTier:tier,materialCost:cost,rankBySalt:true);
            var simulator=new BrewingSimulator(r.World.Map,r.World.Physics,allowVortex:true,useAtlas:false);
            var replay=RecipeReplay.Run(r,Plan(1),simulator:simulator,correctFinalPour:false);
            if (!replay.Success || replay.Tier!=tier || replay.MinimumHealth<=0)
            {
                failures.Add(x.source+"/replay/"+replay.Failure);
                continue;
            }
            var plan=Plan(replay.MinimumHealth);
            bool checkedSafe=r.SafeOnly && ReachabilitySearch.ToleratesDrift(r,plan,()=>false,simulator);
            if (r.SafeOnly && !checkedSafe)
            {
                failures.Add(x.source+"/drift");
                continue;
            }
            var report=JsonSerializer.SerializeToElement(Stress.Evaluate(r,plan,tier,true,64));
            if (!report.GetProperty("Success").GetBoolean() || r.SafeOnly && !report.GetProperty("robust").GetBoolean())
            {
                failures.Add(x.source+"/stress");
                continue;
            }
            salt=grains;chosen=(x.source,x.data);
            nominalMinimum=replay.MinimumHealth;
            plans.Add(report);
            break;
        }
        var summary=new {id,map,targets,n,safeOnly=r.SafeOnly,salt,nominalMinimum,source=chosen.source,
            seconds=chosen.data.GetProperty("seconds").GetDouble(),elapsed=chosen.data.GetProperty("elapsed").GetDouble(),
            status=salt!=null?"OrderPlanReady":"NoQualifiedPlan",failures,
            runs=sources.Select(x=>new {x.source,status=x.data.GetProperty("status"),salt=x.data.GetProperty("salt")}),plans};
        var file=Path.Combine(output,key);
        File.WriteAllBytes(file+".tmp",JsonSerializer.SerializeToUtf8Bytes(summary));
        File.Move(file+".tmp",file,true);
        if (salt!=null || failures.Count!=0) Console.WriteLine($"{n} {id} {salt} {chosen.source} {string.Join(",",failures)}");
    }
}
