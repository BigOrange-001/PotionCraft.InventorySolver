// Replan after every throw, preserving the physical prefix for final verification.
// This complements complete queue proposals when a free move changes the corridor.
sealed partial class ChainSearch
{
    (IngredientPathProfile profile,double price)[]? catalog;
    double PriceOf(Node n) => n.Paid+n.Salt*saltPrice;

    void Inspect(Node n)
    {
        if(PriceOf(n)>check.Room+1e-5) return;
        if(n.P.DistanceTo(goal)<check.Closest)check.Closest=n.P.DistanceTo(goal);
        float radius=req.ContactRadius;
        if(n.P.DistanceTo(goal)<=radius) Finish(n);
        var axis=w.BasePosition-n.P;
        if(axis.Length<.001f) return;
        var u=axis/axis.Length;
        var d=goal-n.P;
        float t=Point2.Dot(d,u),off=Math.Abs(Point2.Cross(d,u));
        if(t<0 || off>=radius) return;
        float half=MathF.Sqrt(radius*radius-off*off);
        // The centre of the effect may be the wrong tier. Also test both
        // sides of the contact interval, with room for numerical drift.
        foreach(float pull in new[]{t-.84f*half,t,t+.84f*half})
            if(Water(n,pull) is {} landed) Finish(landed);
    }

    void FreeLandings(Node n,List<Node> next,bool broad)
    {
        if(PriceOf(n)>check.Room+1e-5) return;
        Inspect(n);
        next.Add(n);
        float radius=n.P.DistanceTo(w.BasePosition);
        if(radius<.02f) return;
        var direction=(w.BasePosition-n.P)/radius;
        if(regional)
        {
            var wish=DrawToward(n,default);
            if(Pull(n,wish) is {} landed)
            {
                next.Add(landed);
                if(Jump(landed,Polyline.Empty) is {} moved) next.Add(moved);
            }
            if(wish>.35f && Pull(n,wish*(.1f+.85f*rng.NextSingle())) is {} partial)
                next.Add(partial);
            if(sim.TouchingVortex(n.P,n.A,0)!=null)
                foreach(var spin in Swirl(n,default))
                {
                    next.Add(spin);
                    Inspect(spin);
                }
        }
        var projected=Point2.Dot(goal-n.P,direction);
        var pulls=broad ? new[]{projected,projected*.5f,rng.NextSingle()*radius,.2f+5*rng.NextSingle()}
            : new[]{projected,.1f+7*rng.NextSingle()};
        foreach(float distance in pulls)
            if(Water(n,distance) is {} moved) next.Add(moved);
        foreach(var exit in Free(n,broad,Polyline.Empty))
        {
            Inspect(exit);
            next.Add(exit);
        }
        if(!regional && sim.TouchingVortex(n.P,n.A,0) is {} gate)
        {
            float size=gate.ColliderCenter.DistanceTo(n.P);
            foreach(float sweep in new[]{.7f,1.6f,3f,4.7f})
            {
                float arc=size*sweep;
                if(arc<.1f) continue;
                var motion=sim.FollowArc(gate,n.P,n.A,n.Hp,arc,coolBeforeMotion:true);
                if(!motion.Success || motion.Minimum<check.Floor) continue;
                var arcStop=n.Next(new RecipeStep("vortex:"+gate.Id,"",0,"",motion.EndPosition,
                    RecipeAction.VortexArc,n.A,arc),motion.Health,motion.Minimum);
                next.Add(arcStop);
                if(Water(arcStop,.1f+2*rng.NextSingle()) is {} shift) next.Add(shift);
            }
        }
    }

    // Look for a stop inside an ordinary ingredient even if its endpoint
    // would pass through a wall or leave the contact disk altogether.
    void Along(Node start,Polyline curve)
    {
        var r=req.ContactRadius;
        if(start.P.DistanceTo(goal)>curve.Length+r) return;
        var d=(goal-start.P).Rotate(start.Reference-start.A);
        float traveled=0;
        for(int i=1;i<curve.Points.Count;i++)
        {
            var a=curve.Points[i-1];var v=curve.Points[i]-a;
            float len=v.Length;
            if(len<1e-7f) continue;
            float t=Math.Clamp(Point2.Dot(d-a,v)/len,0,len);
            var q=a+v*(t/len);
            if(traveled+t>.05f && q.DistanceTo(d)<r*.86f)
            {
                if(Stir(start,curve.Prefix(traveled+t),false) is {} hit) Inspect(hit);
                return;
            }
            traveled+=len;
        }
    }

