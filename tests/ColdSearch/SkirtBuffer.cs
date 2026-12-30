using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using J=System.Text.Json.JsonElement;

// Offline local search for the near-record variant. No trial changes the
// requested quota. A failed fit is never evidence for a lower bound.
internal sealed partial class SkirtBuffer
{
    private sealed record Trial(RecipeStep[] Steps,int Cost,float Health,float Power,float Contact,int Focus)
    {
        internal bool Meets => Health>=SkirtClearance.Health && Power>=SkirtClearance.Power && Contact>=SkirtClearance.Contact;
        internal float Margin => Math.Min(Health/SkirtClearance.Health,
            Math.Min(Power/SkirtClearance.Power,Contact/SkirtClearance.Contact));
        internal double Loss => Cost + 15*Math.Max(0,1-Margin)-.15*Math.Clamp(Margin,0,4);
    }
    private readonly SearchRequest r;
    private readonly string[] targets;
    private readonly string map;
    private readonly BrewingSimulator sim;
    private readonly RecipeReplay.ReplayCache cache;
    private readonly Random random;
    private readonly int floor,cap;
    private readonly float unit;
    private readonly string moon,sun;
    private readonly EffectGoal end;
    private readonly int round;
    private int visits;
    private Trial? record,buffer,centered;
    private readonly HashSet<int> seen=new();
    private SkirtBuffer(SearchRequest request,EffectGoal[] spec,RecipeStep[] original,int round)
    {
        r=request;
        map=r.Snapshot.BaseId;
        this.round=round;
        targets=spec.Select(g=>g.Target.EffectId+":"+g.Tier).ToArray();
        end=r.Compound?.Find(original[^1].IngredientId) ?? spec[0];
        var world=r.World;
        sim=new BrewingSimulator(world.Map,world.Physics,allowVortex:true,useAtlas:false);
        cache=new RecipeReplay.ReplayCache(original.Length+2,null);
        unit=world.Salts.MoonDeltaDegrees;
        moon=world.Salts.MoonId;
        sun=world.Salts.SunId;
        floor=r.SkirtFloor(r.MaxTargetTier).Grains;
        cap=Price(original)+SkirtClearance.ExtraGrains;
        random=new Random(7937*round+cap*11+original.Length);
    }
    internal static void Run(string[] args)
    {
        if(args.Length<7) throw new ArgumentException("--skirt-buffer maps library output seconds jobs round [compound|single|unsafe|five] [stable] [joint|shield|trim] [dual] [fine] [extended]");
        var folder=Directory.CreateDirectory(args[3]).FullName;
        double seconds=double.Parse(args[4]);
        int jobs=int.Parse(args[5]),round=int.Parse(args[6]);
        bool singles=args.Contains("single"),compound=args.Contains("compound"),five=args.Contains("five");
        var batch=new List<Action>();
        foreach(var map in new[]{"Water","Oil","Wine"})
        {
            var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(args[1],map+".json"))).GetProperty("effects");
            var radii=effects.EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!,x=>x.GetProperty("radius").GetSingle());
            var source=WorldData.Load(args[1],map,radii.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
            var file=Path.Combine(args[2],map+".tsv");
            if(!File.Exists(file)) continue;
            var rows=File.ReadAllLines(file).Select(l=>l.Split('\t'))
                .GroupBy(a=>a[0].Substring(0,a[0].LastIndexOf('/')));
            foreach(var group in rows)
            {
                int n=int.Parse(group.Key.Split('/')[0]);
                var row=group.OrderBy(l=>int.Parse(l[0].Split('/')[2])).First();
                if(args.Contains("unsafe") && row[1]=="full") continue;
                if(args.Contains("stable")) row=group.Where(l=>l[1]=="full").MinBy(l=>int.Parse(l[0].Split('/')[2])) ?? row;
                string[] names=row[2].Split(',');
                if(singles && names.Length>1 || compound && names.Length==1 || five && names.Length!=5) continue;
                string filename=map+"-"+string.Join("+",names.Select(u=>u.Replace(":","")))+"-"+n;
                var path=Path.Combine(folder,filename);
                batch.Add(()=>{
                    var spec=names.Select(t=>{
                        var pair=t.Split(':');
                        return new EffectGoal(source.Snapshot.Targets.Single(g=>g.EffectId==pair[0]),int.Parse(pair[1]),
                            radii[pair[0]]+source.World.Physics.Radius);
                    }).ToArray();
                    var req=new SearchRequest(source.World,source.Snapshot,spec[0].Target,spec[0].Radius,Polyline.Empty,true,false,map,
                        allowRotationSalts:true,allowVortex:true,maxTargetTier:spec[0].Tier,safeOnly:true,
                        compound:names.Length==1?null:new CompoundSpec(spec),exactSkirts:n);
                    var entry=new SolverRoutes.Entry(row[0],row[1]=="full",names,row[3]);
                    if(entry.Resolve(req) is not {} seed || !req.AcceptsSkirts(seed) || Price(seed)!=int.Parse(row[0].Split('/')[2]))
                        throw new InvalidDataException(filename);
                    var fit=new SkirtBuffer(req,spec,seed,round);
                    if(args.Contains("trim")) fit.Trim(seed,path,seconds,args.Contains("stable"));
                    else if(args.Contains("shield")) fit.Shield(seed,path,seconds,args.Contains("extended") ? 256 : 64);
                    else fit.Explore(seed,path,seconds,args.Contains("stable"),args.Contains("joint"),args.Contains("dual"),args.Contains("fine"));
                });
            }
        }
        Parallel.ForEach(batch,new ParallelOptions{MaxDegreeOfParallelism=jobs},job=>job());
    }
    private static int Price(RecipeStep[] steps)=>steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
    private RecipePlan Plan(RecipeStep[] steps,int salt,float health=1) =>
        new RecipePlan(r.Snapshot.Sequence,r.Target.Id,steps,"",r.MaxTargetTier,health,saltGrains:salt,
            usesVortex:steps.Any(s=>s.Action is RecipeAction.Vortex or RecipeAction.VortexArc),
            goalTier:r.MaxTargetTier,rankBySalt:true);
    private static RecipeStep Edit(RecipeStep s,float? travel=null,float? grind=null,int? amount=null)=>
        new(s.IngredientId,s.Name,grind??s.GrindFraction,s.Instruction,s.ExpectedPosition,s.Action,s.ExpectedAngle,
            travel??s.TravelDistance,s.StirToEnd,s.MinimumGrind,s.IsTeleportation,amount??s.Amount,s.TargetHeat,
            s.ExpectedRemainingPathLength,s.GrindInterval,s.PositionTolerance,s.AdaptiveStir,s.QueueOnly);
    private Trial? Test(RecipeStep[] script,bool correct=true)
    {
        int price=Price(script);
        if(price>cap || price<floor && !correct) return null;
        int hpIndex=0,worst=0;
        float low=1,edge=1;
        var trial=Plan(script,price);
        var measure=new SkirtClearance(r,trial);
        var replay=RecipeReplay.RunObserved(r,trial,simulator:sim,correctFinalPour:false,cache:cache,
            onDamage:(i,hp)=>{ if(hp<low) { low=hp; hpIndex=i; } },
            observe:(i,p,a,h,t)=>{
                if(script[i].Action!=RecipeAction.Collect) return;
                measure.Observe(i,p,a,h,t);
                float gap=Math.Min(measure.PowerGap,measure.ContactGap*.2f);
                if(gap<edge) { worst=i; edge=gap; }
            });
        visits++;
        Trial? current=null;
        if(replay.Success)
        {
            if(price<floor) throw new InvalidDataException("lower bound violated");
            int focus=replay.MinimumHealth<.005f || replay.MinimumHealth<5*edge ? hpIndex : worst;
            current=new Trial(script,price,replay.MinimumHealth,measure.PowerGap,measure.ContactGap,focus);
            if(record==null || Better(current,record)) record=current;
            if(current.Meets && (buffer==null || Better(current,buffer))) buffer=current;
            if(current.Meets && current.Power>=.016f && (centered==null || Better(current,centered))) centered=current;
        }
        if(!correct || !replay.Success && (replay.Failure!="Collect" || replay.FailedAt!=script.Length) ||
            r.World.Physics.Offset.Length>1e-6f || unit<.001f || Math.Abs(unit+r.World.Salts.SunDeltaDegrees)>1e-6f)
            return current;
        int final=script.Length-1;
        int previous=0;
        while(final>0 && script[final-1].Action==RecipeAction.Salt)
        {
            var s=script[--final];
            previous+=s.IngredientId==moon ? s.Amount : -s.Amount;
            price-=s.Amount;
        }
        // A final turn changes neither position nor the earlier crossings.
        // Find the first integer dose in the requested tier, with and without
        // a small gap on both sides. Always replay the actual integer input.
        float delta=TierRules.DeltaAngle(replay.Angle-previous*unit,end.Target.Rotation);
        float distance=replay.Position.DistanceTo(end.Target.Position);
        var rules=r.World.Tiers;
        if(distance>end.Radius) return current;
        int last=int.MinValue;
        for(int attempt=0;attempt<2;attempt++)
        {
            float gap=attempt*SkirtClearance.Power;
            float lower=end.Tier switch {1=>float.NegativeInfinity,2=>rules.Middle+gap,_=>1+gap};
            float upper=end.Tier switch {1=>rules.Middle-gap,2=>1-gap,_=>float.PositiveInfinity};
            bool Fits(int dose)
            {
                float angle=Math.Abs(TierRules.DeltaAngle(dose*unit,delta));
                float power=rules.RawPower(distance,angle);
                return power>=lower && power<upper;
            }
            int sign=delta>=0 ? 1 : -1;
            int max=(int)MathF.Round(Math.Abs(delta)/unit);
            if(rules.RawPower(distance,delta)>=upper)
            {
                sign=-sign;
                max=(int)MathF.Round((180-Math.Abs(delta))/unit);
            }
            max=Math.Min(max,cap-price);
            int answer=-1;
            if(Fits(0)) answer=0;
            else if(max>0)
            {
                int lo=0,hi=max;
                while(lo+1<hi)
                {
                    int m=(lo+hi)/2;
                    float power=rules.RawPower(distance,TierRules.DeltaAngle(sign*m*unit,delta));
                    if(sign*delta>0 ? power>=lower : power<upper) hi=m; else lo=m;
                }
                if(Fits(sign*hi)) answer=hi;
            }
            if(answer<0 || answer*sign==last || price+answer<floor) continue;
            int signed=last=answer*sign;
            if(signed==previous && price+answer==trial.SaltGrains) continue;
            var steps=new RecipeStep[final+(signed==0 ? 1 : 2)];
            Array.Copy(script,steps,final);
            if(signed!=0) steps[final]=new RecipeStep(signed>0?moon:sun,"",0,"",null,RecipeAction.Salt,amount:answer);
            steps[^1]=script[^1];
            var adjusted=Test(steps,false);
            if(adjusted!=null && (current==null || adjusted.Loss<current.Loss)) current=adjusted;
        }
        return current;
    }
    private static bool Better(Trial trial,Trial old) =>
        trial.Cost<old.Cost || trial.Cost==old.Cost && trial.Margin>old.Margin;
    private void Explore(RecipeStep[] seed,string path,double seconds,bool stable,bool joint,bool dual,bool fine)
    {
        var watch=Stopwatch.StartNew();
        var start=Test(seed) ?? throw new InvalidDataException(path);
        int original=Price(seed);
        int iteration=0;
        var pool=new List<Trial>{start};
        var frontier=new List<Trial>();
        var screened=new List<Trial>();
        // A nominal record may already depend on an unreliable early
        // crossing. Continue refining from earlier screened controls too.
        void Offer(Trial? candidate)
        {
            if(!dual || candidate==null || !candidate.Meets || candidate.Cost>=original ||
                candidate.Health<=ReachabilitySearch.HealthReserve(r.World.Physics)) return;
            if(screened.Count>0 && !Better(candidate,screened[^1])) return;
            if(Screen(candidate,true).Failed==0) screened.Add(candidate);
        }
        if(joint) RefineCaptures(seed,()=>watch.Elapsed.TotalSeconds>=seconds*.55);
        if(buffer!=null) frontier.Add(buffer);
        Offer(buffer);
        while(watch.Elapsed.TotalSeconds<seconds && !(buffer?.Cost==floor && buffer.Margin>=1.15f) &&
             (original!=0 || buffer==null))
        {
            int pass=iteration++;
            var root=(pass%6) switch
            {
                0=>start,
                1=>record!,
                2=>buffer??record!,
                3 or 4 when dual=>screened.Count==0 ? start : screened[^1],
                _=>pool[random.Next(pool.Count)]
            };
            var old=root.Steps;
            int end=pass%5==0 ? old.Length-1 : root.Focus;
            if(end==0) end=old.Length-1;
            int left=Math.Max(0,end-(pass%3==0?old.Length:pass%3==1?6:18));
            int index=random.Next(left,end+1);
            var next=(RecipeStep[])old.Clone();
            bool changed=false;
            int count=pass%7<4 ? 1 : pass%7<6 ? 2 : 3;
            for(int j=0;j<count;j++)
            {
                if(j>0) index=random.Next(Math.Max(0,index-6),Math.Min(old.Length,index+7));
                var item=next[index];
                int sign=random.Next(2)*2-1;
                // A small shift can move the bottle across a sharp minimum
                // without changing which side of a tier boundary it hits.
                float scale=fine && pass%4!=0 ? (float)Math.Pow(10,-5.3+random.NextDouble()*3.3) :
                    (float)Math.Pow(10,-3+random.NextDouble()*2.74);
                if(item.Action==RecipeAction.Salt)
                {
                    int delta=Math.Max(1,(int)Math.Round(item.Amount*Math.Pow(random.NextDouble(),4)*.42));
                    if(pass%3==0 || fine) delta=random.Next(1,4);
                    int amount=item.Amount<=1 ? 2 : Math.Max(1,item.Amount-delta);
                    if(j==0 && pass%6==1) amount=item.Amount+random.Next(1,3);
                    int diff=amount-item.Amount;
                    if(pass%3!=1)
                    {
                        for(int z=index+1;z<next.Length;z++)
                        {
                            if(next[z].Action!=RecipeAction.Salt) continue;
                            var second=next[z];
                            int b=second.Amount+(item.IngredientId==second.IngredientId ? -diff : diff);
                            if(b>0) next[z]=Edit(second,amount:b);
                            break;
                        }
                    }
                    next[index]=Edit(item,amount:amount);
                    changed=true;
                }
                if(item.Action==RecipeAction.Ingredient)
                {
                    next[index]=Edit(item,grind:Math.Clamp(item.GrindFraction+sign*scale*.048f,0,1));
                    changed=true;
                }
                if(item.Action is RecipeAction.Stir or RecipeAction.Pour or RecipeAction.VortexArc &&
                    !item.StirToEnd && !item.AdaptiveStir && item.TravelDistance>0)
                {
                    var d=sign*scale;
                    if(item.TravelDistance+d<.002f) continue;
                    next[index]=Edit(item,travel:item.TravelDistance+d);
                    changed=true;
                    if(item.Action==RecipeAction.Stir && random.Next(3)!=0)
                    {
                        for(int z=index+1;z<next.Length;z++)
                        {
                            if(next[z].Action==RecipeAction.Ingredient) break;
                            if(next[z].Action!=RecipeAction.Stir) continue;
                            var stop=next[z];
                            if(!stop.StirToEnd && stop.TravelDistance-d>.002f)
                                next[z]=Edit(stop,travel:stop.TravelDistance-d);
                            break;
                        }
                    }
                }
            }
            if(!changed) continue;
            int hash=17;
            foreach(var s in next)
            {
                hash=unchecked((hash*31+s.Amount)*31+s.GrindFraction.GetHashCode());
                hash=unchecked(hash*31+s.TravelDistance.GetHashCode());
            }
            if(!seen.Add(hash)) continue;
            var prev=buffer;
            if(joint && iteration%47==0 && (buffer==null || record!.Cost<buffer.Cost))
                Recenter(next,2,()=>watch.Elapsed.TotalSeconds>=seconds);
            var t=Test(next);
            if(dual && pass%6 is 0 or 3 or 4) Offer(t);
            if(buffer!=prev && buffer!=null) frontier.Add(buffer);
            if(t==null || t.Loss>pool[0].Loss+5) continue;
            pool.Add(t);
            pool.Sort((a,b)=>a.Loss.CompareTo(b.Loss));
            if(pool.Count>12) pool.RemoveAt(12);
        }
        var minima=new[]{record,buffer}.OfType<Trial>().Distinct();
        // Check more than the five latest records. They can share the
        // same weak prefix. Spread checks over the improving sequence.
        var probes=screened.AsEnumerable().Reverse().DistinctBy(t=>t.Cost).ToArray();
        var attempts=dual ? minima.Concat(probes.Take(3)).Concat(
            Enumerable.Range(1,6).Select(i=>probes.Skip((probes.Length-1)*i/6).FirstOrDefault())
                .OfType<Trial>()).Distinct() :
            stable ? frontier.AsEnumerable().Reverse().Take(5) : minima;
        var emitted=new HashSet<int>();
        bool savedRobust=false;
        foreach(var candidate in attempts.OrderBy(x=>x.Cost).ThenByDescending(x=>x.Margin))
        {
            bool primary=dual && minima.Contains(candidate);
            if(!primary && savedRobust) continue;
            if(candidate.Cost>cap || !dual && emitted.Contains(candidate.Cost) ||
                candidate.Cost>=original && !candidate.Meets ||
                !r.AcceptsSkirts(candidate.Steps) || SolverRoutes.Replay(r,candidate.Steps) is not {} replay) continue;
            var ready=Plan(replay,candidate.Cost,candidate.Health);
            bool requireRobust=dual ? !primary : stable;
            bool drift=(!stable && !dual) || ReachabilitySearch.ToleratesDrift(r,ready,()=>false);
            if(requireRobust && !drift) continue;
            var eval=JsonSerializer.SerializeToElement(Stress.Evaluate(r,ready,r.MaxTargetTier,true,64));
            bool robust=drift && eval.GetProperty("robust").GetBoolean();
            if(!eval.GetProperty("Success").GetBoolean() || requireRobust && !robust) continue;
            int n=r.ExactSkirts,salt=candidate.Cost;
            bool margin=eval.GetProperty("margin").GetBoolean();
            object result=targets.Length>1 ?
                new {map,n,targets,salt,lower=floor,margin,original,visits,plans=new[]{eval}} :
                new {map,count=n,effect=end.Target.EffectId,salt,lower=floor,margin,original,visits,plan=eval};
            File.WriteAllBytes(path+"-"+salt+".json",JsonSerializer.SerializeToUtf8Bytes(result));
            emitted.Add(salt);
            if(dual) savedRobust|=robust;
            else if(stable) break;
        }
        Console.WriteLine($"{Path.GetFileName(path)} {original}->{record?.Cost} margin={buffer?.Cost} emitted={string.Join(',',emitted)} in {visits}");
    }
}
