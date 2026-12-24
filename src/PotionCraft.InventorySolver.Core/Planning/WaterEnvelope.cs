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