    public void Walk(bool useRegions=false)
    {
        regional=useRegions;
        pendingCuts.Clear();
        swirls.Clear();
        Attempts++;
        catalog??=new MaterialChainPlanner(req,field).Stock
            .Select(p=>(p,check.Prices.Price(p.Definition.Id))).ToArray();
        if(catalog.Length==0 || check.Room<0) return;
        int span=rng.Next(20,52);
        double greed=1.65+rng.NextDouble()*3.25;
        double mix=.83+.17*rng.NextDouble();
        double jitter=.1+rng.NextDouble()*2;
        // A portal or a large crystal can jump many contours in one
        // operation. Reserve part of the beam for cheaper, slower progress.
        bool frugal=regional && rng.Next(3)!=0;
        costWeight=check.Future==null?0:.47f+.49f*rng.NextSingle();
        if(regional)
        {
            span=frugal?rng.Next(32,52):rng.Next(20,39);
            greed=1.7+rng.NextDouble()*2.65;
            mix=.96+.04*rng.NextDouble();
        }
        saltLimit=int.MaxValue;
        double Estimate(Point2 p,float health=1)
        {
            var distance=p.DistanceTo(goal);
            var remaining=Guidance(p,health);
            if(!float.IsFinite(remaining)) remaining=field.DistanceAt(p)+6;
            return (1-mix)*distance+mix*remaining;
        }
        double Score(Node n)=>PriceOf(n)+greed*Estimate(n.P,n.Hp)+(1-n.Hp)*2+(1-n.Min)*.7+jitter*rng.NextDouble();
        List<Node> Beam(List<Node> raw)
        {
            var unique=new HashSet<(int,int,int,int)>();
            var best=new List<Node>(span);
            IEnumerable<Node> Ranked()
            {
                var ranked=raw.OrderBy(Score).ToArray();
                if(frugal)
                {
                    var groups=new HashSet<(int,int,int)>();
                    int count=0;
                    foreach(var n in ranked.OrderBy(x=>PriceOf(x)+1.12*Estimate(x.P,x.Hp)+2*(1-x.Hp)))
                    {
                        if(PriceOf(n)>check.Room+1e-5 || !groups.Add(((int)Math.Round(n.P.X/1.5),
                            (int)Math.Round(n.P.Y/1.5),(int)(PriceOf(n)/10)))) continue;
                        yield return n;
                        if(++count>=span/3)break;
                    }
                }
                foreach(var n in ranked)yield return n;
            }
            foreach(var n in Ranked())
            {
                var key=((int)Math.Round(n.P.X*1.4),(int)Math.Round(n.P.Y*1.4),
                    (int)Math.Round(TierRules.DeltaAngle(0,n.A)/30),regional?(int)(n.Hp*2):0);
                if(!unique.Add(key) || PriceOf(n)>check.Room+1e-5) continue;
                best.Add(n);
                if(best.Count>=span) break;
            }
            return best;
        }
        var batch=new List<Node>();
        resuming=false;
        if(!startingAtExit && regional && rng.Next(5)<(frugal?2:3))
        {
            foreach(var mark in Marks().Pick(rng,check.Room))
                FreeLandings(mark,batch,false);
            resuming=batch.Count>0;
            if(resuming) Restarts++;
        }
        if(!resuming) foreach(var entry in Openings())
        {
            var path=OpeningPath;
            if(path.Length<=.0001f) FreeLandings(entry,batch,true);
            else
            {
                foreach(var n in new[]{entry,Water(entry,rng.NextSingle()*entry.P.DistanceTo(w.BasePosition))})
                {
                    if(n==null) continue;
                    Along(n,path);
                    if(regional && path.Length>.15f)
                        Interrupt(n,path,check.Future?.Guide(n.P,true).At??Terrain.Aim(n.P,n.Hp,6),pendingCuts,true);
                    if(Stir(n,path,true) is {} spent) FreeLandings(spent,batch,true);
                }
            }
        }
        if(regional) Resume(batch,span,greed);
        var front=Beam(batch);
        var origin=transfer?.N??Original();
        var estimate=check.Future==null?Estimate(origin.P):Terrain.Distance(origin.P,origin.Hp);
        int depthLimit=8+(int)Math.Ceiling(Math.Min(150,estimate)/3);
        for(int depth=0;depth<depthLimit && front.Count>0;depth++)
        {
            batch.Clear();
            swirls.Clear();
            foreach(var n in front)
            {
                if(check.Expired) return;
                var room=check.Room-PriceOf(n);
                var options=new List<(IngredientPathProfile profile,double cost,float grind,double score)>();
                var toward=check.Terrain!.Aim(n.P,n.Hp,5);
                var guide=regional?Terrain.Aim(n.P,n.Hp,6+7*rng.NextSingle()):toward;
                if(check.Future is {} map)
                {
                    var hint=map.Guide(n.P,false);
                    if(hint.Move!=IngredientCostField.Kind.Goal || n.P.DistanceTo(goal)<8)
                    {
                        Advised++;
                        toward=hint.At;
                        guide=rng.Next(3)==0?toward:map.Guide(n.P,true).At;
                        if(hint.Herb!=null)
                        {
                            var price=check.Prices.Price(hint.Herb.Definition.Id);
                            if(price<=room+1e-5)
                            {
                                ProposedThrows++;
                                // Test the reverse predecessor even if its
                                // raw endpoint would miss the forward beam.
                                options.Add((hint.Herb,price,hint.Grind,double.NegativeInfinity));
                            }
                        }
                    }
                }
                if(regional && sim.TouchingVortex(guide,n.A,0) is {} pivot)
                    guide=pivot.ColliderCenter;
                foreach(var (p,cost) in catalog)
                {
                    if(cost>room+1e-5) continue;
                    foreach(float grind in new[]{1f,rng.NextSingle()})
                    {
                        if(options.Count>0 && double.IsNegativeInfinity(options[0].score) &&
                           options[0].profile.Definition==p.Definition && options[0].grind==grind)continue;
                        var tip=n.P+p.EndAtGrind(grind);
                        var score=cost+greed*Estimate(tip)+.4*tip.DistanceTo(toward)+rng.NextDouble()*jitter*2;
                        if(regional)
                        {
                            var axis=w.BasePosition-tip;
                            var best=tip+axis*Math.Clamp(Point2.Dot(guide-tip,axis)/Math.Max(.001f,Point2.Dot(axis,axis)),0,1);
                            score=Math.Min(score,cost+greed*Estimate(best)+.35*best.DistanceTo(guide)+rng.NextDouble()*jitter);
                        }
                        options.Add((p,cost,grind,score));
                    }
                }
                int rank=0;
                foreach(var (p,cost,grind,_) in options.OrderBy(x=>x.score).Take(regional&&!frugal?14:18))
                {
                    rank++;
                    var path=p.AtGrind(grind);
                    var id=p.Definition.Id;
                    if(p.Definition.IsTeleportation)
                    {
                        Moves++;
                        var flight=sim.Teleport(n.P,path,n.A,n.Hp);
                        var end=n.P+path.End;
                        if(!flight.Success || flight.Minimum<check.Floor || !sim.InitialPositionAllowed(end)) continue;
                        var arrived=n.Next(new RecipeStep(id,id,grind,"",end,RecipeAction.Ingredient,n.A,
                            isTeleportation:true),flight.Health,flight.Minimum) with {Paid=n.Paid+cost};
                        Inspect(arrived);
                        batch.Add(arrived);
                        continue;
                    }
                    var add=n.Next(new RecipeStep(id,id,grind,"",n.P,RecipeAction.Ingredient,n.A,
                        queueOnly:true),n.Hp,n.Hp) with {Reference=n.A,Paid=n.Paid+cost};
                    var align=(int)MathF.Round(TierRules.DeltaAngle(Heading(path.End),Heading(toward-n.P))/grain);
                    var turns=rng.Next(3) switch {0=>rng.Next(-30,31),1=>Math.Clamp(align,-100,100),_=>0};
                    for (int k=0;k<(turns==0?1:2);k++)
                    {
                        var action=k==0?add:Turn(add,turns);
                        if(action==null || PriceOf(action)>check.Room+1e-5) continue;
                        Along(action,path);
                        if(regional && k==0 && path.Length>.45f && (rank<=4 || rng.Next(6)==0))
                            Interrupt(action,path,n.P.DistanceTo(goal)<path.Length+2?goal:guide,pendingCuts,rank<=2);
                        if(Stir(action,path,true) is not {} landed) continue;
                        Inspect(landed);
                        batch.Add(landed);
                        if(sim.TouchingVortex(landed.P,landed.A,0)!=null && Jump(landed,Polyline.Empty) is {} exit)
                            batch.Add(exit);
                    }
                }
            }
            if(regional) Resume(batch,span,greed);
            var open=new List<Node>();
            foreach(var n in Beam(batch))
            {
                if(check.Expired) return;
                FreeLandings(n,open,false);
            }
            front=Beam(open);
            if(check.JointMotion) OfferSweep(front);
            if(regional && front.Count>0)
                Marks().Offer(this,front);
        }
    }
}
