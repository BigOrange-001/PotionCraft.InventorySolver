using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Simultaneous constraints on a cut s in the paid curve C:
    //   entry = p + C(s) - C(cursor) must be in the capture disk
    //   exit  = goal - C(end) + C(s) must also lie in that disk.
    // Work in curve coordinates so both constraints become circles.
    // The second circle is an envelope. The actual control solve below
    // includes rotation on pour and tests the walls on every leg.
    internal static bool CutRange(Point2 p,Point2 q,Point2 a,Point2 b,float radius,
        float min,out float lo,out float hi)
    {
        lo=Math.Max(0,min); hi=1;
        var d=q-p;
        float sq=Point2.Dot(d,d);
        if (sq<1e-12f || radius<=0 || lo>1)return false;
        for(int i=0;i<2;i++)
        {
            var z=(i==0?a:b)-p;
            float mid=Point2.Dot(z,d)/sq;
            float side=Point2.Cross(z,d);
            float half2=(radius*radius-side*side/sq)/sq;
            if(half2<0)return false;
            float half=MathF.Sqrt(half2);
            lo=Math.Max(lo,mid-half);
            hi=Math.Min(hi,mid+half);
            if(lo>hi)return false;
        }
        return true;
    }

    // Solve for spiral angle followed by a draw towards the base. For a
    // desired exit point b, the spiral must cross the ray origin -> b.
    // Split the signed perpendicular error at its analytic extrema, then
    // invert each monotone interval. This includes nearly tangent contacts.
    internal static int SpiralDrawRoots(Point2 origin,Point2 at,Point2 center,Point2 exit,
        float pitch,Span<float> angles)
    {
        var radial=at-center;
        var u=exit-origin;
        float gap=u.Length,r=radial.Length,k=pitch/(2*MathF.PI);
        if(gap<1e-5f || r<=.12f || k<.001f)return 0;
        u/=gap;
        var offset=center-origin;
        float a=Point2.Cross(u,offset),b=Point2.Dot(u,offset);
        float phi=MathF.Atan2(Point2.Cross(u,radial),Point2.Dot(u,radial));
        float last=(r-.12f)/k;
        float Side(float t)=>a+(r-k*t)*MathF.Sin(phi-t);
        float Phase(float t)=>phi-t-MathF.Atan2(k,r-k*t);
        float limit=Phase(last), half=MathF.PI*.5f;
        float stationary=half+MathF.Floor((Phase(0)-half)/MathF.PI)*MathF.PI;
        float left=0;
        int count=0;
        while(left<last && count<angles.Length)
        {
            float right=last;
            if(stationary>limit)
            {
                float lo=left,hi=Math.Min(last,left+MathF.PI);
                for(int i=0;i<17;i++)
                {
                    float mid=(lo+hi)*.5f;
                    if(Phase(mid)>stationary)lo=mid;else hi=mid;
                }
                right=hi;
            }
            stationary-=MathF.PI;
            float f=Side(left),g=Side(right);
            if(f*g<=0 || Math.Min(Math.Abs(f),Math.Abs(g))<.00001f)
            {
                float lo=left,hi=right;
                if(f*g<0)
                {
                    for(int i=0;i<20;i++)
                    {
                        float mid=(lo+hi)*.5f;
                        if(Side(mid)*f>0)lo=mid;else hi=mid;
                    }
                }
                float angle=Math.Abs(Side(lo))<Math.Abs(Side(hi))?lo:hi;
                if(b+(r-k*angle)*MathF.Cos(phi-angle)>=gap-.0001f &&
                    (count==0 || angle-angles[count-1]>.0001f))angles[count++]=angle;
            }
            if(right<=left)break;
            left=right;
        }
        return count;
    }

    internal sealed partial class Tide
    {
        private readonly HashSet<(int,int,int,int,int)> _regions=new();

        private void InvertRegion(State n,VortexDefinition v)
        {
            var path=n.Path;
            var tail=path.Length-n.Cursor;
            if(tail<.15f || _regions.Count>_capacity/6)return;
            var key=(n.Queue?.Key??Array.IndexOf(_choices,n.Active!), (int)(n.Cursor*4),
                (int)MathF.Round(n.At.X*6),(int)MathF.Round(n.At.Y*6),(int)MathF.Round(n.Turn*4));
            if(!_regions.Add(key))return;
            // Target an empty-queue stop, a later gate, or the effect's
            // return ray. All intermediate stops come from this request.
            float radius=v.ColliderRadius+_world.Physics.Radius;
            float max=tail+radius;
            var c=v.ColliderCenter;
            float beyond=Point2.Dot(c+(path.End-path.AtDistance(n.Cursor)).Rotate(n.Turn)-_target,_s._axis);
            if(c.DistanceTo(_target)<=max)
            {
                Aim(n,v,_target);
                if(beyond>.05f)Aim(n,v,_target+_s._axis*beyond);
            }
            if(n.Next<_via.Count && _via[n.Next]!=v && c.DistanceTo(_via[n.Next].EntryCenter)<=max)
                Aim(n,v,_via[n.Next].EntryCenter);
            int remaining=3;
            foreach(var j in _joins)
            {
                if(n.Spent+j.price>=_limit || n.Depth+j.count>_s._options.MaxIngredients ||
                    c.DistanceTo(j.at)>max || j.at.DistanceTo(c)<radius)continue;
                Aim(n,v,j.at);
                if(--remaining==0)break;
            }
        }

        private void Aim(State n,VortexDefinition v,Point2 goal)
        {
            var path=n.Path;
            var lead=path.AtDistance(n.Cursor);
            float radius=v.ColliderRadius+_world.Physics.Radius;
            var center=v.ColliderCenter;
            var entry=lead+(center-n.At).Rotate(-n.Turn);
            var exit=path.End+(center-goal).Rotate(-n.Turn);
            if(!path.Bounds.Expand(radius).Contains(exit))return;
            // The free-domain test is deliberately independent of the dry
            // contact constraint. Try its witness first, keeping the original
            // direct solve as fallback. Only replayable actions can advance.
            var field=_world.Motion.Field(v);
            if (field.CanEnter(n.At) && field.TrySuffix(path,n.Cursor,n.Turn,goal,out var from,out var to))
            {
                float wanted=(from+to)*.5f;
                if (wanted>n.Cursor+.01f && wanted<path.Length-.02f)
                {
                    var trial=StirPart(n,wanted,false);
                    if (trial!=null && _map.Gate(trial.At)==v && ExitAt(trial,v,goal)) return;
                }
            }
            if(entry.DistanceTo(exit)>2*radius) return;
            int first=path.FirstAfter(n.Cursor,true);
            float best=float.PositiveInfinity,cut=-1;
            for(int i=first;i<path.Points.Count;i++)
            {
                float x=path.ArcAt(i-1),y=path.ArcAt(i);
                if(y<=x)continue;
                var p=path.Points[i-1]; var q=path.Points[i];
                if(!CutRange(p,q,entry,exit,radius,(n.Cursor-x)/(y-x),out float lo,out float hi))continue;
                // Prefer a non-grazing exit and leave radial room to turn.
                float t=lo+(hi-lo)*.5f;
                var point=p+(q-p)*t;
                float value=point.DistanceTo(exit)-.36f*point.DistanceTo(entry);
                if(value>=best)continue;
                best=value; cut=x+(y-x)*t;
            }
            if(cut<0)return;
            _stats.RegionWindows++;
            if(n.Queue?.Combined==true) _stats.MultiRegionWindows++;
            bool direct=lead.DistanceTo(exit)<=radius;
            if(direct && ExitAt(n,v,goal))return;
            if(cut<=n.Cursor+.01f || cut>path.Length-.02f)return;
            var later=StirPart(n,cut,false);
            if(later!=null && _map.Gate(later.At)==v) ExitAt(later,v,goal);
        }

        private State? StirPart(State n,float cut,bool release)
        {
            var path=n.Path;
            var start=path.AtDistance(n.Cursor);
            float hp=n.Hp,low=n.Low;
            int i=1;
            var at=n.At;
            for(float t=n.Cursor;t<cut;)
            {
                float x=Math.Min(t+.055f,cut);
                at=n.At+(path.Advance(x,ref i)-start).Rotate(n.Turn);
                if (!Move(at,x-t,ref hp,ref low))return null;
                t=x;
            }
            return Motion(n,RecipeAction.Stir,at,cut-n.Cursor,hp,low,cut,release);
        }

        private static State Motion(State n,RecipeAction action,Point2 at,float travel,float hp,float low,
            float cursor,bool released=false,float turn=0,VortexDefinition? vortex=null)
            =>new State{Parent=n,Active=n.Active,At=at,Action=action,Travel=travel,Gate=vortex,
                Queue=released?null:n.Queue,HasBundle=n.HasBundle,Hp=hp,Low=low,
                Heading=n.Heading+turn,Turn=n.Turn,Cursor=cursor,Spent=n.Spent,Depth=n.Depth,
                Next=n.Next,Steps=n.Steps+1,Released=released};

        private bool ExitAt(State n,VortexDefinition v,Point2 goal)
        {
            var arm=(n.Path.End-n.Path.AtDistance(n.Cursor)).Rotate(n.Turn);
            var settings=_world.Physics.Vortex;
            Span<float> roots=stackalloc float[12];
            int count=SpiralDrawRoots(_origin,n.At,v.EntryCenter,goal-arm,settings.SpiralStep,roots);
            var radial=n.At-v.EntryCenter;
            float r=radial.Length,k=settings.SpiralStep/(2*MathF.PI);
            Point2 Spiral(float t)=>v.EntryCenter+radial.Rotate(-t*(180/MathF.PI))*(1-t*k/r);
            for(int j=0;j<count;j++)
            {
                float angle=roots[j];
                var point=Spiral(angle);
                float draw=Math.Max(0,point.DistanceTo(_origin)-(goal-arm).DistanceTo(_origin));
                // A draw also rotates the paid suffix. Correct both control
                // parameters against that law instead of translating blindly.
                Point2 End(float t,float d)
                {
                    var p=Spiral(t);
                    var dir=_origin-p;
                    var q=p+dir*(d/Math.Max(.00001f,dir.Length));
                    return q+(_s._request.RotatePathOnPour?arm.Rotate(BrewingSimulator.PourRotation(
                        p,q,_origin,n.Heading,_world.BaseAngle,_world.PourDegreesPerUnit)):arm);
                }
                for(int i=0;i<4;i++)
                {
                    var p=End(angle,draw);
                    var error=goal-p;
                    if(error.Length<.0004f)break;
                    var a=(End(angle+.001f,draw)-p)*1000;
                    var b=(End(angle,draw+.001f)-p)*1000;
                    float det=Point2.Cross(a,b);
                    if(Math.Abs(det)<.001f)break;
                    angle=Math.Clamp(angle+Point2.Cross(error,b)/det,0,(r-.12f)/k);
                    draw=Math.Max(0,draw+Point2.Cross(a,error)/det);
                }
                if(End(angle,draw).DistanceTo(goal)>.008f)continue;
                var pivot=n;
                float hp=n.Hp,low=n.Low;
                if(angle>.0001f)
                {
                    if(!_s.PredictArc(n.At,v,angle,out point,out float travel))continue;
                    var prev=n.At;
                    bool ok=true;
                    for(float t=.035f;;t+=.035f)
                    {
                        var p=Spiral(Math.Min(t,angle));
                        if(!Move(p,prev.DistanceTo(p),ref hp,ref low)){ok=false;break;}
                        if(t>=angle)break;
                        prev=p;
                    }
                    if(!ok)continue;
                    pivot=Motion(n,RecipeAction.VortexArc,point,travel,hp,low,n.Cursor,vortex:v);
                }
                if(draw>.0001f)
                {
                    var dir=_origin-pivot.At;
                    if(draw>dir.Length)continue;
                    dir/=dir.Length;
                    bool ok=true;
                    for(float u=0;u<draw;)
                    {
                        float d=Math.Min(draw,u+.055f);
                        if(!Move(pivot.At+dir*d,d-u,ref hp,ref low)){ok=false;break;}
                        u=d;
                    }
                    if(!ok)continue;
                    var p=pivot.At+dir*draw;
                    float rot=BrewingSimulator.PourRotation(pivot.At,p,_origin,pivot.Heading,
                        _world.BaseAngle,_world.PourDegreesPerUnit);
                    pivot=Motion(pivot,RecipeAction.Pour,p,draw,hp,low,n.Cursor,turn:rot);
                    if(_s._request.RotatePathOnPour)pivot.Turn+=rot;
                }
                _stats.RegionHits++;
                if(n.Queue?.Combined==true) _stats.MultiRegionHits++;
                var end=StirPart(pivot,n.Path.Length,true);
                if(end==null || end.At.DistanceTo(goal)>.01f)continue;
                _stats.RegionFinishes++;
                if(n.Queue?.Combined==true) _stats.MultiRegionFinishes++;
                // Offer the actual surviving state. Never insert the desired
                // coordinates or use an unverified prefix to set a bound.
                var state=Offer(pivot,end.At,RecipeAction.Stir,end.Travel,end.Hp,end.Low,
                    n.Active,end.Cursor,true,pivot.Heading,pivot.Turn);
                if(state!=null)Reconnect(state);
                return state!=null;
            }
            return false;
        }
    }
}
