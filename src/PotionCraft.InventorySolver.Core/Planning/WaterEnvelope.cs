using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

// An immutable material-local convex hull, retaining the exact stirring
// parameter of each vertex. No base position, stock, target or recipe.
internal sealed class WaterEnvelope
{
    private readonly (Point2 at,float arc)[] _rim;
    private readonly Point2 _end;

    // Find the closest terminal point attainable with one pull anywhere
    // along the curve in a fixed frame. Each edge sweeps a triangle with
    // the origin. Test its interior and project onto all three sides.
    // Adjacent triangles share a radial edge, so only visit each ray once.
    internal static float NearestDraw(Polyline path,Point2 start,Point2 origin,Point2 target,
        out float cursor,out float pull)
    {
        var want=start+path.End-target;
        var offset=start-origin;
        float error=Point2.Dot(want,want);
        cursor=pull=0;
        var prev=offset;
        for(int i=0;i<path.Points.Count;i++)
        {
            var at=offset+path.Points[i];
            float len2=Point2.Dot(at,at);
            if(len2>1e-12f)
            {
                float s=Math.Clamp(Point2.Dot(want,at)/len2,0,1);
                var diff=want-at*s;
                float miss=Point2.Dot(diff,diff);
                if(miss<error)
                {
                    error=miss;cursor=path.ArcAt(i);pull=s*MathF.Sqrt(len2);
                }
            }
            if(i==0) {prev=at;continue;}
            var edge=at-prev;
            var det=Point2.Cross(prev,edge);
            if(Math.Abs(det)>1e-8f)
            {
                var f=Point2.Cross(want,edge)/det;
                var v=Point2.Cross(prev,want)/det;
                if(f>0 && f<=1 && v>=0 && v<=f)
                {
                    cursor=path.ArcAt(i-1)+(path.ArcAt(i)-path.ArcAt(i-1))*(v/f);
                    pull=want.Length;
                    return 0;
                }
            }
            float span=Point2.Dot(edge,edge);
            if(span>1e-12f)
            {
                float t=Math.Clamp(Point2.Dot(want-prev,edge)/span,0,1);
                var onEdge=prev+edge*t;
                var diff=want-onEdge;
                float miss=Point2.Dot(diff,diff);
                if(miss<error)
                {
                    error=miss;cursor=path.ArcAt(i-1)+(path.ArcAt(i)-path.ArcAt(i-1))*t;
                    pull=onEdge.Length;
                }
            }
            prev=at;
        }
        return MathF.Sqrt(error);
    }
    // Pull AFTER stirring to an interior point, leaving the unpaid
    // continuation in the pot. Clip each segment to the cone of rays
    // intersecting the requested ring. Neither end of the original
    // segment has to be in the cone. At a chosen cursor both intersections
    // are possible and can have very different continuation values.
    internal static bool PullThrough(Polyline path,Point2 start,Point2 home,
        Point2 target,float radius,float min,Func<Point2,Point2,double>? quote,
        out float cursor,out float draw)
    {
        cursor=draw=0;
        var goal=target-home;
        float range=goal.Length;
        if (radius<=.01f || range<=radius || path.Length<min) return false;
        var axis=goal/range;
        float slope=radius/MathF.Sqrt(range*range-radius*radius);
        var offset=start-home;
        // Reject only when the whole path box lies outside a tangent or
        // behind the nearest point of the target disk.
        var box = path.Bounds.Translate(offset);
        float Support(float x,float y) =>
            x * (x >= 0 ? box.MaxX : box.MinX) + y * (y >= 0 ? box.MaxY : box.MinY);
        if (Support(axis.X, axis.Y) < range - radius - .0001f ||
            Support(slope*axis.X + axis.Y, slope*axis.Y - axis.X) < -.0001f ||
            Support(slope*axis.X - axis.Y, slope*axis.Y + axis.X) < -.0001f) return false;
        double best=double.PositiveInfinity;
        float selected=0,water=0;
        for (int i=1;i<path.Points.Count;i++)
        {
            float left=path.ArcAt(i-1),span=path.ArcAt(i)-left;
            if (span<.00001f || left+span<min) continue;
            var basePoint=path.Points[i-1];
            var a=offset+basePoint;
            var edge=path.Points[i]-basePoint;
            float x=Point2.Dot(axis,a),dx=Point2.Dot(axis,edge);
            float y=Point2.Cross(axis,a),dy=Point2.Cross(axis,edge);
            float lo=Math.Max(0,(min-left)/span),hi=1;
            if (!Clip(x-range+radius,dx,ref lo,ref hi) ||
                !Clip(x*slope-y,dx*slope-dy,ref lo,ref hi) ||
                !Clip(x*slope+y,dx*slope+dy,ref lo,ref hi)) continue;
            void Probe(float t)
            {
                var v=a+edge*t;
                float len=v.Length;
                if (len<.025f) return;
                var unit=v/len;
                float side=Point2.Cross(unit,goal);
                float half=MathF.Sqrt(Math.Max(0,radius*radius-side*side));
                float projection=Point2.Dot(unit,goal);
                float arc=left+span*t;
                var tail=path.End-(basePoint+edge*t);
                for (int k=0;k<2;k++)
                {
                    float after=projection+(k==0 ? half : -half);
                    float pull=len-after;
                    if (after<=0 || pull<.035f) continue;
                    var at=home+unit*after;
                    double fare=quote?.Invoke(at,tail)??0;
                    double score=fare+.006*pull+.015*Math.Abs(side)/radius;
                    if (score>=best) continue;
                    selected=arc; water=pull; best=score;
                }
            }
            Probe(Math.Abs(dy)>.00001f ? Math.Clamp(-y/dy,lo,hi) : (lo+hi)*.5f);
            if (quote!=null || !double.IsFinite(best)) { Probe(lo); Probe(hi); }
        }
        cursor=selected; draw=water;
        return water>0;
    }

