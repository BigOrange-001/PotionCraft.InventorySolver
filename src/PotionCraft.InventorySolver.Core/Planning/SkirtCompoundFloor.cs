using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Necessary conditions only. We grant free, arbitrary radial contractions,
// free entry-disk motion and teleports, no collisions, and independent
// rotations on each infinitesimal piece of the ordered ingredient path.
internal sealed partial class SkirtCompoundFloor
{
    internal readonly int GrainsFromAngles, GrainsFromTravel;
    internal readonly float RequiredArc;
    internal readonly bool InsufficientArc;
    private static readonly ConditionalWeakTable<SearchRequest,SkirtCompoundFloor> Cache = new();
    internal static SkirtCompoundFloor For(SearchRequest request) =>
        Cache.GetValue(request,r=>new SkirtCompoundFloor(r));
    internal static int Grains(SearchRequest request)
    {
        var f=For(request);
        return Math.Max(f.GrainsFromAngles,f.GrainsFromTravel);
    }

    private readonly struct Disk
    {
        internal readonly Point2 Center,Whole;
        internal readonly float Radius,Outer;
        internal Disk(Point2 center,float radius)
        { Whole=Center=center; Outer=Radius=radius; }
        internal Disk(Disk whole,Point2 offset,float radius)
        { Whole=whole.Center; Center=whole.Center+offset; Outer=whole.Radius; Radius=radius; }
        internal float Max(Point2 axis) => Math.Min(Point2.Dot(axis,Center)+Radius,Point2.Dot(axis,Whole)+Outer);
    }

    // Bound both coordinates of the complete level set by maximizing the
    // other coordinate. Dropping the upper power cutoff can only enlarge it.
    private static float Span(CurveModel curve,float max,float other,float need)
    {
        float low=0,high=max;
        for (int i=0;i<18;i++)
        {
            float mid=(low+high)*.5f;
            if (curve.ValueRange(mid,max).Maximum+other<need-.00002f) high=mid;
            else low=mid;
        }
        return high;
    }

