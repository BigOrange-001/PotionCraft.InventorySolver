// A portal approach is its own search problem. Keep physical prefixes by
// remaining travel and heading, so cheap turns are not ranked against the
// cost field on the far side of the portal before they reach it.
sealed partial class ChainSearch
{
    internal sealed class Corridors
    {
        sealed record Site(Cursor C,double Cost,double Rank,int Sector)
        {
            public int Uses;
        }
        sealed class Track
        {
            public readonly Dictionary<int,List<Site>> Bands=[];
            public int Passes,Arrivals,Carried;
            public readonly Dictionary<int,Site> Useful=[];
            public double Cheapest=double.PositiveInfinity,Loaded=double.PositiveInfinity;
            public double? Middle;
        }
        readonly Dictionary<string,Track> tracks=[];
        readonly List<Site> starts=[];
        public long Variants,Cuts,Swirls,Landings,Resumes,Saved,Observed,Rewinds;
        // Keep a second frontier exclusively for physical paid remainders.
        // Score more than one heading, length and price band independently.
        public void SaveExit(ChainSearch s,VortexDefinition gate,Cursor c,double value)
        {
            if(c.Remaining.Length<.05f)return;
            var delta=c.Delta;
            var heading=Heading(delta);
            int key=HashCode.Combine((int)MathF.Round(heading/22.5f),
                (int)MathF.Round(c.Remaining.Length*.8f),(int)MathF.Round(TierRules.DeltaAngle(0,c.N.A)/8));
            double cost=s.PriceOf(c.N);
            lock(tracks)
            {
                var saved=tracks[gate.Id].Useful;
                if(saved.TryGetValue(key,out var old) && old.Rank<=value)return;
                saved[key]=new(c,cost,value,key);
                if(saved.Count>48)saved.Remove(saved.Values.MaxBy(v=>v.Rank)!.Sector);
            }
        }
        public Cursor? UsefulExit(VortexDefinition gate,Random rng,double limit)
        {
            lock(tracks)
            {
                var options=tracks[gate.Id].Useful.Values.Where(s=>s.Cost<limit).ToArray();
                if(options.Length==0)return null;
                bool cheap=rng.Next(3)==0;
                var picked=options.MinBy(s=>(cheap?s.Cost:s.Rank)+2.6*Math.Log(1+s.Uses)+rng.NextDouble()*5)!;
                picked.Uses++;
                return picked.C;
            }
        }
        public void Register(Cursor c,double cost,bool variant)
        {
            lock(tracks)
            {
                if(variant)Variants++;
                starts.Add(new(c,cost,cost,0));
                starts.Sort((a,b)=>a.Cost.CompareTo(b.Cost));
                if(starts.Count>96)starts.RemoveAt(96);
            }
        }
        public Cursor Pick(ChainSearch s,VortexDefinition gate,Cursor fallback)
        {
            lock(tracks)
            {
                if(!tracks.TryGetValue(gate.Id,out var t))tracks[gate.Id]=t=new Track();
                t.Passes++;
                if(t.Bands.Count>0 && s.rng.Next(4)!=0)
                {
                    int k=s.rng.Next(t.Bands.Count);
                    var band=t.Bands.Values.ElementAt(k);
                    int breadth=s.rng.Next(4)==0?8:3;
                    var pick=band.MinBy(e=>e.Rank+Math.Log(1+e.Uses)*.9+s.rng.NextDouble()*breadth)!;
                    pick.Uses++;Resumes++;
                    return pick.C;
                }
                if(starts.Count==0 || s.rng.Next(5)==0)return fallback;
                var best=starts.MinBy(x=>x.Cost+1.55*s.Gap(x.C.N.P+x.C.Delta,gate)+
                    s.rng.NextDouble()*5+.55*Math.Log(1+x.Uses))!;
                best.Uses++;
                return best.C;
            }
        }
        public void Offer(ChainSearch s,VortexDefinition gate,Cursor c)
        {
            var n=c.N;
            var cost=s.PriceOf(n);
            var left=c.Remaining.Length>.04f;
            float gap=s.Gap(n.P,gate);
            float after=s.Gap(n.P+c.Delta,gate);
            var key=(int)(Math.Min(gap,after)/2.5f)*2+(left?1:0);
            int sector=HashCode.Combine((int)Math.Round(n.P.X*1.35),(int)Math.Round(n.P.Y*1.35),
                (int)Math.Round(TierRules.DeltaAngle(0,n.A)/8),(int)Math.Round(c.Delta.X),
                (int)Math.Round(c.Delta.Y),(int)Math.Round(n.Hp*2));
            double rank=cost+1.3*(.2*gap+.8*after)+2*(1-n.Hp)+15*Math.Max(0,.04-n.Min);
            lock(tracks)
            {
                var track=tracks[gate.Id];
                if(cost>track.Cheapest+4 || cost>=s.check.Room)return;
                if(!track.Bands.TryGetValue(key,out var rows))track.Bands[key]=rows=[];
                if(rows.Count>=26 && rank>=rows[^1].Rank)return;
                int at=rows.FindIndex(x=>x.Sector==sector);
                if(at>=0)
                {
                    if(rows[at].Rank<=rank)return;
                    rows.RemoveAt(at);
                }
                int pos=rows.FindIndex(x=>x.Rank>rank);
                rows.Insert(pos<0?rows.Count:pos,new(c,cost,rank,sector));
                if(rows.Count>26)rows.RemoveAt(26);
                Saved++;
            }
        }
        public double Budget(VortexDefinition g,double fallback)
        {
            lock(tracks)return Math.Min(fallback,tracks[g.Id].Cheapest+9);
        }
        public void Record(ChainSearch s,VortexDefinition g,Cursor c)
        {
            var price=s.PriceOf(c.N);
            lock(tracks)
            {
                var t=tracks[g.Id];
                t.Arrivals++;
                if(price<t.Cheapest)
                {
                    t.Cheapest=price;
                    var it=c.N;
                    while(it?.Step?.Action!=RecipeAction.Collect && it!=null)it=it.Prev;
                    if(it!=null)t.Middle=price-s.PriceOf(it);
                }
                if(c.Remaining.Length>.05f)
                {
                    t.Carried++;
                    t.Loaded=Math.Min(price,t.Loaded);
                }
            }
        }
        public object Describe()
        {
            lock(tracks)return new {Variants,Cuts,Swirls,Landings,Resumes,Saved,Observed,Rewinds,entries=starts.Count,
                gates=tracks.Select(g=>new{gate=g.Key,g.Value.Passes,g.Value.Arrivals,g.Value.Carried,retained=g.Value.Useful.Count,
                    revisits=g.Value.Useful.Values.Sum(c=>c.Uses),
                    cost=g.Value.Arrivals>0?(double?)g.Value.Cheapest:null,g.Value.Middle,
                    withTail=g.Value.Carried>0?(double?)g.Value.Loaded:null})
                    .OrderByDescending(g=>g.Passes).ToArray()};
        }
    }

