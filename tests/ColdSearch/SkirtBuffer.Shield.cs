using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal sealed partial class SkirtBuffer
{
    private sealed record RobustFit(Trial Trial,double Score,int Index,int Failed);

    // The screen used for steering is deliberately small. Passing these
    // probes never substitutes for the full independent validation below.
    private RobustFit Screen(Trial trial,bool mixed=false)
    {
        var steps=trial.Steps;
        var grinds=steps.Select(s=>s.GrindFraction).ToArray();
        var set=Enumerable.Range(0,steps.Length).Where(i=>steps[i].Action==RecipeAction.Ingredient).ToArray();
        int failed=0,index=trial.Focus,earliest=steps.Length;
        float low=trial.Health;
        double shift=0,miss=0;
        var reserve=ReachabilitySearch.HealthReserve(r.World.Physics);
        var plan=Plan(steps,trial.Cost,low);
        for(int pass=0;pass<(mixed ? 20 : 12);pass++)
        {
            int hz=(pass%5) switch {0=>30,1=>60,2=>144,3=>165,_=>240};
            float phase=((pass*17)%13)/13f;
            var engine=pass<2 ? sim : pass==10 && r.World.Physics.InstantRegeneration ?
                sim.WithBoneMargin(hz,phase,.004f) :
                pass%2==1 ? sim.WithRenderCadence(hz,phase) : sim.WithSpoonFrames(hz,phase);
            var samplePlan=plan;
            if(pass>=12)
            {
                // Aim the next edit at the first joint failure rather
                // than the least healthy nominal crossing. Perturb spoon,
                // pour and grind together, separately from Stress's RNG.
                var noise=new Random(14119+pass*89);
                var variant=steps.ToArray();
                for(int i=0;i<variant.Length;i++)
                {
                    var item=steps[i];
                    if(item.Action is RecipeAction.Pour or RecipeAction.VortexArc ||
                        item.Action==RecipeAction.Stir && !item.StirToEnd && !item.AdaptiveStir)
                        variant[i]=Edit(item,travel:Math.Max(0,item.TravelDistance+.0005f*(noise.NextSingle()*2-1)));
                }
                samplePlan=Plan(variant,trial.Cost,trial.Health);
            }
            foreach(int j in set)
            {
                float offset=pass==0 ? .0001f : pass==1 ? -.0001f : pass<6 ? 0 :
                    ((j*73+pass*179)%97-48)*.000002f;
                grinds[j]=Math.Clamp(steps[j].GrindFraction+offset,0,1);
            }
            int worst=0;
            float local=1;
            var sample=RecipeReplay.RunObserved(r,samplePlan,grinds,simulator:engine,correctFinalPour:false,
                onDamage:(i,h)=>{if(h<local){local=h;worst=i;}},
                pulseDelta:pass<2 ? null : (_,_)=>1f/hz,
                pulseTiming:pass%3==0 ? PulseTiming.AfterCooling : PulseTiming.WithCooling);
            low=Math.Min(low,sample.MinimumHealth);
            if(sample.Success && sample.MinimumHealth>reserve)
            {
                if(steps[^1].ExpectedPosition is {} endPoint)
                    shift+=Math.Min(.05f,endPoint.DistanceTo(sample.Position));
                continue;
            }
            failed++;
            int at=sample.Success ? worst : Math.Clamp(sample.FailedAt-1,0,steps.Length-1);
            miss+=1-(double)at/steps.Length;
            if(at<earliest) {earliest=at;index=at;}
        }
        // Prefer a later failure before trying to improve the final stop.
        double score=failed*2+miss+shift*.2+Math.Max(0,.15f-low)*3+
            3*Math.Max(0,1-trial.Margin)-Math.Min(3,trial.Margin)*.05+trial.Cost*.0001;
        return new RobustFit(trial,score,index,failed);
    }

    private void Shield(RecipeStep[] initial,string path,double seconds,int samples)
    {
        var watch=Stopwatch.StartNew();
        initial=SolverRoutes.Replay(r,initial) ?? throw new InvalidDataException(path);
        var start=Test(initial,false) ?? throw new InvalidDataException(path);
        int[] arcs=Enumerable.Range(0,initial.Length).Where(i=>initial[i].Action==RecipeAction.VortexArc).ToArray();
        int queries=0,checks=0;
        var first=Screen(start,true);
        var pool=new List<RobustFit>{first};
        int? rejectedAt=null;
        int age=0;
        while(watch.Elapsed.TotalSeconds<seconds)
        {
            int pass=queries++;
            var root=pass%11==0 ? first : pass%4==0 ? pool[0] : pool[random.Next(pool.Count)];
            var old=root.Trial.Steps;
            int right=pass%5==4 ? old.Length-1 : Math.Min(old.Length-1,rejectedAt??root.Index);
            int left=Math.Max(0,right-(pass%3==0 ? 5 : pass%3==1 ? 17 : old.Length));
            var next=(RecipeStep[])old.Clone();
            // A distance-only turn can amplify radial error from an earlier
            // pour. Try engaging the game's marker controller at the measured
            // stop, or dropping a misplaced marker. This changes the actual
            // command, so it must pass all the normal checks from scratch.
            if(arcs.Length>0 && (pass is >0 and <5 || pass%8==5))
            {
                int pick=random.Next(arcs.Length);
                for(int j=0;j<arcs.Length;j++)
                {
                    if(pass>2 && j!=pick && random.Next(4)!=0) continue;
                    int index=arcs[j];
                    if(index>=old.Length || old[index].Action!=RecipeAction.VortexArc) continue;
                    var a=old[index];
                    var marker=pass==2 || pass>2 && a.ExpectedPosition!=null && random.Next(4)==0
                        ? null : a.ExpectedLanding;
                    if(pass>4 && marker!=null)
                    {
                        float amplitude=pass%3==0 ? .012f : .0014f;
                        marker+=new PotionCraftInventorySolver.Core.Model.Point2(
                            (random.NextSingle()*2-1)*amplitude,(random.NextSingle()*2-1)*amplitude);
                    }
                    next[index]=new RecipeStep(a.IngredientId,a.Name,a.GrindFraction,a.Instruction,marker,a.Action,
                        a.ExpectedAngle,a.TravelDistance,a.StirToEnd,a.MinimumGrind,a.IsTeleportation,a.Amount,
                        a.TargetHeat,a.ExpectedRemainingPathLength,a.GrindInterval,a.PositionTolerance,a.AdaptiveStir,a.QueueOnly);
                }
            }
            else if(pass>0)
            {
                int index=random.Next(left,right+1);
                bool changed=false;
                for(int edit=0;edit<2;edit++)
                {
                    if(edit>0)
                    {
                        if(changed && pass%3!=0) break;
                        index=random.Next(Math.Max(0,index-7),Math.Min(old.Length,index+8));
                    }
                    var s=old[index];
                    float delta=(float)Math.Pow(10,-3+random.NextDouble()*2.9)*(random.Next(2)==0 ? 1 : -1);
                    if(s.Action==RecipeAction.Ingredient)
                    {
                        next[index]=Edit(s,grind:Math.Clamp(s.GrindFraction+delta/30,0,1));
                        changed=true;
                    }
                    if(s.Action==RecipeAction.VortexArc && !s.ExpectedPosition.HasValue ||
                       s.Action==RecipeAction.Pour && s.ExpectedPosition!=null && s.TravelDistance>.01f ||
                       s.Action==RecipeAction.Stir && !s.AdaptiveStir && !s.StirToEnd)
                    {
                        if(s.TravelDistance+delta<=.01f) continue;
                        next[index]=Edit(s,travel:s.TravelDistance+delta);
                        changed=true;
                        if(s.Action==RecipeAction.Stir && random.Next(2)==0)
                        {
                            for(int j=index+1;j<old.Length;j++)
                            {
                                if(old[j].Action==RecipeAction.Ingredient) break;
                                if(old[j].Action!=RecipeAction.Stir) continue;
                                if(!old[j].StirToEnd && old[j].TravelDistance>delta+.01f)
                                    next[j]=Edit(old[j],travel:old[j].TravelDistance-delta);
                                break;
                            }
                        }
                    }
                    if(s.Action==RecipeAction.Salt && s.Amount>1)
                    {
                        next[index]=Edit(s,amount:s.Amount+(delta<0 ? -1 : 1));
                        changed=true;
                    }
                }
                if(!changed) continue;
            }
            var tested=Test(next,pass%4==3);
            if(tested==null || !tested.Meets || tested.Health<=ReachabilitySearch.HealthReserve(r.World.Physics)) continue;
            var rebound=SolverRoutes.Replay(r,tested.Steps);
            if(rebound==null) continue;
            var updated=Screen(tested with {Steps=rebound},true);
            if(updated.Score<pool[0].Score) age=0;
            pool.Add(updated);
            pool.Sort((a,b)=>a.Score.CompareTo(b.Score));
            if(pool.Count>10) pool.RemoveAt(10);
            if(updated.Failed>0 || ++age%8!=1 && age>2) continue;
            var verified=Plan(rebound,tested.Cost,tested.Health);
            checks++;
            if(!ReachabilitySearch.ToleratesDrift(r,verified,()=>watch.Elapsed.TotalSeconds>seconds+3,sim,
                rejected:failed=>rejectedAt=failed.FailedAt>0 ? failed.FailedAt-1 : null)) continue;
            rejectedAt=null;
            var eval=JsonSerializer.SerializeToElement(Stress.Evaluate(r,verified,r.MaxTargetTier,true,samples));
            if(!eval.GetProperty("robust").GetBoolean() || !eval.GetProperty("margin").GetBoolean()) continue;
            int n=r.ExactSkirts,salt=tested.Cost;
            object result=targets.Length>1 ?
                new {map,n,targets,salt,lower=floor,margin=true,full=true,samples,plans=new[]{eval}} :
                new {map,count=n,effect=end.Target.EffectId,salt,lower=floor,margin=true,full=true,samples,plan=eval};
            File.WriteAllBytes(path+"-"+salt+".json",JsonSerializer.SerializeToUtf8Bytes(result));
            Console.WriteLine($"{Path.GetFileName(path)} full {start.Cost}->{salt}, {queries} probes, {checks} tests");
            return;
        }
        Console.WriteLine($"{Path.GetFileName(path)} no promotion, failures {first.Failed}->{pool[0].Failed}, {queries} probes, {checks} tests");
    }
}
