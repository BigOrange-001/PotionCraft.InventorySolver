// Workers for one ordered pair share immutable paths and complete action
// histories. They never share a frontier with the opposite order.
sealed partial class ChainSearch
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Acceptance,ExitPool> exits=new();
    ExitPool Exits=>exits.GetValue(check,static _=>new ExitPool());
    public long ExitStarts,ExitSplices;
    bool startingAtExit;

    sealed class ExitPool
    {
        sealed record Sample(Cursor C,double Cost,double Score,int Sector)
        {
            public int Visits;
        }
        readonly Dictionary<string,List<Sample>> groups=[];
        long accepted;
        public void Offer(ChainSearch s,Node n,Polyline path)
        {
            var cost=s.PriceOf(n);
            if(cost>=s.check.Room || n.Hp<s.check.Floor)return;
            // A cheap verified arrival can fit a stored suffix even if
            // its price-field forecast would exclude it from the exit pool.
            s.check.Exchange?.Arrive(new(n,path),cost,false);
            var delta=path.End.Rotate(n.A-n.Reference);
            var id=n.Step!.IngredientId;
            var field=s.check.Future!;
            float gap=field.Cost(n.P+delta);
            if(!float.IsFinite(gap))gap=field.Cost(n.P);
            if(!float.IsFinite(gap))return;
            double score=cost+(s.check.Negotiate?TailCost(s.check,n,path):gap)+2*(1-n.Hp)+5*Math.Max(0,.1f-n.Min);
            var hint=path.AtDistance(Math.Min(1.5f,path.Length)).Rotate(n.A-n.Reference);
            var sector=HashCode.Combine(s.check.Negotiate?(int)Math.Round(Heading(hint)/24):0,
                (int)Math.Round(TierRules.DeltaAngle(0,n.A)/6),
                (int)Math.Round(delta.X*2),(int)Math.Round(delta.Y*2),
                (int)Math.Round(path.Length),path.Length<.001f);
            lock(groups)
            {
                if(!groups.TryGetValue(id,out var rows))groups[id]=rows=[];
                int cap=s.check.Negotiate?36:20;
                if(rows.Count>=cap && rows[^1].Score<=score)return;
                int at=rows.FindIndex(x=>x.Sector==sector);
                if(at>=0)
                {
                    if(rows[at].Score<=score)return;
                    rows.RemoveAt(at);
                }
                // Entry controls use the path in its current frame. Rotate
                // exactly once when converting the pending cursor to a root.
                var frame=path.Rotate(n.A-n.Reference);
                var placed=new Sample(new(n with {Reference=n.A},frame),cost,score,sector);
                int pos=rows.FindIndex(t=>t.Score>score);
                rows.Insert(pos<0?rows.Count:pos,placed);
                if(rows.Count>cap)rows.RemoveAt(cap);
                accepted++;
            }
        }
        public Cursor? Pick(Random rng,double ceiling,bool preferTail)
        {
            lock(groups)
            {
                if(groups.Count==0)return null;
                bool cheap=rng.Next(4)==0;
                double best=double.PositiveInfinity;
                Sample? pick=null;
                foreach(var group in groups.Values)
                {
                    if(group[0].Score>=best+15)continue;
                    foreach(var sample in group)
                    {
                        if(sample.Cost>=ceiling || preferTail && sample.C.Remaining.Length<.1f)continue;
                        double score=(cheap?group[0].Score+(sample.Cost-group[0].Cost):sample.Score)
                            +rng.NextDouble()*7+.45*Math.Log(1+sample.Visits);
                        if(score>=best)continue;
                        pick=sample;best=score;
                    }
                }
                if(pick==null)return null;
                pick.Visits++;
                return pick.C;
            }
        }
        // Draw from the gates that were really reached, without ranking
        // all samples against the cheapest *estimated* exit on the map.
        public Cursor? Observed(Random rng,double ceiling,string? specific=null)
        {
            lock(groups)
            {
                var candidates=groups.Where(g=>specific==null || g.Key==specific)
                    .Select(g=>g.Value.Where(v=>v.Cost<ceiling).OrderBy(v=>v.Cost).Take(5).ToArray())
                    .Where(t=>t.Length>0).OrderBy(t=>t[0].Cost).ToArray();
                if(candidates.Length==0)return null;
                var group=candidates[(int)(Math.Pow(rng.NextDouble(),1.75)*candidates.Length)];
                var pick=group[rng.Next(group.Length)];
                pick.Visits++;
                return pick.C;
            }
        }

        public object Describe()
        {
            lock(groups)return new {accepted,exits=groups.Count,top=groups.Select(g=>new {
                gate=g.Key,cost=g.Value.Min(s=>s.Cost),estimate=g.Value[0].Score,
                choices=g.Value.Count,visits=g.Value.Sum(s=>s.Visits)
            }).OrderBy(g=>g.estimate).Take(5).ToArray()};
        }
    }

    readonly HashSet<Node> tested=new(ReferenceEqualityComparer.Instance);
    RecipePlan? testedAgainst;
    void RejoinExit(Cursor c,RecipePlan route)
    {
        if(testedAgainst!=route){tested.Clear();testedAgainst=route;}
        if(!tested.Add(c.N))return;
        double price=0;
        bool second=false;
        for(int i=0;i<route.Steps.Count;i++)
        {
            var s=route.Steps[i];
            if(s.Action==RecipeAction.Collect)second=true;
            if(s.Action==RecipeAction.Ingredient)price+=check.Prices.Price(s.IngredientId);
            if(s.Action==RecipeAction.Salt)price+=check.Prices.Price(s.IngredientId)*s.Amount;
            if(!second || s.Action!=RecipeAction.Vortex || s.IngredientId!=c.N.Step!.IngredientId ||
                price<=PriceOf(c.N)+.0001 || Math.Abs(s.ExpectedRemainingPathLength.GetValueOrDefault()-c.Remaining.Length)>.12f)
                continue;
            var stack=new Stack<RecipeStep>();
            for(var n=c.N;n?.Step!=null;n=n.Prev)stack.Push(n.Step);
            ExitSplices++;
            check.Try(stack.Concat(route.Steps.Skip(i+1)).ToArray(),lane,"exit-splice");
        }
    }

    public void Pass(Cursor? entry)
    {
        if(check.Shared!=(entry!=null))throw new InvalidOperationException("Missing or unexpected first effect");
        var incumbent=check.Best;
        bool compatible=incumbent!=null && incumbent.Steps[^1].IngredientId=="effect:"+req.Target.EffectId;
        startingAtExit=false;
        if(check.Negotiate)
        {
            Ask(compatible?incumbent:null);
            // Keep the original first-solution workers and random streams
            // intact. Optimise a known crossing, or explore reached ones if
            // expensive or fragile complete candidates keep failing replay.
            if(check.Corridor!=null && lane>0 && lane%6==0 && (compatible || check.Progress>.1)
                && PortalPass(entry!.Value,compatible?incumbent:null))return;
            // Do not let a high-ranked but fragile restart dominate the
            // no-solution phase. Periodically start at the actual collection
            // without using an intermediate archive or a portal substitute.
            if(check.Corridor!=null && incumbent==null && check.Progress>.1 && Attempts%5==0)
            {
                transfer=entry;
                openings=null;
                startingAtExit=true;
                Walk(true);
                return;
            }
            if((lane%6==0 && rng.Next(4)!=0 || rng.Next(22)==0) &&
                Negotiate(entry!.Value))return;
        }
        if(check.Shared && (check.Negotiate?rng.Next(3):rng.Next(4))==0 &&
            (check.Corridor!=null && check.Progress>.1 && !compatible && Attempts%3==0?
                Exits.Observed(rng,check.Room):
                Exits.Pick(rng,check.Room,check.Negotiate && rng.Next(3)==0)) is {} portal)
        {
            ExitStarts++;
            startingAtExit=true;
            entry=portal;
            if(portal.Remaining.Length>.05f)FromTail++;
            if(compatible)RejoinExit(portal,incumbent!);
            if(check.Negotiate)Bid(portal);
        }
        if(!ReferenceEquals(transfer?.N,entry?.N))openings=null;
        transfer=entry;
        if(compatible && check.Transverse && WantsBridge() && Bridge(incumbent!))return;
        if(check.Shared ? lane%3!=0 || lane==0 && Attempts%3!=0 : rng.Next(3)!=0)
            JointSweep();
        else Walk(true);
    }

    public static object Summary(ChainSearch[] lanes)=>new{
        queues=lanes.Sum(l=>l.Queues),multi=lanes.Sum(l=>l.Multi),longest=lanes.Max(l=>l.Longest),
        sweeps=lanes.Sum(l=>l.Sweeps),transfers=lanes.Sum(l=>l.Transfers),
        wetArcs=lanes.Sum(l=>l.WetArcs),repeated=lanes.Sum(l=>l.Repeated),
        longestCycle=lanes.Max(l=>l.LongestCycle),maxDraws=lanes.Max(l=>l.MaxDraws),
        restarts=lanes.Sum(l=>l.JointRestarts),archive=lanes[0].ArchiveSummary(),
        batches=lanes.Sum(l=>l.Batches),pairs=lanes.Sum(l=>l.Pairs),triples=lanes.Sum(l=>l.Triples),
        links=lanes.Sum(l=>l.Links),joins=lanes.Sum(l=>l.Joins),
        exitStarts=lanes.Sum(l=>l.ExitStarts),exitSplices=lanes.Sum(l=>l.ExitSplices),
        portals=lanes[0].Exits.Describe(),
        requests=lanes.Sum(l=>l.Requests),learned=lanes.Sum(l=>l.Learned),quoted=lanes.Sum(l=>l.Quoted),
        arrived=lanes.Sum(l=>l.Arrived),withTail=lanes.Sum(l=>l.WithTail),fromTail=lanes.Sum(l=>l.FromTail),
        offered=lanes.Sum(l=>l.Offered),matched=lanes.Sum(l=>l.Matched)
    };
}