    private SkirtCompoundFloor(SearchRequest request)
    {
        if (request.ExactSkirts<=0 || request.SkirtViolation!=null || !SearchRequest.IsFreshPot(request) ||
            request.Compound is not { Auto:false } spec || spec.Goals.Count is <2 or >5) return;
        var w=request.World;
        var unit=Math.Max(Math.Abs(w.Salts.SunDeltaDegrees),Math.Abs(w.Salts.MoonDeltaDegrees));
        if (!float.IsFinite(unit) || unit<.001f || !float.IsFinite(w.BaseAngle) || !(w.PourDegreesPerUnit>=0)) return;
        var tiers=w.Tiers;
        bool regular=tiers.Angle.PreWrap is not (2 or 4) && tiers.Angle.PostWrap is not (2 or 4) &&
            tiers.Distance.PreWrap is not (2 or 4) && tiers.Distance.PostWrap is not (2 or 4);
        int count=spec.Goals.Count;
        var goals=new Disk[count];
        var positive=new float[count];
        var negative=new float[count];
        for (int i=0;i<count;i++)
        {
            var g=spec.Goals[i];
            var r=g.Radius+w.Physics.Offset.Length+.01f;
            if (!(r>=0) || !float.IsFinite(r) || !float.IsFinite(g.Target.Rotation)) return;
            float spread=180;
            if (regular && g.Tier>=2 && tiers.Middle>0 && tiers.Middle<=1)
            {
                float need=g.Tier==3 ? 1 : tiers.Middle;
                spread=Span(tiers.Angle,180,tiers.Distance.ValueRange(0,r).Maximum,need)+.04f;
                r=Math.Min(r,Span(tiers.Distance,r,tiers.Angle.ValueRange(0,180).Maximum,need)+.01f);
            }
            goals[i]=new Disk(g.Target.Position-w.BasePosition,r);
            float d=TierRules.DeltaAngle(w.BaseAngle,g.Target.Rotation);
            if (Math.Abs(d)<=spread) continue;
            positive[i]=Math.Min(180,(d<0 ? d+360 : d)-spread);
            negative[i]=Math.Min(180,(d>0 ? 360-d : -d)-spread);
        }
        // Until first touching the antipode (already 180 degrees of paid
        // rotation), positive and negative excursions must be paid separately.
        // A pour can return freely to zero, never farther. Enumerate the
        // furthest positive pickup and cover all others on the negative side.
        float turn=180;
        for (int k=-1;k<count;k++)
        {
            float pos=k<0 ? 0 : positive[k], neg=0;
            for (int i=0;i<count;i++)
                if (positive[i]>pos) neg=Math.Max(neg,negative[i]);
            turn=Math.Min(turn,pos+neg);
        }
        GrainsFromAngles=Math.Max(0,(int)Math.Ceiling((turn-.02)/unit));
        if ((request.RemainingSkirts>6 && count!=5) || w.Map.Vortexes.Count>120 ||
            request.AllowVortex && w.Map.Vortexes.Count!=0 &&
                (w.Physics.Vortex.SpiralThetaPower!=1 || !(w.Physics.Vortex.SpiralStep>0))) return;
        var def=w.Ingredients.FirstOrDefault(d=>d.Id==SearchPolicy.PhantomSkirtId);
        if (def==null || def.IsTeleportation) return;
        var profile=IngredientPathProfile.For(def,request.RemainingSkirts);
        if (profile.HasCacheDifference || !float.IsFinite(profile.Full.Length) || profile.Full.Length<.01f ||
            profile.Full.Points.Count>8192 || !float.IsFinite(w.Physics.Offset.Length) ||
            profile.Full.Points.Count<2 || profile.Full.Points[0].Length>.001f) return;
        var graph=new Tour(request,goals,profile.Full,spec.FixedOrder);
        RequiredArc=graph.Minimum;
        float capacity=profile.Full.Length*request.RemainingSkirts;
        if (request.RemainingSkirts<=2 && RequiredArc>capacity*.93f && RequiredArc<=capacity+.02f &&
            goals.Any(g=>g.Radius>.5f))
        {
            var fine=new Tour(request,goals,profile.Full,spec.FixedOrder,refine:true);
            RequiredArc=Math.Max(RequiredArc,fine.Minimum);
        }
        if (RequiredArc>capacity+.02f)
        {
            InsufficientArc=true;
            return; // no finite geometric optimum to report
        }
        int low=0,high=(int)Math.Ceiling(180d/unit);
        // Large quotas commonly satisfy this relaxation even at zero.
        // A passing bound says nothing about the existence of a recipe.
        if (count==5 && request.RemainingSkirts>4 && graph.Possible(.15f)) return;
        while (low<high)
        {
            int mid=(low+high)/2;
            if (graph.Possible(mid*unit+.15f)) high=mid;
            else low=mid+1;
        }
        GrainsFromTravel=low;
    }

