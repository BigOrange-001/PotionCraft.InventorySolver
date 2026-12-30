using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using J=System.Text.Json.JsonElement;

internal sealed partial class SkirtCircuits
{
    // A previous bottle may have paid for a convenient start, or for a
    // complete excursion. A cut is legal only back at the base without
    // remaining path or tilt. The final test never skips across this cut.
    private void Restore(J row)
    {
        void Recover(J data)
        {
            if(!data.TryGetProperty("steps",out var script) ||
                !data.TryGetProperty("robust",out var flag)) return;
            bool stable=flag.GetBoolean() && (!row.TryGetProperty("full",out var f) || f.GetBoolean());
            if(steady && !stable) return;
            int start=0,pick=-1;
            RecipeStep[]? steps=null;
            string? key=null;
            int index=0;
            foreach(var s in script.EnumerateArray())
            {
                int i=index++;
                var action=s.GetProperty("action").GetString();
                if(action=="Collect")
                {
                    string name=s.GetProperty("id").GetString()!.Substring(7)+":"+s.GetProperty("Amount").GetInt32();
                    if(pick<0 && legs.ContainsKey(name))
                    {
                        steps??=script.EnumerateArray().Select(Parse).ToArray();
                        var outbound=steps[start..(i+1)];
                        if(Quota(outbound)>0)
                        {
                            int cost=Price(outbound);
                            legs[name].Add(new Leg(outbound,null,Quota(outbound),cost,stable,outbound.Length*.01f));
                            key=name;
                        }
                    }
                    else key=null;
                    pick=i;
                }
                if(action!="Pour" || pick<0) continue;
                if(Math.Abs(s.GetProperty("x").GetSingle())+Math.Abs(s.GetProperty("y").GetSingle())>.0001f ||
                    Math.Abs(PotionCraftInventorySolver.Core.Simulation.TierRules.DeltaAngle(s.GetProperty("ExpectedAngle").GetSingle(),world.BaseAngle))>.001f ||
                    !s.TryGetProperty("ExpectedRemainingPathLength",out var remaining) ||
                    remaining.ValueKind!=JsonValueKind.Number || remaining.GetSingle()>.00001f) continue;
                if(key!=null)
                {
                    var outbound=steps![start..(pick+1)];
                    var closed=steps[start..(i+1)];
                    legs[key].Add(new Leg(outbound,closed,Quota(outbound),Price(outbound),stable,closed.Length*.01f));
                }
                key=null;
                pick=-1;
                start=i+1;
            }
        }
        if(row.TryGetProperty("plan",out var plan)) Recover(plan);
        if(row.TryGetProperty("plans",out var all))
            foreach(var item in all.EnumerateArray()) Recover(item);
    }

