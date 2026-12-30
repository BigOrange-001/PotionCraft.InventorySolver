using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using J=System.Text.Json.JsonElement;

internal sealed partial class SkirtCircuits
{
    // A whole excursion can visit more than one effect. Keep those
    // effects together, including actions that spend previously paid path.
    // Only the last excursion is allowed to have a nonempty tail.
    private sealed record Block(string[] Labels,RecipeStep[] Commands,bool Closed,int Count,int Salt,bool Tested);
    private readonly List<Block> blocks=new();
    private void ReadLibrary(string directory,bool retier)
    {
        foreach(var line in File.ReadLines(Path.Combine(directory,map+".tsv")))
        {
            var row=line.Split('\t');
            var names=row[2].Split(',');
            var entry=new SolverRoutes.Entry(row[0],row[1]=="full",names,row[3]);
            if(steady && !entry.Safe) continue;
            int n=int.Parse(row[0].Split('/')[0]);
            if(retier && names.Length==1 && names[0].EndsWith(":3",StringComparison.Ordinal))
                foreach(var (key,goal) in goals.Where(p=>p.Value.Tier<3 && p.Value.Target.EffectId+":3"==names[0]))
                    AddLowerBlocks(key,goal,entry,n);
            if(!names.All(goals.ContainsKey)) continue;
            var spec=names.Select(label=>goals[label]).ToArray();
            var req=Request(spec,n);
            if(entry.Resolve(req) is not {} stored || SolverRoutes.Replay(req,stored) is not {} actual)
                throw new InvalidDataException(row[0]);
            ReadBlocks(JsonSerializer.SerializeToElement(new {plan=new {robust=entry.Safe,steps=Stress.Commands(actual)}}));
        }
    }

    // A tier III archive hit can serve a different order. Stop early, omit
    // the alignment dose or pull a little farther from the center. The old
    // safety label does not apply to the new pickup or the return trip.
    private void AddLowerBlocks(string key,EffectGoal goal,SolverRoutes.Entry entry,int count)
    {
        var strong=Request([new EffectGoal(goal.Target,3,goal.Radius)],count);
        if(entry.Resolve(strong) is not {} stored || SolverRoutes.Replay(strong,stored) is not {} input)
            throw new InvalidDataException(entry.Id);
        var req=Request([goal],count);
        int cut=input.Length-1;
        while(cut>0 && input[cut-1].Action==RecipeAction.Salt) cut--;
        var collect=new RecipeStep("effect:"+goal.Target.EffectId,"",0,"",goal.Target.Position,
            RecipeAction.Collect,amount:goal.Tier);
        IEnumerable<RecipeStep[]> Trials()
        {
            foreach(var trial in LowerTier(goal,input)) yield return trial;
            foreach(float travel in goal.Tier==1 ? new[]{.82f,1.12f,.59f,1.36f} : new[]{.18f,.26f,.12f})
                yield return [..input[..cut],new RecipeStep("base:"+map,"",0,"",goal.Target.Position,
                    RecipeAction.Pour,travelDistance:travel),collect];
        }
        var prices=new HashSet<(int,bool,bool)>();
        foreach(var trial in Trials())
        {
            int salt=Price(trial);
            if(!req.AcceptsSkirts(trial) || SolverRoutes.Replay(req,trial) is not {} script) continue;
            var plan=Plan(req,script,salt);
            var clearance=new SkirtClearance(req,plan);
            float finish=0;
            var trace=RecipeReplay.Run(req,plan,observe:clearance.Observe,simulator:sim,correctFinalPour:false,
                onCollect:(hp,_)=>finish=hp);
            if(!trace.Success || trace.Tier!=goal.Tier || !clearance.Meets(trace.MinimumHealth)) continue;
            bool screened=entry.Safe && Quick(req,script);
            if(steady && !screened) continue;
            if(prices.Add((salt,screened,false))) blocks.Add(new Block([key],script,false,count,salt,screened));
            if(!prices.Contains((salt,screened,true)) && Return(script,trace,finish) is {} back)
            {
                prices.Add((salt,screened,true));
                blocks.Add(new Block([key],back,true,count,salt,screened));
            }
        }
    }