    // Each cell stores the maximum projected speed of *any* tangent crossing
    // it. A partial grind may skip the rest of a copy at zero displacement.
    // Prefix sums never decrease, including through swamp and pour losses.
    private sealed class Progress
    {
        internal const int Directions=12,Cells=96;
        private readonly float[][] _positive=new float[Directions][],_negative=new float[Directions][],
            _prefix=new float[Directions][];
        private readonly float[][] _sectors;
        private readonly Signed? _signed;
        private readonly float _swamp;
        internal readonly int Sectors;
        internal static readonly Point2[] Axes=Enumerable.Range(0,Directions)
            .Select(i=>new Point2(1,0).Rotate(i*(360f/Directions))).ToArray();
        private readonly int _end;
        internal Progress(Polyline path,int copies,int sectors,float swamp)
        {
            if (swamp is >=0 and <=1 && copies>=2) _signed=new Signed(copies);
            _swamp=swamp;
            Sectors=sectors;
            _sectors=Enumerable.Range(0,sectors).Select(_=>new float[Directions*Cells]).ToArray();
            _end=Cells*copies;
            for (int j=0;j<Directions;j++)
            {
                var pos=_positive[j]=Enumerable.Repeat(360f,Cells).ToArray();
                var neg=_negative[j]=Enumerable.Repeat(360f,Cells).ToArray();
                _prefix[j]=new float[_end+1];
                for (int i=1;i<path.Points.Count;i++)
                {
                    var d=path.Points[i]-path.Points[i-1];
                    float turn=MathF.Atan2(Point2.Cross(d,Axes[j]),Point2.Dot(d,Axes[j]))*(180/MathF.PI);
                    float left=d.Length<=1e-7f ? 0 : turn<0 ? turn+360 : turn;
                    float right=d.Length<=1e-7f ? 0 : turn>0 ? 360-turn : -turn;
                    int a=Math.Max(0,(int)(path.ArcAt(i-1)*Cells/path.Length-.0001f));
                    int z=Math.Min(Cells-1,(int)(path.ArcAt(i)*Cells/path.Length+.0001f));
                    for (int k=a;k<=z;k++)
                    {
                        pos[k]=Math.Min(pos[k],left);
                        neg[k]=Math.Min(neg[k],right);
                    }
                }
            }
        }
        internal void Set(float degrees)
        {
            // Beyond two throws, take the maximum over outward
            // angular intervals independently on each copy. This avoids
            // enumerating exponentially many combinations of intervals.
            int bins=_signed!=null && Sectors==1 ? (_end>6*Cells ? 2 : 4) : Sectors;
            Span<float> signed=stackalloc float[Cells];
            for (int sector=0;sector<bins;sector++)
            {
                // On one throw, net rotations range over an interval
                // containing zero with total width <= the paid variation.
                // Cover every possible split, rounding both ends outward.
                float pos=degrees*(sector+1)/bins;
                float neg=degrees*(bins-sector)/bins;
                var table=_sectors[sector%Sectors];
                for (int j=0;j<Directions;j++)
                {
                    for (int k=0;k<Cells;k++)
                    {
                        float residual=Math.Min(_positive[j][k]-pos,_negative[j][k]-neg);
                        float value=residual<=0 ? 1 : MathF.Cos(Math.Min(180,residual)*(MathF.PI/180));
                        // Keep the original positive support for individual
                        // cells. A signed interval uses ONE sector throughout.
                        float gain=Math.Max(0,value)+.001f;
                        table[j*Cells+k]=sector<Sectors ? gain : Math.Max(gain,table[j*Cells+k]);
                        if (_signed!=null) signed[k]=Math.Max(value,value*(1-_swamp))+.001f;
                    }
                    _signed?.AddSector(j,signed,sector==0);
                }
            }
        }
        internal void Choose(int first,int second)
        {
            for (int j=0;j<Directions;j++)
            {
                var a=_prefix[j];
                for (int k=0;k<_end;k++)
                    a[k+1]=a[k]+_sectors[k<Cells ? first : second][j*Cells+k%Cells];
            }
        }
        internal bool SignedPath => _signed!=null;
        internal float Advance(int dir,float start,float arrival,float amount,float deadline)
        {
            if (amount<=0 || arrival>_end || arrival>deadline) return arrival;
            if (_signed!=null)
            {
                arrival=_signed.Advance(dir,start,arrival,amount,deadline);
                // The signed estimate alone is safe. For shorter paths
                // retain the continuous positive envelope on partial cells.
                if (arrival>_end || arrival>deadline || _end>12*Cells) return arrival;
            }
            var a=_prefix[dir];
            float At(float s) { int t=Math.Min(_end-1,(int)s); return a[t]+(a[t+1]-a[t])*(s-t); }
            float desired=At(start)+amount;
            if (At(arrival)>=desired) return arrival;
            if (a[_end]<desired) return float.PositiveInfinity;
            int low=(int)arrival,high=_end;
            while (low+1<high)
            {
                int mid=(low+high)/2;
                if (a[mid]<desired) low=mid; else high=mid;
            }
            return Math.Max(arrival,low+(desired-a[low])/(a[high]-a[low]));
        }
    }

