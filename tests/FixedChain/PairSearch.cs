using System.Diagnostics;

// Two goals share one deadline. Prefixes propose starting states, never
// independent partial scores that could be combined without a full replay.
sealed class PairSearch(SearchRequest seed, EffectGoal[] goals, float floor, Stopwatch clock,
    int seconds, int workers, Action<string,object> save, Action<object> log,bool regionOnly,bool backCost,
    bool jointMotion,bool transverse,bool negotiate,bool migrate,bool corridor)
{
    sealed class Transfer(int id,int index,Acceptance next,ObstaclePotential field,double price,float hp)
    {
        public readonly int Id=id,Index=index;
        public readonly Acceptance Next=next;
        public readonly ObstaclePotential Field=field;
        public readonly double Price=price;
        public readonly float Hp=hp;
        public int Visits;
        public ChainSearch.Cursor? Landing;
        public double Estimate;
        public object Describe() => new {Id,Index,Price,Hp,Visits,Estimate,
            tail=Next.Request.RemainingPath.Length,Closest=Landing==null?(float?)Next.Closest:null,position=Next.Request.Snapshot.Brew!.Position,
            angle=Next.Request.Snapshot.Brew.Angle,chains=Next.Pool?.Tried};
    }

    readonly List<Transfer> transfers=[];
    readonly ObstaclePotential[] fields=new ObstaclePotential[2];
    readonly RecoveryPotential[] terrain=new RecoveryPotential[2];
    readonly IngredientCostField?[] future=new IngredientCostField?[2];
    readonly Acceptance[] heads=new Acceptance[2];
    readonly Acceptance[] continuations=new Acceptance[2];
    readonly long[] starts=new long[2],extensionsByOrder=new long[2];
    ChainSearch[][] engines=[];
    readonly double[] estimates=new double[2];
    readonly object io=new();
    Acceptance joint=null!;
    long moves,initial,continued,macroStarts,guided;
    long regional,interrupted,resumed,gateTails,draws,twoDraws,restarts;
    long advised,proposedThrows,repriced;
    int serial;

    SearchRequest Request(GameSnapshot snap,IEnumerable<PendingSegment> remaining,params EffectGoal[] targets)
    {
        var pending=remaining.ToArray();
        return new SearchRequest(seed.World,snap,targets[0].Target,targets[0].Radius,
            pending.Length==0?Polyline.Empty:pending.Single().Path,true,true,"pair",
            pendingSegments:pending,maxTargetTier:targets[0].Tier,compound:new CompoundSpec(targets),
            safeOnly:true,rainbowCap:seed.RainbowCap);
    }

    void Keep(int index,RecipePlan prefix,float hp)
    {
        var request=heads[index].Request;
        float health=0;
        PendingSegment[]? remaining=null;
        var brew=request.Snapshot.Brew!;
        var last=new ChainSearch.Node(brew.Position,brew.Angle,brew.Health,brew.Health,0,brew.Angle);
        double paid=0;
        var low=brew.Health;
        var result=RecipeReplay.Run(request,prefix,correctFinalPour:false,
            onDamage:(_,v)=>low=Math.Min(low,v),
            observe:(i,p,a,h,r)=>{
                if(!jointMotion)return;
                var s=prefix.Steps[i];
                if(s.Action==RecipeAction.Ingredient)paid+=heads[index].Prices.Price(s.IngredientId);
                low=Math.Min(low,h);
                last=new ChainSearch.Node(p,a,h,low,last.Salt+(s.Action==RecipeAction.Salt?s.Amount:0),
                    a,last,s,paid);
            },
            onCollect:(h,tail)=>{health=h;remaining=tail;});
        if (!result.Success || result.MinimumHealth<floor || remaining==null ||
            remaining.Length>1 || remaining.Any(p=>p.IsTeleportation)) return;
        var used=prefix.Steps.Where(s=>s.Action is RecipeAction.Ingredient or RecipeAction.Salt)
            .GroupBy(s=>s.IngredientId).ToDictionary(g=>g.Key,g=>g.Sum(s=>s.Action==RecipeAction.Salt?s.Amount:1));
        var snap=request.Snapshot;
        InventoryEntry Resize(InventoryEntry i,int n) => new(i.Id,i.Name,i.Category,n,i.IsIngredient,i.BasePrice,i.RarityWeight,i.PriceKnown);
        var stock=snap.Inventory.Select(i=>Resize(i,i.Count-used.GetValueOrDefault(i.Id))).Where(i=>i.Count>0);
        var spent=snap.Inventory.Where(i=>used.ContainsKey(i.Id)).Select(i=>Resize(i,used[i.Id]));
        var before=snap.Brew!;
        var state=new BrewSnapshot(result.Position,result.Angle,health,0,remaining.Length,"",0,"",0,
            before.UsedComponents.Concat(spent),before.CollectedEffects.Append(request.Target.EffectId),new BrewMotion(0));
        var after=new GameSnapshot(1,snap.Availability,"",snap.BaseId,snap.BaseName,null,state,stock,snap.Targets);
        var next=new Acceptance(Request(after,remaining,goals[1-index]),null,goals[1-index].Tier,floor,
            clock,seconds,save,log){Joint=joint,Prefix=prefix,Terrain=terrain[1-index],Future=future[1-index]};
        double price=prefix.MaterialCost!.Added;
        var tip=state.Position+next.Request.RemainingPath.End;
        var field=fields[1-index];
        var goal=goals[1-index].Target.Position;
        var estimate=price+Math.Min(terrain[1-index].Distance(tip,1),field.DistanceAt(tip))+goal.DistanceTo(tip)*.1;
        if(next.Future is {} f)
        {
            f.Pull(seed.World,state.Position,state.Angle,health,next.Request.RemainingPath.End,out var best);
            if(float.IsFinite(best))
                estimate=price+.82*best+.18*(estimate-price)*1.45;
        }
        if(negotiate && next.Future!=null)
        {
            // The future search values both the end and intermediate points
            // of this paid remainder, in the frame observed at collection.
            estimate=.4*estimate+.6*(price+ChainSearch.TailCost(next,last,next.Request.RemainingPath));
        }
        lock(transfers)
        {
            if(joint.Expired || price>=joint.BestCost) return;
            var item=new Transfer(++serial,index,next,field,price,hp){Estimate=estimate};
            if(jointMotion)
            {
                if(last.Step?.Action!=RecipeAction.Collect || last.Step.IngredientId!="effect:"+request.Target.EffectId ||
                    Math.Abs(last.Paid+last.Salt*heads[index].Prices.Price(seed.World.Salts.SunId)-price)>.001)
                    throw new InvalidDataException("Inconsistent first-effect ledger");
                item.Landing=new(last,next.Request.RemainingPath);
            }
            transfers.Add(item);
            if(migrate)continuations[index].Exchange!.Head(item.Landing!.Value,price,item.Id,clock.Elapsed.TotalSeconds);
        }
        if(corridor)ChainSearch.PrepareEntries(heads[index],prefix,continuations[index].Corridor!,
            new ChainSearch.Cursor(last,next.Request.RemainingPath));
    }

    Transfer? Choose(Random rng,int turn)
    {
        lock(transfers)
        {
            if (transfers.Count==0) return null;
            var feasible=transfers.Where(t=>t.Price<joint.BestCost);
            if(jointMotion && turn%4==0)
            {
                int order=(turn/4)%2;
                if(feasible.Any(t=>t.Index==order))feasible=feasible.Where(t=>t.Index==order);
            }
            if(negotiate && turn%7==3 && joint.Best is {} plan)
            {
                var quotes=continuations.Select(c=>c.Demands).ToArray();
                var byDemand=feasible.Where(t=>quotes[t.Index].Length>0 &&
                    quotes[t.Index][0].Basis==plan).MinBy(t=>t.Price+
                        quotes[t.Index].Min(q=>q.Value(t.Landing!.Value,seed.World.BasePosition))+
                        rng.NextDouble()*4+.55*Math.Log(1+t.Visits));
                if(byDemand!=null)
                {
                    guided++;
                    byDemand.Visits++;
                    return byDemand;
                }
            }
            Transfer? choice=(turn%7) switch {
                0 => feasible.OrderBy(t=>t.Visits==0?0:1).ThenBy(t=>t.Price).FirstOrDefault(),
                1 => feasible.OrderBy(t=>t.Price).FirstOrDefault(),
                2 => feasible.MinBy(t=>t.Estimate-6*t.Hp),
                _ => feasible.MinBy(t=>t.Estimate+Math.Log(1+t.Visits)*.9+rng.NextDouble()*7)
            };
            if(choice!=null) choice.Visits++;
            return choice;
        }
    }

    void Worker(int worker)
    {
        var rng=new Random(38197+worker);
        var first=engines[worker];
        int near=estimates[0]<=estimates[1]?0:1;
        var extensions=new Dictionary<int,ChainSearch>();
        var polish=new ChainSearch(joint,fields[0],worker);
        int count=0,refinements=0;
        RecipePlan? last=null;
        while(!joint.Expired)
        {
            int turn=count++ + worker;
            // Reserve approach lanes once there is an end-to-end plan.
            // These lanes used to spend almost all of the remaining budget
            // repeatedly polishing salt on every new incumbent.
            if(corridor && worker>0 && worker%6==0 && joint.Best is {} incumbent)
            {
                int index=incumbent.Steps[^1].IngredientId=="effect:"+goals[1].Target.EffectId?0:1;
                Transfer? startLeg;
                lock(transfers)startLeg=transfers.Where(t=>t.Index==index).MinBy(t=>t.Price);
                if(startLeg!=null)
                {
                    var active=first[2+index];
                    long before=active.Moves;
                    active.Focus(startLeg.Landing!.Value,incumbent);
                    Interlocked.Add(ref moves,active.Moves-before);
                    Interlocked.Increment(ref extensionsByOrder[index]);
                    Interlocked.Increment(ref continued);
                    Interlocked.Increment(ref regional);
                    continue;
                }
            }
            // Even a late first-effect result goes straight to idle
            // workers, outside the random pass and restart selection.
            if(migrate && joint.Best!=null)
            {
                bool handled=false;
                for(int k=0;k<2;k++)
                {
                    var engine=first[2+((turn+k)&1)];
                    var previous=engine.Moves;
                    bool onlyHead=turn%5!=0 || worker>0 && worker<=workers/4;
                    if(!engine.TryMigration(onlyHead))continue;
                    Interlocked.Add(ref moves,engine.Moves-previous);
                    handled=true;
                    break;
                }
                if(handled)continue;
            }
            if(worker%6==0 && joint.Best is {} best && best.SaltGrains>0 && (last!=best || refinements<3))
            {
                refinements=last==best?refinements+1:1;
                last=best;
                polish.Simplify(best);
                continue;
            }
            // Keep producing new first-effect states even if some workers
            // are exploring a long continuation with many control events.
            bool assigned=worker>0 && worker<=workers/4;
            bool start=negotiate ? assigned || turn%11==0 : jointMotion ? worker==1 || turn%24==0 : (worker>0 && worker<=workers/5) || turn%9==0;
            var leg=start ? null : Choose(rng,turn);
            if(leg==null)
            {
                int index=turn%6==1?1-near:near;
                if(jointMotion && !negotiate)
                    index=Interlocked.Read(ref initial)%4==0?1-near:near;
                var a=first[index];
                long old=a.Moves;
                if(negotiate)
                {
                    // Keep an independent macro search on both goals. Only
                    // non-reserved workers alternate it with long sweeps.
                    if(!assigned && turn%3==0)a.Pass(null);
                    else {a.Once();Interlocked.Increment(ref macroStarts);}
                }
                else if(jointMotion && rng.Next(4)!=0)a.Pass(null);
                else a.Once();
                Interlocked.Increment(ref starts[index]);
                Interlocked.Add(ref moves,a.Moves-old);
                Interlocked.Increment(ref initial);
                continue;
            }
            Interlocked.Increment(ref extensionsByOrder[leg.Index]);
            if(jointMotion)
            {
                var engine=first[2+leg.Index];
                long old=engine.Moves;
                engine.Pass(leg.Landing!.Value);
                Interlocked.Add(ref moves,engine.Moves-old);
                Interlocked.Increment(ref continued);
                Interlocked.Increment(ref regional);
                continue;
            }
            if(!extensions.TryGetValue(leg.Id,out var solver))
            {
                solver=new ChainSearch(leg.Next,leg.Field,worker+workers*leg.Id);
                extensions.Add(leg.Id,solver);
            }
            var prior=solver.Moves;
            if(regionOnly || turn%10!=9)
            {
                bool region=regionOnly || turn%4!=0;
                var oldCuts=solver.Interrupted;
                var oldResumed=solver.Resumed;
                var oldGates=solver.ContinuedThroughGate;
                var oldDraws=solver.Draws;
                var oldPairs=solver.TwoDraws;
                var oldRestarts=solver.Restarts;
                var oldHints=solver.Advised;
                var oldThrows=solver.ProposedThrows;
                var oldPrices=solver.Repriced;
                solver.Walk(region);
                if(region)
                {
                    Interlocked.Increment(ref regional);
                    Interlocked.Add(ref interrupted,solver.Interrupted-oldCuts);
                    Interlocked.Add(ref resumed,solver.Resumed-oldResumed);
                    Interlocked.Add(ref gateTails,solver.ContinuedThroughGate-oldGates);
                    Interlocked.Add(ref draws,solver.Draws-oldDraws);
                    Interlocked.Add(ref twoDraws,solver.TwoDraws-oldPairs);
                    Interlocked.Add(ref restarts,solver.Restarts-oldRestarts);
                    Interlocked.Add(ref advised,solver.Advised-oldHints);
                    Interlocked.Add(ref proposedThrows,solver.ProposedThrows-oldThrows);
                    Interlocked.Add(ref repriced,solver.Repriced-oldPrices);
                }
            }
            else
            {
                lock(leg)
                    leg.Next.Pool??=new MacroPool(leg.Next,leg.Field,solver.OpeningTips());
                solver.Once();
            }
            Interlocked.Add(ref moves,solver.Moves-prior);
            Interlocked.Increment(ref continued);
        }
    }

    object Status()
    {
        if(jointMotion)
        {
            var all=engines.SelectMany(x=>x).ToArray();
            interrupted=all.Sum(x=>x.Interrupted);resumed=all.Sum(x=>x.Resumed);
            gateTails=all.Sum(x=>x.ContinuedThroughGate);draws=all.Sum(x=>x.Draws);
            twoDraws=all.Sum(x=>x.TwoDraws);restarts=all.Sum(x=>x.Restarts);
            advised=all.Sum(x=>x.Advised);proposedThrows=all.Sum(x=>x.ProposedThrows);
            repriced=all.Sum(x=>x.Repriced);
        }
        lock(transfers)
            return new {elapsed=clock.Elapsed.TotalSeconds,initial,macroStarts,macroTrials=engines.Sum(e=>e[0].MacroTrials+e[1].MacroTrials),guided,continued,moves,regional,interrupted,resumed,gateTails,draws,twoDraws,restarts,transfers=transfers.Count,
                orderStats=Enumerable.Range(0,2).Select(i=>new {
                    first=goals[i].Target.EffectId,starts=starts[i],extensions=extensionsByOrder[i],
                    states=transfers.Count(t=>t.Index==i),
                    fullReplays=joint.ByFirst.GetValueOrDefault("effect:"+goals[i].Target.EffectId),
                    corridor=corridor?continuations[i].Corridor!.Describe():null,
                    migration=migrate?continuations[i].Exchange!.Summary():null,
                    motion=jointMotion?ChainSearch.Summary(engines.Select(e=>e[i+2]).ToArray()):null
                }).ToArray(),joint.Splices,
                advised,proposedThrows,repriced,extended=transfers.Count(t=>t.Visits>0),firstCosts=heads.Select(h=>h.Best?.MaterialCost?.Added).ToArray(),
                nearest=jointMotion?continuations.Min(c=>c.Closest):transfers.Count>0?transfers.Min(t=>t.Next.Closest):float.MaxValue,
                joint.Replayed,joint.Validated,joint.First,joint.BestSalt,cost=joint.Best?.MaterialCost?.Added};
    }

    // Embedded mode refines only a suffix produced during the current run.
    // A suffix is never a five-effect result until its caller replays the join.
    public bool Run(RecipeStep[]? initialSuffix=null, Action<RecipePlan>? onImproved=null)
    {
        joint=new Acceptance(Request(seed.Snapshot,seed.PendingSegments,goals),null,goals[0].Tier,
            floor,clock,seconds,save,v=>{lock(io)log(v);});
        var world=seed.World;
        for(int i=0;i<goals.Length;i++)
        {
            int index=i;
            var target=goals[i];
            string tag="head"+i+"-";
            var first=heads[i]=new Acceptance(Request(seed.Snapshot,seed.PendingSegments,target),null,target.Tier,
                floor,clock,seconds,(f,v)=>save(tag+f,v),_=>{}){Offer=(plan,hp)=>Keep(index,plan,hp)};
            var grid=fields[i]=ObstaclePotential.Build(world.Map,world.Physics,seed.Snapshot.Brew!.Position,
                target.Target.Position,world.BasePosition,world.Map.SpatialIndex,false,()=>{},()=>joint.Expired,discountPour:true);
            terrain[i]=new RecoveryPotential(world,target.Target.Position,floor,()=>joint.Expired);
            if(backCost)
            {
                var stock=new MaterialChainPlanner(first.Request,grid).Stock;
                future[i]=new IngredientCostField(first.Request,stock,first.Prices,floor,()=>joint.Expired);
                log(new {elapsed=clock.Elapsed.TotalSeconds,effect=target.Target.EffectId,reverse=future[i]!.Describe()});
            }
            var tips=new ChainSearch(first,grid,0).OpeningTips().ToArray();
            first.Pool=new MacroPool(first,grid,tips);
            estimates[i]=tips.Min(p=>p.DistanceTo(target.Target.Position));
            if(jointMotion)
            {
                first.Terrain=terrain[i];first.Future=future[i];first.JointMotion=true;first.Transverse=transverse;
                continuations[1-i]=new Acceptance(Request(seed.Snapshot,seed.PendingSegments,target,goals[1-i]),null,
                    target.Tier,floor,clock,seconds,save,log)
                    {Joint=joint,Terrain=terrain[i],Future=future[i],JointMotion=true,Transverse=transverse,Negotiate=negotiate};
            }
        }
        if(migrate)
        {
            foreach(var a in continuations)
            {
                a.Exchange=new ChainSearch.Exchange(joint);
                if(corridor)a.Corridor=new ChainSearch.Corridors();
            }
            joint.Updated=plan=>{
                var first=plan.Steps.First(s=>s.Action==RecipeAction.Collect);
                int index=Array.FindIndex(goals,g=>"effect:"+g.Target.EffectId==first.IngredientId);
                continuations[index].Exchange!.Publish(plan);
                onImproved?.Invoke(plan);
            };
        }
        engines=Enumerable.Range(0,workers).Select(worker=>new[]{
            new ChainSearch(heads[0],fields[0],worker),new ChainSearch(heads[1],fields[1],worker)
        }.Concat(jointMotion?Enumerable.Range(0,2).Select(i=>
            new ChainSearch(continuations[i],fields[1-i],worker)):[]).ToArray()).ToArray();
        log(new {elapsed=clock.Elapsed.TotalSeconds,stock=heads[0].Pool!.Stock,estimates,
            proposed=heads.Select(h=>h.Pool!.Count).ToArray()});
        if(initialSuffix!=null)
        {
            int end=Array.FindIndex(initialSuffix,s=>s.Action==RecipeAction.Collect);
            int index=Array.FindIndex(goals,g=>"effect:"+g.Target.EffectId==initialSuffix[end].IngredientId);
            heads[index].Try(initialSuffix[..(end+1)],-1,"current-head");
            joint.Try(initialSuffix,-1,"current-pair");
        }
        var tasks=Enumerable.Range(0,workers).Select(i=>Task.Factory.StartNew(()=>Worker(i),
            TaskCreationOptions.LongRunning)).ToArray();
        while(!Task.WaitAll(tasks,15000))
        {
            var status=Status();
            lock(io) log(status);
        }
        if(initialSuffix==null) clock.Stop();
        var final=Status();
        log(final); save("summary",final);
        save("handoffs",new {goals=goals.Select(g=>g.Target.EffectId),states=transfers.Select(t=>t.Describe()),joint.Failures});
        return initialSuffix==null ? joint.Audit() : joint.Best!=null;
    }
}
