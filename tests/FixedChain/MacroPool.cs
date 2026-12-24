using System.Collections.Concurrent;

// No recipe files or seed queues. Geometry supplies free opening states;
// the planner proposes ordered queues, then receives live handoffs and costs.
sealed class MacroPool
{
    readonly Acceptance check;
    readonly MaterialChainPlanner planner;
    readonly MaterialChainPlanner.Proposal[] ranked, cheap;
    readonly MaterialChainPlanner.Proposal[][] depths;
    readonly ConcurrentQueue<MaterialChainPlanner.Proposal> live=new();
    readonly ConcurrentDictionary<string,Stats> stats=new();
    sealed class Stats
    {
        public int Trials,Hits;
        public float Closest=float.MaxValue;
        public double? Qualified;
    }
    public int Count=>ranked.Length;
    public int Stock=>planner.Stock.Count;
    public int Depths=>depths.Length;
    public int Tried=>stats.Count;
    public int Updates;

    public MacroPool(Acceptance check,ObstaclePotential field,IEnumerable<Point2> starts)
    {
        this.check=check;
        planner=new MaterialChainPlanner(check.Request,field);
        ranked=planner.Propose(starts,24,()=>check.Expired);
        cheap=ranked.OrderBy(c=>c.Cost).ThenBy(c=>c.Rank).ToArray();
        depths=ranked.GroupBy(c=>c.Links.Length).OrderBy(g=>g.Key).Select(g=>g.ToArray()).ToArray();
    }

    public void Handoff(IEnumerable<Point2> tips)
    {
        if(live.Count>128 || check.Expired) return;
        var updates=planner.Propose(tips,8,()=>check.Expired);
        foreach(var proposal in updates.Take(18)) live.Enqueue(proposal);
        Interlocked.Increment(ref Updates);
    }

    public MaterialChainPlanner.Proposal? Pick(Random rng,int lane,long turn)
    {
        if (ranked.Length==0 || turn%13==12 || (turn==0 && lane==0)) return null;
        if(turn==0) return ranked[(lane-1)%ranked.Length];
        if(turn%5==2 && live.TryDequeue(out var recent)) return recent;
        int mode=(int)((lane+turn)%7);
        var pool=mode switch {
            0 or 1=>cheap,
            2 or 3=>depths[rng.Next(depths.Length)],
            _=>ranked
        };
        var count=mode==0?pool.Length:Math.Min(mode<=3?45:22,pool.Length);
        if(mode==0 && check.Best!=null)
        {
            int lo=0,hi=count;
            while(lo<hi)
            {
                int mid=lo+(hi-lo)/2;
                if(pool[mid].Cost<check.BestCost) lo=mid+1;
                else hi=mid;
            }
            count=Math.Max(1,lo);
        }
        return pool[(int)(Math.Pow(rng.NextDouble(),mode>=4?2.6:1.45)*count)];
    }

    public void Record(string key,float distance,bool hit)
    {
        var s=stats.GetOrAdd(key,_=>new Stats());
        lock(s)
        {
            s.Trials++;
            if(hit) s.Hits++;
            s.Closest=Math.Min(s.Closest,distance);
        }
    }

    public void Qualified(string key,double cost)
    {
        var s=stats.GetOrAdd(key,_=>new Stats());
        lock(s) s.Qualified=Math.Min(cost,s.Qualified??double.MaxValue);
    }

    public object Summary()=>new {
        Stock,Count,Depths,Updates,
        proposals=ranked.Select((c,i)=>new {position=i+1,c.Key,c.Cost,score=c.Rank}),
        trials=stats.OrderBy(s=>s.Key).Select(s=>new {s.Key,s.Value.Trials,s.Value.Hits,s.Value.Closest,s.Value.Qualified})
    };
}