    // For a unit axis u, the projected end of a leg cannot exceed
    // max(0, u.start + startRadius) plus the sum of all positive projected
    // strokes. Keep a few such necessary inequalities as well as arc length.
    private readonly struct Leg
    {
        internal readonly int To;
        private readonly int _dir;
        internal readonly float Arc;
        private readonly float _center,_left,_right,_farLeft,_farRight,_outerLeft,_outerRight;
        internal Leg(Disk a,Disk b,int to,float scale)
        {
            To=to;
            var s=a.Center; var t=b.Center;
            float f=Math.Clamp(Point2.Dot(s,t)/Math.Max(1e-12f,Point2.Dot(s,s)),0,1);
            var v=t-s*f;
            float gap=v.Length-a.Radius-b.Radius;
            if (a.Outer!=a.Radius)
                gap=Math.Max(gap,ReachabilityFloor.Gap(a.Whole,b.Center)-a.Outer-b.Radius);
            if (b.Outer!=b.Radius)
                gap=Math.Max(gap,ReachabilityFloor.Gap(a.Center,b.Whole)-a.Radius-b.Outer);
            if (a.Outer!=a.Radius && b.Outer!=b.Radius)
                gap=Math.Max(gap,ReachabilityFloor.Gap(a.Whole,b.Whole)-a.Outer-b.Outer);
            Arc=Math.Max(0,gap-.035f)*scale;
            const int n=Progress.Directions;
            _dir=((int)Math.Round(Math.Atan2(v.Y,v.X)*(n/(2*Math.PI)))+n)%n;
            float Need(int j)
            {
                var axis=Progress.Axes[j%n];
                return (-b.Max(axis*-1)-Math.Max(0,a.Max(axis))-.035f)*scale;
            }
            _center=Need(_dir); _left=Need(_dir+n-1); _right=Need(_dir+1);
            _farLeft=Need(_dir+n-2); _farRight=Need(_dir+2);
            _outerLeft=Need(_dir+n-3); _outerRight=Need(_dir+3);
        }
        internal float Arrival(Progress p,float start,float deadline)
        {
            const int n=Progress.Directions;
            var end=p.Advance(_dir,start,start+Arc,_center,deadline);
            if (end>deadline) return end;
            end=p.Advance((_dir+n-1)%n,start,end,_left,deadline);
            end=p.Advance((_dir+1)%n,start,end,_right,deadline);
            if (!p.SignedPath || end>deadline) return end;
            end=p.Advance((_dir+n-2)%n,start,end,_farLeft,deadline);
            end=p.Advance((_dir+2)%n,start,end,_farRight,deadline);
            if (_outerLeft>0) end=p.Advance((_dir+n-3)%n,start,end,_outerLeft,deadline);
            return _outerRight<=0 ? end : p.Advance((_dir+3)%n,start,end,_outerRight,deadline);
        }
    }

