using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal static class Mend
{
    // A portal resets position, so shifting grain counts on opposite sides
    // of a risky stroke can move its path without changing later headings.
    static IEnumerable<RecipeStep[]> Proposals(SearchRequest r,RecipeStep[] steps,int failed)
    {
        var salts=r.World.Salts;
        var signed=steps.Select(s=>s.IngredientId==salts.SunId ? -s.Amount : s.Amount).ToArray();
        var turns=Enumerable.Range(0,steps.Length).Where(i=>steps[i].Action==RecipeAction.Salt)
            .OrderBy(i=>Math.Abs(i-failed)).Take(8).ToArray();
        RecipeStep Adjust(int i,int change)
        {
            var s=steps[i];
            int value=signed[i]+change;
            return new RecipeStep(value<0 ? salts.SunId : salts.MoonId,"",0,"",s.ExpectedPosition,
                RecipeAction.Salt,s.ExpectedAngle,amount:Math.Abs(value));
        }
        var centered=CompoundPlanner.CenterFinish(r,steps);
        if (centered!=null) yield return centered;
        foreach (var amount in new[]{3,6,11,18,30,50,1,2,4,7,9,14,22,40,60,80,120})
        foreach (int i in turns)
        foreach (int j in turns)
        {
            if (i>=j || j<failed-7 || i>failed+1) continue;
            foreach (int s in new[]{-Math.Sign(signed[i]),Math.Sign(signed[i])})
            {
                int change=s*amount;
                if (signed[i]+change==0 || signed[j]-change==0) continue;
                var v=(RecipeStep[])steps.Clone();
                v[i]=Adjust(i,change);
                v[j]=Adjust(j,-change);
                yield return v;
            }
        }
    }

    static IEnumerable<RecipeStep[]> Nudge(SearchRequest r,RecipeStep[] steps,int failed)
    {
        var partials=Enumerable.Range(0,steps.Length).Where(i=>steps[i].Action==RecipeAction.Stir&&!steps[i].StirToEnd)
            .OrderBy(i=>Math.Abs(i-failed)).Take(6).ToArray();
        RecipeStep Change(int index,float delta)
        {
            var s=steps[index];
            return new RecipeStep(s.IngredientId,s.Name,0,"",s.ExpectedPosition,RecipeAction.Stir,s.ExpectedAngle,s.TravelDistance+delta,false);
        }
        foreach (var amount in new[]{.012f,.026f,.055f,.13f,.3f,.65f,.004f,.007f,.018f,.043f,.081f})
        foreach (int j in partials)
        foreach (float delta in new[]{amount,-amount})
        {
            if (steps[j].TravelDistance+delta<=.006f) continue;
            var after=(RecipeStep[])steps.Clone();
            after[j]=Change(j,delta);
            yield return after;
            foreach (int i in partials)
            {
                if (i>=j || steps[i].TravelDistance-delta<=.006f) continue;
                var v=(RecipeStep[])after.Clone();
                v[i]=Change(i,-delta);
                yield return v;
            }
        }
    }

    internal static void Check(SearchRequest r,string id,int n,string map,string[] targets,string output,
        string source,double seconds)
    {
        if (!r.SafeOnly) throw new ArgumentException("mending requires safe-only mode");
        string key=Path.Combine(n.ToString(),id+".json");
        string input=Path.Combine(source,key);
        if (!File.Exists(input)) return;
        var data=JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(input));
        var entry=data.GetProperty("plans").EnumerateArray().FirstOrDefault();
        if (entry.ValueKind!=JsonValueKind.Object || !entry.GetProperty("Success").GetBoolean()) return;
        var seed=entry.GetProperty("steps").EnumerateArray().Select(Audit.Parse).ToArray();
        var sim=new BrewingSimulator(r.World.Map,r.World.Physics,allowVortex:true,useAtlas:false);
        var slow=sim.WithRenderCadence(30,.35f);
        var spoon=sim.WithSpoonFrames(30,.7f);
        int tier=r.Compound!.Goals[0].Tier;
        RecipePlan Plan(RecipeStep[] steps,float hp=1) => new RecipePlan(r.Snapshot.Sequence,r.Target.Id,steps,"",tier,hp,
            saltGrains:steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount),usesVortex:true,goalTier:tier,
            materialCost:new MaterialCostLedger(r.PricingSnapshot).Estimate(steps),rankBySalt:true);
        var timer=Stopwatch.StartNew();
        bool Stop()=>timer.Elapsed.TotalSeconds>=seconds;
        var report=new List<JsonElement>();
        int? salt=null;
        int tested=0;
        var reasons=new Dictionary<string,int>();
        int failed=seed.Length-1;
        var center=CompoundPlanner.CenterFinish(r,seed);
        var trial=center??seed;
        void Record(RecipeReplayResult bad)
        {
            if (bad.FailedAt>0) failed=bad.FailedAt-1;
            var reason=bad.Failure+"@"+failed;
            reasons[reason]=reasons.GetValueOrDefault(reason)+1;
        }
        if (SolverRoutes.Replay(r,trial) is {} script)
        {
            var verification=Plan(script);
            var initial=RecipeReplay.Run(r,verification,simulator:sim,correctFinalPour:false);
            if (initial.Success)
                ReachabilitySearch.ToleratesDrift(r,Plan(script,initial.MinimumHealth),Stop,sim,rejected:Record);
        }
        for (int pass=0;pass<4 && !Stop() && salt==null;pass++)
        {
            int first=failed;
            int last=first;
            RecipeStep[]? farther=null;
            var withTurns=Proposals(r,seed,failed);
            var withCuts=Nudge(r,trial,failed);
            var candidates=withTurns.Take(120).Concat(withCuts.Take(180)).Concat(withTurns.Skip(120)).Concat(withCuts.Skip(180));
            foreach (var candidate in candidates)
            {
                if (Stop()) break;
                ++tested;
                int grains=candidate.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
                if (!r.AcceptsSkirts(candidate)) continue;
                if (SolverRoutes.Replay(r,candidate) is not {} steps) continue;
                var plan=Plan(steps);
                var replay=RecipeReplay.Run(r,plan,simulator:sim,correctFinalPour:false);
                if (!replay.Success || replay.MinimumHealth<=ReachabilitySearch.HealthReserve(r.World.Physics)) continue;
                var a=RecipeReplay.Run(r,plan,simulator:slow,correctFinalPour:false);
                if (!a.Success) { Record(a); if (failed>last) { last=failed; farther=steps; } continue; }
                var b=RecipeReplay.Run(r,plan,simulator:spoon,correctFinalPour:false);
                if (!b.Success) { Record(b); if (failed>last) { last=failed; farther=steps; } continue; }
                plan=Plan(steps,replay.MinimumHealth);
                if (!ReachabilitySearch.ToleratesDrift(r,plan,Stop,sim,rejected:Record))
                {
                    if (failed>last) { last=failed; farther=steps; }
                    continue;
                }
                var checkedPlan=JsonSerializer.SerializeToElement(Stress.Evaluate(r,plan,tier,true,64));
                if (!checkedPlan.GetProperty("robust").GetBoolean()) continue;
                report.Add(checkedPlan);
                salt=grains;
                break;
            }
            if (farther==null || last<=first) break;
            failed=last;
            seed=farther;
            trial=CompoundPlanner.CenterFinish(r,seed)??seed;
        }
        var result=new { id,map,targets,n,safeOnly=true,source,seconds,elapsed=timer.Elapsed.TotalSeconds,salt,
            status=salt!=null?"OrderPlanReady":"NoQualifiedPlan",tested,reasons,plans=report };
        File.WriteAllBytes(Path.Combine(output,key),JsonSerializer.SerializeToUtf8Bytes(result));
        Console.WriteLine($"{n} {id} {salt} {tested} {string.Join("/",reasons.Select(kv=>kv.Key+"="+kv.Value))}");
    }
}