    private static bool Clip(float value,float step,ref float lo,ref float hi)
    {
        if (Math.Abs(step)<1e-8f) return value>=0;
        if (step>0) lo=Math.Max(lo,-value/step);
        else hi=Math.Min(hi,-value/step);
        return lo<=hi;
    }

    // Meet a forward pour and a reversed pour at an unknown stroke
    // cursor. In the base frame, x*inward + C(t) = y*outward. Both
    // distances are affine inside one edge of the stroke. Intersect
    // their permitted intervals before doing any physics simulation.
    internal static bool BetweenRays(Polyline path,Point2 start,Point2 home,Point2 aim,
        float min,bool early,out float before,out float cursor,out float after)
    {
        before=cursor=after=0;
        var a=start-home;
        var b=aim-home;
        float length=a.Length,range=b.Length;
        if (length<=.08f || range<.02f || min>path.Length) return false;
        var source=a/length;
        var dest=b/range;
        float det=Point2.Cross(source,dest);
        // Collinear cases are covered by the ordinary single-pour tests.
        if (Math.Abs(det)<1e-5f) return false;
        float x=0,y=0;
        for (int i=1;i<path.Points.Count;i++)
        {
            float left=path.ArcAt(i-1),span=path.ArcAt(i)-left;
            var v=path.Points[i];
            float u=Point2.Cross(dest,v)/det;
            float w=Point2.Cross(source,v)/det;
            float dx=u-x,dy=w-y;
            x=u;y=w;
            if (span<1e-6f || left+span<min) continue;
            float lo=Math.Max((min-left)/span,0),hi=1;
            if (!Clip(x-dx,dx,ref lo,ref hi) ||
                !Clip(length-.04f-x+dx,-dx,ref lo,ref hi) ||
                !Clip(y-dy-range-.04f,dy,ref lo,ref hi)) continue;
            float t=early ? lo+.32f*(hi-lo) : hi-.24f*(hi-lo);
            cursor=left+span*t;
            before=length-(x-dx*(1-t));
            after=y-dy*(1-t)-range;
            if (early) break;
        }
        return before>0;
    }

    internal WaterEnvelope(Polyline path)
    {
        _end=path.End;
        var points=new (Point2 at,float arc)[path.Points.Count];
        for(int i=0;i<points.Length;i++) points[i]=(path.Points[i],path.ArcAt(i));
        Array.Sort(points,(p,q)=>p.at.X!=q.at.X ? p.at.X.CompareTo(q.at.X) :
            p.at.Y!=q.at.Y ? p.at.Y.CompareTo(q.at.Y) : p.arc.CompareTo(q.arc));
        var rim=new List<(Point2 at,float arc)>();
        void Push((Point2 at,float arc) p,int floor)
        {
            while(rim.Count>=floor+2 && Point2.Cross(rim[^1].at-rim[^2].at,p.at-rim[^1].at)<=0)
                rim.RemoveAt(rim.Count-1);
            rim.Add(p);
        }
        foreach(var p in points) Push(p,0);
        int floor=rim.Count-1;
        for(int i=points.Length-2;i>=0;i--) Push(points[i],floor);
        if(rim.Count>1) rim.RemoveAt(rim.Count-1);
        _rim=rim.ToArray();
    }

    // The swept reduction is conv(0, start-origin+C(t)). A ray from zero
    // meets a hull edge at two (possibly non-adjacent) material cursors.
    // Order the cursors before recovering the physical pull fractions:
    // reduction = f1*(1-f2)*A1 + f2*A2. This is a proposal in the fixed
    // frame only. Bone crossings and the actual suffix are checked later.
    internal bool Pair(Point2 start,Point2 origin,Point2 goal,
        out float first,out float f1,out float second,out float f2)
    {
        first=f1=second=f2=0;
        var delta=start+_end-goal;
        var offset=start-origin;
        float best=0;
        for(int i=0;i<_rim.Length;i++)
        {
            var a=_rim[i];
            var b=_rim[(i+1)%_rim.Length];
            if (a.arc>b.arc) (a,b)=(b,a);
            var x=a.at+offset; var y=b.at+offset;
            float det=Point2.Cross(x,y);
            if (Math.Abs(det)<1e-7f) continue;
            float u=Point2.Cross(delta,y)/det;
            float v=Point2.Cross(x,delta)/det;
            if (u<=0 || v<=0 || u+v>1 || v>=1) continue;
            float slack=Math.Min(Math.Min(u,v),1-u-v+.000001f);
            if (slack<=best) continue;
            best=slack;
            first=a.arc; second=b.arc;
            f1=u/(1-v); f2=v;
        }
        return best>0;
    }
}