    // The base pull is free along the radial axis only. Preserve a small
    // charge for time exposed to obstacles; this heuristic never certifies a hit.
    float Gap(Point2 p,VortexDefinition gate)
    {
        var axis=w.BasePosition-p;
        var v=gate.ColliderCenter-p;
        float slide=Math.Clamp(Point2.Dot(axis,v)/Math.Max(.001f,Point2.Dot(axis,axis)),0,1);
        return Math.Max(0,(v-axis*slide).Length-gate.ColliderRadius-w.Physics.Radius)+.09f*v.Length;
    }

    // Sample the last ordinary throw again, then replay the entire first
    // effect. A stir-to-end must be converted to the distance originally
    // travelled or extending the grind also changes the collection point.
    internal static void PrepareEntries(Acceptance a,RecipePlan plan,Corridors pool,Cursor initial)
    {
        var steps=plan.Steps.ToArray();
        double price=plan.MaterialCost!.Added;
        pool.Register(initial,price,false);
        int i=Array.FindLastIndex(steps,x=>x.Action==RecipeAction.Ingredient);
        int stop=Array.FindLastIndex(steps,x=>x.Action==RecipeAction.Stir);
        if(i<0 || stop<i || steps[i].IsTeleportation || !steps[i].QueueOnly)return;
        var ingredient=steps[i];
        var turn=steps[stop];
        var b=a.Request.Snapshot.Brew!;
        foreach(float offset in new[]{0f,-.35f,.35f,-.85f,.85f,-1.55f,1.55f})
        {
            if(a.Expired)return;
            if(offset==0 && ingredient.GrindFraction>.99999f)continue;
            float travel=turn.TravelDistance+offset;
            if(travel<.02f)continue;
            steps[i]=new(ingredient.IngredientId,"",1,"",ingredient.ExpectedPosition,
                RecipeAction.Ingredient,ingredient.ExpectedAngle,queueOnly:true);
            steps[stop]=new("","",0,"",turn.ExpectedPosition,RecipeAction.Stir,turn.ExpectedAngle,travel,false);
            var edited=new RecipePlan(1,a.Request.Target.Id,steps,"",a.Tier,saltGrains:plan.SaltGrains,
                goalTier:a.Tier,materialCost:plan.MaterialCost);
            PendingSegment[]? tail=null;
            var root=new Node(b.Position,b.Angle,b.Health,b.Health,0,b.Angle);
            var low=b.Health;
            var result=RecipeReplay.Run(a.Request,edited,correctFinalPour:false,
                onCollect:(_,t)=>tail=t,onDamage:(_,h)=>low=Math.Min(low,h),
                observe:(j,p,angle,h,left)=>{
                    var s=steps[j];
                    low=Math.Min(low,h);
                    root=new(p,angle,h,low,root.Salt+(s.Action==RecipeAction.Salt?s.Amount:0),angle,
                        root,s,root.Paid+(s.Action==RecipeAction.Ingredient?a.Prices.Price(s.IngredientId):0));
                });
            if(!result.Success || result.Tier!=a.Tier || result.MinimumHealth<a.Floor ||
                tail==null || tail.Length>1 || tail.Any(t=>t.IsTeleportation))continue;
            var path=tail.Length==0?Polyline.Empty:tail[0].Path;
            if(root.P.DistanceTo(initial.N.P)<.02f && Math.Abs(initial.Remaining.Length-path.Length)<.03f)continue;
            pool.Register(new(root,path),price,true);
        }
    }