    private void ReadBlocks(J row)
    {
        void Read(J plan)
        {
            if(!plan.TryGetProperty("steps",out var data) || !plan.TryGetProperty("robust",out var safe)) return;
            bool proven=safe.GetBoolean() && (!row.TryGetProperty("full",out var full) || full.GetBoolean());
            if(steady && !proven) return;
            var steps=data.EnumerateArray().ToArray();
            int start=0;
            var labels=new List<string>();
            void Add(int i,bool reset)
            {
                if(labels.Count==0 || labels.Any(l=>!goals.ContainsKey(l))) return;
                var route=steps[start..(i+1)].Select(Parse).ToArray();
                int count=Quota(route);
                if(count==0 || count>SearchPolicy.MaxSkirts) return;
                blocks.Add(new Block(labels.ToArray(),route,reset,count,Price(route),proven));
            }
            for(int i=0;i<steps.Length;i++)
            {
                var s=steps[i];
                string? action=s.GetProperty("action").GetString();
                if(action=="Collect")
                {
                    labels.Add(s.GetProperty("id").GetString()!.Substring(7)+":"+s.GetProperty("Amount").GetInt32());
                    Add(i,false);
                }
                if(action!="Pour" || labels.Count==0 || s.GetProperty("x").ValueKind!=JsonValueKind.Number ||
                    Math.Abs(s.GetProperty("x").GetSingle())+Math.Abs(s.GetProperty("y").GetSingle())>.0001f ||
                    Math.Abs(TierRules.DeltaAngle(s.GetProperty("ExpectedAngle").GetSingle(),world.BaseAngle))>.001f ||
                    !s.TryGetProperty("ExpectedRemainingPathLength",out var remaining) ||
                    remaining.ValueKind!=JsonValueKind.Number || remaining.GetSingle()>.00001f) continue;
                Add(i,true);
                labels.Clear();
                start=i+1;
            }
        }
        if(row.TryGetProperty("plan",out var plan)) Read(plan);
        if(row.TryGetProperty("plans",out var list)) foreach(var p in list.EnumerateArray()) Read(p);
    }

