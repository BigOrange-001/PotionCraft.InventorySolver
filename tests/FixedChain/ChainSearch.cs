// Arc length, rather than number of actions, synchronizes alternative trajectories.
// The headings are continuous until projected onto the game's integer salt increments.
sealed partial class ChainSearch
{
    internal sealed record Node(Point2 P,float A,float Hp,float Min,int Salt,float Reference,
        Node? Prev=null,RecipeStep? Step=null,double Paid=0)
    {
        public Node Next(RecipeStep s,float hp,float low,int extra=0) =>
            new(s.ExpectedPosition!.Value,s.ExpectedAngle,hp,Math.Min(Min,low),Salt+extra,Reference,this,s,Paid);
    }

    readonly Acceptance check;
    readonly int lane;
    readonly Random rng;
    readonly SearchRequest req;
    readonly WorldSnapshot w;
    readonly ObstaclePotential field;
    readonly BrewingSimulator sim;
    readonly IngredientPathProfile[] fixedProfiles;
    IngredientPathProfile[] profiles=[];
    int saltLimit;
    float nearestTip;
    bool hitTarget;
    readonly double saltPrice;
    readonly Point2 goal;
    readonly float grain;
    readonly string positive,negative;
    public long Attempts,Moves,MacroTrials;
    public float Closest;

    public ChainSearch(Acceptance acceptance,ObstaclePotential field,int lane)
    {
        check=acceptance;
        this.field=field;
        this.lane=lane;
        rng=new Random(314159+lane*127);
        req=check.Request;
        w=req.World;
        sim=new BrewingSimulator(w.Map,w.Physics,allowVortex:true,useAtlas:false);
        goal=req.Target.Position;
        Closest=req.Snapshot.Brew!.Position.DistanceTo(goal);
        fixedProfiles=check.Chain?.Select(id=>new IngredientPathProfile(w.Ingredients.Single(d=>d.Id==id),100000)).ToArray()??[];
        var salts=w.Salts;
        if (salts.SunDeltaDegrees==0 || Math.Abs(salts.SunDeltaDegrees+salts.MoonDeltaDegrees)>.00001f)
            throw new NotSupportedException("Expected symmetric rotation salts");
        grain=Math.Abs(salts.SunDeltaDegrees);
        positive=salts.SunDeltaDegrees>0?salts.SunId:salts.MoonId;
        negative=positive==salts.SunId?salts.MoonId:salts.SunId;
        saltPrice=Math.Min(check.Prices.Price(positive),check.Prices.Price(negative));
    }

    Node? Turn(Node n,int units)
    {
        if (units==0) return n;
        if (n.Salt+Math.Abs(units)>saltLimit) return null;
        var delta=units*grain;
        var result=sim.RotateInPlace(n.P,n.A,delta,n.Hp);
        if (!result.Success || result.Minimum<check.Floor) return null;
        return n.Next(new RecipeStep(units>0?positive:negative,"",0,"",n.P,RecipeAction.Salt,
            n.A+delta,amount:Math.Abs(units)),result.Health,result.Minimum,Math.Abs(units));
    }

    Node? Stir(Node n,Polyline segment,bool end)
    {
        Moves++;
        var path=segment.Rotate(n.A-n.Reference);
        var move=sim.StirPhysical(n.P,path,n.A,n.Hp);
        if (!move.Success || move.Minimum<check.Floor) return null;
        return n.Next(new RecipeStep("","",0,"",move.EndPosition,RecipeAction.Stir,n.A,
            segment.Length,stirToEnd:end),move.Health,move.Minimum);
    }

    Node? Water(Node n,float distance)
    {
        var axis=w.BasePosition-n.P;
        if (distance<.01f || distance>axis.Length) return null;
        var q=n.P+axis*(distance/axis.Length);
        var move=sim.Pour(n.P,q,w.BasePosition,n.A,w.BaseAngle,w.PourDegreesPerUnit,n.Hp,out var a);
        if (!move.Success || move.Minimum<check.Floor) return null;
        return n.Next(new RecipeStep("base:"+req.Snapshot.BaseId,"",0,"",q,RecipeAction.Pour,a,distance),
            move.Health,move.Minimum);
    }