    // Intersect the *travelled* part of a polyline with the capture circle.
    // Rank possible interruptions by how useful the remaining curve is on
    // the other side. A gate contact is always confirmed by the simulator.
    void SplitForGate(Node n,Polyline tail,VortexDefinition gate,Point2 wish,
        List<(Cursor c,double score)> arrivals)
    {
        var center=gate.ColliderCenter-n.P-w.Physics.Offset.Rotate(n.A);
        float radius=gate.ColliderRadius+w.Physics.Radius-.015f;
        if(center.Length>tail.Length+radius+.05f)return;
        var local=center.Rotate(n.Reference-n.A);
        var ideal=tail.End-wish.Rotate(n.Reference-n.A);
        float early=float.PositiveInfinity,late=-1,best=float.PositiveInfinity,closest=-1;
        if(center.Length<radius)early=late=closest=0;
        for(int i=1;i<tail.Points.Count;i++)
        {
            var a=tail.Points[i-1];
            var v=tail.Points[i]-a;
            var len=v.Length;
            if(len<1e-6f)continue;
            var u=v/len;
            float offset=Point2.Cross(local-a,u);
            if(Math.Abs(offset)>=radius)continue;
            float mid=Point2.Dot(local-a,u);
            float reach=MathF.Sqrt(radius*radius-offset*offset);
            float lo=Math.Max(0,mid-reach),hi=Math.Min(len,mid+reach);
            if(lo>hi)continue;
            float start=tail.ArcAt(i-1);
            early=Math.Min(early,start+lo);
            late=Math.Max(late,start+hi);
            var at=Math.Clamp(Point2.Dot(ideal-a,u),lo,hi);
            var err=(ideal-a-u*at).Length;
            if(err<best){best=err;closest=start+at;}
        }
        if(late<0)return;
        var seen=new HashSet<int>();
        foreach(float cut in new[]{closest,Math.Min(late,early+.07f),Math.Max(early,late-.07f),early+(late-early)*rng.NextSingle()})
        {
            if(check.Expired || cut<0 || !seen.Add((int)(cut*16)))continue;
            Interlocked.Increment(ref check.Corridor!.Cuts);
            bool end=tail.Length-cut<.006f;
            var at=cut<.003f?n:Stir(n,end?tail:tail.Prefix(cut),end);
            if(at==null || sim.TouchingVortex(at.P,at.A,0)?.Id!=gate.Id)continue;
            var rest=end?Polyline.Empty:cut<.003f?tail:tail.TailRelative(cut);
            if(Jump(at,rest) is not {} exit)continue;
            Cursor found=new(exit,rest);
            check.Corridor.Record(this,gate,found);
            double score=PriceOf(exit)+.55*TailCost(check,exit,rest)+
                .95*ReachError(exit,rest,gate.ExitCenter+wish)+1.5*(1-exit.Hp);
            check.Corridor.SaveExit(this,gate,found,score);
            arrivals.Add((found,score));
        }
    }

