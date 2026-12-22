using System;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class PourRayTrack
{
    // Closest vector in the sum of two rotated, clipped contours.
    // At a leaf the sum fills a parallelogram. Its nearest point is
    // either the target itself or a projection onto one of four edges.
    internal bool NearestPair(PourRayTrack other,Point2 target,Point2 rotation,
        float minFirst,float maxSecond,float radius,out float first,out float second)
    {
        float u=-1,v=-1,best=radius*radius;
        float c=rotation.X,s=rotation.Y;
        Point2 Rot(Point2 p)=>new(c*p.X-s*p.Y,s*p.X+c*p.Y);
        void Visit(PourRayTrack left,PourRayTrack right)
        {
            if (best<1e-14f || left._b.Arc<minFirst || right._a.Arc>maxSecond) return;
            float cx=(right._minX+right._maxX)*.5f,cy=(right._minY+right._maxY)*.5f;
            float sx=(right._maxX-right._minX)*.5f,sy=(right._maxY-right._minY)*.5f;
            float x=target.X-c*cx+s*cy,y=target.Y-s*cx-c*cy;
            float dx=Math.Max(0,Math.Max(left._minX-x,x-left._maxX)-Math.Abs(c)*sx-Math.Abs(s)*sy-Epsilon);
            float dy=Math.Max(0,Math.Max(left._minY-y,y-left._maxY)-Math.Abs(s)*sx-Math.Abs(c)*sy-Epsilon);
            if (dx*dx+dy*dy>best) return;
            if (left._left!=null && (right._left==null || left._b.Arc-left._a.Arc>=right._b.Arc-right._a.Arc))
            {
                Visit(left._right!,right);
                Visit(left._left,right);
                return;
            }
            if (right._left!=null)
            {
                Visit(left,right._left);
                Visit(left,right._right!);
                return;
            }
            var p=new Point2(left._a.X,left._a.Y);
            var q=Rot(new Point2(right._a.X,right._a.Y));
            var a=new Point2(left._b.X-left._a.X,left._b.Y-left._a.Y);
            var b=Rot(new Point2(right._b.X-right._a.X,right._b.Y-right._a.Y));
            var gap=target-p-q;
            float len=left._b.Arc-left._a.Arc,span=right._b.Arc-right._a.Arc;
            float lo=len>0 ? Math.Clamp((minFirst-left._a.Arc)/len,0,1) : 0;
            float hi=span>0 ? Math.Clamp((maxSecond-right._a.Arc)/span,0,1) : 1;
            void Test(float t,float r)
            {
                var d=gap-a*t-b*r;
                var dist=Point2.Dot(d,d);
                if (dist>best) return;
                best=dist;
                u=left._a.Arc+len*t;
                v=right._a.Arc+span*r;
            }
            float det=Point2.Cross(a,b);
            if (Math.Abs(det)>1e-12f)
            {
                float t=Point2.Cross(gap,b)/det,r=Point2.Cross(a,gap)/det;
                if (t>=lo && t<=1 && r>=0 && r<=hi) { Test(t,r); return; }
            }
            float aa=Math.Max(1e-16f,Point2.Dot(a,a)),bb=Math.Max(1e-16f,Point2.Dot(b,b));
            Test(lo,Math.Clamp(Point2.Dot(gap-a*lo,b)/bb,0,hi));
            Test(1,Math.Clamp(Point2.Dot(gap-a,b)/bb,0,hi));
            Test(Math.Clamp(Point2.Dot(gap,a)/aa,lo,1),0);
            Test(Math.Clamp(Point2.Dot(gap-b*hi,a)/aa,lo,1),hi);
        }
        if (radius>=0) Visit(this,other);
        first=u;
        second=v;
        return u>=0;
    }
}
