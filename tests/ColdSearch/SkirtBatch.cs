using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal static class SkirtBatch
{
    // Fresh engine per case. Share no incumbent between maps, effects or counts.
    public static void Run(string[] args)
    {
        bool safe=args.Contains("--safe"), seed=args.Contains("--seed");
        args=args.Where(a=>a is not ("--safe" or "--seed")).ToArray();
        if (args.Length < 6) throw new ArgumentException("--skirts maps output seconds workers parallel [1,2] [subset.txt] [--safe] [--seed]");
        var maps = args[1];
        var output = Directory.CreateDirectory(args[2]).FullName;
        double seconds = double.Parse(args[3]);
        int workers = int.Parse(args[4]), parallel = int.Parse(args[5]);
        var counts = (args.ElementAtOrDefault(6) ?? "1,2").Split(',').Select(int.Parse).Distinct().ToArray();
        var subset = args.Length > 7 ? File.ReadAllLines(args[7]).ToHashSet() : null;
        foreach (int count in counts)
        {
            var stock = new Dictionary<string,int> { ["PhantomSkirt"]=count, ["Moon Salt"]=100000, ["Sun Salt"]=100000 };
            File.WriteAllText(Path.Combine(output, $"stock{count}.json"), JsonSerializer.Serialize(stock));
        }
        var cases = from map in new[] {"Water","Oil","Wine"}
                    from e in JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(maps,map+".json"))).GetProperty("effects").EnumerateArray()
                    let effect=e.GetProperty("id").GetString()!
                    from count in counts
                    let id=$"{map}-{effect}-{count}"
                    where subset==null || subset.Contains(id)
                    orderby effect is "Strength" or "Sleep" or "StoneSkin" ? 0 : 1
                    select (map,effect,count,id);
        CooperativeSearchEngine.PreferredWorkers = workers;
        ThreadPool.GetMinThreads(out int min, out int io);
        ThreadPool.SetMinThreads(Math.Max(min, parallel*(workers+2)), io);
        var start = Stopwatch.StartNew();
        var cpu = Process.GetCurrentProcess();
        var initial = cpu.TotalProcessorTime;
        Parallel.ForEach(cases.ToArray(), new ParallelOptions { MaxDegreeOfParallelism = parallel }, item => {
            var (map,effect,count,id) = item;
            var file = Path.Combine(output,id+".json");
            var raw = WorldData.Load(maps,map,effect,3,"@"+Path.Combine(output,$"stock{count}.json"),
                OptimizationMode.CostFirst,allowVortex:true,safeOnly:false);
            var request=new SearchRequest(raw.World,raw.Snapshot,raw.Target,raw.ContactRadius,
                PotionCraftInventorySolver.Core.Geometry.Polyline.Empty,true,false,id,
                allowRotationSalts:true,allowVortex:true,optimization:OptimizationMode.CostFirst,maxTargetTier:3,
                safeOnly:safe,rainbowCap:RainbowCapMode.Salted,exactSkirts:count);
            var opts = new SearchOptions(seconds,beamWidth:192,maxIngredients:count,workers:workers,
                memoryMiB:384,enableReachability:true,enableHybridAStar:false);
            var engine = new CooperativeSearchEngine { UseRouteLibrary=seed };
            var watch = Stopwatch.StartNew();
            // Timestamp only fully submitted, correctly sized plans. No perturbation feedback.
            var gate = new object();
            var times = new Dictionary<int,double>();
            void Observe(RecipePlan? plan)
            {
                if (plan is not {PredictedTier:3,MeetsOrder:true} || plan.IngredientCount!=count) return;
                lock(gate) times.TryAdd(plan.SaltGrains,watch.Elapsed.TotalSeconds);
            }
            engine.FirstSolution=(_,c)=>Observe(c.Plan);
            using var timer = new Timer(_ => Observe(engine.Pareto.At(count)?.Plan),null,5,5);
            var result = engine.Search(request,opts);
            timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            watch.Stop();
            RecipePlan? best = null;
            var sim = new BrewingSimulator(request.World.Map,request.World.Physics,allowVortex:true,useAtlas:false);
            foreach (var p in result.Candidates.Select(c=>c.Plan).Append(engine.Pareto.At(count)?.Plan)
                .OfType<RecipePlan>().Where(p=>p.MeetsOrder && p.IngredientCount==count && p.PredictedTier==3)
                .OrderBy(p=>p.SaltGrains))
            {
                if (p.Steps.Count(s=>s.Action==RecipeAction.Ingredient)!=count ||
                    p.Steps.Any(s=>s.Action==RecipeAction.Ingredient && s.IngredientId!="PhantomSkirt" ||
                           s.Action==RecipeAction.Salt && (s.IngredientId is not ("Sun Salt" or "Moon Salt") || s.Amount<=0)) ||
                    p.Steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)!=p.SaltGrains) continue;
                var check = RecipeReplay.Run(request,p,simulator:sim,correctFinalPour:false);
                if (!check.Success || check.Tier!=3) continue;
                best=p;
                Observe(p);
                break;
            }
            var floor=request.SkirtFloor(3);
            if (best!=null && (best.SaltGrains<floor.Grains || count<floor.Pieces))
                throw new InvalidDataException($"Invalid lower bound for {id}");
            var data = new { map,effect,count,seconds,workers,safe,seed,library=result.Diagnostics?.LibraryAccepted,elapsed=watch.Elapsed.TotalSeconds,
                angle=floor.Angle,geometry=floor.Geometry,lower=floor.Grains,optimal=best?.SaltGrains==floor.Grains,
                first=best==null?(double?)null:times.Values.Min(), atBest=best==null?(double?)null:times[best.SaltGrains],
                status=result.Status.ToString(), result.Expanded, salt=best?.SaltGrains, steps=best?.Steps.Count,
                plan=best==null?null:Stress.Evaluate(request,best,3,true) };
            File.WriteAllText(file,JsonSerializer.Serialize(data));
            Console.WriteLine($"{id} {data.salt?.ToString()??"-"} {data.elapsed:F3} {data.first:F3}/{data.atBest:F3}");
        });
        Console.WriteLine($"wall {start.Elapsed.TotalSeconds:F2} cpu {(cpu.TotalProcessorTime-initial).TotalSeconds:F2} peak {cpu.PeakWorkingSet64>>20} MiB");
    }
}
