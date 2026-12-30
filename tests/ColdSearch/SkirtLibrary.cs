using System.Globalization;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using J = System.Text.Json.JsonElement;

internal static class SkirtLibrary
{
    // A rotation after the last displacement cannot change earlier commands.
    // Look for a safer variant without ever replacing the nominal record.
    public static void Margin(string[] args)
    {
        if(args.Length!=4) throw new ArgumentException("--skirt-margin maps tsvDirectory output");
        string folder=Directory.CreateDirectory(args[3]).FullName;
        foreach(string map in new[]{"Water","Oil","Wine"})
        {
            var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(args[1],map+".json"))).GetProperty("effects");
            var radius=effects.EnumerateArray().ToDictionary(e=>e.GetProperty("id").GetString()!,e=>e.GetProperty("radius").GetSingle());
            var raw=WorldData.Load(args[1],map,radius.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
            var world=raw.World;
            if(world.Physics.Offset.Length!=0 || world.Salts.MoonDeltaDegrees<=0 ||
                Math.Abs(world.Salts.MoonDeltaDegrees+world.Salts.SunDeltaDegrees)>1e-6f) continue;
            var groups=File.ReadLines(Path.Combine(args[2],map+".tsv")).Select(line=>line.Split('\t'))
                .Where(f=>!f[2].Contains(',') && f[2].EndsWith(":3",StringComparison.Ordinal))
                .GroupBy(f=>f[0].Substring(0,f[0].LastIndexOf('/'))).ToArray();
            Parallel.ForEach(groups,new ParallelOptions{MaxDegreeOfParallelism=5},group=>
            {
                int Cost(string[] row)=>int.Parse(row[0].Split('/')[2]);
                int best=group.Where(f=>f[1]=="full").Select(Cost).DefaultIfEmpty(int.MaxValue).Min();
                int count=int.Parse(group.Key.Split('/')[0]);
                string effect=group.First()[2].Split(':')[0];
                if(count>SearchPolicy.MaxSkirts) return;
                var goal=raw.Snapshot.Targets.Single(t=>t.EffectId==effect);
                var req=new SearchRequest(world,raw.Snapshot,goal,radius[effect]+world.Physics.Radius,
                    Polyline.Empty,true,false,group.Key,allowRotationSalts:true,allowVortex:true,
                    maxTargetTier:3,safeOnly:true,exactSkirts:count);
                foreach(var row in group.OrderBy(Cost))
                {
                    int current=Cost(row);
                    if(current+1>=best) break;
                    var input=new SolverRoutes.Entry(row[0],false,new[]{row[2]},row[3]).Resolve(req);
                    if(input==null || input.Length<2 || input[^1].Action!=RecipeAction.Collect) continue;
                    float delta=TierRules.DeltaAngle(input[^1].ExpectedAngle,goal.Rotation);
                    int cap=Math.Min((int)MathF.Round(Math.Abs(delta)/world.Salts.MoonDeltaDegrees),best-current-1);
                    if(cap<1) continue;
                    string id=delta>0 ? world.Salts.MoonId : world.Salts.SunId;
                    var prefix=input.Take(input.Length-1).ToList();
                    int prior=0;
                    if(prefix[^1].Action==RecipeAction.Salt && prefix[^1].IngredientId==id)
                    {
                        prior=prefix[^1].Amount;
                        prefix.RemoveAt(prefix.Count-1);
                    }
                    RecipePlan? Test(int n)
                    {
                        var steps=prefix.Append(new RecipeStep(id,id,0,"",null,RecipeAction.Salt,amount:n+prior))
                            .Append(input[^1]).ToArray();
                        if(!req.AcceptsSkirts(steps) || SolverRoutes.Replay(req,steps) is not {} rebound) return null;
                        var hp=RecipeReplay.Run(req,new RecipePlan(1,goal.Id,rebound,"",3),correctFinalPour:false);
                        if(!hp.Success || hp.Tier!=3) return null;
                        var plan=new RecipePlan(req.Snapshot.Sequence,goal.Id,rebound,"",3,hp.MinimumHealth,
                            saltGrains:current+n,usesVortex:rebound.Any(s=>s.Action is RecipeAction.VortexArc or RecipeAction.Vortex),
                            goalTier:3,rankBySalt:true);
                        return ReachabilitySearch.ToleratesDrift(req,plan,()=>false) ? plan : null;
                    }
                    // Bracket with the nearest angle. Bisection proposes a
                    // smaller margin only. It never certifies an optimum.
                    var solution=Test(cap);
                    if(solution==null) continue;
                    int lo=0,hi=cap;
                    while(lo+1<hi)
                    {
                        int mid=(lo+hi)/2;
                        if(Test(mid) is {} cheaper) { solution=cheaper; hi=mid; }
                        else lo=mid;
                    }
                    var floor=req.SkirtFloor(3);
                    int salt=solution.SaltGrains;
                    var data=new {map,effect,count,salt,lower=floor.Grains,angle=floor.Angle,geometry=floor.Geometry,
                        optimal=salt==floor.Grains,plan=Stress.Evaluate(req,solution,3,true)};
                    File.WriteAllBytes(Path.Combine(folder,$"{map}-{effect}-{count}.json"),JsonSerializer.SerializeToUtf8Bytes(data));
                    Console.WriteLine($"{map} {effect} x{count} {current}+{hi}={salt}");
                    best=salt;
                }
            });
        }
    }

    // Evaluate independently of the incumbent. Include unreachable and
    // timed out cases and keep different exact quotas as distinct problems.
    public static void Floors(string[] args)
    {
        if (args.Length<4) throw new ArgumentException("--skirt-floors maps manifest output.json [1,2]");
        var manifest=JsonSerializer.Deserialize<J>(File.ReadAllBytes(args[2])).GetProperty("cases");
        var counts=(args.ElementAtOrDefault(4) ?? "1,2").Split(',').Select(int.Parse).Distinct().ToArray();
        var rows=new List<object>();
        foreach (var map in new[]{"Water","Oil","Wine"})
        {
            var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(args[1],map+".json"))).GetProperty("effects");
            var radius=effects.EnumerateArray().ToDictionary(e=>e.GetProperty("id").GetString()!,e=>e.GetProperty("radius").GetSingle());
            var w=WorldData.Load(args[1],map,radius.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
            var cases=radius.Keys.Select(e=>e+":3").Concat(
                manifest.EnumerateObject().Where(p=>p.Value.GetProperty("map").GetString()==map)
                .Select(p=>string.Join(",",p.Value.GetProperty("targets").EnumerateArray()
                    .Select(s=>s.GetString()!).OrderBy(s=>s,StringComparer.Ordinal)))).Distinct();
            foreach (var targets in cases)
            {
                var goals=targets.Split(',');
                var spec=goals.Select(name=>{
                    var t=name.Split(':');
                    return new EffectGoal(w.Snapshot.Targets.Single(e=>e.EffectId==t[0]),int.Parse(t[1]),radius[t[0]]+w.World.Physics.Radius);
                }).ToArray();
                foreach (int count in counts)
                {
                    var request=new SearchRequest(w.World,w.Snapshot,spec[0].Target,spec[0].Radius,Polyline.Empty,true,false,targets,
                        allowRotationSalts:true,allowVortex:true,maxTargetTier:spec.Max(g=>g.Tier),safeOnly:false,
                        compound:goals.Length==1?null:new CompoundSpec(spec),exactSkirts:count);
                    if (request.SkirtViolation!=null) throw new InvalidOperationException(request.SkirtViolation);
                    var timer=System.Diagnostics.Stopwatch.StartNew();
                    var floor=request.SkirtFloor(request.MaxTargetTier);
                    bool insufficient=floor.Pieces>count || goals.Length>1 && SkirtCompoundFloor.For(request).InsufficientArc;
                    timer.Stop();
                    rows.Add(new {map,goals,count,angle=floor.Angle,geometry=floor.Geometry,lower=floor.Grains,
                        pieces=floor.Pieces,insufficient,ms=timer.Elapsed.TotalMilliseconds});
                }
            }
        }
        File.WriteAllBytes(args[3],JsonSerializer.SerializeToUtf8Bytes(rows));
        Console.WriteLine($"Scored {rows.Count} unique map, effect and quota combinations");
    }

    // Exercise both lookup and cold live rebinding. A stored "full" tag
    // cannot substitute for either the current safety gate or the stress run.
    // Exercise the normal first result, subsequent bound and panel choice
    // together. The audit below separately checks all serialized controls.
    public static void Choices(string[] args)
    {
        if(args.Length!=4) throw new ArgumentException("--skirt-choices maps tsvDirectory seconds");
        double budget=double.Parse(args[3]);
        int total=0,pairs=0,failed=0;
        foreach(var map in new[]{"Water","Oil","Wine"})
        {
            var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(args[1],map+".json"))).GetProperty("effects");
            var radii=effects.EnumerateArray().ToDictionary(e=>e.GetProperty("id").GetString()!,e=>e.GetProperty("radius").GetSingle());
            var source=WorldData.Load(args[1],map,radii.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
            var groups=File.ReadLines(Path.Combine(args[2],map+".tsv")).Select(l=>l.Split('\t'))
                .GroupBy(row=>row[0][..row[0].LastIndexOf('/')]);
            Parallel.ForEach(groups,new ParallelOptions{MaxDegreeOfParallelism=3},group=>{
                int min=group.Min(r=>int.Parse(r[0].Split('/')[2]));
                var first=group.First();
                int chosen=int.Parse(first[0].Split('/')[2]),n=int.Parse(first[0].Split('/')[0]);
                if(chosen==min) return;
                var spec=first[2].Split(',').Select(name=>{
                    var t=name.Split(':');
                    return new EffectGoal(source.Snapshot.Targets.Single(e=>e.EffectId==t[0]),int.Parse(t[1]),
                        radii[t[0]]+source.World.Physics.Radius);
                }).ToArray();
                var req=new SearchRequest(source.World,source.Snapshot,spec[0].Target,spec[0].Radius,Polyline.Empty,
                    true,false,group.Key,allowRotationSalts:true,allowVortex:true,maxTargetTier:spec[0].Tier,
                    safeOnly:false,compound:spec.Length==1 ? null : new CompoundSpec(spec),exactSkirts:n);
                var options=new SearchOptions(budget,maxIngredients:n,workers:1,memoryMiB:192,
                    enableReachability:true,enableHybridAStar:false);
                var outcome=spec.Length==1 ? new CooperativeSearchEngine {UseRouteLibrary=true}.Search(req,options) :
                    CompoundPlanner.Run(req,options,default,null,0,new CompoundPlanner.Frontier {Library=new SolverRoutes()});
                var shown=PlanAlternative.Select(outcome.Candidates,req);
                var cheapest=shown.MinBy(p=>p.Plan.SaltGrains);
                bool needsPad=cheapest!=null && cheapest.Plan.SaltGrains==min && !SkirtClearance.Buffered(req,cheapest.Plan);
                bool padded=shown.Count>=2 && shown[0].Label=="留余量" && shown[0].Plan.SaltGrains<=chosen &&
                    SkirtClearance.Buffered(req,shown[0].Plan) && shown[1].Plan.SaltGrains==min && shown[1].Label=="省盐";
                if(needsPad && padded) Interlocked.Increment(ref pairs);
                if(cheapest==null || cheapest.Plan.SaltGrains>min || needsPad && !padded ||
                    shown.Any(p=>!req.AcceptsSkirts(p.Plan.Steps) || !RecipeReplay.Run(req,p.Plan,correctFinalPour:false).Success))
                {
                    string Explain(string[] row)
                    {
                        var entry=new SolverRoutes.Entry(row[0],row[1]=="full",row[2].Split(','),row[3]);
                        if(entry.Resolve(req) is not {} raw || SolverRoutes.Replay(req,raw) is not {} commands) return "replay";
                        var trace=new List<RecipeStep>();
                        var plan=new RecipePlan(req.Snapshot.Sequence,req.Target.Id,commands,"",spec[0].Tier);
                        var replay=RecipeReplay.Run(req,plan,trace:trace);
                        if(!replay.Success) return replay.Failure+"@"+replay.FailedAt;
                        for(int i=0;i<trace.Count;i++)
                            if(commands[i].ExpectedLanding is {} a && trace[i].ExpectedPosition is {} b &&
                                a.DistanceTo(b)>commands[i].PositionTolerance+.0001f)
                                return commands[i].Action+"@"+i+"/"+a.DistanceTo(b).ToString("F4");
                        return "ok";
                    }
                    Console.WriteLine($"{map} {group.Key}: expected {chosen}/{min}, got "+
                        string.Join(",",shown.Select(s=>s.Plan.SaltGrains))+" status="+outcome.Status+
                        $" library={outcome.Diagnostics?.LibraryAccepted}/{outcome.Diagnostics?.LibraryAttempts} "+
                        string.Join(",",group.Take(2).Select(Explain)));
                    Interlocked.Increment(ref failed);
                }
                Interlocked.Increment(ref total);
            });
        }
        Console.WriteLine($"Checked {total} exact counts, {pairs} separate margin and minimum pairs, {failed} failures");
        if(failed>0 || total==0) Environment.ExitCode=2;
    }

    public static void Audit(string[] args)
    {
        if (args.Length is <4 or >5) throw new ArgumentException("--audit-skirts maps tsvDirectory auditDirectory [samples>=64]");
        int samples=args.Length==5 ? int.Parse(args[4]) : 64;
        if (samples<64) throw new ArgumentOutOfRangeException(nameof(samples));
        var audit=Directory.CreateDirectory(args[3]).FullName;
        int tested=0,failures=0;
        foreach (var map in new[]{"Water","Oil","Wine"})
        {
            var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(args[1],map+".json"))).GetProperty("effects");
            var radius=effects.EnumerateArray().ToDictionary(e=>e.GetProperty("id").GetString()!,e=>e.GetProperty("radius").GetSingle());
            var world=WorldData.Load(args[1],map,radius.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
            var scripts=File.ReadAllLines(Path.Combine(args[2],map+".tsv"));
            // Shards can contain a subset. Reject an old binary even if a
            // route kept its ID and price but the actual controls changed.
            using var stream=typeof(SolverRoutes).Assembly.GetManifestResourceStream("SkirtRoutes."+map+".tsv")
                ?? throw new InvalidDataException("Missing embedded map "+map);
            using var reader=new StreamReader(stream);
            var embedded=new HashSet<string>(StringComparer.Ordinal);
            while (reader.ReadLine() is {} row) embedded.Add(row);
            foreach (var line in scripts)
                if (!embedded.Contains(line)) throw new InvalidDataException("Script mismatch "+map+" "+line.Split('\t')[0]);
            Parallel.ForEach(scripts,new ParallelOptions{MaxDegreeOfParallelism=4},line=>{
                var columns=line.Split('\t');
                var id=columns[0];
                int n=int.Parse(id.Split('/')[0]),salt=int.Parse(id.Split('/')[2]);
                var goals=columns[2].Split(',');
                var spec=goals.Select(name=>{
                    var t=name.Split(':');
                    return new EffectGoal(world.Snapshot.Targets.Single(e=>e.EffectId==t[0]),int.Parse(t[1]),radius[t[0]]+world.World.Physics.Radius);
                }).ToArray();
                var request=new SearchRequest(world.World,world.Snapshot,spec[0].Target,spec[0].Radius,Polyline.Empty,true,false,id,
                    allowRotationSalts:true,allowVortex:true,maxTargetTier:spec[0].Tier,safeOnly:true,
                    compound:goals.Length==1?null:new CompoundSpec(spec),exactSkirts:n);
                var matching=SolverRoutes.SkirtEntries(request).ToArray();
                if (matching.Any(row=>row.Safe) && !matching[0].Safe)
                    throw new InvalidDataException("Safe variant not prioritized "+id);
                var entry=matching.Single(row=>row.Id==id);
                if (entry.Safe != (columns[1]=="full")) throw new InvalidDataException("Mismatched safety flag "+id);
                var steps=SolverRoutes.Replay(request,entry.Resolve(request)!) ?? throw new InvalidDataException(id);
                var floor=request.SkirtFloor(spec[0].Tier);
                if (!request.AcceptsSkirts(steps) || request.Compound?.Matches(request,steps)==false ||
                    steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)!=salt ||
                    floor.Pieces>n || floor.Grains>salt || goals.Length>1 && SkirtCompoundFloor.For(request).InsufficientArc)
                    throw new InvalidDataException(id);
                RecipePlan Plan(float hp)=>new RecipePlan(world.Snapshot.Sequence,spec[0].Target.Id,steps,"",spec[0].Tier,
                    hp,saltGrains:salt,usesVortex:steps.Any(s=>s.Action is RecipeAction.Vortex or RecipeAction.VortexArc or RecipeAction.VortexPulse),
                    goalTier:spec[0].Tier,materialCost:new MaterialCostLedger(request.PricingSnapshot).Estimate(steps),rankBySalt:true);
                var replay=RecipeReplay.Run(request,Plan(1),correctFinalPour:false);
                if (!replay.Success || replay.Tier!=spec[0].Tier) throw new InvalidDataException(id);
                var verified=Plan(replay.MinimumHealth);
                if (request.AtKnownSaltFloor(verified) != (floor.Grains==salt))
                    throw new InvalidDataException("Invalid proof label "+id);
                bool safety=ReachabilitySearch.ToleratesDrift(request,verified,()=>false);
                var stress=JsonSerializer.SerializeToElement(Stress.Evaluate(request,verified,spec[0].Tier,true,samples));
                bool robust=stress.GetProperty("robust").GetBoolean();
                if (entry.Safe && !(safety && robust))
                {
                    Console.WriteLine($"Reclassify {map} {id} safety={safety} robust={robust}");
                    Interlocked.Increment(ref failures);
                }
                string key=map+"-"+string.Join("+",goals.Select(s=>s.Replace(":","")))+"-"+n+"-"+salt;
                var data=new { map,id,count=n,salt,goals,hp=replay.MinimumHealth,safety,robust,full=entry.Safe,samples,
                    lower=floor.Grains,angle=floor.Angle,geometry=floor.Geometry,optimal=salt==floor.Grains,plan=stress };
                File.WriteAllBytes(Path.Combine(audit,key+".json"),JsonSerializer.SerializeToUtf8Bytes(data));
                Interlocked.Increment(ref tested);
            });
        }
        Console.WriteLine($"Replayed {tested} embedded plans, incorrect full labels {failures}");
        if (failures>0) Environment.ExitCode=2;
    }

    // Reads only plans from the offline skirt benchmarks. Rebind Unity IDs
    // to portal exits and verify the precise serialized controls from scratch.
    public static void Pack(string[] args)
    {
        if (args.Length<4) throw new ArgumentException("--pack-skirts maps output benchmarkDirectory ...");
        var output=Directory.CreateDirectory(args[2]).FullName;
        var files=args.Skip(3).SelectMany(dir=>Directory.GetFiles(dir,"*.json",SearchOption.AllDirectories))
            .OrderBy(p=>p,StringComparer.Ordinal).ToArray();
        var data=new Dictionary<string,List<(string path,J info)>>();
        foreach (var file in files)
        {
            var d=JsonSerializer.Deserialize<J>(File.ReadAllBytes(file));
            if (d.ValueKind!=JsonValueKind.Object || !d.TryGetProperty("salt",out var s) || s.ValueKind!=JsonValueKind.Number) continue;
            if (d.TryGetProperty("tier",out var tier) && tier.GetInt32()!=3) continue;
            var map=d.GetProperty("map").GetString()!;
            if (!data.TryGetValue(map,out var inputs)) data.Add(map,inputs=new());
            inputs.Add((file,d));
        }
        Parallel.ForEach(data,pair=>
        {
            var (map,inputs)=pair;
            var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(args[1],map+".json"))).GetProperty("effects");
            var radius=effects.EnumerateArray().ToDictionary(e=>e.GetProperty("id").GetString()!,e=>e.GetProperty("radius").GetSingle());
            var world=WorldData.Load(args[1],map,radius.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
            var exits=world.World.Map.Vortexes.ToDictionary(g=>"vortex:"+g.Id,g=>g.ExitCenter);
            string Encode(J s,bool single)
            {
                string F(string name)=>s.GetProperty(name).ValueKind==JsonValueKind.Null ? "" :
                    s.GetProperty(name).GetSingle().ToString("R",CultureInfo.InvariantCulture);
                string Flag(string name,string symbol)=>s.GetProperty(name).GetBoolean() ? symbol : "";
                var flags=Flag("StirToEnd","E")+Flag("QueueOnly","Q")+Flag("MinimumGrind","M")+
                    Flag("IsTeleportation","T")+Flag("AdaptiveStir","A");
                string id=s.GetProperty("id").GetString()!, action=s.GetProperty("action").GetString()!;
                if (action is "Vortex" or "VortexArc")
                {
                    var point=exits[id];
                    id=$"{point.X:R}/{point.Y:R}";
                }
                return string.Join(',',action,id,F("grind"),F("x"),F("y"),F("ExpectedAngle"),F("travel"),flags,
                    single && action=="Collect" ? "3" : F("Amount"), F("TargetHeat"),F("ExpectedRemainingPathLength"));
            }
            var rows=new List<(string key,int salt,bool robust,bool margin,string text)>();
            foreach (var (path,d) in inputs.OrderBy(t=>t.info.GetProperty("salt").GetInt32()))
            {
                var single=d.TryGetProperty("plan",out var plan);
                int n=d.GetProperty(single?"count":"n").GetInt32(),salt=d.GetProperty("salt").GetInt32();
                if (!single) plan=d.GetProperty("plans").EnumerateArray().First(p=>p.GetProperty("salt").GetInt32()==salt);
                var steps=plan.GetProperty("steps").EnumerateArray().ToArray();
                if (steps.Any(s=>s.GetProperty("action").GetString()=="VortexPulse")) continue;
                var goals=single ? new[]{ d.GetProperty("effect").GetString()+":3" } :
                    d.GetProperty("targets").EnumerateArray().Select(s=>s.GetString()!).Order().ToArray();
                var spec=goals.Select(name=>{
                    var t=name.Split(':');
                    return new EffectGoal(world.Snapshot.Targets.Single(e=>e.EffectId==t[0]),int.Parse(t[1]),radius[t[0]]+world.World.Physics.Radius);
                }).ToArray();
                var key=n+"/"+string.Join("+",goals);
                var request=new SearchRequest(world.World,world.Snapshot,spec[0].Target,spec[0].Radius,Polyline.Empty,true,false,key,
                    allowRotationSalts:true,allowVortex:true,maxTargetTier:spec[0].Tier,safeOnly:true,
                    compound:single?null:new CompoundSpec(spec),exactSkirts:n);
                // A geometry-only batch can omit the screening result. In
                // that case run the complete safety check below as well.
                bool robust=!plan.TryGetProperty("robust",out var screened) || screened.GetBoolean();
                // A slightly dearer plan can be the first one to clear
                // both tier boundaries. Do not drop it before rebinding.
                if (rows.Any(x=>x.key==key && x.salt<=salt && (x.robust || !robust) &&
                    (x.margin || x.salt+SkirtClearance.ExtraGrains<salt))) continue;
                var encoded=string.Join(';',steps.Select(s=>Encode(s,single)));
                var entry=new SolverRoutes.Entry(key,robust,goals,encoded);
                if (entry.Resolve(request) is not {} decoded || !request.AcceptsSkirts(decoded) ||
                    decoded.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)!=salt ||
                    SolverRoutes.Replay(request,decoded) is not {} replay ||
                    !replay.Where(s=>s.Action==RecipeAction.Collect).Select(s=>s.IngredientId.Substring(7)+":"+s.Amount)
                        .Order().SequenceEqual(goals))
                {
                    Console.WriteLine($"Rejected {path}");
                    continue;
                }
                var trial=new RecipePlan(world.Snapshot.Sequence,spec[0].Target.Id,replay,"",spec[0].Tier,
                    saltGrains:salt,usesVortex:replay.Any(s=>s.Action is RecipeAction.Vortex or RecipeAction.VortexArc),
                    goalTier:spec[0].Tier,materialCost:new MaterialCostLedger(request.PricingSnapshot).Estimate(replay),rankBySalt:true);
                var clearance=new SkirtClearance(request,trial);
                var nominal=RecipeReplay.Run(request,trial,observe:clearance.Observe,correctFinalPour:false);
                if (!nominal.Success) continue;
                if (robust)
                {
                    var checkedPlan=new RecipePlan(trial.SnapshotSequence,trial.TargetId,replay,"",trial.PredictedTier,
                        nominal.MinimumHealth,saltGrains:salt,usesVortex:trial.UsesVortex,goalTier:trial.GoalTier,
                        materialCost:trial.MaterialCost,rankBySalt:true);
                    robust=nominal.Success && ReachabilitySearch.ToleratesDrift(request,checkedPlan,()=>false) &&
                        JsonSerializer.SerializeToElement(Stress.Evaluate(request,checkedPlan,spec[0].Tier,true,64))
                            .GetProperty("robust").GetBoolean();
                }
                rows.Add((key,salt,robust,clearance.Meets(nominal.MinimumHealth),
                    string.Join('\t',key+"/"+salt,robust?"full":"nominal",string.Join(",",goals),encoded)));
            }
            var accepted=rows.GroupBy(x=>x.key).OrderBy(g=>g.Key,StringComparer.Ordinal).SelectMany(g=>{
                var sorted=g.OrderBy(x=>x.salt).ThenByDescending(x=>x.robust).ThenByDescending(x=>x.margin)
                    .DistinctBy(x=>x.salt).ToArray();
                var padded=sorted.Where(x=>x.margin && x.salt<=sorted[0].salt+SkirtClearance.ExtraGrains)
                    .OrderByDescending(x=>x.robust).Take(1);
                return padded.Concat(sorted.Take(1)).Concat(sorted.Where(x=>x.robust).Take(1)).Distinct();
            }).ToArray();
            File.WriteAllLines(Path.Combine(output,map+".tsv"),accepted.Select(x=>x.text));
            Console.WriteLine($"{map}: {accepted.Length} scripts, {accepted.Select(x=>x.key).Distinct().Count()} problems");
        });
    }
}
