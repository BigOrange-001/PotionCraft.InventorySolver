// Share intermediate states only between workers extending the very same
// validated prefix within this invocation. Nodes include their entire history.
// No coordinates, candidate prices or past solutions are loaded from disk.
sealed partial class ChainSearch
{
    bool resuming;
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Acceptance,Milestones> marks=new();
    Milestones Marks()=>marks.GetValue(check,static _=>new Milestones());

    sealed class Milestones
    {
        sealed record Entry(Node N,double Rank,double Cost,int Sector);
        readonly Dictionary<int,List<Entry>> bands=[];

        public void Offer(ChainSearch s,List<Node> frontier)
        {
            if(s.check.Exchange is {} exchange)
                foreach(var n in frontier.Take(8)) exchange.Arrive(new(n,Polyline.Empty),s.PriceOf(n),true);
            var entries=new List<(int band,Entry entry)>();
            foreach(var n in frontier)
            {
                // Called only on completed ordinary paths / crystal flights.
                // An interrupted path must stay in the cursor frontier.
                var gap=s.Guidance(n.P,n.Hp);
                if(!float.IsFinite(gap)||gap>240 || gap<1) continue;
                double cost=s.PriceOf(n);
                int sector=(int)MathF.Round(Heading(n.P-s.goal)/18);
                double rank=cost+1.55*gap+2*(1-n.Hp)-3*n.Min;
                entries.Add(((int)(gap/5),new(n,rank,cost,sector)));
            }
            lock(bands)
            {
                foreach(var (band,entry) in entries)
                {
                    if(!bands.TryGetValue(band,out var items))
                        bands.Add(band,items=[]);
                    if(items.Count>=20 && items[^1].Rank<=entry.Rank) continue;
                    int i=items.FindIndex(e=>e.Sector==entry.Sector &&
                        e.N.P.DistanceTo(entry.N.P)<.5f && Math.Abs(TierRules.DeltaAngle(e.N.A,entry.N.A))<10);
                    if(i>=0)
                    {
                        if(items[i].Rank<=entry.Rank) continue;
                        items.RemoveAt(i);
                    }
                    items.Add(entry);
                    items.Sort((a,b)=>a.Rank.CompareTo(b.Rank));
                    if(items.Count>20)items.RemoveAt(20);
                }
            }
        }

        public Node[] Pick(Random rng,double room)
        {
            lock(bands)
            {
                if(bands.Count<2) return [];
                var options=bands.Values.Where(b=>b.Any(x=>x.Cost<room)).ToArray();
                if(options.Length==0) return [];
                var group=options[rng.Next(options.Length)];
                return group.Where(x=>x.Cost<room).OrderBy(x=>x.Rank+rng.NextDouble()*6)
                    .Take(9).Select(x=>x.N).ToArray();
            }
        }
    }
}
