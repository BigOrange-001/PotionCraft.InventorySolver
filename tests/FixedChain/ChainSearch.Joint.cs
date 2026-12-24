// Online archive of physically reached prefixes. A paid suffix is part of the
// state: restarting it must restore the actual path, reference angle and history.
sealed partial class ChainSearch
{
    public long Queues,Multi,Sweeps,Transfers,WetArcs,Repeated,JointRestarts;
    public int LongestCycle,MaxDraws;
    public float Longest;
    bool inSweep;
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Acceptance,SweepStore> stores=new();
    SweepStore Archive=>stores.GetValue(check,static _=>new SweepStore());
    public object ArchiveSummary()=>Archive.Summary();
    sealed class SweepStore
    {
        sealed record Stop(Cursor State,double Cost,double Rank,int Cell)
        {
            public int Visits;
        }
        readonly Dictionary<(int,bool),List<Stop>> bins=[];
        long saved;
        public object Summary()
        {
            lock(bins)return new {saved,empty=bins.Where(x=>!x.Key.Item2).Sum(x=>x.Value.Count),
                tails=bins.Where(x=>x.Key.Item2).Sum(x=>x.Value.Count)};
        }
        public void Offer(ChainSearch s,Cursor c)
        {
            var n=c.N;
            double cost=s.PriceOf(n);
            if(cost>=s.check.Room || n.Hp<s.check.Floor)return;
            bool tail=c.Remaining.Length>.05f;
            float d=s.Terrain.Distance(n.P,n.Hp);
            if(!float.IsFinite(d))return;
            var value=s.check.Future!.Cost(n.P);
            float gap=float.IsFinite(value)?.5f*(d+value/ScalePrice):d;
            if(tail)
            {
                var future=s.check.Future.Cost(n.P+c.Delta);
                if(float.IsFinite(future))gap=.45f*gap+.55f*future/ScalePrice;
            }
            var key=((int)(gap/4),tail);
            int cell=HashCode.Combine((int)MathF.Round(n.P.X),(int)MathF.Round(n.P.Y),
                (int)MathF.Round(TierRules.DeltaAngle(0,n.A)/12),
                (int)MathF.Round(c.Delta.X),(int)MathF.Round(c.Delta.Y));
            double rank=cost+1.48*gap+1.4*(1-n.Hp)+.6*(1-n.Min)+Math.Max(0,.045-n.Min)*65;
            lock(bins)
            {
                if(!bins.TryGetValue(key,out var list)) bins.Add(key,list=[]);
                if(list.Count>=28 && rank>=list[^1].Rank)return;
                int old=list.FindIndex(z=>z.Cell==cell);
                if(old>=0)
                {
                    if(rank>=list[old].Rank)return;
                    list.RemoveAt(old);
                }
                int i=list.FindIndex(z=>z.Rank>rank);
                list.Insert(i<0?list.Count:i,new(c,cost,rank,cell));
                if(list.Count>28)list.RemoveAt(28);
                saved++;
            }
        }

        public Cursor? Pick(Random random,double budget,bool tail)
        {
            lock(bins)
            {
                var groups=bins.Where(b=>b.Key.Item2==tail && b.Value[0].Cost<budget).ToArray();
                if(groups.Length==0)return null;
                var group=groups[random.Next(groups.Length)].Value;
                double noise=random.Next(3)==0?9:3;
                Stop? best=null;
                double low=double.PositiveInfinity;
                foreach(var entry in group)
                {
                    if(entry.Cost>=budget)continue;
                    var score=entry.Rank+Math.Log(1+entry.Visits)*.65+noise*random.NextDouble();
                    if(score<low){low=score;best=entry;}
                }
                if(best==null)return null;
                best.Visits++;
                return best.State;
            }
        }
    }

    void OfferSweep(List<Node> front)
    {
        foreach(var n in front.Take(7)) Archive.Offer(this,new(n,Polyline.Empty));
    }