    // Follow a different vortex only as far as it helps the approach.
    // The unconsumed queue survives the arc, including any existing turns.
    void Corner(Node n,Polyline tail,VortexDefinition target,List<Node> options)
    {
        var g=sim.TouchingVortex(n.P,n.A,0);
        if(g==null)return;
        var radius=n.P.DistanceTo(g.ColliderCenter);
        if(radius<.025f)return;
        var heading=Heading(target.ColliderCenter-g.ColliderCenter);
        float diff=Math.Abs(TierRules.DeltaAngle(Heading(n.P-g.ColliderCenter),heading))*MathF.PI/180;
        foreach(float angle in new[]{diff,2*MathF.PI-diff,.2f+5.9f*rng.NextSingle()})
        {
            float travel=angle*radius;
            if(travel<.025f)continue;
            var move=sim.FollowArc(g,n.P,n.A,n.Hp,travel,coolBeforeMotion:true);
            if(!move.Success || move.Minimum<check.Floor)continue;
            var turn=n.Next(new RecipeStep("vortex:"+g.Id,"",0,"",move.EndPosition,RecipeAction.VortexArc,n.A,travel),
                move.Health,move.Minimum);
            options.Add(turn);
            Interlocked.Increment(ref check.Corridor!.Swirls);
            if(Pull(turn,.05f+1.3f*rng.NextSingle()) is {} wet)options.Add(wet);
        }
        if(g.Id!=target.Id && Jump(n,tail) is {} jumped)options.Add(jumped);
    }

