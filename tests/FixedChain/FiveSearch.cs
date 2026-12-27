using System.Diagnostics;
using System.Security.Cryptography;

// Empty-pot five-effect trials use the same whole-tour planner throughout.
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
                verified=d?.OrderVerified?.Count, cost=full.Best?.MaterialCost?.Added });
            if (!budget.ShouldAdvance(t,result.Status,false,d?.DeferredEdges ?? 0,d?.GeometryTimedOut == true))
                break;
            result = engine.Continue(budget.Options(++round,t,request));
        }
        clock.Stop();
        var summary = new {elapsed=clock.Elapsed.TotalSeconds, full.Replayed, full.Validated, full.First,
            full.Failures, cost=full.Best?.MaterialCost?.Added};
        Save("summary",summary);
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return full.Audit() ? 0 : 2;
    }
}