    Node? Jump(Node n,Polyline? remaining=null)
    {
        var gate=sim.TouchingVortex(n.P,n.A,0);
        if (gate==null) return null;
        const float heat=.45f;
        var move=sim.SimulateVortex(gate,n.P,n.A,n.Hp,heat,out _);
        if (!move.Success || move.Minimum<check.Floor) return null;
        var exit=n.Next(new RecipeStep("vortex:"+gate.Id,"",0,"",gate.ExitCenter,RecipeAction.Vortex,n.A,
            targetHeat:heat),move.Health,move.Minimum);
        if(check.Shared && remaining!=null)Exits.Offer(this,exit,remaining);
        return exit;
    }

    // Project the water ray onto each collider. A projection only proposes an
    // entry. Both the approach and the spiral must survive forward simulation.
    IEnumerable<Node> Free(Node n,bool full,Polyline? remaining=null)
    {
        var direct=Jump(n,remaining);
        if (direct!=null) yield return direct;
        var toBase=w.BasePosition-n.P;
        if (toBase.Length<.01f) yield break;
        var u=toBase/toBase.Length;
        var body=n.P+w.Physics.Offset.Rotate(n.A);
        foreach (var g in w.Map.Vortexes)
        {
            var c=g.ColliderCenter-body;
            float radius=g.ColliderRadius+w.Physics.Radius;
            float t=Point2.Dot(c,u),off=Math.Abs(Point2.Cross(c,u));
            if (off>=radius || t<=0 || t>toBase.Length || (!full && t>10)) continue;
            float half=MathF.Sqrt(radius*radius-off*off);
            for (int j=0;j<(full?3:1);j++)
            {
                var near=Water(n,t+(j==0?0:j==1?-.8f:.8f)*half);
                if (near!=null && Jump(near,remaining) is {} exit) yield return exit;
            }
        }
    }

    void Finish(Node n)
    {
        if (n.Salt>saltLimit) return;
        float d=n.P.DistanceTo(goal);
        Closest=Math.Min(Closest,d);
        nearestTip=Math.Min(nearestTip,d);
        if ((n.P+w.Physics.Offset.Rotate(n.A)).DistanceTo(goal)>req.ContactRadius-.005f ||
            w.Tiers.Tier(d,Math.Abs(TierRules.DeltaAngle(n.A,req.Target.Rotation)),float.PositiveInfinity)!=check.Tier ||
            sim.TouchingVortex(n.P,n.A)!=null) return;
        hitTarget=true;
        var steps=new Stack<RecipeStep>();
        steps.Push(new RecipeStep("effect:"+req.Target.EffectId,"",0,"",n.P,RecipeAction.Collect,n.A,amount:check.Tier));
        for (var it=n;it?.Step!=null;it=it.Prev) steps.Push(it.Step);
        check.Try(steps.ToArray(),lane,inBridge?"cross-finish":inSweep?"joint-motion":check.Future!=null?(resuming?"back-resume":"back-cost"):
            regional?(resuming?"resume":"regions"):"ordinary");
    }

    static float Heading(Point2 v)=> MathF.Atan2(v.Y,v.X)*(180/MathF.PI);
    float Rank(Node n,Point2 future,float bias,float saltWeight)
    {
        var distance=n.P.DistanceTo(goal);
        var fieldCost=field.DistanceAt(n.P);
        var estimate=float.IsFinite(fieldCost)?Math.Min(distance+12,fieldCost):distance+8;
        float miss=(n.P+future.Rotate(n.A-n.Reference)).DistanceTo(goal);
        return (1-bias)*distance + bias*estimate + miss*endWeight + saltWeight*n.Salt
            + (1-n.Hp)*1.35f + (1-n.Min)*.25f + rng.NextSingle()*noise;
    }

    float endWeight,noise;
    int width;
    List<Node> Select(List<Node> choices,Point2 future,float bias,float weight)
    {
        var ranked=choices.Select(n=>(node:n,score:Rank(n,future,bias,weight))).OrderBy(x=>x.score);
        var selected=new List<Node>();
        var cells=new HashSet<(int,int,int)>();
        var places=new Dictionary<(int,int),int>();
        foreach (var (n,_) in ranked)
        {
            int x=(int)MathF.Round(n.P.X*2),y=(int)MathF.Round(n.P.Y*2);
            int heading=(int)MathF.Round(TierRules.DeltaAngle(n.Reference,n.A)/8);
            if (!cells.Add((x,y,heading))) continue;
            var count=places.GetValueOrDefault((x,y));
            if (count>=3) continue;
            places[(x,y)]=count+1;
            selected.Add(n);
            if (selected.Count>=width) break;
        }
        return selected;
    }

