using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

// Positions here are relative to the base. A geometric witness never
// certifies a jump. The simulator must execute the entire prefix and tail.
internal static class PortalChord
{
    // Restrict parameter t of p+t*d to the capsule from 0 to line.
    // Its strip and circular ends have a connected union on any segment.
    private static bool Capsule(Point2 p,Point2 d,Point2 line,float radius,out float a,out float b)
    {
        float min=1,max=0;
        float length=line.Length;
        if (length>1e-6f)
        {
            var axis=line/length;
            float l=0,h=1;
            if (Clip(Point2.Dot(axis,p),Point2.Dot(axis,d),0,length,ref l,ref h) &&
                Clip(Point2.Cross(axis,p),Point2.Cross(axis,d),-radius,radius,ref l,ref h))
            { min=l; max=h; }
        }
        void End(Point2 q)
        {
            float rr=radius*radius;
            float dd=Point2.Dot(d,d);
            if (dd<1e-12f)
            {
                if (Point2.Dot(q,q)<=rr) {min=0; max=1;}
                return;
            }
            float cross=Point2.Cross(q,d);
            float disc=rr*dd-cross*cross;
            if (disc<0) return;
            float r=MathF.Sqrt(disc);
            float v=-Point2.Dot(q,d);
            float left=Math.Max(0,(v-r)/dd),right=Math.Min(1,(v+r)/dd);
            if (left>right) return;
            min=Math.Min(min,left);
            max=Math.Max(max,right);
        }
        End(p); End(p-line);
        a=min; b=max;
        return min<=max;
    }

    private static bool Clip(float value,float step,float low,float high,ref float a,ref float b)
    {
        if (Math.Abs(step)<1e-8f) return value>=low-.00001f && value<=high+.00001f;
        var l=(low-value)/step;
        var h=(high-value)/step;
        a=Math.Max(a,Math.Min(l,h));
        b=Math.Min(b,Math.Max(l,h));
        return a<=b;
    }

    // E is the exit position and D = P(v)-P(u) is the remaining displacement.
    // Solve either T=f*(E+D) or T=f*E+D. Project onto the normal to
    // T or E, then clip the remaining degree of freedom by arc order,
    // the allowable pour interval and a real pre-entry return ray.
    internal static bool Visit(Polyline path,Point2 start,Point2 gate,float radius,Point2 exit,
        Point2 target,float minimum,bool drawFirst,Func<float,float,float,float,bool> accept,Func<bool> stop)
    {
        var direction=drawFirst ? exit : target;
        float range=direction.Length;
        if (range<.01f || radius<.01f || path.Length<=.02f) return false;
        var axis=direction/range;
        var shift=target-exit;
        float low=Point2.Dot(axis,shift);
        float high=drawFirst ? low+range : float.PositiveInfinity;
        float lateral=Point2.Cross(axis,shift);
        var points=path.Points;
        // Nearby curve edges tend to give the same wall collision. Visit
        // coarse arc indices first and fill in every intervening edge on
        // finer passes. No segment is dropped, even on non-power-of-two paths.
        int first=1,visited=0;
        while (first<=(points.Count-1)/2) first*=2;
        for (int stride=first;stride>0;stride>>=1)
        for (int i=stride;i<points.Count;i+=2*stride)
        {
            if ((visited++&31)==0 && stop()) return false;
            var a=points[i-1];
            var d=points[i]-a;
            float begin=path.ArcAt(i-1),du=path.ArcAt(i)-begin;
            if (du<1e-6f || !Capsule(gate-a,d*(-1),start,radius,out var left,out var right)) continue;
            left=Math.Max(left,(.015f-begin)/du);
            if (left>right) continue;
            float x=Point2.Cross(axis,d);
            for (int j=points.Count-1;j>=i;j--)
            {
                float end=path.ArcAt(j-1),dv=path.ArcAt(j)-end;
                if (path.ArcAt(j)<minimum) break;
                if (dv<1e-6f) continue;
                // Clip v in the segment's own parameter. Clipping its
                // reconstructed arc separately can lose s=1 on the last
                // segment to rounding when all remaining path must be used.
                float minS=Math.Clamp((minimum-end)/dv,0,1);
                var e=points[j]-points[j-1];
                var gap=points[j-1]-a;
                float y=Point2.Cross(axis,e);
                float need=lateral-Point2.Cross(axis,gap);
                if (need>Math.Max(0,y)-Math.Min(x*left,x*right)+.00001f ||
                    need<Math.Min(0,y)-Math.Max(x*left,x*right)-.00001f) continue;
                if (stop()) return false;
                // y*s - x*t = need. Use the better-conditioned divisor.
                bool Line(float t0,float dt,float s0,float ds)
                {
                    float l=0,h=1;
                    if (!Clip(t0,dt,left,right,ref l,ref h) ||
                        !Clip(s0,ds,minS,1,ref l,ref h) ||
                        !Clip(end+dv*s0-begin-du*t0,dv*ds-du*dt,.015f,path.Length,ref l,ref h) ||
                        !Clip(Point2.Dot(axis,gap+e*s0-d*t0),Point2.Dot(axis,e*ds-d*dt),low,high,ref l,ref h))
                        return false;
                    bool Emit(float z)
                    {
                        var t=Math.Clamp(t0+dt*z,left,right);
                        var s=Math.Clamp(s0+ds*z,0,1);
                        var chord=gap+e*s-d*t;
                        float along=Point2.Dot(axis,chord);
                        float keep=drawFirst ? (high-along)/range : range/(range+along-low);
                        var want=gate-(a+d*t);
                        var r2=Point2.Dot(start,start);
                        float before=r2<=.000001f?1:Math.Clamp(Point2.Dot(start,want)/r2,0,1);
                        float u=begin+du*t,v=end+dv*s;
                        if (want.DistanceTo(start)<=radius && accept(u,v,1,Math.Clamp(keep,0,1))) return true;
                        return before<.999999f && accept(u,v,before,Math.Clamp(keep,0,1));
                    }
                    // Spend one physical probe per solution interval before
                    // revisiting adjacent arcs along the same section.
                    return Emit((l+h)*.5f);
                }
                if (Math.Max(Math.Abs(x),Math.Abs(y))<1e-7f)
                {
                    if (Line(left,0,0,1) || Line(0,1,1,0) || Line(right,0,0,1)) return true;
                }
                else if (Math.Abs(y)>=Math.Abs(x) ? Line(0,1,need/y,x/y) : Line(-need/x,y/x,0,1)) return true;
            }
        }
        return false;
    }
}