    private sealed class Tour
    {
        internal readonly float Minimum;
        private readonly int _goals,_mask,_home;
        private readonly int[] _owner;
        private readonly float _budget;
        private readonly bool _fixed;
        private readonly Leg[][] _legs;
        private readonly float[] _states;
        private readonly float[] _gates;
        private readonly bool[] _seen;
        private readonly Progress? _progress;
        private readonly float[][]? _distance;
        private readonly float[]? _future;
        private readonly float[]? _latest;
        internal Tour(SearchRequest r,Disk[] goals,Polyline path,bool fixedOrder,bool refine=false)
        {
            _mask=(1<<goals.Length)-1;
            // A large pickup disk can be entered on one side and left on
            // another in a naive pair-distance relaxation. Cover it by a
            // center disk and six disks at sqrt(3)/2 times the radius.
            // At the worst azimuth (30 deg) both radial extremes of the
            // outer annulus, R/2 and R, are within R/2 of a disk center.
            var landings=new List<Disk>();
            var owner=new List<int>();
            for (int i=0;i<goals.Length;i++)
            {
                var disk=goals[i];
                if (r.RemainingSkirts>2 || disk.Radius<.5f)
                {
                    landings.Add(disk); owner.Add(i);
                    continue;
                }
                float inner=refine ? .25f : .5f;
                landings.Add(new Disk(disk,default,inner*disk.Radius+.001f));
                owner.Add(i);
                void Ring(int n,float near,float far)
                {
                    // Place a center midway between the two extreme
                    // radii in the worst direction of this sector.
                    float cosine=MathF.Cos(MathF.PI/n);
                    float center=(near+far)/(2*cosine);
                    float cover=MathF.Sqrt(center*center-near*far)*disk.Radius+.001f;
                    for (int j=0;j<n;j++)
                    {
                        var offset=new Point2(center*disk.Radius,0).Rotate(360f*j/n);
                        landings.Add(new Disk(disk,offset,cover));
                        owner.Add(i);
                    }
                }
                Ring(6,inner,refine ? .65f : 1);
                if (refine) Ring(12,.65f,1);
            }
            _owner=owner.ToArray();
            _goals=landings.Count;
            _fixed=fixedOrder;
            var world=r.World;
            var origin=world.BasePosition;
            int count=r.AllowVortex ? world.Map.Vortexes.Count : 0;
            _home=_goals+count;
            _budget=r.RemainingSkirts*Progress.Cells;
            _gates=new float[_home];
            _seen=new bool[_home];
            _states=new float[(_mask+1)*_goals];
            var disks=new Disk[_home+1];
            landings.CopyTo(disks,0);
            for (int i=0;i<count;++i)
            {
                var g=world.Map.Vortexes[i];
                float radius=g.EntryCenter.DistanceTo(g.ColliderCenter)+g.ColliderRadius+
                    world.Physics.Offset.Length+world.Physics.Radius+.03f;
                disks[_goals+i]=new Disk(g.EntryCenter-origin,radius);
            }
            disks[_home]=new Disk(r.Snapshot.Brew!.Position-origin,.002f);
            float scale=Progress.Cells/path.Length;
            _legs=new Leg[_home+1][];
            for (int i=0;i<=_home;i++)
            {
                bool gate=i>=_goals && i<_home;
                int cursor=0;
                var edges=new Leg[(_home-(i<_home ? 1 : 0))*(gate ? 2 : 1)];
                void Link(Disk start)
                {
                    for (int j=0;j<_home;j++)
                        if (j!=i) edges[cursor++]=new Leg(start,disks[j],j,scale*.998f);
                }
                Link(disks[i]);
                if (gate)
                    Link(new Disk(world.Map.Vortexes[i-_goals].ExitCenter-origin,.025f));
                Array.Sort(edges,(a,b)=>a.Arc.CompareTo(b.Arc));
                _legs[i]=edges;
            }
            if (goals.Length==5 && _goals==5 && count>12)
            {
                // Reverse graph distances ignore steering and keep both
                // free departures. For each mask, bound the arc still
                // needed after its next pickup in any admissible order.
                _distance=GoalDistances();
                _future=new float[_states.Length];
                _latest=new float[_home];
                for (int mask=_mask-1;mask>0;mask--)
                for (int i=0;i<_goals;i++)
                {
                    if ((mask&(1<<i))==0) continue;
                    float best=float.PositiveInfinity;
                    for (int j=0;j<_goals;j++)
                    {
                        int bit=1<<j;
                        if ((mask&bit)!=0 || _fixed && bit!=mask+1) continue;
                        best=Math.Min(best,_distance[j][i]+_future[(mask|bit)*_goals+j]);
                    }
                    _future[mask*_goals+i]=Math.Max(0,best-.01f);
                }
                float min=float.PositiveInfinity;
                for (int j=0;j<(_fixed ? 1 : _goals);j++)
                    min=Math.Min(min,_distance[j][_home]+_future[(1<<j)*_goals+j]);
                Minimum=Math.Max(0,min-.01f)/scale;
            }
            else Minimum=Earliest(null)/scale;
            if (!refine && Minimum<=path.Length*r.RemainingSkirts+.02f)
                _progress=new Progress(path,r.RemainingSkirts,r.RemainingSkirts switch
                    { 1=>5, 2 when _goals<=2 || count<=24=>3, 2=>2, _=>1 },
                    goals.Length==5 ? (world.Map.Zones.Any(z=>z.Kind==ZoneKind.Swamp)
                        ? world.Physics.SwampPathDeletion : 0) : -1);
        }