    Cursor? transfer;
    Polyline OpeningPath=>transfer?.Remaining??req.RemainingPath;
    Node Original()
    {
        var b=req.Snapshot.Brew!;
        return new Node(b.Position,b.Angle,b.Health,b.Health,0,b.Angle);
    }
    List<Node>? openings;
    List<Node> Openings()
    {
        if(openings!=null) return openings;
        var root=transfer?.N??Original();
        var all=new List<Node>{root};
        all.AddRange(Free(root,true,OpeningPath));
        foreach(var f in all.Skip(1).ToArray()) all.AddRange(Free(f,true,OpeningPath));
        openings=all;
        return all;
    }

    public IEnumerable<Point2> OpeningTips() => Openings().Select(n=>
        n.P+req.RemainingPath.End.Rotate(n.A-n.Reference)).Distinct();

    public void Once()
    {
        regional=false;
        Attempt();
        Attempts++;
    }

    void Attempt()
    {
        var proposal=check.Pool?.Pick(rng,lane,Attempts);
        profiles=proposal?.Links??fixedProfiles;
        var key=proposal?.Key??string.Join("/",profiles.Select(p=>p.Definition.Id));
        var cost=proposal?.Cost??profiles.Sum(p=>check.Prices.Price(p.Definition.Id));
        var limit=check.Limit(key,(lane+Attempts)%4==0);
        if (cost>limit+1e-5) return;
        saltLimit=saltPrice<=0?int.MaxValue:(int)Math.Min(int.MaxValue,Math.Floor((limit-cost+1e-5)/saltPrice));
        nearestTip=float.MaxValue;
        hitTarget=false;
        MacroTrials++;
        Search(proposal);
        check.Pool?.Record(key,nearestTip,hitTarget);
    }

