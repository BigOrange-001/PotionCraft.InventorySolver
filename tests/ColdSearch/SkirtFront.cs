using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

// Offline, multi-destination search. The lattice proposes paths only. No
// estimate, collision or failed fit here is used to raise a salt lower bound.
internal sealed partial class SkirtFront
{
    private const string Skirt = SearchPolicy.PhantomSkirtId;
    private readonly SearchRequest source;
    private readonly BrewingSimulator sim;
    private readonly IngredientPathProfile profile;
    private readonly Polyline path;
    private readonly float min, unit;
    private readonly string map,output;
    private readonly EffectGoal[] goals;
    private readonly Bounds2 box;
    private const float Tile = .05f;
    private readonly int width;
    private readonly byte[] risk,gate,near,swamp,heal,rayAt;
    private readonly int[,] limit;
    private readonly int[] counts;
    private readonly float cell;
    private readonly int stride;
    private readonly float reserve;
    private readonly bool dense;
    private readonly bool fine;
    private readonly bool safe;
    private readonly Stopwatch timer = Stopwatch.StartNew();
    private readonly record struct Motion(Point2 P, float Life, float Low, Link? Last,
        int Phase = 0, int Active = 0, int Complexity = 0);
    private enum Act { Trim, Throw, Turn, Warp, Arc, Pull }
    // Persist ancestry at operations only. A walk across 30 cells still
    // emits one stir, with its distance controlled by a continuous cursor.
    private sealed record Link(Link? Prev, float Cursor, Act Action, int Id = 0, float Amount = 0);
    private readonly record struct Hit(Motion State, float Cursor, int Due, float Rank, float Pull=0);
    private sealed class Spin
    {
        public readonly string Name;
        public readonly int Phases;
        public readonly int[] Angle,Grains,Delta;
        public readonly bool[] Pour;
        public Spin(string spec)
        {
            Name=spec;
            string[] chunks=spec=="0" ? Array.Empty<string>() : spec.Split('+');
            Phases=chunks.Length;
            if(Phases>12) throw new ArgumentException("At most twelve turn boundaries per sweep.");
            Angle=new int[Phases+1]; Grains=new int[Phases+1];
            Delta=new int[Phases]; Pour=new bool[Phases];
            for(int i=0;i<Phases;i++)
            {
                Pour[i]=chunks[i].StartsWith('p');
                Delta[i]=int.Parse(Pour[i] ? chunks[i][1..] : chunks[i]);
                if(Delta[i] is < -1000 or 0 or > 1000) throw new ArgumentException(spec);
                Angle[i+1]=Angle[i]+Delta[i];
                Grains[i+1]=Grains[i]+(Pour[i] ? 0 : Math.Abs(Delta[i]));
            }
        }
    }
    public static void Run(string[] args)
    {
        var input=args.Where(x=>x is not ("--dense" or "--fine" or "--safe")).ToArray();
        if (input.Length is <7 or >10) throw new ArgumentException(
            "--skirt-front maps output Water|Oil|Wine 1,2,3 0,92,100+50 cell [stride] [reserve] [limits.tsv] [--dense] [--fine] [--safe]");
        var f=new SkirtFront(input,args.Contains("--dense"),args.Contains("--fine"),args.Contains("--safe"));
        foreach (var s in input[5].Split(',')) f.Sweep(new Spin(s));
    }
    private SkirtFront(string[] args,bool dense,bool fine,bool safe)
    {
        this.dense=dense;
        this.fine=fine;
        this.safe=safe;
        output=Directory.CreateDirectory(args[2]).FullName;
        map=args[3];
        counts=args[4].Split(',').Select(int.Parse).Distinct().Order().ToArray();
        cell=float.Parse(args[6]);
        stride=int.Parse(args.ElementAtOrDefault(7)??"18");
        reserve=float.Parse(args.ElementAtOrDefault(8)??".09");
        if (stride<=0 || !(cell>0 && float.IsFinite(cell)) || !(reserve>=0 && reserve<1) || counts[0]<1 || counts[^1]>4)
            throw new ArgumentException("bad grid, reserve or count");
        var all=JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(args[1],map+".json")))
            .GetProperty("effects").EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!,x=>x.GetProperty("radius").GetSingle());
        source=WorldData.Load(args[1],map,all.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
        var world=source.World;
        var physics=world.Physics;
        if (world.BasePosition.Length>1e-5f || physics.Offset.Length>1e-5f || world.BaseAngle!=0 ||
            Math.Abs(world.Salts.MoonDeltaDegrees+world.Salts.SunDeltaDegrees)>1e-6f || !(world.Salts.MoonDeltaDegrees>=.001f))
            throw new InvalidDataException("Unsupported map or salt model");
        unit=world.Salts.MoonDeltaDegrees;
        goals=all.Select(x=>new EffectGoal(source.Snapshot.Targets.Single(t=>t.EffectId==x.Key),3,x.Value+physics.Radius)).ToArray();
        limit=new int[goals.Length,5];
        for(int i=0;i<goals.Length;i++)
            for(int j=1;j<=4;j++) limit[i,j]=int.MaxValue;
        if (args.Length>9)
        {
            foreach(var line in File.ReadLines(args[9]))
            {
                if(string.IsNullOrWhiteSpace(line)) continue;
                var fields=line.Split('\t');
                if(fields.Length!=4) throw new InvalidDataException("Expected map, effect, count, salt limit");
                if (fields[0]!=map) continue;
                int index=Array.FindIndex(goals,g=>g.Target.EffectId==fields[1]);
                int quota=int.Parse(fields[2]);
                if(index<0 || quota is <1 or >4) throw new InvalidDataException(line);
                limit[index,quota]=int.Parse(fields[3]);
            }
        }
        sim=new BrewingSimulator(world.Map,physics,allowVortex:true,useAtlas:false);
        profile=IngredientPathProfile.For(world.Ingredients.Single(d=>d.Id==Skirt),counts[^1]);
        path=profile.Full;
        min=profile.AtGrind(0).Length;
        box=world.Map.Bounds;
        width=(int)((box.MaxX-box.MinX)/Tile)+2;
        int size=width*((int)((box.MaxY-box.MinY)/Tile)+2);
        risk=new byte[size]; gate=new byte[size]; near=new byte[size]; swamp=new byte[size]; heal=new byte[size];
        rayAt=fine ? new byte[size] : Array.Empty<byte>();
        foreach(var z in world.Map.Zones)
        {
            if(z.Kind==ZoneKind.Heal)
            {
                Raster(z.Bounds.Expand(physics.Radius),p=>z.IntersectsCircle(p,physics.Radius),heal,1);
                continue;
            }
            byte mode=z.Kind switch {ZoneKind.Strong=>3,ZoneKind.Weak=>2,ZoneKind.Excluded or ZoneKind.ForcefieldEdge=>4,
                ZoneKind.Swamp=>1,_=>0};
            if(mode==0) continue;
            float r=physics.Radius+(mode==1 ? 0 : .02f);
            Raster(z.Bounds.Expand(r),p=>z.IntersectsCircle(p,r),mode==1 ? swamp : risk,mode);
        }
        for(int i=0;i<world.Map.Vortexes.Count;i++)
        {
            var v=world.Map.Vortexes[i];
            float r=v.ColliderRadius+physics.Radius-.07f;
            Raster(v.ColliderBounds.Expand(physics.Radius),p=>p.DistanceTo(v.ColliderCenter)<r,gate,checked((byte)(i+1)));
        }
        for(int i=0;i<goals.Length;i++)
        {
            var p=goals[i].Target.Position;
            float r=fine ? 1.45f : Math.Clamp(cell*.8f,.27f,.73f);
            Raster(Bounds2.Segment(p,p).Expand(r),q=>q.DistanceTo(p)<r,near,checked((byte)(i+1)));
            if(fine && p.Length>1)
            {
                var direction=p/p.Length;
                Raster(Bounds2.Segment(p,p+direction*12).Expand(.55f),
                    q=>Point2.Dot(q-p,direction)>.1f && Math.Abs(Point2.Cross(q,direction))<.52f,rayAt,checked((byte)(i+1)));
            }
        }
        Console.WriteLine($"{map} raster {timer.ElapsedMilliseconds}ms");
    }
    private int Grid(Point2 p) => (int)((p.X-box.MinX)/Tile+.5f)+width*(int)((p.Y-box.MinY)/Tile+.5f);
    private void Raster(Bounds2 b,Func<Point2,bool> test,byte[] grid,byte value)
    {
        int x0=Math.Max(0,(int)((b.MinX-box.MinX)/Tile)),y0=Math.Max(0,(int)((b.MinY-box.MinY)/Tile));
        int x1=Math.Min(width-1,(int)((b.MaxX-box.MinX)/Tile)+1);
        int y1=Math.Min(grid.Length/width-1,(int)((b.MaxY-box.MinY)/Tile)+1);
        for(int y=y0;y<=y1;y++)
            for(int x=x0;x<=x1;x++)
                if(grid[x+y*width]<value && test(new Point2(box.MinX+x*Tile,box.MinY+y*Tile))) grid[x+y*width]=value;
    }
    private bool Alive(Point2 p, float d, ref float hp, ref float low)
    {
        if(!box.Contains(p,.01f)) return false;
        int g=Grid(p);
        var hz=risk[g];
        if(hz>=4) return false;
        var physics=source.World.Physics;
        if(heal[g]!=0) hp=Math.Min(1,hp+d*(physics.Heal+(hz==3 ? physics.Strong : hz==2 ? physics.Weak : 0)));
        else if(hz>0) hp+=d*(hz==3 ? physics.Strong : physics.Weak);
        else hp=physics.InstantRegeneration ? 1 : Math.Min(1,hp+physics.Regeneration*d);
        low=Math.Min(low,hp);
        return hp>reserve;
    }
    private long Cell(Motion s)
    {
        long x=(int)MathF.Round(s.P.X/cell), y=(int)MathF.Round(s.P.Y/cell);
        return ((x*65536+y)<<8) + (s.Phase<<4) + s.Active;
    }
    private static float Quality(Motion s) => s.Low+.46f*s.Life-.02f*s.Complexity;
    private void Insert(Dictionary<long,Motion> table,Motion s)
    {
        long k=Cell(s);
        if(!table.TryGetValue(k,out var v) || Quality(s)>Quality(v)) table[k]=s;
    }
    private void Sweep(Spin spin)
    {
        var world=source.World;
        var arms=new Dictionary<(int,int),Point2[]>();
        var finals=new int[goals.Length,spin.Phases+1];
        for(int i=0;i<=spin.Phases;i++)
        {
            for(int j=0;j<=i;j++)
            {
                float angle=(spin.Angle[i]-spin.Angle[j])*unit;
                arms[(i,j)]=path.Points.Select(v=>v.Rotate(angle)).ToArray();
            }
            for(int k=0;k<goals.Length;k++)
            {
                float d=TierRules.DeltaAngle(spin.Angle[i]*unit,goals[k].Target.Rotation);
                // Propose a terminal dose assuming exact centering. Replay
                // below uses the real tier curves and the measured angle.
                int dose=0,nearest=(int)MathF.Round(Math.Abs(d)/unit);
                while(dose<nearest && world.Tiers.Tier(0,Math.Abs(d)-dose*unit,goals[k].Radius)<3) dose++;
                finals[k,i]=Math.Sign(d)*dose;
            }
        }
        var front=new Dictionary<long,Motion>();
        var work=new Dictionary<long,Motion>();
        var next=new Dictionary<long,Motion>();
        var after=new Dictionary<long,Motion>();
        int last=path.Points.Count-1;
        for(int count=1;count<=counts[^1];count++)
        {
            long visited=0;
            var hits=goals.Select(_=>new PriorityQueue<Hit,float>()).ToArray();
            bool collect=counts.Contains(count);
            after.Clear();
            var portals=new HashSet<(int,int,int)>();
            var arcs=new List<Motion>();
            var arrivals=new List<Motion>();
            var ring=new Dictionary<long,Motion>();
            for(int j=0;j<last;j+=stride)
            {
                int end=Math.Min(last,j+stride);
                var cursor=path.ArcAt(j);
                if(count==1) Insert(front,new Motion(default,1,1,j==0 ? null : new Link(null,cursor,Act.Trim)));
                work.Clear(); arcs.Clear(); portals.Clear();
                if(dense) ring.Clear();
                foreach(var s in front.Values)
                {
                    Insert(work,s);
                    int id=gate[Grid(s.P)]-1;
                    if(dense && id>=0) Insert(ring,s);
                    if(id>=0)
                    {
                        var v=world.Map.Vortexes[id];
                        if(portals.Add((id,s.Phase,s.Active)))
                        {
                            var warp=sim.SimulateVortex(v,s.P,spin.Angle[s.Phase]*unit,s.Life,.45f,out _);
                            if(warp.Success && warp.Minimum>reserve)
                                Insert(work,new Motion(v.ExitCenter,warp.Health,Math.Min(warp.Minimum,s.Low),
                                    new Link(s.Last,cursor,Act.Warp,id),s.Phase,s.Active,s.Complexity+1));
                        }
                        if(s.P.DistanceTo(v.EntryCenter)>.93f && (j/stride)%2==0)
                        {
                            for(int a=1;a<=5;a++)
                            {
                                if(!ReachabilitySearch.PredictArc(world.Physics.Vortex,s.P,v,MathF.PI*a/3,out var p,out var dist)) break;
                                float hp=s.Life,low=s.Low;
                                if(!Alive(p,0,ref hp,ref low)) break;
                                Insert(work,s with {P=p,Last=new Link(s.Last,cursor,Act.Arc,id,dist),Complexity=s.Complexity+3});
                            }
                        }
                    }
                    if(spin.Angle[s.Phase]%1000!=0 || (!dense && (j/stride)%3!=1) || s.P.Length<1.35f) continue;
                    float life=s.Life,minimum=s.Low;
                    var ray=s.P/s.P.Length;
                    float step=dense ? Math.Max(.44f,s.P.Length*.115f) : Math.Max(.8f,s.P.Length*.17f);
                    float mark=step;
                    for(float d=.15f;d<s.P.Length;d+=.15f)
                    {
                        var p=s.P-ray*d;
                        if(!Alive(p,.15f,ref life,ref minimum)) break;
                        if(d<mark) continue;
                        mark+=step;
                        var t=s with {P=p, Life=life, Low=minimum,
                            Last=new Link(s.Last,cursor,Act.Pull,0,d),Complexity=s.Complexity+1};
                        Insert(work,t);
                        if(dense && gate[Grid(p)]!=0) Insert(ring,t);
                    }
                }
                // A pull can enter a whirlpool while the path is stationary.
                // Allow a partial orbit and a second pull before consuming
                // the next edge of the ingredient. Keep both actions in the trace.
                if(dense && ring.Count!=0)
                {
                    arrivals.Clear();
                    foreach(var s in ring.Values) arrivals.Add(s);
                    for(int wave=0;wave<2;wave++)
                    {
                        ring.Clear();
                        foreach(var s in arrivals)
                        {
                            int id=gate[Grid(s.P)]-1;
                            var v=world.Map.Vortexes[id];
                            if(portals.Add((id,s.Phase,s.Active)))
                            {
                                var warp=sim.SimulateVortex(v,s.P,spin.Angle[s.Phase]*unit,s.Life,.45f,out _);
                                if(warp.Success && warp.Minimum>reserve)
                                    Insert(work,new Motion(v.ExitCenter,warp.Health,Math.Min(warp.Minimum,s.Low),
                                        new Link(s.Last,cursor,Act.Warp,id),s.Phase,s.Active,s.Complexity+1));
                            }
                            if(s.P.DistanceTo(v.EntryCenter)<.58f) continue;
                            float hp=s.Life,low=s.Low;
                            var prev=s.P;
                            for(int a=1;a<=14;a++)
                            {
                                if(!ReachabilitySearch.PredictArc(world.Physics.Vortex,s.P,v,MathF.PI*a/7,out var p,out var dist)) break;
                                if(!Alive(p,p.DistanceTo(prev),ref hp,ref low)) break;
                                prev=p;
                                var u=s with {P=p, Life=hp, Low=low, Last=new Link(s.Last,cursor,Act.Arc,id,dist),Complexity=s.Complexity+3};
                                Insert(work,u);
                                if(wave!=0 || spin.Angle[s.Phase]%1000!=0 || p.Length<2) continue;
                                float r=p.DistanceTo(v.EntryCenter);
                                var ray=p/p.Length;
                                if(Point2.Dot(p-v.EntryCenter,ray)>0) continue;
                                for(float d=.3f;d<v.ColliderRadius+world.Physics.Radius-r+.2f;d+=.41f)
                                {
                                    var q=p-ray*d;
                                    if(gate[Grid(q)]!=id+1) break;
                                    var t=u with {P=q,Last=new Link(u.Last,cursor,Act.Pull,0,d),Complexity=u.Complexity+1};
                                    Insert(ring,t);
                                }
                            }
                        }
                        arrivals.Clear();
                        foreach(var t in ring.Values) arrivals.Add(t);
                    }
                }
                // Spend a dose at a free cursor, including just after a
                // teleport. A new throw can inherit the tilt (queued) or
                // start upright (added after those turns).
                if(spin.Phases!=0)
                {
                    foreach(var s in work.Values)
                    {
                        if(s.Phase>=spin.Phases) continue;
                        int delta=spin.Delta[s.Phase];
                        if(!spin.Pour[s.Phase])
                        {
                            arcs.Add(s with {Phase=s.Phase+1,Last=new Link(s.Last,cursor,Act.Turn,delta),Complexity=s.Complexity+1});
                            continue;
                        }
                        float d=Math.Abs(delta)*unit/world.PourDegreesPerUnit;
                        if(s.P.Length<d+.01f) continue;
                        var ray=s.P/s.P.Length;
                        var endPoint=s.P-ray*d;
                        float a=BrewingSimulator.PourRotation(s.P,endPoint,world.BasePosition,spin.Angle[s.Phase]*unit,
                            world.BaseAngle,world.PourDegreesPerUnit,0);
                        if(Math.Abs(a-delta*unit)>.001f) continue;
                        float hp=s.Life,low=s.Low;
                        int strokes=(int)Math.Ceiling(d/.17f);
                        for(int u=1;u<=strokes;u++)
                        {
                            if(!Alive(s.P-ray*(d*u/strokes),d/strokes,ref hp,ref low)) break;
                            if(u==strokes) arcs.Add(s with {Phase=s.Phase+1,P=endPoint,Life=hp,Low=low,
                                Last=new Link(s.Last,cursor,Act.Pull,0,d),Complexity=s.Complexity+1});
                        }
                    }
                    foreach(var s in arcs) Insert(work,s);
                }
                next.Clear();
                visited+=work.Count;
                foreach(var s in work.Values)
                {
                    var vec=arms[(s.Phase,s.Active)];
                    float life=s.Life,low=s.Low;
                    var p=s.P;
                    int begin=j;
                    while(begin<end)
                    {
                        int k=Math.Min(end,begin+3);
                        var step=vec[k]-vec[begin];
                        if(swamp[Grid(p)]!=0) step*=1-world.Physics.SwampPathDeletion;
                        p+=step;
                        if(!Alive(p,step.Length,ref life,ref low)) break;
                        begin=k;
                        if(!collect) continue;
                        int grid=Grid(p);
                        int i=near[grid]-1;
                        if(fine && rayAt[grid]>0 && spin.Angle[s.Phase]%1000==0)
                        {
                            int target=rayAt[grid]-1;
                            int bill=spin.Grains[s.Phase]+Math.Abs(finals[target,s.Phase]);
                            if(bill<limit[target,count])
                            {
                                var q=goals[target].Target.Position;
                                float costOfPull=p.Length-q.Length;
                                float rank=(p*(q.Length/p.Length)).DistanceTo(q)+.1f*(1-low)+bill;
                                var line=hits[target];
                                if(line.Count<256 || line.Peek().Rank>rank)
                                {
                                    if(line.Count>=256) line.Dequeue();
                                    line.Enqueue(new Hit(s,path.ArcAt(k),finals[target,s.Phase],rank,costOfPull),-rank);
                                }
                            }
                        }
                        if(i<0 || spin.Phases>0 && s.Phase==0) continue;
                        int due=finals[i,s.Phase];
                        int cost=spin.Grains[s.Phase]+Math.Abs(due);
                        if(cost>=limit[i,count]) continue;
                        float ranking=p.DistanceTo(goals[i].Target.Position)+(safe ? .65f : .23f)*(1-low)
                            +(safe ? .047f : .012f)*s.Complexity+cost;
                        var heap=hits[i];
                        if(heap.Count>=256 && heap.Peek().Rank<=ranking) continue;
                        if(heap.Count>=256) heap.Dequeue();
                        heap.Enqueue(new Hit(s,path.ArcAt(k),due,ranking),-ranking);
                    }
                    if(begin!=end) continue;
                    var t=s with { P=p, Life=life, Low=low };
                    if(end<last) Insert(next,t);
                    if(count==counts[^1] || path.ArcAt(end)<min) continue;
                    var buy=new Link(s.Last,path.ArcAt(end),Act.Throw);
                    Insert(after,t with { Last=buy });
                    if(s.Phase!=s.Active)
                        Insert(after,t with { Active=s.Phase,Last=buy with {Id=1} });
                }
                (next,front)=(front,next);
            }
            for(int i=0;i<goals.Length;i++)
            {
                if(hits[i].Count==0) continue;
                if(fine) Console.WriteLine($"Candidate {goals[i].Target.EffectId} x{count} {hits[i].Count} {hits[i].UnorderedItems.Min(x=>x.Element.Rank):F3}");
                Fit(i,count,hits[i].UnorderedItems.Select(x=>x.Element).OrderBy(h=>h.Rank));
            }
            Console.WriteLine($"{spin.Name} x{count} expanded {visited}, next {after.Count}, t={timer.ElapsedMilliseconds}ms");
            (front,after)=(after,front);
        }
    }
}
