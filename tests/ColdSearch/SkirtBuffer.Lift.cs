using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using J=System.Text.Json.JsonElement;

internal sealed partial class SkirtBuffer
{
    // A tier-I arrival that has already crossed the hard part of the map
    // can also be useful for tier III. Recover commands, never copy the
    // original tier, proof, or safety result.
    internal static void Lift(string[] args)
    {
        if(args.Length<9) throw new ArgumentException("--skirt-lift maps out map jobs seconds round effect:limit,... dirs...");
        string map=args[3];
        int jobs=int.Parse(args[4]),round=int.Parse(args[6]);
        double seconds=double.Parse(args[5]);
        var limits=args[7].Split(',').Select(a=>a.Split(':')).ToDictionary(x=>x[0],x=>int.Parse(x[1]));
        var folder=Directory.CreateDirectory(args[2]).FullName;
        var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(args[1],map+".json"))).GetProperty("effects");
        var radii=effects.EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!,x=>x.GetProperty("radius").GetSingle());
        var source=WorldData.Load(args[1],map,radii.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
        var world=source.World;
        var list=new Dictionary<string,List<(RecipeStep[] steps,int cost,bool safe,float spread)>>();
        foreach(string key in limits.Keys) list[key]=new();
        foreach(var file in args.Skip(8).SelectMany(d=>Directory.GetFiles(d,map+"-*.json",SearchOption.AllDirectories)).Order())
        {
            var data=JsonSerializer.Deserialize<J>(File.ReadAllBytes(file));
            if(!data.TryGetProperty("effect",out var id) || !list.TryGetValue(id.GetString()!,out var group) ||
                !data.TryGetProperty("plan",out var plan)) continue;
            var steps=plan.GetProperty("steps").EnumerateArray().Select(SkirtCircuits.Parse).ToArray();
            if(steps.Length==0 || steps[^1].Action!=RecipeAction.Collect) continue;
            float spread=plan.TryGetProperty("maxShift",out var shift) ? shift.GetSingle() : 1;
            group.Add((steps,Price(steps),plan.GetProperty("robust").GetBoolean(),spread));
        }
        Parallel.ForEach(limits,new ParallelOptions {MaxDegreeOfParallelism=jobs},entry=>{
            string effect=entry.Key;
            var goal=new EffectGoal(source.Snapshot.Targets.Single(t=>t.EffectId==effect),3,radii[effect]+world.Physics.Radius);
            var timer=Stopwatch.StartNew();
            bool Stop()=> timer.Elapsed.TotalSeconds>=seconds;
            int ceiling=entry.Value,record=ceiling,candidates=0,seen=0;
            var random=new Random(round*83497+limits.Keys.ToList().IndexOf(effect));
            var ordered=list[effect].OrderBy(x=>x.cost+(x.safe ? 0 : 75)+Math.Min(x.spread,.5f)*900)
                .ThenBy(x=>x.steps.Length)
                .DistinctBy(x=>(x.cost,x.steps.Length,(int)((x.steps[^1].ExpectedRemainingPathLength??0)*5)))
                .ToArray();
            Console.WriteLine($"{map} {effect} lift {ordered.Length} approaches");
            for(int pass=0;pass<5 && !Stop() && ceiling>0;pass++)
            foreach(var item in ordered)
            {
                if(Stop()) break;
                if(item.cost>=ceiling) continue;
                int count=item.steps.Count(s=>s.Action==RecipeAction.Ingredient);
                var req=new SearchRequest(world,source.Snapshot,goal.Target,goal.Radius,Polyline.Empty,true,false,effect,
                    allowRotationSalts:true,allowVortex:true,maxTargetTier:3,safeOnly:true,exactSkirts:count);
                var initial=item.steps.SkipLast(1).ToList();
                float turn=TierRules.DeltaAngle(item.steps[^1].ExpectedAngle,goal.Target.Rotation);
                int rotation=(int)Math.Round(turn/world.Salts.MoonDeltaDegrees);
                if(item.cost+Math.Max(0,Math.Abs(rotation)-35)>=ceiling) continue;
                if(rotation!=0) initial.Add(new RecipeStep(rotation>0 ? world.Salts.MoonId : world.Salts.SunId,
                    "",0,"",null,RecipeAction.Salt,amount:Math.Abs(rotation)));
                initial.Add(new RecipeStep("effect:"+effect,"",0,"",goal.Target.Position,RecipeAction.Collect,amount:3));
                var script=initial.ToArray();
                var fit=new SkirtBuffer(req,[goal],script,round);
                var last=Array.FindLastIndex(script,s=>s.Action==RecipeAction.Stir);
                var pour=new RecipeStep("base:"+map,"",0,"",new Point2(1,0),RecipeAction.Pour,travelDistance:.12f);
                for(int probe=0;probe<(pass==0 ? 5 : 9) && !Stop();probe++)
                {
                    var guess=script.ToList();
                    if(probe>0 || pass>0)
                    {
                        if(last>=0 && (probe%3!=0 || pass>0))
                        {
                            float delta=probe==1 && pass==0 ? -.7f : (float)(random.NextDouble()*2.8-1.5);
                            if(guess[last].StirToEnd) delta=-Math.Abs(delta);
                            float d=guess[last].TravelDistance+delta;
                            if(d>.01f) guess[last]=new RecipeStep(SearchPolicy.PhantomSkirtId,"",0,"",null,
                                RecipeAction.Stir,travelDistance:d,stirToEnd:false);
                        }
                        if(probe%3!=1)
                            guess.Insert(guess.Count-1-(rotation!=0 ? 1 : 0),Edit(pour,travel:(float)(random.NextDouble()*1.35+.015f)));
                    }
                    fit.Recenter(guess.ToArray(),11,Stop,true);
                    if(fit.centered!=null) break;
                }
                seen++;
                foreach(var trial in new[]{fit.buffer,fit.centered}.OfType<Trial>().Distinct())
                {
                    int salt=trial.Cost;
                    if(!trial.Meets || salt>=ceiling || !req.AcceptsSkirts(trial.Steps) ||
                        SolverRoutes.Replay(req,trial.Steps) is not {} rebound) continue;
                    var plan=fit.Plan(rebound,salt,trial.Health);
                    candidates++;
                    bool full=ReachabilitySearch.ToleratesDrift(req,plan,Stop,fit.sim);
                    if(!full && salt>=record) continue;
                    var eval=JsonSerializer.SerializeToElement(Stress.Evaluate(req,plan,3,true,64));
                    full&=eval.GetProperty("robust").GetBoolean();
                    if(!eval.GetProperty("margin").GetBoolean() || !full && salt>=record) continue;
                    if(full) ceiling=salt;
                    record=Math.Min(record,salt);
                    if(salt<fit.floor) throw new InvalidDataException(effect);
                    var report=new {map,effect,count,salt,lower=fit.floor,tier=3,full,plan=eval};
                    File.WriteAllBytes(Path.Combine(folder,$"{map}-{effect}-{count}-{salt}.json"),JsonSerializer.SerializeToUtf8Bytes(report));
                    Console.WriteLine($"{map} {effect} x{count} {salt} full={full}");
                    if(!full || fit.buffer==null || salt<=fit.buffer.Cost+1 || trial.Steps.Length<2 ||
                        trial.Steps[^2].Action!=RecipeAction.Salt) continue;
                    int index=trial.Steps.Length-2;
                    int hi=trial.Steps[index].Amount,lo=Math.Max(0,hi-(salt-fit.buffer.Cost));
                    int fixedPrice=salt-hi;
                    while(hi>lo+1 && !Stop())
                    {
                        int mid=(lo+hi)/2;
                        var cheaper=(RecipeStep[])trial.Steps.Clone();
                        cheaper[index]=Edit(cheaper[index],amount:mid);
                        var t=fit.Test(cheaper,false);
                        if(t==null || !t.Meets || SolverRoutes.Replay(req,cheaper) is not {} bound)
                        { lo=mid; continue; }
                        var test=fit.Plan(bound,t.Cost,t.Health);
                        if(!ReachabilitySearch.ToleratesDrift(req,test,Stop,fit.sim)) {lo=mid;continue;}
                        var checkedScore=JsonSerializer.SerializeToElement(Stress.Evaluate(req,test,3,true,64));
                        if(!checkedScore.GetProperty("robust").GetBoolean() || !checkedScore.GetProperty("margin").GetBoolean())
                        {lo=mid;continue;}
                        hi=mid;
                        ceiling=fixedPrice+mid;
                        record=Math.Min(record,ceiling);
                        var best=new {map,effect,count,salt=ceiling,lower=fit.floor,tier=3,full=true,plan=checkedScore};
                        File.WriteAllBytes(Path.Combine(folder,$"{map}-{effect}-{count}-{ceiling}.json"),JsonSerializer.SerializeToUtf8Bytes(best));
                        Console.WriteLine($"{map} {effect} x{count} {ceiling} full=True");
                    }
                }
            }
            Console.WriteLine($"{map} {effect} fit {candidates}/{seen}, best {record} robust {ceiling}, {timer.Elapsed.TotalSeconds:F1}s");
        });
    }
}
