using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

internal sealed partial class SkirtCircuits
{
    // A good way back from a single effect can lower several five-effect
    // recipes. Verify the reset by appending a second, independently solved
    // effect. Each future use is replayed again as a whole bottle.
    private void FindExcursions(string folder,string options)
    {
        var fields=options.Split(',');
        int trials=int.Parse(fields[0]),picks=int.Parse(fields[1]),round=int.Parse(fields[2]);
        if(world.Physics.InstantRegeneration) home=new RecoveryPotential(world,world.BasePosition,.056f,()=>false);
        var witnesses=legs.SelectMany(row=>row.Value.Where(l=>l.Stable && l.Salt==0 && goals[row.Key].Tier==1)
            .OrderBy(l=>l.Steps.Length).ThenBy(l=>l.Count).Take(1).Select(l=>(key:row.Key,leg:l)))
            .OrderBy(x=>x.leg.Steps.Length).ToList();
        foreach(string effect in fields.Skip(3))
        {
            string key=effect.Contains(':') ? effect : effect+":1";
            if(!goals.TryGetValue(key,out var goal)) continue;
            var witness=witnesses.FirstOrDefault(x=>goals[x.key].Target.EffectId!=goal.Target.EffectId);
            if(witness.key==null) throw new InvalidDataException($"No verified witness for {key}");
            var tailGoal=goals[witness.key];
            var all=legs[key].OrderBy(l=>l.Salt).ThenByDescending(l=>l.Stable).ThenBy(l=>l.Steps.Length)
                .DistinctBy(l=>(l.Count,l.Salt,(int)(l.Steps[^1].ExpectedRemainingPathLength??0),
                    (int)(l.Steps[^1].ExpectedAngle/7),
                    goal.Tier==2 ? (int)((l.Steps[^1].ExpectedPosition?.DistanceTo(goal.Target.Position)??0)*30) : 0)).ToList();
            // Starts that land at the same spot may have different returns.
            // Compute the ceiling before deduplicating one-way approaches.
            int ceiling=legs[key].Where(l=>l.Stable && l.Closed!=null).Select(l=>Price(l.Closed!)).DefaultIfEmpty(5000).Min();
            int record=ceiling;
            var choices=all.Take(Math.Max(10,picks/5)).Concat(all.OrderBy(l=>l.Salt+l.Count*75).Take(5)).Distinct().ToArray();
            Console.WriteLine($"{map} {key} {choices.Length} starts, best return {ceiling}");
            if(choices.Length==0) continue;
            for(int pass=0;pass<picks;pass++)
            {
                int index=(pass+round)%choices.Length;
                var leg=choices[index];
                if(leg.Salt>=ceiling) continue;
                var req=Request([goal],leg.Count);
                if(SolverRoutes.Replay(req,leg.Steps) is not {} rebound) continue;
                float hp=0;
                Polyline tail=Polyline.Empty;
                var initial=RecipeReplay.Run(req,Plan(req,rebound,leg.Salt),simulator:sim,correctFinalPour:false,
                    onCollect:(life,left)=>{hp=life;if(left.Length==1) tail=left[0].Path;});
                if(!initial.Success || initial.MinimumHealth<SkirtClearance.Health) continue;
                int mode=(pass+round*3+pass/choices.Length)%8;
                int cap=Math.Min(ceiling-leg.Salt-1,mode switch
                    {0=>0,1=>90,2=>220,3=>430,4=>625,5=>910,6=>1330,_=>2350});
                float bias=mode switch {0 or 1 or 2=>.03f,3=>.012f,4=>.008f,5=>.005f,6=>.003f,_=>.0016f};
                float floor=((pass+round)%5) switch {0=>.01f,1=>.022f,2=>.048f,3=>.084f,_=>.123f};
                var reset=Detour(rebound,initial.Position,hp,tail,cap,null,trials,bias,floor);
                if(reset==null) continue;
                int subtotal=Price(reset),count=Quota(reset);
                if(subtotal>=record && !leg.Stable || count+witness.leg.Count>SearchPolicy.MaxSkirts) continue;
                var script=reset.Concat(witness.leg.Steps).ToArray();
                var test=Request([goal,tailGoal],count+witness.leg.Count);
                if(!test.AcceptsSkirts(script) || SolverRoutes.Replay(test,script) is not {} moves) continue;
                var plan=Plan(test,moves,subtotal);
                var clearance=new SkirtClearance(test,plan);
                var result=RecipeReplay.Run(test,plan,observe:clearance.Observe,correctFinalPour:false);
                if(!result.Success || !clearance.Meets(result.MinimumHealth)) continue;
                var final=Plan(test,moves,subtotal,result.MinimumHealth);
                bool safe=ReachabilitySearch.ToleratesDrift(test,final,()=>false,sim);
                if(!safe && (steady || subtotal>=record)) continue;
                var eval=JsonSerializer.SerializeToElement(Stress.Evaluate(test,final,goal.Tier,true,64));
                safe&=eval.GetProperty("robust").GetBoolean();
                if(!safe && (steady || subtotal>=record)) continue;
                record=Math.Min(record,subtotal);
                if(safe) ceiling=subtotal;
                var data=new {map,full=safe,plans=new[]{eval}};
                File.WriteAllBytes(Path.Combine(folder,$"{map}-{key.Replace(":","")}-{count}-{subtotal}.json"),
                    JsonSerializer.SerializeToUtf8Bytes(data));
                Console.WriteLine($"{key} {pass} x{count} {leg.Salt}+{subtotal-leg.Salt}={subtotal} full={safe}");
            }
        }
    }
}
