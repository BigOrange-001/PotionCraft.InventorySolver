using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal static class FiveRepair
{
    internal static void Run(SearchRequest r,string id,int n,string map,string[] targets,string output,
        string source,double seconds,int seed)
    {
        if (targets.Length!=5 || !r.SafeOnly) return;
        string key=Path.Combine(n.ToString(),id+".json");
        string file=Path.Combine(source,key);
        if (!File.Exists(file)) return;
        var input=JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(file));
        var entry=input.GetProperty("plans").EnumerateArray().FirstOrDefault(p=>p.GetProperty("Success").GetBoolean());
        if (entry.ValueKind!=JsonValueKind.Object) return;
        var current=entry.GetProperty("steps").EnumerateArray().Select(Audit.Parse).ToArray();
        int price=entry.GetProperty("salt").GetInt32();
        var timer=Stopwatch.StartNew();
        var random=new Random(seed*51+price);
        var core=new BrewingSimulator(r.World.Map,r.World.Physics,allowVortex:true,useAtlas:false);
        var frames=new List<(BrewingSimulator sim,int hz)> {(core,0)};
        foreach (int hz in new[]{30,60,144,90,120,165})
        foreach(float phase in new[]{.7f,0f,.35f})
        {
            frames.Add((core.WithRenderCadence(hz,phase),hz));
            frames.Add((core.WithSpoonFrames(hz,phase),hz));
        }
        if (r.World.Physics.InstantRegeneration)
            foreach (int hz in new[]{30,60,144})
            foreach (float phase in new[]{.05f,.45f,.85f})
                frames.Add((core.WithBoneMargin(hz,phase,.0028f),hz));
        var salts=r.World.Salts;
        int tested=0,accepted=0;
        float reserve=ReachabilitySearch.HealthReserve(r.World.Physics);
        bool Stop()=>timer.Elapsed.TotalSeconds>=seconds;
        int Price(RecipeStep[] steps)=>steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
        var traces=new List<string>();
        int pivot=-1;
        int previous=-1;
        var trials=new List<RecipeStep[]>();
        bool found=false;
        var contact=r.Compound!.Goals.ToDictionary(g=>"effect:"+g.Target.EffectId);
        float allowance=seed%2==0 ? .017f : .032f;
        var witness=new HashSet<int> {0,1,2,3,4,5,6,7,8};
        int size=current.Length;
        // Protect every earlier crossing before improving the current weak
        // point. The replay may fail later on the route, exposing a new point.
        (int first,float margin) Probe(RecipeStep[] steps,int protect)
        {
            tested++;
            int first=size,leastIndex=-1;
            float minimum=1,margin=1;
            void Observe(int index,float hp)
            {
                if (hp<minimum) { minimum=hp;leastIndex=index; }
                if (hp<reserve+(seed%2==0 ? .004f : .012f) && index<=first)
                {
                    if (index!=first) margin=1;
                    first=index;
                    margin=Math.Min(margin,hp);
                }
            }
            var plan=new RecipePlan(r.Snapshot.Sequence,r.Target.Id,steps,"",1,saltGrains:Price(steps));
            for (int i=0;i<frames.Count;i++)
            {
                if (Stop()) return (-1,-1);
                if (first<size && !witness.Contains(i)) continue;
                var (sim,hz)=frames[i];
                void Watch(int k,Point2 position,float angle,float health,float tail)
                {
                    var s=steps[k];
                    if (s.Action!=RecipeAction.Collect || protect>=0 && k<protect-2) return;
                    var effect=contact[s.IngredientId];
                    var target=effect.Target;
                    float d=position.DistanceTo(target.Position);
                    float angular=TierRules.DeltaAngle(angle,target.Rotation);
                    float clearance=Math.Min(effect.Radius-d,(r.World.Tiers.Middle-r.World.Tiers.RawPower(d,angular))*2.5f);
                    if (clearance<allowance) Observe(k,reserve+clearance-allowance);
                }
                var result=RecipeReplay.Run(r,plan,simulator:sim,onDamage:Observe,correctFinalPour:false,
                    observe:i==0 ? Watch : null,
                    pulseDelta:hz==0 ? null : (_,_)=>1f/hz);
                if (!result.Success)
                {
                    if (i==0) return (-1,-1);
                    Observe(Math.Max(0,result.FailedAt-1),-.001f);
                }
                if (first<size && !witness.Contains(i)) witness.Add(i);
                if (first<protect) return (-1,-1);
            }
            if (first==size)
            {
                if (SolverRoutes.Replay(r,steps) is not {} live) return (-1,-1);
                var real=new RecipePlan(r.Snapshot.Sequence,r.Target.Id,live,"",1,minimum,saltGrains:Price(live));
                int fail=-1;
                if (!ReachabilitySearch.ToleratesDrift(r,real,Stop,core,rejected:f=>fail=f.FailedAt-1))
                    return (fail<0 ? Math.Max(leastIndex,0) : fail,-.0005f);
                trials.Add(live);
                found=true;
            }
            return (first,margin);
        }

        int Signed(RecipeStep s)=>s.IngredientId==salts.SunId ? -s.Amount : s.Amount;
        RecipeStep Spin(RecipeStep s,int delta)
        {
            int v=Signed(s)+delta;
            return new RecipeStep(v<0 ? salts.SunId : salts.MoonId,"",0,"",s.ExpectedPosition,
                RecipeAction.Salt,s.ExpectedAngle,amount:Math.Abs(v));
        }
        RecipeStep Move(RecipeStep s,float delta)=>new RecipeStep(s.IngredientId,s.Name,s.GrindFraction,
            s.Instruction,s.ExpectedPosition,s.Action,s.ExpectedAngle,s.TravelDistance+delta,s.StirToEnd,
            s.MinimumGrind,s.IsTeleportation,s.Amount,s.TargetHeat,s.ExpectedRemainingPathLength,
            s.GrindInterval,s.PositionTolerance,s.AdaptiveStir,s.QueueOnly);

        var score=Probe(current,-1);
        for(int iteration=0;iteration<100 && !found && !Stop();iteration++)
        {
            pivot=score.first;
            if (pivot<0 || pivot>=size) break;
            string trace=$"{pivot}/{score.margin:F4}/{Price(current)}";
            traces.Add(trace);
            var saltsNear=Enumerable.Range(0,size).Where(i=>current[i].Action==RecipeAction.Salt)
                .OrderBy(i=>Math.Abs(i-pivot)).Take(14).ToArray();
            var moveNear=Enumerable.Range(0,size).Where(i=>current[i].Action is RecipeAction.Stir or RecipeAction.Pour &&
                !current[i].StirToEnd && !current[i].AdaptiveStir)
                .OrderBy(i=>Math.Abs(i-pivot)).Take(10).ToArray();
            var thisRound=current;
            var better=score;
            var start=tested;
            var side=iteration%2==0 ? 1 : -1;
            for(int sample=0;sample<1200 && !Stop() && !found;sample++)
            {
                var trial=(RecipeStep[])current.Clone();
                bool pair=sample%3!=1;
                if (pair && saltsNear.Length>0)
                {
                    int x=saltsNear[random.Next(Math.Min(6,saltsNear.Length))];
                    int y=saltsNear[random.Next(saltsNear.Length)];
                    if (Math.Min(x,y)>pivot) continue;
                    if(x>y)(x,y)=(y,x);
                    int amount=new[]{1,2,3,4,6,11,18,30,60,110}[random.Next(10)]*
                        (random.NextDouble()<.5 ? side : -side);
                    if (Signed(current[x])+amount==0) continue;
                    trial[x]=Spin(current[x],amount);
                    if (x!=y && random.NextDouble()<.88)
                    {
                        if (Signed(current[y])-amount==0) continue;
                        trial[y]=Spin(current[y],-amount);
                    }
                }
                if ((!pair || sample%7==0) && moveNear.Length>0)
                {
                    int x=moveNear[random.Next(moveNear.Length)];
                    int y=moveNear[random.Next(moveNear.Length)];
                    if(x>y)(x,y)=(y,x);
                    if (x>pivot && !pair) continue;
                    float d=new[]{.003f,.016f,.045f,.09f,.16f,.33f,.52f,.85f,1.5f}[random.Next(9)]*
                        (random.NextDouble()<.5 ? side : -side);
                    if (current[x].TravelDistance+d<.005f) continue;
                    trial[x]=Move(current[x],d);
                    if (x!=y && random.NextDouble()<.7)
                    {
                        if (current[y].TravelDistance-d<.005f) continue;
                        trial[y]=Move(current[y],-d);
                    }
                }
                var value=Probe(trial,pivot);
                if (value.first>better.first || value.first==better.first && value.margin>better.margin+.0001f ||
                    value==better && Price(trial)<Price(thisRound) && previous==pivot)
                {
                    thisRound=trial; better=value;
                    if (value.first>pivot || tested-start>=80) break;
                }
            }
            previous=pivot;
            if (score!=better || current!=thisRound) accepted++;
            current=thisRound; score=better;
            if (accepted>0)
            {
                var partial=current.Select(s=>new { action=s.Action.ToString(),id=s.IngredientId,grind=s.GrindFraction,
                    travel=s.TravelDistance,s.Amount,s.StirToEnd,s.QueueOnly,s.ExpectedAngle,x=s.ExpectedPosition?.X,
                    y=s.ExpectedPosition?.Y,s.TargetHeat,s.AdaptiveStir,s.MinimumGrind,s.IsTeleportation,s.ExpectedRemainingPathLength });
                File.WriteAllBytes(Path.Combine(output,key+".partial"),JsonSerializer.SerializeToUtf8Bytes(
                    new { plans=new[] { new { Success=true,steps=partial,salt=Price(current) } } }));
                File.WriteAllLines(Path.Combine(output,key+".trace"),traces);
            }
        }
        File.WriteAllLines(Path.Combine(output,key+".trace"),traces);
        Five.Save(r,core,id,n,map,targets,output,source,seconds,timer.Elapsed.TotalSeconds,trials,tested,accepted,price);
        Console.WriteLine($"{n} {id} {string.Join(" ",traces.Take(12))}");
    }
}