    void Search(MaterialChainPlanner.Proposal? proposal)
    {
        int mode=(int)((lane+Attempts)%6);
        bool economy=mode>=3;
        int budget=mode==3 && Attempts>0?0:mode==4 && Attempts>0?rng.Next(1,40):int.MaxValue;
        float bias=(mode%3)*.42f;
        float price=economy?.08f+rng.NextSingle()*.19f:rng.NextSingle()*.006f;
        endWeight=economy?.7f+rng.NextSingle():rng.NextSingle()*.22f;
        noise=rng.NextSingle()*.55f;
        width=Attempts==0?22:rng.Next(30,85);
        float stride=economy?2.7f+rng.NextSingle()*4:1.25f+rng.NextSingle()*2;
        bool together=(lane+Attempts/2)%2==0 && !profiles.Any(p=>p.Definition.IsTeleportation);
        var front=new List<Node>(Openings());
        if(profiles.Length==0) foreach(var n in front) Finish(n);
        var parts=new List<(Polyline path,List<(string id,float grind)> adds,float finalStart)>{(req.RemainingPath,[],0)};
        for(int i=0;i<profiles.Length;i++)
        {
            var grind=proposal!=null && (Attempts==0 || rng.Next(4)==0)?proposal.Grinds[i]:
                Attempts==0 || rng.Next(3)==0?1:rng.NextSingle();
            var shape=profiles[i].AtGrind(grind);
            var add=(profiles[i].Definition.Id,grind);
            if (!together) parts.Add((shape,[add],0));
            else
            {
                var prev=parts[^1];
                prev.adds.Add(add);
                parts[^1]=(prev.path.Append(shape),prev.adds,prev.path.Length);
            }
        }
        for(int index=0;index<parts.Count;index++)
        {
            var (path,adds,finalStart)=parts[index];
            if(index>0 && profiles[index-1].Definition.IsTeleportation)
            {
                var arrivals=new List<Node>();
                var (id,grind)=adds.Single();
                foreach(var n in front)
                {
                    Moves++;
                    var jump=sim.Teleport(n.P,path,n.A,n.Hp);
                    var at=n.P+path.End;
                    if(!jump.Success || jump.Minimum<check.Floor || !sim.InitialPositionAllowed(at)) continue;
                    var moved=n.Next(new RecipeStep(id,id,grind,"",at,RecipeAction.Ingredient,n.A,
                        isTeleportation:true),jump.Health,jump.Minimum);
                    arrivals.Add(moved);
                    arrivals.AddRange(Free(moved,false));
                }
                front=arrivals;
                if(index==parts.Count-1) foreach(var n in front) Finish(n);
                if(front.Count==0 || check.Expired) return;
                continue;
            }
            for(int k=0;k<front.Count;k++)
            {
                var n=front[k];
                if(index>0) n=n with {Reference=n.A};
                foreach(var (id,grind) in adds)
                    n=n.Next(new RecipeStep(id,id,grind,"",n.P,RecipeAction.Ingredient,n.A,queueOnly:true),n.Hp,n.Hp);
                front[k]=n;
            }
            var later=parts.Skip(index+1).Aggregate(new Point2(),(p,q)=>p+q.path.End);
            var remaining=path;
            var units=new HashSet<int>();
            while(remaining.Length>.0001f && front.Count>0 && !check.Expired)
            {
                float dist=Math.Min(remaining.Length,stride*(.8f+.4f*rng.NextSingle()));
                bool end=remaining.Length-dist<.15f;
                if(end) dist=remaining.Length;
                var piece=end?remaining:remaining.Prefix(dist);
                var rest=end?Polyline.Empty:remaining.TailRelative(dist);
                var next=new List<Node>();
                bool last=index==parts.Count-1 && path.Length-rest.Length>finalStart+.01f;
                float minStep=Math.Max(.02f,finalStart-(path.Length-remaining.Length)+.02f);
                foreach(var n in front)
                {
                    if(check.Expired) return;
                    units.Clear();
                    units.Add(0);
                    float current=Heading(piece.End)+n.A-n.Reference;
                    void Aim(Point2 target,float offset=0) =>
                        units.Add((int)MathF.Round(TierRules.DeltaAngle(current,Heading(target-n.P)+offset)/grain));
                    Aim(goal);
                    Aim(field.TurningWaypoint(n.P,dist+1));
                    foreach(int sign in new[]{-1,1})
                    {
                        units.Add(sign);
                        units.Add(sign*rng.Next(2,15));
                        units.Add(sign*rng.Next(16,80));
                        Aim(goal,sign*(8+18*rng.NextSingle()));
                        Aim(goal,sign*(30+55*rng.NextSingle()));
                    }
                    foreach(var gate in w.Map.Vortexes)
                        if (gate.ColliderCenter.DistanceTo(n.P)<dist+4) Aim(gate.ColliderCenter);
                    foreach(int turn in units)
                    {
                        if (Math.Abs(turn)>budget-n.Salt) continue;
                        var rotated=Turn(n,turn);
                        if (rotated==null) continue;
                        if (last && n.P.DistanceTo(goal)<dist+req.ContactRadius)
                        {
                            // Intersect the moving tip with the collection disk before
                            // consuming this span. Do not require a hit at the end.
                            var local=(goal-n.P).Rotate(n.Reference-rotated.A);
                            float nearest=float.MaxValue,arc=0,hit=0;
                            for(int j=1;j<piece.Points.Count;j++)
                            {
                                var a=piece.Points[j-1];var v=piece.Points[j]-a;
                                float length=v.Length;
                                if(length<=0) continue;
                                float t=Math.Clamp(Point2.Dot(local-a,v)/length,Math.Max(0,Math.Min(length,minStep-arc)),length);
                                float miss=(a+v*(t/length)).DistanceTo(local);
                                if(arc+t>=minStep && miss<nearest) { nearest=miss;hit=arc+t; }
                                arc+=length;
                            }
                            if(nearest<req.ContactRadius && hit>=minStep && hit<dist-.003f &&
                                Stir(rotated,piece.Prefix(hit),false) is {} hitNode) Finish(hitNode);
                        }
                        if (Stir(rotated,piece,end) is not {} moved) continue;
                        next.Add(moved);
                        if (last) Finish(moved);
                    }
                }
                remaining=rest;
                var future=remaining.End+later;
                front=Select(next,future,bias,price);
                var free=new List<Node>();
                foreach(var n in front)
                {
                    free.AddRange(Free(n,false));
                    var axis=w.BasePosition-n.P;
                    if (axis.Length<.01f) continue;
                    var projection=Point2.Dot(goal-n.P,axis)/axis.Length;
                    if (projection>0 && Water(n,projection) is {} pour) free.Add(pour);
                    if (Water(n,.08f+2.7f*rng.NextSingle()) is {} shortPour) free.Add(shortPour);
                    if(budget<40)
                    {
                        if (Water(n,.01f+.36f*rng.NextSingle()) is {} small) free.Add(small);
                        var predicted=n.P+future.Rotate(n.A-n.Reference);
                        var optimal=Point2.Dot(goal-predicted,axis)/axis.Length;
                        if (Water(n,optimal) is {} fit) free.Add(fit);
                    }
                }
                if (last) foreach(var f in free) Finish(f);
                front.AddRange(free);
                front=Select(front,future,bias,price);
            }
            if(front.Count==0 || check.Expired) return;
            if (profiles.Length==0 && path.Length>0 && check.Pool!=null && (lane+Attempts)%4==0)
                check.Pool.Handoff(front.Take(5).Select(n=>n.P));
        }
    }

