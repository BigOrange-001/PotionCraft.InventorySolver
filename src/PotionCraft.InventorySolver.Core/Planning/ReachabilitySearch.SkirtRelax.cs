using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // View either an observed tail or two copies of the original contour.
    // Geometry probes never materialize thousands of joined 1,300-point
    // paths. The exact queued geometry is constructed on replay only.
    internal readonly struct SkirtArc
    {
        private readonly Polyline _path;
        private readonly Point2 _offset,_pivot;
        private readonly float _start,_first;
        public readonly float Length;
        internal SkirtArc(Polyline path,float first=0,float start=0)
        {
            _path=path;
            _start=start;
            _first=first;
            _pivot=first==0 ? default : path.AtDistance(first);
            _offset=start==0 ? default : path.AtDistance(start);
            Length=path.Length+first-start;
        }
        internal Point2 AtDistance(float distance)
        {
            float at=_start+distance;
            return (_first>0 && at>_first ? _pivot+_path.AtDistance(at-_first) : _path.AtDistance(at))-_offset;
        }
    }

    // Absolute headings make the salt bill a sum of differences. Changes
    // to both the headings and their breakpoints can correct a missed
    // endpoint. Work in the actual (already turned) paid contour at entry.
    private sealed class BendFit
    {
        private readonly ReachabilitySearch _owner;
        private SkirtArc _path;
        private readonly int _n;
        private readonly float _unit;
        private readonly bool _fixed;
        private readonly Point2[] _rot,_jArc,_jTurn;
        private readonly float[] _x,_z,_proposal,_baseArc,_baseSpin;
        private readonly int[] _dose;
        private float _extent;
        private const float Gap=.001f;
        internal BendFit(ReachabilitySearch owner,SkirtArc path,float[] arc,float[] spin,bool keepEnd)
        {
            _owner=owner;
            _unit=owner._world.Salts.MoonDeltaDegrees;
            _path=path;
            _baseArc=arc;
            _baseSpin=spin;
            _fixed=keepEnd;
            _n=arc.Length;
            _extent=keepEnd ? arc[^1] : path.Length;
            _x=new float[_n]; _z=new float[_n]; _proposal=new float[_n];
            _rot=new Point2[_n]; _jTurn=new Point2[_n]; _jArc=new Point2[_n]; _dose=new int[_n];
        }

        // A lane can sample thousands of grinds. Keep one workspace per
        // chord count, private to this probe. Fit always copies the seeds.
        internal BendFit(ReachabilitySearch owner,int count) :
            this(owner,default,new float[count],new float[count],false) { }
        internal void Seed(SkirtArc path,out float[] arc,out float[] spin)
        {
            _path=path;
            _extent=path.Length;
            arc=_baseArc;
            spin=_baseSpin;
        }

        private Point2 Rot(Point2 v,int i)=>new(_rot[i].X*v.X-_rot[i].Y*v.Y,_rot[i].X*v.Y+_rot[i].Y*v.X);

        private Point2 Evaluate(bool derivatives)
        {
            Point2 prev=default,p=default;
            for (int j=0;j<_n;j++)
            {
                _rot[j]=new Point2(1,0).Rotate(_z[j]*_unit);
                var next=_path.AtDistance(_x[j]);
                var v=Rot(next-prev,j);
                p+=v;
                _jTurn[j]=new Point2(-v.Y,v.X)*(_unit*(MathF.PI/180f));
                prev=next;
            }
            if (derivatives) for (int j=0;j<_n;j++)
            {
                if (j+1==_n && _fixed) { _jArc[j]=default; break; }
                float lo=Math.Max(0,_x[j]-.008f),hi=Math.Min(_path.Length,_x[j]+.008f);
                var t=(_path.AtDistance(hi)-_path.AtDistance(lo))/Math.Max(1e-6f,hi-lo);
                _jArc[j]=Rot(t,j)-(j+1<_n ? Rot(t,j+1) : default);
            }
            return p;
        }

        // Solve a damped two-row least-squares problem. The heading part
        // is disabled for the last projection after rounding to grains.
        private bool Close(Point2 aim,float scale,float radius)
        {
            for (int it=0;it<11;it++)
            {
                if ((it&3)==0) _owner.Check();
                var e=aim-Evaluate(true);
                float gap=e.Length;
                if (gap<=radius+.00075f) return true;
                if (gap>16) return false;
                if (radius>0) e*=1-.98f*radius/gap;
                float xx=.00008f,xy=0,yy=xx;
                for (int i=0;i<_n;i++)
                {
                    var a=_jArc[i]; var b=_jTurn[i]*scale;
                    xx+=a.X*a.X+b.X*b.X;
                    xy+=a.X*a.Y+b.X*b.Y;
                    yy+=a.Y*a.Y+b.Y*b.Y;
                }
                float det=xx*yy-xy*xy;
                if (det<1e-10f) break;
                var d=new Point2(yy*e.X-xy*e.Y,xx*e.Y-xy*e.X)/det;
                for (int j=0;j<_n;j++)
                {
                    _z[j]+=Math.Clamp(Point2.Dot(d,_jTurn[j])*scale*scale,-84f,84f);
                    if (j+1==_n && _fixed) continue;
                    float lo=j==0 ? Gap : _x[j-1]+Gap;
                    float hi=j+1==_n ? _extent : _x[j+1]-Gap;
                    if (hi<lo) return false;
                    _x[j]=Math.Clamp(_x[j]+Math.Clamp(Point2.Dot(d,_jArc[j]),-1.55f,1.55f),lo,hi);
                }
            }
            return aim.DistanceTo(Evaluate(false))<=radius+.004f;
        }

        // The proposed descent can be along one turn, a pair, or every
        // local extremum at once. Cost-neutral turns are free to move too.
        internal bool Fit(Point2 aim,float radius,float end,int step,int variant,int index,float scale,
            Func<float[],int[],bool> admit)
        {
            _baseArc.CopyTo(_x,0);
            _baseSpin.CopyTo(_z,0);
            var period=360/_unit;
            float Nearby(float origin,float wanted)=>wanted+period*MathF.Round((origin-wanted)/period);
            float Clamp(float d)=>Math.Clamp(d,-step,step);
            end=Nearby(_baseSpin[^1],end);
            int pass=variant==0 ? 5 : 2;
            for (int k=0;k<pass;k++)
            {
                for (int i=0;i<_n;i++)
                {
                    float prev=i==0 ? 0 : _z[i-1],next=i+1==_n ? end : _z[i+1];
                    var a=Clamp(prev-_z[i]); var b=Clamp(next-_z[i]);
                    _proposal[i]=variant switch
                    {
                        0=>.58f*(a+b),
                        1=>i==index ? Clamp((prev+next)*.5f-_z[i]) : 0,
                        2=>i>=index ? Clamp((index==0 ? 0 : _z[index-1])-_z[index]) : 0,
                        3=>i<=index ? Clamp((index+1==_n ? end : _z[index+1])-_z[index]) : 0,
                        _=>Clamp(end*(i+1)/_n-_z[i])
                    };
                }
                for (int j=0;j<_n;j++) _z[j]+=_proposal[j];
                if (!Close(aim,scale,radius)) return false;
            }
            int current=0;
            for (int j=0;j<_n;j++)
            {
                int spin=(int)MathF.Round(_z[j]);
                _dose[j]=(int)MathF.Round(Nearby(0,spin-current));
                _z[j]=spin;
                current=spin;
            }
            return Close(aim,0,radius) && admit(_x,_dose);
        }
    }

    // A settled teleport is a disk constraint on its input. This frees
    // early turns without moving the rest of the route. Across a pour or
    // an arc preserve the entry point, unspent travel and orientation.
    private bool RelaxSkirt(RecipePlan plan)
    {
        var source=plan.Steps;
        var salts=_world.Salts;
        float unit=salts.MoonDeltaDegrees;
        if (unit<=0 || Math.Abs(unit+salts.SunDeltaDegrees)>1e-6f ||
            Math.Abs(MathF.Round(360/unit)*unit-360)>.0001f) return false;
        var moon=_request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==salts.MoonId);
        var sun=_request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==salts.SunId);
        if (moon==null || sun==null) return false;
        int Signed(RecipeStep s)=>s.IngredientId==moon.Id ? s.Amount : -s.Amount;
        var pool=_lane.Shared.Pool!;
        int last=source.Count-1;
        while (last>0 && source[last].Action is RecipeAction.Collect or RecipeAction.Pour or RecipeAction.Salt) last--;
        if (last<1) return false;
        var blocks=new List<(int lo,int hi,Point2 p,float angle,Polyline tail)>();
        bool Motion(int i)=>i<=last && source[i].Action is RecipeAction.Salt or RecipeAction.Stir;
        var replay=RecipeReplay.RunObserved(_request,plan,simulator:_sim,checkpoint:Check,
            observeTail:(i,p,a,_,tail)=>{
                if (Motion(i) || !Motion(i+1)) return;
                int j=i+1;
                while (Motion(j+1)) j++;
                if (source[j].Action==RecipeAction.Stir && j-i>=2) blocks.Add((i,j,p,a,tail));
            });
        if (!replay.Success) return false;
        var finalCost=new TurnChoices(_request);
        var steps=new List<RecipeStep>(source.Count+4);
        void Salt(int n)
        {
            if (n==0) return;
            var item=n>0 ? moon : sun;
            steps.Add(new RecipeStep(item.Id,item.Name,0,"转动剩余曲线",null,RecipeAction.Salt,amount:Math.Abs(n)));
        }
        var passes=new List<Func<int,bool>>();
        foreach (var (lo,hi,start,angle,tail) in blocks)
        {
            bool terminal=hi==last;
            var next=source[hi+1];
            bool warp=!terminal && next.Action==RecipeAction.Vortex;
            var gate=warp ? _world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==next.IngredientId) : null;
            if (source[hi].ExpectedPosition is not {} stop) continue;
            int after=hi+(warp ? 2 : 1);
            int paid=0,total=0;
            float length=0;
            var arcs=new List<float>();
            var angles=new List<float>();
            for (int i=lo+1;i<=hi;i++)
            {
                var s=source[i];
                if (s.Action==RecipeAction.Salt) { paid+=s.Amount; total+=Signed(s); continue; }
                length+=s.TravelDistance;
                if (angles.Count>0 && angles[^1]==total) arcs[^1]=length;
                else { arcs.Add(length); angles.Add(total); }
            }
            if (terminal || warp)
                while (after<source.Count && source[after].Action==RecipeAction.Salt)
                {
                    paid+=source[after].Amount;
                    if (!terminal) total+=Signed(source[after]);
                    after++;
                }
            if (length<.02f || length>tail.Length+.001f || arcs.Count>180 || paid<=0) continue;
            if (terminal && next.Action==RecipeAction.Pour)
                paid+=source.Skip(hi+1).Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
            var bend=new BendFit(this,new SkirtArc(tail),arcs.ToArray(),angles.ToArray(),!terminal);
            var extra=Math.Max(0,Point2.Dot(stop-_target,_axis));
            var endpoint=gate==null ? stop : gate.ColliderCenter-_world.Physics.Offset.Rotate(source[hi].ExpectedAngle);
            float radius=gate==null ? 0 : gate.ColliderRadius+_world.Physics.Radius-.06f;
            int n=arcs.Count;
            int offset=(_lane.Index+_lane.SkirtPass)%n;
            passes.Add(step=>{
                var dst=terminal ? _target+_axis*extra : endpoint;
                float degrees=terminal ? TierRules.DeltaAngle(angle,_request.Target.Rotation)/unit : total;
                bool Offer(float[] arc,int[] dose)
                {
                    Check();
                    int value=0,spin=0;
                    foreach (int d in dose) { value+=Math.Abs(d); spin+=d; }
                    int due=0;
                    if (terminal)
                    {
                        var heading=angle+spin*unit;
                        if (extra>0) heading+=BrewingSimulator.PourRotation(dst,_target,_world.BasePosition,heading,
                            _world.BaseAngle,_world.PourDegreesPerUnit);
                        value+=(int)finalCost.Due(heading);
                    }
                    else
                    {
                        due=(int)MathF.Round(TierRules.DeltaAngle(spin*unit,total*unit)/unit);
                        value+=Math.Abs(due);
                    }
                    if (value>=paid) return false;
                    steps.Clear();
                    for (int j=0;j<=lo;j++) steps.Add(source[j]);
                    for (int i=0;i<n;i++)
                    {
                        Salt(dose[i]);
                        steps.Add(new RecipeStep(SearchPolicy.PhantomSkirtId,"幻影裙",0,"搅到标记处",null,RecipeAction.Stir,
                            travelDistance:arc[i]-(i==0 ? 0 : arc[i-1]),stirToEnd:arc[i]>=tail.Length-.0001f));
                    }
                    if (!terminal)
                    {
                        if (warp) steps.Add(next);
                        Salt(due);
                        int end=source.Count-1;
                        while (end>after && source[end-1].Action==RecipeAction.Salt) end--;
                        for (int j=after;j<end;j++) steps.Add(source[j]);
                    }
                    OfferSkirt(steps);
                    return !ReferenceEquals(pool.At(_request.RemainingSkirts)?.Plan,plan);
                }
                for (int t=0;t<Math.Min(n*3+2,42);t++)
                {
                    int kind=t==0 ? 0 : t==1 ? 4 : 1+(t-2)%3;
                    int index=(offset+t/3)%n;
                    if (bend.Fit(dst-start,radius,degrees,step,kind,index,step>30 ? 18 : 9,Offer)) return true;
                }
                return false;
            });
        }
        foreach (int step in new[]{58,26,11,4,1})
            foreach (var run in passes)
                if (run(step)) return true;
        return false;
    }
}
