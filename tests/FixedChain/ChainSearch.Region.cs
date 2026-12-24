// An ordinary path can be interrupted anywhere. Compare ways of reaching
// the next cheap corridor before committing to the endpoint of a throw.
sealed partial class ChainSearch
{
    internal readonly record struct Cursor(Node N,Polyline Remaining,bool Spun=false)
    {
        public Point2 Delta=>Remaining.End.Rotate(N.A-N.Reference);
    }

    public long Interrupted,Resumed,ContinuedThroughGate,Draws,TwoDraws,Restarts;
    public long Advised,ProposedThrows,Repriced;
    float costWeight;
    const float ScalePrice=1.55f;
    float Guidance(Point2 p,float hp)
    {
        float estimate=Terrain.Distance(p,hp);
        if(check.Future==null)return estimate;
        var price=check.Future.Cost(p);
        if(!float.IsFinite(price))return estimate;
        float back=price/ScalePrice;
        return float.IsFinite(estimate)?estimate+(back-estimate)*costWeight:back;
    }

    float DrawToward(Node n,Point2 tail)
    {
        if(check.Future is {} field)
        {
            float d=field.Pull(w,n.P,n.A,n.Hp,tail,out _);
            if(d>.01f)return d;
        }
        return Terrain.SuggestedPull(n.P,w.BasePosition,n.Hp,tail);
    }
    bool regional;
    readonly List<Cursor> pendingCuts=[];
    readonly List<Cursor> spareCuts=[];
    readonly HashSet<(string,int,int)> swirls=[];
    RecoveryPotential Terrain=>check.Terrain!;

    Cursor? Cut(Node n,Polyline path,float arc)
    {
        if(arc<.003f) return new Cursor(n,path);
        if(arc>=path.Length-.003f) return null;
        var moved=Stir(n,path.Prefix(arc),false);
        if(moved==null) return null;
        Interrupted++;
        return new Cursor(moved,path.TailRelative(arc));
    }

    Node? Pull(Node n,float d)
    {
        if(d<.01f) return null;
        return Water(n,Math.Min(d,n.P.DistanceTo(w.BasePosition)));
    }

    void Land(Node n,List<Node> batch)
    {
        Inspect(n);
        batch.Add(n);
        if(sim.TouchingVortex(n.P,n.A,0)!=null && Jump(n,Polyline.Empty) is {} exit)
        {
            batch.Add(exit);
            Inspect(exit);
        }
    }