    void CarryAcross(Cursor start,VortexDefinition gate,Point2 wish,List<(Cursor c,double score)> arrivals)
    {
        var history=check.Corridor!;
        var front=new List<Node>{start.N};
        var tail=start.Remaining;
        var endGoal=gate.ColliderCenter+wish;
        float stride=.65f+1.15f*rng.NextSingle();
        float through=rng.NextSingle();
        int width=rng.Next(4,9);
        while(!check.Expired && front.Count>0)
        {
            var options=new List<Node>();
            int arcs=0;
            foreach(var n in front)
            {
                options.Add(n);
                var home=w.BasePosition-n.P;
                var u=home/Math.Max(.001f,home.Length);
                var delta=tail.End.Rotate(n.A-n.Reference);
                var aim=gate.ColliderCenter-n.P-w.Physics.Offset.Rotate(n.A);
                float shift=Point2.Dot(aim+wish-delta,u);
                if(Pull(n,shift) is {} drawn)options.Add(drawn);
                if(Pull(n,.02f+Math.Min(5,Math.Max(.4f,shift))*rng.NextSingle()) is {} partial)options.Add(partial);
                float side=Point2.Cross(aim,u);
                float r=gate.ColliderRadius+w.Physics.Radius-.07f;
                if(Math.Abs(side)<r && Pull(n,Point2.Dot(aim,u)) is {} landing)options.Add(landing);
                if(arcs<3 && sim.TouchingVortex(n.P,n.A,0)!=null)
                {
                    Corner(n,tail,gate,options);
                    arcs++;
                }
            }
            if(tail.Length>.05f && rng.Next(3)==0)
                options.AddRange(Steer(front[0],tail,endGoal));
            float next=Math.Min(tail.Length,stride*(.55f+.9f*rng.NextSingle()));
            bool done=tail.Length-next<.065f;
            var piece=done?tail:tail.Prefix(next);
            var rest=done?Polyline.Empty:tail.TailRelative(next);
            var ranked=new List<(Node node,double rank,bool touch)>();
            foreach(var n in options)
            {
                if(check.Expired)return;
                if(arrivals.Count<18)SplitForGate(n,tail,gate,wish,arrivals);
                if(tail.Length<.001f)continue;
                var moved=Stir(n,piece,done);
                if(moved==null)continue;
                var tip=moved.P+rest.End.Rotate(moved.A-moved.Reference);
                var g=sim.TouchingVortex(moved.P,moved.A,0);
                bool touch=g!=null;
                var bonus=g==null?0:Math.Clamp(Gap(moved.P,gate)-Gap(g.ColliderCenter,gate)+g.ColliderRadius,0,4);
                var rank=.28*Gap(moved.P,gate)+.72*Gap(tip,gate)+.06*tip.DistanceTo(endGoal)
                    +1.15*(1-moved.Hp)-(.2+through)*bonus+.5*rng.NextDouble();
                ranked.Add((moved,rank,touch));
            }
            if(ranked.Count==0)return;
            front.Clear();
            var seen=new HashSet<(int,int,int)>();
            foreach(var (n,_,touch) in ranked.OrderBy(t=>t.rank))
            {
                if(!seen.Add(((int)MathF.Round(n.P.X*4),(int)MathF.Round(n.P.Y*4),(int)(n.Hp*3))))continue;
                front.Add(n);
                if(done || touch || front.Count==1 && rng.Next(5)==0)history.Offer(this,gate,new(n,rest));
                if(front.Count>=width)break;
            }
            if(done)
            {
                foreach(var n in front)
                {
                    SplitForGate(n,Polyline.Empty,gate,wish,arrivals);
                    if(n.P.DistanceTo(goal)<req.ContactRadius+3)Inspect(n);
                }
                Marks().Offer(this,front);
                return;
            }
            tail=rest;
        }
    }

    public void Focus(Cursor first,RecipePlan incumbent)
    {
        Ask(incumbent);
        PortalPass(first,incumbent);
    }