    // A free pull changes radius, but does not change the polar angle of the
    // bottle about the base. Value transverse displacement and outward reach
    // separately, and also let the reverse cost field nominate ingredients.
    record struct Link(IngredientPathProfile Herb,float Grind,double Price,double Score);
    Link? ChooseLink(Point2 p,Point2 aim,double room)
    {
        var v=aim-p;
        var inward=w.BasePosition-p;
        var u=inward/Math.Max(.01f,inward.Length);
        var paid=v-u*Math.Max(0,Point2.Dot(v,u));
        if(paid.Length<.25f)paid=v;
        var dir=paid/Math.Max(.01f,paid.Length);
        var hint=check.Future!.Guide(p,false);
        float current=check.Future.Cost(p);
        float bias=rng.NextSingle();
        bool through=rng.Next(3)!=0;
        var options=new List<Link>();
        foreach(var (herb,price) in catalog!)
        {
            if(price>room || herb.Definition.IsTeleportation)continue;
            double best=double.NegativeInfinity;
            float grind=1;
            void Evaluate(float fraction)
            {
                var tip=herb.EndAtGrind(fraction);
                var q=p+tip;
                var baseAxis=w.BasePosition-q;
                var to=aim-q;
                var slide=Math.Clamp(Point2.Dot(to,baseAxis)/Math.Max(.0001f,Point2.Dot(baseAxis,baseAxis)),0,1);
                var shift=q+baseAxis*slide;
                double reach=Point2.Dot(tip,dir);
                double gain=v.Length-shift.DistanceTo(aim);
                var future=Math.Min(check.Future.Cost(q),check.Future.Cost(shift));
                double progress=float.IsFinite(current) && float.IsFinite(future)?(current-future)/ScalePrice:gain;
                double score=((through?.62:.17)*reach+(through?.38:.83)*gain+
                    .38*bias*progress)/Math.Max(.05,price);
                if(score>best){best=score;grind=fraction;}
            }
            Evaluate(1);
            Evaluate(rng.NextSingle());
            if(hint.Herb?.Definition.Id==herb.Definition.Id)
            {
                Evaluate(hint.Grind);
                if(rng.Next(4)==0)best+=.55;
            }
            options.Add(new(herb,grind,price,best));
        }
        if(options.Count==0)return null;
        int offset=rng.Next(5)<3?0:rng.Next(Math.Min(options.Count,6));
        return options.OrderByDescending(z=>z.Score).ElementAt(offset);
    }

    Cursor? QueueMotion(Cursor seed)
    {
        var n=seed.N;
        var path=seed.Remaining.Rotate(n.A-n.Reference);
        n=n with {Reference=n.A};
        bool resume=path.Length>.05f;
        var start=n.P+path.End;
        var guide=check.Future!.Guide(start,true);
        var aim=rng.Next(6) switch {
            0=>guide.At,1=>Terrain.Aim(start,1,4+6*rng.NextSingle()),
            2=>goal,_=>Terrain.Aim(start,1,12+20*rng.NextSingle())};
        if(aim.DistanceTo(start)<.2f)aim=goal;
        // The next local waypoint can be behind a bend. Occasionally follow
        // either tangent to the pull circle before taking the turn.
        var radial=start-w.BasePosition;
        if(radial.Length>1 && rng.Next(5)==0)
        {
            var tangent=new Point2(-radial.Y,radial.X)/radial.Length;
            if(rng.Next(2)==0)tangent=tangent*(-1);
            aim=start+tangent*(6+24*rng.NextSingle());
        }
        int count=0;
        bool extend=!resume || rng.Next(4)!=0;
        bool repeat=rng.Next(2)==0;
        float horizon=rng.Next(3)==0?Math.Max(aim.DistanceTo(start),radial.Length*.7f):aim.DistanceTo(start);
        float limit=extend && rng.Next(5)<3?3+Math.Min(38,horizon*1.6f)*rng.NextSingle():0;
        Link? head=null;
        while(extend && !check.Expired)
        {
            var p=n.P+path.End;
            double room=check.Room-PriceOf(n);
            var next=repeat && head.HasValue?head:ChooseLink(p,aim,room);
            if(next is not {} link || link.Price>room)break;
            head??=link;
            float g=link.Grind;
            if(count>0 && rng.Next(5)==0)g=rng.NextSingle();
            var part=link.Herb.AtGrind(g);
            var id=link.Herb.Definition.Id;
            n=n.Next(new RecipeStep(id,id,g,"",n.P,RecipeAction.Ingredient,n.A,queueOnly:true),
                n.Hp,n.Hp) with {Paid=n.Paid+link.Price};
            path=path.Append(part);
            count++;
            if(part.Length<.05f || path.Length>=limit || (n.P+path.End).DistanceTo(goal)<req.ContactRadius ||
               rng.Next(7)==0)break;
        }
        if(path.Length<.05f)return null;
        Queues++;
        if(count>1 || resume && count>0) Multi++;
        Longest=Math.Max(Longest,path.Length);
        if(count>0 && rng.Next(6)==0)
        {
            var turned=Turn(n,rng.Next(-32,33));
            if(turned!=null && PriceOf(turned)<check.Room)n=turned;
        }
        return new(n,path);
    }

