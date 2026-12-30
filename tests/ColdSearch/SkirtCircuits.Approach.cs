using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using J=System.Text.Json.JsonElement;

internal sealed partial class SkirtCircuits
{
    // Reuse reachable intermediate states even when the source recipe had
    // completely different goals. No effect is collected on the prefix.
    private sealed record Prefix(RecipeStep[] Source,int Length,int Salt,int Count,bool Safe)
    {
        public Point2 At => Source[Length-1].ExpectedPosition!.Value;
    }

    private void Approach(List<J> plans,string output,string options)
    {
        var fields=options.Split(',');
        int iterations=int.Parse(fields[0]),attempts=int.Parse(fields[1]),offset=int.Parse(fields[2]);
        var starts=new List<Prefix>();
        foreach(var plan in plans)
        {
            bool stable=plan.GetProperty("robust").GetBoolean();
            if(steady && !stable) continue;
            var steps=plan.GetProperty("steps").EnumerateArray().Select(Parse).ToArray();
            int cost=0,n=0;
            for(int i=0;i<steps.Length;i++)
            {
                var item=steps[i];
                if(item.Action==RecipeAction.Collect) break;
                if(item.Action==RecipeAction.Ingredient) n++;
                if(item.Action==RecipeAction.Salt) cost+=item.Amount;
                if(cost>1500 || n>=SearchPolicy.MaxSkirts-7) break;
                if(item.ExpectedPosition is not {} at || at.Length<3 ||
                    item.Action is RecipeAction.Ingredient or RecipeAction.Salt) continue;
                starts.Add(new Prefix(steps,i+1,cost,n,stable));
            }
        }
        foreach(var effect in fields.Skip(3))
        {
            if(!goals.TryGetValue(effect+":1",out var dest)) continue;
            home=world.Physics.InstantRegeneration ? new RecoveryPotential(world,dest.Target.Position,.09f,()=>false) : null;
            var optionsByRank=starts.Select(p=>{
                float distance=home?.Distance(p.At,1)??p.At.DistanceTo(dest.Target.Position);
                if(!float.IsFinite(distance)) distance=p.At.DistanceTo(dest.Target.Position)+4;
                return (p,distance);
            }).ToArray();
            var queue=new List<Prefix>();
            var seen=new HashSet<(int,int,int,int)>();
            foreach(float price in new[]{.004f,.021f,.07f})
            {
                var order=optionsByRank.OrderBy(x=>x.distance+x.p.Salt*price+x.p.Length*.021f+
                    x.p.Count*.04f+(x.p.Safe ? 0 : 1.8f));
                int take=0;
                foreach(var (p,d) in order)
                {
                    var e=p.Source[p.Length-1];
                    var key=((int)MathF.Round(p.At.X),(int)MathF.Round(p.At.Y),
                        (int)Math.Round((e.ExpectedRemainingPathLength??0)/4),(int)MathF.Round(e.ExpectedAngle/42));
                    if(!seen.Add(key)) continue;
                    queue.Add(p);
                    if(++take>=attempts/3+1) break;
                }
            }
            queue=queue.Select((p,i)=>(p,i)).OrderBy(x=>x.i%(attempts/3+1)).Select(x=>x.p).ToList();
            int record=4800,robust=4800;
            Console.WriteLine($"{map} {effect} {starts.Count} prefixes, {queue.Count} distinct approaches");
            for(int pass=0;pass<attempts && pass<queue.Count;pass++)
            {
                int j=(pass+offset)%queue.Count;
                var p=queue[j];
                if(p.Salt>=robust) continue;
                var prefix=p.Source[..p.Length];
                var req=Request([dest],p.Count);
                var trial=Plan(req,prefix,p.Salt);
                var trace=new List<RecipeStep>();
                float health=0;
                Polyline tail=Polyline.Empty;
                var replay=RecipeReplay.RunObserved(req,trial,trace:trace,simulator:sim,correctFinalPour:false,
                    observe:(i,at,a,h,t)=>health=h,
                    observeTail:(i,at,a,h,line)=>{if(i==p.Length-1) tail=line;});
                if(trace.Count!=p.Length || replay.MinimumHealth<(steady ? .12f : .018f)) continue;
                var seed=RecipeReplay.BindCommands(prefix,trace);
                float bias=((pass+offset)%4) switch {0=>.0012f,1=>.006f,2=>.015f,_=>.0025f};
                int cap=(pass%4==2 ? record : robust)-1-p.Salt;
                if(cap<1) continue;
                var steps=Detour(seed,replay.Position,health,tail,cap,dest,iterations,bias);
                if(steps==null) continue;
                int count=Quota(steps),salt=Price(steps);
                var query=Request([dest],count);
                if(!query.AcceptsSkirts(steps) || SolverRoutes.Replay(query,steps) is not {} actual) continue;
                var candidate=Plan(query,actual,salt);
                var clearance=new SkirtClearance(query,candidate);
                var result=RecipeReplay.Run(query,candidate,observe:clearance.Observe,correctFinalPour:false);
                if(!result.Success || !clearance.Meets(result.MinimumHealth)) continue;
                var final=Plan(query,actual,salt,result.MinimumHealth);
                var report=JsonSerializer.SerializeToElement(Stress.Evaluate(query,final,1,true,64));
                bool full=report.GetProperty("robust").GetBoolean() && ReachabilitySearch.ToleratesDrift(query,final,()=>false);
                if(!full && salt>=record) continue;
                if(full) robust=salt;
                record=Math.Min(record,salt);
                var data=new {map,effect,count,salt,tier=1,full,plan=report};
                var filename=Path.Combine(output,$"{map}-{effect}-{count}-{salt}.json");
                File.WriteAllBytes(filename,JsonSerializer.SerializeToUtf8Bytes(data));
                Console.WriteLine($"{effect} {pass} x{count} {p.Salt}+{salt-p.Salt}={salt} full={full}");
            }
        }
    }
}