    // Start directly at the supplied snapshot. Use the same continuation
    // search and salt refinement policy as a two-effect handoff.
    public void RunRegions()
    {
        RecipePlan? last=null;
        int passes=0;
        while(!check.Expired)
        {
            if(lane%6==0 && check.Best is {} best && best.SaltGrains>0 && (last!=best || passes<3))
            {
                passes=last==best?passes+1:1;
                last=best;
                Simplify(best);
            }
            else if(check.Transverse && check.Best is {} route && WantsBridge() && Bridge(route)) continue;
            else if(check.JointMotion && (lane%3!=0 || lane==0 && Attempts%3!=0)) JointSweep();
            else Walk(true);
        }
    }

    public void Run()
    {
        RecipePlan? last=null;
        int passes=0;
        while(!check.Expired)
        {
            if (lane%7==1 && check.Best is {} best && best.SaltGrains>0 && Attempts%3!=0 &&
                (last!=best || passes<Math.Min(8,best.Steps.Count)))
            {
                passes=last==best?passes+1:1;
                last=best;
                Simplify(best);
            }
            else Attempt();
            Attempts++;
        }
    }

    // This uses only solutions certified in this process. Reduce opposing
    // turns together to keep the downstream direction approximately fixed.
    public void Simplify(RecipePlan source)
    {
        var steps=source.Steps;
        var salts=Enumerable.Range(0,steps.Count).Where(i=>steps[i].Action==RecipeAction.Salt).ToArray();
        for (int k=0;k<36 && !check.Expired && source==check.Best;k++)
        {
            int i=salts[rng.Next(salts.Length)],j=salts[rng.Next(salts.Length)];
            bool pair=steps[i].IngredientId!=steps[j].IngredientId;
            int cap=pair?Math.Min(steps[i].Amount,steps[j].Amount):steps[i].Amount;
            int cut=rng.Next(2)==0?cap:rng.Next(1,cap+1);
            var proposal=new List<RecipeStep>();
            for (int m=0;m<steps.Count;m++)
            {
                var s=steps[m];
                if (m==i || (pair && m==j))
                {
                    if (s.Amount==cut) continue;
                    s=new RecipeStep(s.IngredientId,"",0,"",s.ExpectedPosition,s.Action,s.ExpectedAngle,amount:s.Amount-cut);
                }
                if (s.Action==RecipeAction.Stir && proposal.LastOrDefault()?.Action==RecipeAction.Stir && rng.Next(2)==0)
                {
                    var prev=proposal[^1];
                    proposal.RemoveAt(proposal.Count-1);
                    s=new RecipeStep("","",0,"",s.ExpectedPosition,s.Action,s.ExpectedAngle,
                        prev.TravelDistance+s.TravelDistance,s.StirToEnd);
                }
                proposal.Add(s);
            }
            check.Try(proposal.ToArray(),lane);
        }
    }
}