    // Only the prefix up to first failure matters. Sample the full legal pull
    // interval, including its interior, and intersect it with nearby gates.
    IEnumerable<Node> PullRange(Node n,Point2 tail)
    {
        var axis=w.BasePosition-n.P;
        float radius=axis.Length;
        if(radius<.03f)yield break;
        float limit=radius,lo=0,hi=Math.Min(radius,2.8f);
        Node? far=null;
        while(true)
        {
            var q=Pull(n,hi);
            if(q==null)break;
            far=q;lo=hi;
            if(hi>=limit)break;
            hi=Math.Min(limit,hi*2);
        }
        while(hi-lo>.04f)
        {
            float d=(hi+lo)*.5f;
            var q=Pull(n,d);
            if(q==null)hi=d;
            else{lo=d;far=q;}
        }
        if(far==null)yield break;
        if(lo<.1f || far.Min>=Math.Max(check.Floor,.045f))yield return far;
        else if(Pull(n,lo-.06f) is {} near)yield return near;
        if(lo<=.09f)yield break;
        if(Pull(n,lo*(.18f+.72f*rng.NextSingle())) is {} mid) yield return mid;
        if(lo>2.3f && Pull(n,.24f+1.9f*rng.NextSingle()) is {} small)yield return small;
        if(lo>1)
        {
            float suggested=DrawToward(n,tail);
            if(suggested>.04f && suggested<lo-.04f && Pull(n,suggested) is {} toward)yield return toward;
        }
        var u=axis/radius;
        var body=n.P+w.Physics.Offset.Rotate(n.A);
        foreach(var gate in w.Map.Vortexes)
        {
            var centre=gate.ColliderCenter-body;
            float d=Point2.Dot(centre,u),h=Point2.Cross(centre,u);
            float r=gate.ColliderRadius+w.Physics.Radius-.035f;
            if(Math.Abs(h)>=r || d>lo+r || d< -r)continue;
            var half=MathF.Sqrt(r*r-h*h);
            float left=Math.Max(0,d-half),right=Math.Min(lo,d+half);
            if(right-left<.05f)continue;
            if(Pull(n,left+(right-left)*(.08f+.84f*rng.NextSingle())) is {} hit)yield return hit;
        }
    }