    bool PortalPass(Cursor first,RecipePlan? plan)
    {
        var pool=check.Corridor!;
        catalog??=new MaterialChainPlanner(req,field).Stock
            .Select(p=>(p,check.Prices.Price(p.Definition.Id))).ToArray();
        if(catalog.Length==0)return false;
        // Pick the first post-collection crossing learned from this run,
        // with some lanes still discovering alternatives from terrain.
        VortexDefinition? gate=null;
        Point2 wish=default;
        double budget=check.Room;
        if(plan!=null && rng.Next(6)!=0)
        {
            bool after=false;
            double paid=0;
            for(int i=0;i<plan.Steps.Count;i++)
            {
                var op=plan.Steps[i];
                if(op.Action==RecipeAction.Collect)after=true;
                if(op.Action==RecipeAction.Ingredient)paid+=check.Prices.Price(op.IngredientId);
                if(op.Action==RecipeAction.Salt)paid+=op.Amount*check.Prices.Price(op.IngredientId);
                if(!after || op.Action!=RecipeAction.Vortex)continue;
                gate=w.Map.Vortexes.First(v=>"vortex:"+v.Id==op.IngredientId);
                budget=Math.Min(budget,paid+8);
                for(int j=i+1;j<plan.Steps.Count && op.ExpectedRemainingPathLength>.01f;j++)
                {
                    var next=plan.Steps[j];
                    if(next.Action==RecipeAction.Ingredient || next.Action==RecipeAction.Vortex)break;
                    wish=next.ExpectedPosition!.Value-gate.ExitCenter;
                    if(next.ExpectedRemainingPathLength<.01f)break;
                }
                break;
            }
        }
        Cursor? example=null;
        if(gate==null && Exits.Observed(rng,check.Room) is {} seen)
        {
            example=seen;
            gate=w.Map.Vortexes.First(g=>"vortex:"+g.Id==seen.N.Step!.IngredientId);
            budget=Math.Min(check.Room,PriceOf(seen.N)+9);
            wish=seen.Delta;
            Interlocked.Increment(ref pool.Observed);
        }
        if(gate==null)
        {
            var request=RequestGate(first);
            if(request==null)return false;
            gate=request.Gate;
            wish=request.Aim-gate.ExitCenter;
        }
        if(wish.Length<.1f || rng.Next(4)==0)
            wish=check.Future!.Guide(gate.ExitCenter,rng.Next(3)==0).At-gate.ExitCenter;
        if(wish.Length>5)wish*=5/wish.Length;
        if(rng.Next(4)==0)wish=default;
        var seed=pool.Pick(this,gate,first);
        // Reopen the last ordinary throw or one before it. At the chosen
        // boundary the paid queue must really be empty. Never jump past
        // collection, assume that a partial stir finished, or drop a tail.
        if(rng.Next(4)==0)
        {
            example??=Exits.Observed(rng,check.Room,"vortex:"+gate.Id);
            if(example is {} route)
            {
                int skip=rng.Next(3);
                bool rewound=false;
                for(var it=route.N.Prev;it?.Step!=null;it=it.Prev)
                {
                    if(it.Step.Action==RecipeAction.Collect)break;
                    if(it.Step.Action!=RecipeAction.Ingredient || it.Prev is not {} before)continue;
                    var anchor=before;
                    while(anchor.Step?.Action is RecipeAction.Pour or RecipeAction.Salt or RecipeAction.VortexArc)
                        anchor=anchor.Prev!;
                    bool dry=anchor.Step is { Action:RecipeAction.Stir,StirToEnd:true }
                        or { Action:RecipeAction.Ingredient,IsTeleportation:true,QueueOnly:false };
                    if(!dry)continue;
                    rewound=true;
                    seed=new(before with {Reference=before.A},Polyline.Empty);
                    if(skip--==0)break;
                }
                if(rewound)
                    Interlocked.Increment(ref pool.Rewinds);
            }
        }
        double cap=pool.Budget(gate,budget);
        if(PriceOf(seed.N)>cap+.0001)return false;
        Attempts++;
        saltLimit=int.MaxValue;
        costWeight=.6f;
        var arrivals=new List<(Cursor c,double score)>();
        var n=seed.N;
        var path=seed.Remaining.Rotate(n.A-n.Reference);
        n=n with {Reference=n.A};
        if(path.Length>.01f && (rng.Next(3)!=0 || PriceOf(n)+catalog.Min(x=>x.price)>cap))
            CarryAcross(new(n,path),gate,wish,arrivals);
        else
        {
            var pos=n.P+path.End;
            var room=cap-PriceOf(n);
            var menu=new List<(Leg leg,double score)>();
            var ratio=1.25+1.45*rng.NextDouble();
            var before=Gap(pos,gate);
            foreach(var (herb,price) in catalog)
            {
                if(price>room+.0001 || herb.Definition.IsTeleportation)continue;
                double best=double.PositiveInfinity;
                float chosen=1;
                void Rate(float grind)
                {
                    var tip=herb.EndAtGrind(grind);
                    var p=pos+tip;
                    float delta=Gap(p,gate)-before;
                    var score=ratio*delta+.04*p.DistanceTo(gate.ColliderCenter+wish)+rng.NextDouble()*.75;
                    if(score<best){chosen=grind;best=score;}
                }
                foreach(var tpl in herb.Templates)Rate(tpl.Grind);
                Rate(rng.NextSingle());
                // Include the full curve for an early interception. Its
                // endpoint can go in the wrong direction before teleporting.
                if(before<herb.Full.Length+2)
                {
                    for(int i=0;i<=12;i++)
                    {
                        var hit=herb.Full.AtDistance(herb.Full.Length*i/12);
                        var gap=Gap(pos+hit,gate);
                        if(gap>2)continue;
                        var error=(herb.Full.End-hit-wish).Length;
                        double score=ratio*(gap-before)+.3*error-1.5;
                        if(score<best){chosen=1;best=score;}
                    }
                }
                menu.Add((new(herb,chosen,price,herb.EndAtGrind(chosen)),price+best+2*rng.NextDouble()));
            }
            if(menu.Count==0)return false;
            var sorted=menu.OrderBy(x=>x.score).ToArray();
            int pick=(int)(Math.Pow(rng.NextDouble(),2.45)*Math.Min(7,sorted.Length));
            var l=sorted[pick].leg;
            float fraction=rng.Next(5) switch {0=>1,1=>rng.NextSingle(),_=>l.Grind};
            var id=l.Herb.Definition.Id;
            var add=n.Next(new RecipeStep(id,id,fraction,"",n.P,RecipeAction.Ingredient,n.A,
                queueOnly:true),n.Hp,n.Hp) with {Paid=n.Paid+l.Price};
            var curve=l.Herb.AtGrind(fraction);
            if(path.Length>.001f)curve=path.Append(curve);
            if(rng.Next(7)==0)
            {
                int wanted=(int)MathF.Round(TierRules.DeltaAngle(Heading(curve.End),Heading(gate.ColliderCenter-n.P))/grain);
                int limit=(int)Math.Min(38,Math.Max(0,(cap-PriceOf(add))/Math.Max(.01,saltPrice)));
                add=Turn(add,Math.Clamp(wanted,-limit,limit))??add;
            }
            CarryAcross(new(add,curve),gate,wish,arrivals);
        }
        // One approach lane expands the middle continuously. The other
        // periodically spends a pass carrying a promising tail beyond it.
        if(lane%12==0 && !check.Expired && rng.Next(11)==0 &&
           pool.UsefulExit(gate,rng,check.Room) is {} saved)
        {
            var remaining=saved.Remaining.Rotate(saved.N.A-saved.N.Reference);
            transfer=new Cursor(saved.N with {Reference=saved.N.A},remaining);
            openings=null;
            startingAtExit=true;
            Interlocked.Increment(ref pool.Landings);
            if(rng.Next(6)==0)Walk(true);else JointSweep();
        }
        if(arrivals.Count==0)return true;
        foreach(var (c,_) in arrivals.OrderBy(x=>x.score).Take(3))
        {
            if(check.Expired)break;
            Archive.Offer(this,c);
            Bid(c);
            if(plan!=null)RejoinExit(c,plan);
        }
        if(!check.Expired && lane%12==0 && rng.Next(6)==0)
        {
            var picked=arrivals.MinBy(t=>t.score).c;
            var carried=picked.Remaining.Rotate(picked.N.A-picked.N.Reference);
            transfer=new Cursor(picked.N with {Reference=picked.N.A},carried);
            openings=null;
            startingAtExit=true;
            Interlocked.Increment(ref pool.Landings);
            if(rng.Next(5)==0)Walk(true);else JointSweep();
        }
        return true;
    }
}
