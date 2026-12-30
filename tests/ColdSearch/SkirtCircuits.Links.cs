using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using J=System.Text.Json.JsonElement;

internal sealed partial class SkirtCircuits
{
    // Resume the ordinary tour planner at a real intermediate state. Keep
    // all pending curves and held tilt. The resulting proposal is accepted
    // only by replaying the whole bottle again from an empty pot.
    private sealed record Opening(string[] Effects,RecipeStep[] Steps,int Count,int Cost,bool Stable);
    private sealed record LinkJob(string Id,string[] Targets,Opening Prefix,int More,int Pass);
    private static int Price(RecipeStep[] script) => script.Where(x=>x.Action==RecipeAction.Salt).Sum(x=>x.Amount);
    private static int Quota(RecipeStep[] script) => script.Count(x=>x.Action==RecipeAction.Ingredient);

    private IEnumerable<Opening> Openings(string[] targets)
    {
        var used=new HashSet<string>();
        foreach(bool safe in new[]{true,false})
        foreach(int budget in new[]{0,160,730,1550,-1})
        foreach(var first in targets)
        {
            var hits=legs[first].Where(l=>!safe || l.Stable);
            var selected=hits.OrderBy(l=>l.Salt).ThenBy(l=>l.Score).ThenBy(l=>l.Count).Take(1)
                .Concat(hits.OrderBy(l=>l.Count*135+l.Salt).Take(1));
            foreach(var head in selected)
            {
                var resets=targets.Where(s=>s!=first)
                    .Select(s=>(name:s,leg:legs[s].Where(l=>l.Closed!=null && (!safe || l.Stable))
                        .OrderBy(l=>Price(l.Closed!)).ThenBy(l=>l.Score).Select(l=>l.Closed).FirstOrDefault()))
                    .Where(x=>x.leg!=null && Price(x.leg)<=budget)
                    .OrderBy(x=>Price(x.leg!)).Take(targets.Length-2).ToArray();
                var prefix=resets.Select(x=>x.name).Append(first).ToArray();
                var list=resets.SelectMany(x=>x.leg!).Concat(head.Steps).ToArray();
                if(Quota(list)>SearchPolicy.MaxSkirts-1) continue;
                var hash=string.Join("+",prefix)+"/"+Quota(list)+"/"+Price(list)+"/"+list.Length;
                if(used.Add(hash)) yield return new Opening(prefix,list,Quota(list),Price(list),safe);
            }
        }
    }
    private void SearchLinks(string folder,(string id,string[] goals)[] cases,string option)
    {
        var settings=option.Split(',').Select(int.Parse).ToArray();
        if(settings.Length!=4 || settings[0]<1 || settings[1]<1 || settings[2]<1)
            throw new ArgumentException("--links=seconds,workers,attempts,round");
        var (seconds,jobs,attempts,round)=(settings[0],settings[1],settings[2],settings[3]);
        var work=new List<LinkJob>();
        foreach(var c in cases)
        {
            var offers=Openings(c.goals).ToList();
            if(offers.Count==0) continue;
            var queue=offers.GroupBy(o=>o.Effects.Last()).SelectMany(g=>g.OrderBy(x=>x.Cost+
                550*(c.goals.Length-x.Effects.Length)).Select((x,i)=>(offer:x,index:i)))
                .OrderBy(t=>t.index).ThenBy(t=>t.offer.Cost).Select(t=>t.offer).ToArray();
            for(int attempt=0;attempt<attempts;attempt++)
            {
                int pass=attempt+round*attempts;
                var h=queue[pass%queue.Length];
                int left=c.goals.Length-h.Effects.Length;
                int extra=(pass/queue.Length+round+attempt)%4;
                int n=map switch
                {
                    "Water"=>left*2+extra,
                    "Oil"=>left+1+extra,
                    _=>Math.Max(1,left-1)+extra
                };
                if(h.Count+n<=SearchPolicy.MaxSkirts)
                    work.Add(new LinkJob(c.id,c.goals,h,n,pass));
            }
        }
        var lowest=cases.ToDictionary(c=>c.id,c=>int.MaxValue);
        var robust=cases.ToDictionary(c=>c.id,c=>int.MaxValue);
        Parallel.ForEach(work.OrderBy(job=>job.Pass),new ParallelOptions{MaxDegreeOfParallelism=jobs},job=>
        {
            var (id,targets,prefix,more,pass)=job;
            var subset=prefix.Effects.Select(s=>goals[s]).ToArray();
            var first=Request(subset,prefix.Count);
            PendingSegment[] pending=[];
            float health=0;
            var replay=RecipeReplay.Run(first,Plan(first,prefix.Steps,prefix.Cost),
                correctFinalPour:false,onCollect:(hp,paths)=>{health=hp;pending=paths;});
            if(!replay.Success || replay.MinimumHealth<SkirtClearance.Health || pending.Length>1) return;
            var full=targets.Select(s=>goals[s]).ToArray();
            int n=prefix.Count+more;
            var before=source.Snapshot;
            var spent=prefix.Steps.Where(s=>s.Action is RecipeAction.Salt or RecipeAction.Ingredient)
                .GroupBy(s=>s.IngredientId).ToDictionary(g=>g.Key,g=>g.Sum(s=>s.Amount));
            InventoryEntry Entry(InventoryEntry e,int count)=>new InventoryEntry(e.Id,e.Name,e.Category,count,e.IsIngredient,
                e.BasePrice,priceKnown:true);
            var used=before.Inventory.Where(e=>spent.ContainsKey(e.Id)).Select(e=>Entry(e,spent[e.Id])).ToArray();
            var stock=before.Inventory.Select(e=>Entry(e,e.Count-spent.GetValueOrDefault(e.Id))).Where(e=>e.Count>0).ToArray();
            var tail=pending.Length==1 ? pending[0].Path : Polyline.Empty;
            var pot=new BrewSnapshot(replay.Position,replay.Angle,health,0,tail.Points.Count,subset[^1].Target.EffectId,
                subset[^1].Tier,"",0,used,subset.SelectMany(g=>Enumerable.Repeat(g.Target.EffectId,g.Tier)));
            var state=new GameSnapshot(before.Sequence,before.Availability,"",map,map,null,pot,stock,before.Targets);
            var req=new SearchRequest(world,state,full[0].Target,full[0].Radius,tail,true,false,id,
                allowRotationSalts:true,allowVortex:true,pendingSegments:pending,maxTargetTier:full[0].Tier,
                compound:new CompoundSpec(full),safeOnly:steady,exactSkirts:n);
            if(req.SkirtViolation!=null || req.RemainingSkirts!=more)
                throw new InvalidDataException(id+" "+req.SkirtViolation);
            var options=new SearchOptions(seconds,64,more,memoryMiB:384,workers:1);
            var frontier=new CompoundPlanner.Frontier {Round=pass};
            var result=CompoundPlanner.Run(req,options,default,null,0,frontier);
            Console.WriteLine($"{id} {pass} at {prefix.Effects[^1]} {prefix.Count}+{more} skirts, {result.Candidates.Count} continuations");
            foreach(var trial in result.Candidates)
            {
                var commands=prefix.Steps.Concat(trial.Plan.Steps).ToArray();
                int salt=Price(commands);
                lock(lowest) if(robust[id]<=salt || !prefix.Stable && lowest[id]<=salt) continue;
                var r=Request(full,n);
                if(!r.AcceptsSkirts(commands) || !r.Compound!.Matches(r,commands) ||
                    SolverRoutes.Replay(r,commands) is not {} rebound) continue;
                var start=RecipeReplay.Run(r,Plan(r,rebound,salt),correctFinalPour:false);
                if(!start.Success || start.MinimumHealth<SkirtClearance.Health) continue;
                var verified=Plan(r,rebound,salt,start.MinimumHealth);
                var eval=JsonSerializer.SerializeToElement(Stress.Evaluate(r,verified,full[0].Tier,true,64));
                bool safe=eval.GetProperty("robust").GetBoolean() && ReachabilitySearch.ToleratesDrift(r,verified,()=>false);
                lock(lowest)
                {
                    if(!safe && lowest[id]<=salt || robust[id]<=salt) continue;
                    if(safe) robust[id]=salt;
                    lowest[id]=Math.Min(lowest[id],salt);
                }
                int lower=r.SkirtFloor(full[0].Tier).Grains;
                if(salt<lower) throw new InvalidDataException(id);
                var report=new {id,map,targets,n,salt,lower,full=safe,plans=new[]{eval}};
                File.WriteAllBytes(Path.Combine(folder,$"{id}-{n}-{salt}-{pass}.json"),JsonSerializer.SerializeToUtf8Bytes(report));
                Console.WriteLine($"{id} x{n} {salt}/{lower} full={safe}");
            }
        });
    }
}
