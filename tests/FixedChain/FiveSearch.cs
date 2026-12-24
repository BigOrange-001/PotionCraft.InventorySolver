using System.Diagnostics;
using System.Security.Cryptography;

// Empty-pot five-effect trials. Only the shared clock and plans produced in
// this process cross the boundary between compound planning and pair search.
internal static class FiveSearch
{
    public static int Run(string[] args)
    {
        if (args.Length != 11 || !int.TryParse(args[3], out int seconds) || seconds is < 1 or > 300 ||
            !int.TryParse(args[4], out int workers) || workers is < 1 or > 64)
            throw new ArgumentException("--five <maps> <empty output> <seconds> <workers> <map> <five distinct effect ids>");
        string maps = args[1], output = args[2], map = args[5];
        var ids = args[6..].Order(StringComparer.Ordinal).ToArray();
        if (ids.Distinct().Count() != 5) throw new ArgumentException("Duplicate effect");
        Directory.CreateDirectory(output);
        if (Directory.EnumerateFileSystemEntries(output).Any()) throw new IOException("Use a fresh output directory");
        var loaded = ids.Select(id => WorldData.Load(maps, map, id, 1, "full", OptimizationMode.CostFirst, true)).ToArray();
        var first = loaded[0];
        var goals = loaded.Select(g => new EffectGoal(g.Target, 1, g.ContactRadius)).ToArray();
        var request = new SearchRequest(first.World, first.Snapshot, first.Target, first.ContactRadius,
            first.RemainingPath,true,false,"five",maxTargetTier:1,compound:new CompoundSpec(goals),
            safeOnly:true,rainbowCap:first.RainbowCap);
        object io = new();
        void Save(string name, object value) =>
            File.WriteAllText(Path.Combine(output, name+".json"), JsonSerializer.Serialize(value));
        void Log(object value)
        {
            lock(io) File.AppendAllText(Path.Combine(output,"events.jsonl"),JsonSerializer.Serialize(value)+"\n");
        }
        const float floor = .008f;
        var hashes = new[] { "common.json", map+".json" }.ToDictionary(f=>f,
            f=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(maps,f)))));
        Log(new { map, targets=ids, seconds, workers, floor, stock="full", fixedOrder=false, hashes });
        CooperativeSearchEngine.PreferredWorkers = workers;
        ThreadPool.GetMinThreads(out int min, out int ports);
        ThreadPool.SetMinThreads(Math.Max(min,workers),ports);
        var budget = new SearchBudget(seconds,true,4096,adaptiveStop:false);
        var engine = new BonusAwareSearch();
        var clock = Stopwatch.StartNew();
        var full = new Acceptance(request,null,1,floor,clock,seconds,Save,Log);
        var seen = new HashSet<RecipePlan>();
        var result = engine.Search(request,budget.Options(0,0,request));
        bool paired = false;
        int round = 0;
        while (!full.Expired)
        {
            foreach (var candidate in result.Candidates.Take(3))
            {
                var plan = candidate.Plan;
                if (!seen.Add(plan) || full.Expired || plan.MaterialCost?.Added >= full.BestCost-1e-5) continue;
                full.Try(plan.Steps.ToArray(),-1,"compound");
            }
            double t = clock.Elapsed.TotalSeconds;
            var d = result.Diagnostics;
            Log(new { elapsed=t, phase="compound", round, orders=d?.OrderAttempts?.Count,
                finished=d?.OrderFinishes?.Count, cost=full.Best?.MaterialCost?.Added });
            // Retain the general planner if there is no usable handoff.
            if (t >= seconds*.5 && t < seconds-.5 && full.Best is {} winner &&
                Split(request,winner,goals,out var seed,out var last,out var prefix,out var suffix))
            {
                paired=true;
                Log(new { elapsed=clock.Elapsed.TotalSeconds, phase="pair", prefix=prefix.Length,
                    tail=seed.RemainingPath.Length, targets=last.Select(g=>g.Target.EffectId) });
                var pair = new PairSearch(seed,last,floor,clock,seconds,workers,
                    (name,value)=>Save("pair-"+name,value),Log,regionOnly:true,backCost:true,jointMotion:true,
                    transverse:true,negotiate:true,migrate:true,corridor:true);
                pair.Run(suffix, plan => {
                    if (!full.Expired) full.Try(prefix.Concat(plan.Steps).ToArray(),-1,"corridor");
                });
                break;
            }
            if (!budget.ShouldAdvance(t,result.Status,false,d?.DeferredEdges ?? 0,d?.GeometryTimedOut == true))
                break;
            result = engine.Continue(budget.Options(++round,t,request));
        }
        clock.Stop();
        var summary = new {elapsed=clock.Elapsed.TotalSeconds, paired, full.Replayed,full.Validated,full.First,
            full.Failures, cost=full.Best?.MaterialCost?.Added};
        Save("summary",summary);
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return full.Audit() ? 0 : 2;
    }

    static bool Split(SearchRequest request, RecipePlan plan, EffectGoal[] goals, out SearchRequest seed,
        out EffectGoal[] remaining, out RecipeStep[] prefix, out RecipeStep[] suffix)
    {
        var steps=plan.Steps.ToArray();
        int split=steps.Select((s,i)=>(s,i)).Where(x=>x.s.Action==RecipeAction.Collect).ElementAt(2).i+1;
        prefix=steps[..split];
        suffix=steps[split..];
        seed=null!;
        var collected=prefix.Where(s=>s.Action==RecipeAction.Collect)
            .Select(s=>request.Compound!.Find(s.IngredientId)!.Target.EffectId).ToArray();
        remaining=goals.Where(g=>!collected.Contains(g.Target.EffectId)).ToArray();
        float hp=0,angle=0;
        Point2 at=default;
        PendingSegment[]? tail=null;
        int count=0;
        var replay=RecipeReplay.Run(request,plan,correctFinalPour:false,
            observe:(i,p,a,_,_)=>{ if(i==split-1) { at=p; angle=a; } },
            onCollect:(h,r)=>{ if(++count==3) { hp=h; tail=r; } });
        if(!replay.Success || tail==null || tail.Length>1 || tail.Any(t=>t.IsTeleportation))return false;
        var used=prefix.Where(s=>s.Action is RecipeAction.Ingredient or RecipeAction.Salt)
            .GroupBy(s=>s.IngredientId).ToDictionary(g=>g.Key,g=>g.Sum(s=>s.Action==RecipeAction.Salt?s.Amount:1));
        InventoryEntry Resize(InventoryEntry i,int n) => new(i.Id,i.Name,i.Category,n,i.IsIngredient,i.BasePrice,i.RarityWeight,i.PriceKnown);
        var snap=request.Snapshot;
        var stock=snap.Inventory.Select(i=>Resize(i,i.Count-used.GetValueOrDefault(i.Id))).Where(i=>i.Count>0);
        var spent=snap.Inventory.Where(i=>used.ContainsKey(i.Id)).Select(i=>Resize(i,used[i.Id]));
        var state=new BrewSnapshot(at,angle,hp,0,tail.Length,"",0,"",0,spent,collected,new BrewMotion(0));
        var after=new GameSnapshot(1,snap.Availability,"",snap.BaseId,snap.BaseName,null,state,stock,snap.Targets);
        seed=new SearchRequest(request.World,after,remaining[0].Target,remaining[0].Radius,
            tail.Length==0 ? Polyline.Empty : tail[0].Path,true,false,"suffix",pendingSegments:tail,
            maxTargetTier:1,compound:new CompoundSpec(remaining),safeOnly:true,rainbowCap:request.RainbowCap);
        return true;
    }
}