        private float[][] GoalDistances()
        {
            var incoming=new float[_home][];
            for (int j=0;j<_home;j++) incoming[j]=Enumerable.Repeat(float.PositiveInfinity,_home+1).ToArray();
            for (int i=0;i<=_home;i++)
                foreach (var e in _legs[i]) incoming[e.To][i]=Math.Min(incoming[e.To][i],e.Arc);
            for (int j=0;j<_goals;j++)
            {
                Array.Clear(_seen,0,_home);
                var cost=incoming[j];
                for (;;)
                {
                    int next=-1;
                    float first=float.PositiveInfinity;
                    for (int i=_goals;i<_home;i++)
                        if (!_seen[i] && cost[i]<first) { next=i; first=cost[i]; }
                    if (next<0) break;
                    _seen[next]=true;
                    for (int i=0;i<=_home;i++)
                        cost[i]=Math.Min(cost[i],first+incoming[next][i]);
                }
            }
            return incoming;
        }
        // With B < 180 degrees of paid angular variation, the bottle never
        // crosses the antipode. Its difference between any two instants is
        // <= B: contraction can release at most the offset already paid for.
        // This also bounds the rotation of each tail since it was thrown.
        internal bool Possible(float degrees)
        {
            if (_progress==null || degrees>=180) return true;
            _progress.Set(degrees);
            int bins=_progress.Sectors;
            for (int i=0;i<bins;i++)
            for (int j=0;j<(_budget==Progress.Cells ? 1 : bins);j++)
            {
                _progress.Choose(i,j);
                if (Earliest(_progress)<=_budget) return true;
            }
            return false;
        }
        // Positions are discarded only at a pickup disk or gate. Since all
        // cumulative supports are nondecreasing, an earlier arc coordinate
        // dominates a later one at the same vertex. One multi-source
        // Dijkstra per visited mask covers every pickup order and gate chain.
        private float Earliest(Progress? progress)
        {
            const float inf=float.PositiveInfinity;
            var limit=progress==null ? inf : _budget;
            Array.Fill(_states,inf);
            for (int mask=0;mask<_mask;mask++)
            {
                if (_latest!=null)
                {
                    // A useful arrival at a portal must still have time
                    // to reach at least one unvisited goal and complete
                    // the itinerary. An earlier cursor at that same goal
                    // already covers every later one in this relaxation.
                    Array.Fill(_latest,float.NegativeInfinity);
                    for (int j=0;j<_goals;j++)
                    {
                        int bit=1<<j;
                        if ((mask&bit)!=0 || _fixed && bit!=mask+1) continue;
                        int place=(mask|bit)*_goals+j;
                        float until=limit-_future![place]+.02f;
                        _latest[j]=until;
                        until=Math.Min(until,_states[place]+.01f);
                        var lower=_distance![j];
                        for (int i=_goals;i<_home;i++) _latest[i]=Math.Max(_latest[i],until-lower[i]+.02f);
                    }
                }
                Array.Fill(_gates,inf);
                Array.Clear(_seen,0,_seen.Length);
                bool Done(int i,float used)
                {
                    for (int j=0;j<_goals;j++)
                    {
                        int bit=1<<j;
                        if ((mask&bit)!=0 || _fixed && bit!=mask+1) continue;
                        float until=Math.Min(_latest![j],_states[(mask|bit)*_goals+j]);
                        if (used+_distance![j][i]<=until+.02f) return false;
                    }
                    return true;
                }
                void Emit(int i,float used)
                {
                    if (used>limit || float.IsPositiveInfinity(used)) return;
                    if (_latest!=null && Done(i,used)) return;
                    foreach (ref readonly var edge in _legs[i].AsSpan())
                    {
                        float arrival=used+edge.Arc;
                        if (arrival>limit) break;
                        int j=edge.To;
                        if (_latest!=null && arrival>_latest[j]) continue;
                        if (j<_goals)
                        {
                            int bit=1<<_owner[j];
                            if ((mask&bit)!=0 || _fixed && bit!=mask+1) continue;
                            ref var old=ref _states[(mask|bit)*_goals+j];
                            if (old<=arrival) continue;
                            if (progress!=null) arrival=edge.Arrival(progress,used,Math.Min(_latest?[j]??limit,old));
                            if (arrival<old && arrival<=limit && (_latest==null || arrival<=_latest[j])) old=arrival;
                        }
                        else if (!_seen[j] && arrival<_gates[j])
                        {
                            if (progress!=null) arrival=edge.Arrival(progress,used,Math.Min(_latest?[j]??limit,_gates[j]));
                            if (arrival<_gates[j] && arrival<=limit && (_latest==null || arrival<=_latest[j])) _gates[j]=arrival;
                        }
                    }
                }
                if (mask==0) Emit(_home,0);
                else for (int j=0;j<_goals;j++) Emit(j,_states[mask*_goals+j]);
                while (true)
                {
                    int next=-1;
                    float first=inf;
                    for (int j=_goals;j<_home;j++)
                        if (!_seen[j] && _gates[j]<first) { next=j; first=_gates[j]; }
                    if (next<0) break;
                    _seen[next]=true;
                    Emit(next,first);
                }
            }
            float best=inf;
            for (int j=0;j<_goals;j++) best=Math.Min(best,_states[_mask*_goals+j]);
            return best;
        }
    }
}