    // Expand the reachable arc/pull pairs with the same unpaid geometry.
    // A repeated bucket must recover health or improve its value. The work
    // budget is shared across entries, with no action-count bound per route.
    void SweepGates(List<Node> nodes,Polyline suffix,int breadth)
    {
        var frontier=new PriorityQueue<(Node N,int cycles),double>();
        var visited=new Dictionary<(string,int,int,int),float>();
        void Offer(Node n,int depth)
        {
            if(sim.TouchingVortex(n.P,n.A,0) is not {} gate)return;
            var key=(gate.Id,(int)Math.Round(n.P.X*8),(int)Math.Round(n.P.Y*8),
                (int)Math.Round(TierRules.DeltaAngle(0,n.A)*2));
            if(visited.TryGetValue(key,out var hp) && n.Hp<=hp+.025f)return;
            visited[key]=n.Hp;
            var target=n.P+suffix.End.Rotate(n.A-n.Reference);
            var score=check.Future!.Cost(target)+.36f*n.P.DistanceTo(gate.ColliderCenter)
                +1-n.Hp+.85*rng.NextDouble();
            frontier.Enqueue((n,depth),score);
        }
        foreach(var n in nodes)Offer(n,0);
        int work=rng.Next(40)==0?breadth*24:breadth*2;
        while(work-->0 && !check.Expired && frontier.TryDequeue(out var item,out _))
        {
            var (at,depth)=item;
            var gate=sim.TouchingVortex(at.P,at.A,0)!;
            if(Jump(at,suffix) is {} exit)
            {
                nodes.Add(exit);
                if(suffix.Length>.05f)ContinuedThroughGate++;
                if(rng.Next(2)==0)nodes.AddRange(PullRange(exit,suffix.End.Rotate(exit.A-exit.Reference)));
            }
            float radius=gate.ColliderCenter.DistanceTo(at.P);
            if(radius<.02f)continue;
            float best=float.PositiveInfinity;
            Node? lead=null;
            foreach(float scale in new[]{.12f+.68f*rng.NextSingle(),.82f+rng.NextSingle(),
                1.9f+rng.NextSingle()*1.7f,3.6f+rng.NextSingle()*2.5f})
            {
                float travel=radius*scale;
                var result=sim.FollowArc(gate,at.P,at.A,at.Hp,travel,coolBeforeMotion:true);
                if(!result.Success || result.Minimum<check.Floor)continue;
                var spun=at.Next(new RecipeStep("vortex:"+gate.Id,"",0,"",result.EndPosition,
                    RecipeAction.VortexArc,at.A,travel),result.Health,result.Minimum);
                nodes.Add(spun);
                if(suffix.Length>.05f)
                {
                    WetArcs++;
                    if(depth>0)Repeated++;
                    LongestCycle=Math.Max(LongestCycle,depth+1);
                }
                var v=w.BasePosition-spun.P;
                if(v.Length<.03f)continue;
                var u=v/v.Length;
                float r=gate.ColliderRadius+w.Physics.Radius-.045f;
                var d=gate.ColliderCenter-spun.P-w.Physics.Offset.Rotate(spun.A);
                float side=Point2.Cross(d,u);
                if(Math.Abs(side)<r)
                {
                    var hi=Point2.Dot(d,u)+MathF.Sqrt(r*r-side*side);
                    if(Pull(spun,hi*(.14f+.82f*rng.NextSingle())) is {} again)
                    {
                        nodes.Add(again);
                        Offer(again,depth+1);
                    }
                }
                var wanted=DrawToward(spun,suffix.End.Rotate(spun.A-spun.Reference));
                Node next=Pull(spun,wanted)??spun;
                if(!ReferenceEquals(next,spun))nodes.Add(next);
                var score=check.Future!.Cost(next.P+suffix.End.Rotate(next.A-next.Reference));
                if(score<best){best=score;lead=spun;}
            }
            if(lead!=null && depth==0)
                nodes.AddRange(PullRange(lead,suffix.End.Rotate(lead.A-lead.Reference)));
        }
    }

    // Compete at the same arc coordinate, not the same command count.
    // Reserve both sides of the radial interval and a route through a gate.
    List<Node> Diverse(List<Node> options,Polyline tail,int breadth,bool pullIn)
    {
        var chosen=new List<Node>();
        var unique=new HashSet<(int,int,int,int)>();
        bool Offer(Node n)
        {
            if(chosen.Count>=breadth || PriceOf(n)>check.Room)return false;
            if(!unique.Add(((int)MathF.Round(n.P.X*4),(int)MathF.Round(n.P.Y*4),
                (int)MathF.Round(n.Hp*3),(int)MathF.Round(TierRules.DeltaAngle(n.Reference,n.A)/6))))return false;
            chosen.Add(n);
            return true;
        }
        if(options.Count==0)return chosen;
        float Rank(Node n)
        {
            var current=Guidance(n.P,n.Hp);
            var tip=n.P+tail.End.Rotate(n.A-n.Reference);
            var forecast=check.Future!.Cost(tip)/ScalePrice;
            var value=float.IsFinite(forecast)?.54f*current+.46f*forecast:current;
            return value+1.3f*(1-n.Hp)+Math.Max(0,.065f-n.Min)*21+.35f*rng.NextSingle();
        }
        var ranked=options.OrderBy(Rank).ToList();
        Offer(ranked[0]);
        Offer(ranked.MinBy(x=>x.P.DistanceTo(w.BasePosition)+.8f*(1-x.Hp))!);
        Offer(ranked.MaxBy(x=>x.P.DistanceTo(w.BasePosition)+.8f*x.Hp)!);
        var gates=ranked.Where(x=>sim.TouchingVortex(x.P,x.A,0)!=null).Take(2);
        foreach(var n in gates)Offer(n);
        if(pullIn)
        {
            int count=breadth/3;
            foreach(var n in ranked.OrderBy(x=>x.P.DistanceTo(w.BasePosition)+rng.NextSingle()*1.2f))
                if(Offer(n) && --count==0)break;
        }
        var spread=new HashSet<(int,int)>();
        foreach(var n in ranked)
        {
            if(chosen.Count==breadth)break;
            if(spread.Add(((int)MathF.Round(n.P.X),(int)MathF.Round(n.P.Y))))Offer(n);
        }
        foreach(var n in ranked)
        {
            if(chosen.Count==breadth)break;
            Offer(n);
        }
        return chosen;
    }