    private sealed record Mix(Block[] Parts,int Count,int Cost,bool Safe);
    private void Stitch(string folder,string id,string[] labels,string options)
    {
        int[] cap=options.Split(',').Select(int.Parse).ToArray();
        if(cap.Length!=3 || cap.Any(x=>x<=0)) throw new ArgumentException("--stitch=seconds,checks,width");
        var watch=Stopwatch.StartNew();
        bool Stop()=>watch.Elapsed.TotalSeconds>=cap[0];
        var powers=labels.Select((l,i)=>(l,b:1<<i)).ToDictionary(a=>a.l,a=>a.b);
        var spec=labels.Select(l=>goals[l]).ToArray();
        int total=(1<<labels.Length)-1;
        var parts=blocks.Where(b=>b.Labels.All(powers.ContainsKey) && b.Labels.Distinct().Count()==b.Labels.Length)
            .GroupBy(b=>(set:b.Labels.Sum(l=>powers[l]),b.Closed,b.Count,b.Tested))
            .SelectMany(g=>g.OrderBy(b=>b.Salt).ThenBy(b=>b.Commands.Length)
                .DistinctBy(b=>(b.Salt,b.Commands.Length)).Take(cap[2]).Select(b=>(mask:g.Key.set,block:b))).ToArray();
        var loops=parts.Where(x=>x.block.Closed).ToArray();
        var table=new Dictionary<int,Mix[]> { [0]=[new Mix([],0,0,true)] };
        Mix[] RoundTrips(int rest)
        {
            if(table.TryGetValue(rest,out var ready)) return ready;
            int first=rest & -rest;
            var walks=from arm in loops
                      where (arm.mask & first)!=0 && (arm.mask & rest)==arm.mask
                      from end in RoundTrips(rest ^ arm.mask)
                      let size=arm.block.Count+end.Count
                      where size<SearchPolicy.MaxSkirts
                      select new Mix([arm.block,..end.Parts],size,arm.block.Salt+end.Cost,arm.block.Tested && end.Safe);
            return table[rest]=walks.GroupBy(x=>(x.Count,x.Safe))
                .SelectMany(g=>g.OrderBy(x=>x.Cost).DistinctBy(x=>x.Cost).Take(cap[2])).ToArray();
        }
        var choices=from leg in parts
                    where !leg.block.Closed
                    from trips in RoundTrips(total ^ leg.mask)
                    let size=trips.Count+leg.block.Count
                    where size<=SearchPolicy.MaxSkirts
                    select new Mix([..trips.Parts,leg.block],size,trips.Cost+leg.block.Salt,trips.Safe && leg.block.Tested);
        var ordered=choices.OrderBy(c=>c.Cost).ThenByDescending(c=>c.Safe).ThenBy(c=>c.Count)
            .DistinctBy(c=>(c.Cost,c.Count,c.Safe)).ToArray();
        var queue=ordered.Take(3).Concat(ordered.Where(x=>x.Safe).Take(3)).Concat(ordered).Distinct();
        Console.WriteLine($"{id} {parts.Length} blocks, {ordered.Length} legal combinations");
        int raw=int.MaxValue,stable=int.MaxValue,checkedCount=0;
        foreach(var c in queue)
        {
            if(Stop() || checkedCount>=cap[1]) break;
            if(c.Cost>=stable) continue;
            var req=Request(spec,c.Count);
            var steps=c.Parts.SelectMany(b=>b.Commands).ToArray();
            if(!req.AcceptsSkirts(steps) || !req.Compound!.Matches(req,steps) || SolverRoutes.Replay(req,steps) is not {} script)
                continue;
            var plan=Plan(req,script,c.Cost);
            var margins=new SkirtClearance(req,plan);
            var trace=RecipeReplay.Run(req,plan,observe:margins.Observe,correctFinalPour:false);
            if(!trace.Success || trace.MinimumHealth<SkirtClearance.Health) continue;
            // Keep a witnessed floor even when the tier is too close to
            // the boundary. The archive will retain the padded choice too.
            if(!margins.Meets(trace.MinimumHealth) && c.Cost!=req.SkirtFloor(req.MaxTargetTier).Grains) continue;
            var checkedPlan=Plan(req,script,c.Cost,trace.MinimumHealth);
            checkedCount++;
            bool full=ReachabilitySearch.ToleratesDrift(req,checkedPlan,Stop,sim);
            if(!full && c.Cost>=raw) continue;
            var eval=JsonSerializer.SerializeToElement(Stress.Evaluate(req,checkedPlan,req.MaxTargetTier,true,64));
            full &= eval.GetProperty("robust").GetBoolean();
            if(!full && c.Cost>=raw) continue;
            raw=Math.Min(raw,c.Cost);
            if(full) stable=c.Cost;
            int lower=req.SkirtFloor(req.MaxTargetTier).Grains;
            if(c.Cost<lower) throw new InvalidDataException(id);
            var report=new {id,map,targets=labels,n=c.Count,salt=c.Cost,lower,full,plans=new[]{eval}};
            File.WriteAllBytes(Path.Combine(folder,$"{id}-{c.Count}-{c.Cost}.json"),JsonSerializer.SerializeToUtf8Bytes(report));
            Console.WriteLine($"{id} x{c.Count} {c.Cost} full={full}, {c.Parts.Length} excursions");
        }
        Console.WriteLine($"{id} {checkedCount} tests in {watch.Elapsed.TotalSeconds:F2}s");
    }
}