    // Compare near and far targets independently. The nearest point to
    // the final effect may lie on the wrong side of a bend.
    void Interrupt(Node n,Polyline path,Point2 aim,List<Cursor> cuts,bool wide)
    {
        var home=w.BasePosition;
        var heading=n.Reference-n.A;
        var baseLocal=(home-n.P).Rotate(heading);
        var aimLocal=(aim-n.P).Rotate(heading);
        float miss=WaterEnvelope.NearestDraw(path,default,baseLocal,aimLocal,out var arc,out var pull);
        if(pull>.015f && arc<path.Length-.01f && Cut(n,path,arc) is {} c && Pull(c.N,pull) is {} first)
        {
            Draws++;
            cuts.Add(c with {N=first});
        }
        if(miss>.015f && miss<2 && wide && path.Points.Count>=3 &&
           new WaterEnvelope(path).Pair(default,baseLocal,aimLocal,out float x,out float f,out float y,out float g) &&
           Cut(n,path,x) is {} left && Pull(left.N,f*left.N.P.DistanceTo(home)) is {} middle &&
           Cut(middle,left.Remaining,y-x) is {} right && Pull(right.N,g*right.N.P.DistanceTo(home)) is {} finish)
        {
            cuts.Add(right with {N=finish});
            TwoDraws++;
        }

        // Intersect an intermediate pull ray with the next bend or portal.
        // The waypoints are generated from terrain and physics, never recipes.
        float offset=Point2.Cross(path.Points[0]-baseLocal,aimLocal-baseLocal);
        float nearest=float.PositiveInfinity,where=0;
        var axis=aimLocal-baseLocal;
        float closest=0,err=float.MaxValue;
        for(int i=1;i<path.Points.Count;i++)
        {
            var p=path.Points[i]-baseLocal;
            var side=Point2.Cross(p,axis);
            var line=path.Points[i]-path.Points[i-1];
            var len2=Point2.Dot(line,line);
            if(len2>1e-9f)
            {
                var k=Math.Clamp(Point2.Dot(aimLocal-path.Points[i-1],line)/len2,0,1);
                var diff=path.Points[i-1]+line*k-aimLocal;
                var loss=Point2.Dot(diff,diff);
                if(loss<err)
                {
                    err=loss;
                    closest=path.ArcAt(i-1)+(path.ArcAt(i)-path.ArcAt(i-1))*k;
                }
            }
            if(offset*side<=0 && Math.Abs(side-offset)>1e-7f)
            {
                var u=offset/(offset-side);
                var hit=path.ArcAt(i-1)+(path.ArcAt(i)-path.ArcAt(i-1))*u;
                var distance=(path.AtDistance(hit)-baseLocal).Length-axis.Length;
                if(distance>=-.01f && distance<nearest && hit>.06f && hit<path.Length-.06f)
                {nearest=distance;where=hit;}
            }
            offset=side;
        }
        if(err<5 && closest>.1f && Cut(n,path,closest) is {} entry &&
            sim.TouchingVortex(entry.N.P,entry.N.A,0)!=null)
        {
            cuts.Add(entry);
            if(Jump(entry.N,entry.Remaining) is {} jump)
            {
                ContinuedThroughGate++;
                cuts.Add(entry with {N=jump,Spun=true});
            }
        }
        if(where>0 && Cut(n,path,where) is {} through)
        {
            if(nearest>.02f && Pull(through.N,nearest) is {} toward)
                cuts.Add(through with {N=toward});
            if(sim.TouchingVortex(through.N.P,through.N.A,0)!=null)
                cuts.Add(through);
        }

        // A straight-line optimum can be blocked. Split before the first
        // high-risk grid transition, with a changing fallback for narrow gaps.
        float cursor=path.Length*(.12f+.76f*rng.NextSingle());
        var grid=MapObstacleGrid.ForWorld(w);
        var sinCos=new Point2(1,0).Rotate(-heading);
        if(rng.Next(4)!=0)
        {
            for(int i=1;i<path.Points.Count;i+=3)
            {
                var local=path.Points[i];
                var p=n.P+new Point2(local.X*sinCos.X-local.Y*sinCos.Y,Point2.Cross(sinCos,local));
                int ix=(int)MathF.Floor((p.X-grid.Bounds.MinX)/grid.CellSize);
                int iy=(int)MathF.Floor((p.Y-grid.Bounds.MinY)/grid.CellSize);
                if((uint)ix>=grid.Width || (uint)iy>=grid.Height || grid.Costs[ix+iy*grid.Width]>1)
                {
                    if(path.ArcAt(i)>.4f)
                        cursor=Math.Clamp(path.ArcAt(i)-rng.NextSingle()*1.4f,.12f,path.Length-.05f);
                    break;
                }
            }
        }
        if(Cut(n,path,cursor) is not {} before) return;
        var at=before.N;
        var wish=DrawToward(at,before.Delta);
        var chosen=wish>.05f?wish:.15f+3*rng.NextSingle();
        if(Pull(at,chosen) is {} mid) cuts.Add(before with {N=mid});
        if(wide || wish>2)
        {
            var d=.03f+rng.NextSingle()*Math.Min(6,chosen);
            if(Pull(at,d) is {} shorter) cuts.Add(before with {N=shorter});
        }
        if(sim.TouchingVortex(at.P,at.A,0)!=null) cuts.Add(before);
    }