    void ProbeGoal(Node n,Polyline part)
    {
        Inspect(n);
        if(part.Length<.04f)return;
        var axis=w.BasePosition-n.P;
        var target=goal-n.P;
        if(target.Length<=part.Length+req.ContactRadius)Along(n,part);
        if(Math.Abs(Point2.Cross(axis,target))>(part.Length+req.ContactRadius)*axis.Length)return;
        float angle=n.Reference-n.A;
        var miss=WaterEnvelope.NearestDraw(part,default,axis.Rotate(angle),target.Rotate(angle),
            out var arc,out var draw);
        if(miss>=req.ContactRadius || arc<.02f || arc>=part.Length-.01f || draw<.01f)return;
        if(Cut(n,part,arc) is {} entry)Inspect(entry.N);
    }

    void JointSweep()
    {
        regional=true;
        inSweep=true;
        try
        {
            Attempts++;
            catalog??=new MaterialChainPlanner(req,field).Stock
                .Select(p=>(p,check.Prices.Price(p.Definition.Id))).ToArray();
            saltLimit=int.MaxValue;
            costWeight=.32f+.64f*rng.NextSingle();
            var start=Openings()[0];
            Cursor seed=new(start,OpeningPath);
            if(!startingAtExit && rng.Next(7)!=0 && Archive.Pick(rng,check.Room,rng.Next(5)==0) is {} mark)
            {
                JointRestarts++;
                seed=mark;
            }
            if(QueueMotion(seed) is not {} queue)return;
            int breadth=rng.Next(5,12);
            bool pullIn=rng.Next(3)!=0;
            float scale=.62f+1.8f*rng.NextSingle();
            var tail=queue.Remaining;
            var front=new List<Node>{queue.N};
            var shifted=new List<Node>();
            while(!check.Expired && front.Count>0)
            {
                Sweeps++;
                shifted.Clear();
                foreach(var n in front)
                {
                    if(PriceOf(n)>check.Room)continue;
                    shifted.Add(n);
                    shifted.AddRange(PullRange(n,tail.End.Rotate(n.A-n.Reference)));
                }
                if(shifted.Count==0)break;
                SweepGates(shifted,tail,breadth);
                if(check.Expired)return;
                if(tail.Length<=.001f)
                {
                    var ends=Diverse(shifted,tail,breadth*2,pullIn);
                    foreach(var n in ends)
                    {
                        Inspect(n);
                        Archive.Offer(this,new(n,Polyline.Empty));
                    }
                    Transfers+=ends.Count;
                    Marks().Offer(this,ends);
                    break;
                }
                if(shifted.Count>breadth*5) shifted=Diverse(shifted,tail,breadth*4,pullIn);
                float distance=scale*(.55f+rng.NextSingle());
                if(distance>=tail.Length-.25f)distance=tail.Length;
                var next=new List<Node>();
                while(!check.Expired)
                {
                    bool last=distance>=tail.Length-.001f;
                    var piece=last?tail:tail.Prefix(distance);
                    next.Clear();
                    foreach(var n in shifted)
                    {
                        if(check.Expired)return;
                        ProbeGoal(n,piece);
                        if(Stir(n,piece,last) is {} moved)next.Add(moved);
                    }
                    if(next.Count>0 || distance<.22f)break;
                    // Before a wall, shorten the stroke and recompute water
                    // and heat controls at the newly reached interior point.
                    distance*=.5f;
                }
                if(next.Count==0 || check.Expired)return;
                tail=distance>=tail.Length-.001f?Polyline.Empty:tail.TailRelative(distance);
                front=Diverse(next,tail,breadth,pullIn);
                if(front.Count==0)break;
                if(tail.Length>.05f && rng.Next(3)==0)
                    foreach(var n in front.Take(2))Archive.Offer(this,new(n,tail));
                int draws=0;
                for(var it=front[0];it!=null && !ReferenceEquals(it,queue.N);it=it.Prev)
                    if(it.Step?.Action==RecipeAction.Pour)draws++;
                MaxDraws=Math.Max(MaxDraws,draws);
            }
        }
        finally{inSweep=false;}
    }
}