    private sealed record Chain(int Mask,int Last,RecipeStep[] Script,int Count,int Cost,bool Stable);
    private void Chains(string folder,string id,string[] labels,string options)
    {
        var config=options.Split(',').Select(int.Parse).ToArray();
        if(config.Length<3 || labels.Any(x=>goals[x].Tier!=1))
            throw new ArgumentException("Expected --chains=iterations,width,round[,depth] and a tier-I combination");
        int iterations=config[0],width=config[1],round=config[2],depth=config.Length>3 ? config[3] : 4;
        var spec=labels.Select(k=>goals[k]).ToArray();
        int size=labels.Length,all=(1<<size)-1;
        var potential=new RecoveryPotential?[size];
        var active=new List<Chain>();
        var returns=new List<Chain>[size];
        var finished=new List<Chain>();
        for(int j=0;j<size;j++)
        {
            var optionsHere=legs[labels[j]];
            var starts=optionsHere.OrderBy(l=>l.Salt).ThenByDescending(l=>l.Stable).ThenBy(l=>l.Score)
                .DistinctBy(l=>(l.Salt,l.Count,(int)(l.Steps[^1].ExpectedRemainingPathLength??0))).ToList();
            returns[j]=optionsHere.Where(l=>l.Closed!=null).Select(l=>new Chain(1<<j,j,l.Closed!,Quota(l.Closed!),Price(l.Closed!),l.Stable))
                .OrderBy(c=>c.Cost).ThenByDescending(c=>c.Stable).ThenBy(c=>c.Script.Length).DistinctBy(c=>c.Count).ToList();
            Console.WriteLine($"{id} {labels[j]} {starts.Count} starts, {returns[j].Count} returns");
            foreach(var l in starts.Take(width+1).Concat(starts.OrderBy(l=>l.Salt+l.Count*91).Take(2)).Distinct())
                active.Add(new Chain(1<<j,j,l.Steps,l.Count,l.Salt,l.Stable));
        }
        var circuits=new Dictionary<int,List<Chain>> { [0]=[new Chain(0,-1,[],0,0,true)] };
        List<Chain> Closed(int mask)
        {
            if(circuits.TryGetValue(mask,out var saved)) return saved;
            int i=0;
            while((mask&(1<<i))==0) i++;
            var partial=Closed(mask^(1<<i));
            var combined=from a in partial from b in returns[i]
                         where a.Count+b.Count<=SearchPolicy.MaxSkirts
                         select new Chain(mask,i,[..a.Script,..b.Script],a.Count+b.Count,a.Cost+b.Cost,a.Stable && b.Stable);
            return circuits[mask]=combined.OrderBy(x=>x.Cost).ThenByDescending(c=>c.Stable)
                .ThenBy(x=>x.Script.Length).DistinctBy(x=>x.Count).ToList();
        }
        void Complete(Chain c)
        {
            foreach(var a in Closed(all^c.Mask).Where(x=>x.Count+c.Count<=SearchPolicy.MaxSkirts).Take(2))
                finished.Add(new Chain(all,c.Last,[..a.Script,..c.Script],a.Count+c.Count,a.Cost+c.Cost,c.Stable && a.Stable));
        }
        foreach(var c in active) Complete(c);
        int attempts=0;
        for(int length=2;length<=Math.Min(depth,size) && active.Count>0;length++)
        {
            var next=new List<Chain>();
            for(int j=0;j<size;j++)
            {
                var dest=spec[j];
                if(returns[j].Count>0 && returns[j][0].Cost==0) continue;
                home=world.Physics.InstantRegeneration ? potential[j]??=new RecoveryPotential(world,dest.Target.Position,.075f,()=>false) : null;
                foreach(var c in active)
                {
                    if((c.Mask&(1<<j))!=0 || c.Count>SearchPolicy.MaxSkirts-1) continue;
                    var subset=spec.Where((_,i)=>(c.Mask&(1<<i))!=0).ToArray();
                    var req=Request(subset,c.Count);
                    float hp=0;
                    Polyline tail=Polyline.Empty;
                    var replay=RecipeReplay.Run(req,Plan(req,c.Script,c.Cost),simulator:sim,correctFinalPour:false,
                        onCollect:(h,t)=>{hp=h;tail=t.Length==1 ? t[0].Path : Polyline.Empty;});
                    if(!replay.Success || replay.MinimumHealth<SkirtClearance.Health) continue;
                    int mask=c.Mask|(1<<j);
                    int limit=finished.Select(x=>x.Cost).DefaultIfEmpty(15000).Min();
                    int cap=Math.Min(4600,limit-c.Cost);
                    if(cap<0) continue;
                    var mode=(round+attempts++)%5;
                    float bias=mode switch {0=>.001f,1=>.003f,2=>.009f,3=>.005f,_=>.002f};
                    var steps=Detour(c.Script,replay.Position,hp,tail,cap,dest,iterations,bias);
                    if(steps==null) continue;
                    int count=Quota(steps);
                    if(count>SearchPolicy.MaxSkirts) continue;
                    var r=Request(spec.Where((_,i)=>(mask&(1<<i))!=0).ToArray(),count);
                    if(!r.AcceptsSkirts(steps) || SolverRoutes.Replay(r,steps) is not {} actual) continue;
                    bool safe=c.Stable && Quick(r,actual);
                    if(!safe && steady) continue;
                    var chain=new Chain(mask,j,actual,count,Price(actual),safe);
                    next.Add(chain);
                    Complete(chain);
                }
            }
            active=next.GroupBy(x=>(x.Mask,x.Last)).SelectMany(g=>g.OrderBy(x=>x.Cost)
                .ThenByDescending(x=>x.Stable).DistinctBy(x=>(x.Count,(int)(x.Script[^1].ExpectedRemainingPathLength??0)))
                .Take(width)).ToList();
            Console.WriteLine($"{id} length {length} {attempts} attempts, {active.Count} retained, {finished.Count} finishes, best {finished.Select(x=>x.Cost).DefaultIfEmpty(-1).Min()}");
        }
        int best=int.MaxValue,robust=int.MaxValue,probes=0;
        foreach(var c in finished.OrderBy(x=>x.Cost).ThenByDescending(x=>x.Stable).DistinctBy(x=>(x.Count,x.Cost)))
        {
            if(c.Cost>=robust || !c.Stable && c.Cost>=best || ++probes>12) continue;
            var r=Request(spec,c.Count);
            if(!r.AcceptsSkirts(c.Script) || !r.Compound!.Matches(r,c.Script) ||
                SolverRoutes.Replay(r,c.Script) is not {} moves) continue;
            var proposal=Plan(r,moves,c.Cost);
            var clearance=new SkirtClearance(r,proposal);
            var result=RecipeReplay.Run(r,proposal,observe:clearance.Observe,correctFinalPour:false);
            if(!result.Success || !clearance.Meets(result.MinimumHealth)) continue;
            var verified=Plan(r,moves,c.Cost,result.MinimumHealth);
            var eval=JsonSerializer.SerializeToElement(Stress.Evaluate(r,verified,1,true,64));
            bool full=eval.GetProperty("robust").GetBoolean() && ReachabilitySearch.ToleratesDrift(r,verified,()=>false);
            if(!full && c.Cost>=best) continue;
            best=Math.Min(best,c.Cost);
            if(full) robust=c.Cost;
            int lower=r.SkirtFloor(1).Grains;
            if(c.Cost<lower) throw new InvalidDataException(id);
            var report=new {id,map,targets=labels,n=c.Count,salt=c.Cost,lower,full,plans=new[]{eval}};
            File.WriteAllBytes(Path.Combine(folder,$"{id}-{c.Count}-{c.Cost}.json"),JsonSerializer.SerializeToUtf8Bytes(report));
            Console.WriteLine($"{id} x{c.Count} {c.Cost} full={full}");
        }
    }
}