    // Free operations preserve the path cursor. A fresh pour can move the
    // bottle onto another part of the swirl, then another arc is legal.
    IEnumerable<Node> Swirl(Node start,Point2 tail,Polyline? remainder=null)
    {
        var at=start;
        var seen=new HashSet<(int,int,int)>();
        while(!check.Expired && sim.TouchingVortex(at.P,at.A,0) is {} gate)
        {
            // Rank the best few incoming sectors per material layer first.
            // Do not recursively generate a new tree for every arc stop.
            if(ReferenceEquals(at,start))
            {
                int sector=(int)Math.Round(Heading(at.P-gate.EntryCenter)/60);
                if(!swirls.Add((gate.Id,sector,tail.Length>.05f?1:0))) yield break;
            }
            var size=gate.ColliderCenter.DistanceTo(at.P);
            if(size<.03f || !seen.Add(((int)MathF.Round(at.P.X*10),(int)MathF.Round(at.P.Y*10),
                (int)MathF.Round(at.Hp*10)))) yield break;
            if(Jump(at,remainder??Polyline.Empty) is {} exit) yield return exit;
            Node? next=null;
            float key=float.PositiveInfinity;
            foreach(var sweep in new[]{.25f+1.2f*rng.NextSingle(),1.45f+3.8f*rng.NextSingle()})
            {
                float arc=size*sweep;
                var result=sim.FollowArc(gate,at.P,at.A,at.Hp,arc,coolBeforeMotion:true);
                if(!result.Success || result.Minimum<check.Floor) continue;
                var spin=at.Next(new RecipeStep("vortex:"+gate.Id,"",0,"",result.EndPosition,
                    RecipeAction.VortexArc,at.A,arc),result.Health,result.Minimum);
                yield return spin;
                float wish=DrawToward(spin,tail.Rotate(spin.A-spin.Reference));
                if(wish>.05f && Pull(spin,wish) is {} drained) yield return drained;
                var axis=w.BasePosition-spin.P;
                if(axis.Length<.02f)continue;
                var u=axis/axis.Length;
                var d=gate.ColliderCenter-spin.P-w.Physics.Offset.Rotate(spin.A);
                var side=Point2.Cross(u,d);
                float rad=gate.ColliderRadius+w.Physics.Radius;
                var range=Point2.Dot(u,d)+MathF.Sqrt(Math.Max(0,rad*rad-side*side));
                if(Pull(spin,range*(.15f+.8f*rng.NextSingle())) is not {} again)continue;
                yield return again;
                float score=Guidance(again.P+tail.Rotate(again.A-again.Reference),again.Hp)
                    +.4f*again.P.DistanceTo(gate.EntryCenter)+rng.NextSingle();
                if(score<key){key=score;next=again;}
            }
            if(next==null) yield break;
            at=next;
            // Diminishing exploration probability, no fixed operation count.
            if(rng.Next(2)==0) yield break;
        }
    }

    void Resume(List<Node> batch,int width,double greed)
    {
        var active=pendingCuts;
        var later=spareCuts;
        var seen=new HashSet<(int,int,int,int,ulong)>();
        // Compute is budgeted across the frontier, independent of the
        // number of commands that produced any particular cursor.
        int fuel=width*5;
        while(active.Count>0 && fuel>0 && !check.Expired)
        {
            later.Clear();
            double RankCut(Cursor c)
            {
                var tip=c.N.P+c.Delta;
                var current=Guidance(c.N.P,c.N.Hp);
                var future=Guidance(tip,1);
                if(check.Future is {} map)
                {
                    Repriced++;
                    // Only the paid suffix is credited. Its length by itself
                    // has no value if it points away from the next region.
                    var hint=map.Guide(c.N.P,false);
                    var v=w.BasePosition-c.N.P;
                    float k=Math.Clamp(Point2.Dot(hint.At-tip,v)/Math.Max(.001f,Point2.Dot(v,v)),0,1);
                    if(k>0)
                    {
                        var q=c.N.P+v*k;
                        var shift=BrewingSimulator.PourRotation(c.N.P,q,w.BasePosition,c.N.A,w.BaseAngle,w.PourDegreesPerUnit);
                        future=Math.Min(future,Guidance(q+c.Delta.Rotate(shift),1)+.15f+.05f*k*v.Length);
                    }
                }
                return PriceOf(c.N)+greed*(.76*future+.24*current)+2*(1-c.N.Hp)+rng.NextDouble()*1.8;
            }
            int take=Math.Min(fuel,width*3);
            foreach(var c in active.OrderBy(RankCut))
            {
                if(check.Expired) return;
                var n=c.N;
                if(PriceOf(n)>check.Room+1e-5 || !seen.Add(((int)Math.Round(n.P.X*3),(int)Math.Round(n.P.Y*3),
                    (int)Math.Round(TierRules.DeltaAngle(n.Reference,n.A)/5),(int)Math.Round(n.Hp*5),c.Remaining.Signature)))
                    continue;
                fuel--;
                Resumed++;
                Inspect(n);
                var path=c.Remaining;
                Along(n,path);
                var end=Stir(n,path,true);
                if(end!=null) Land(end,batch);
                if(!c.Spun && sim.TouchingVortex(n.P,n.A,0)!=null)
                {
                    foreach(var gate in Swirl(n,path.End,path))
                    {
                        ContinuedThroughGate++;
                        Inspect(gate);
                        later.Add(c with {N=gate,Spun=true});
                    }
                }
                if(path.Length>.45f && (end==null || rng.Next(3)==0))
                    Interrupt(n,path,check.Future?.Guide(n.P,true).At??Terrain.Aim(n.P,n.Hp,path.Length+1),later,false);
                if(--take==0) break;
            }
            (active,later)=(later,active);
        }
        pendingCuts.Clear();
        spareCuts.Clear();
    }
}
