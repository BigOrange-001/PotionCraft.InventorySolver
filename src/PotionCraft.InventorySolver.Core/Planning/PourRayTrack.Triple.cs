using System;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class PourRayTrack
{
    // Solve for all three controls before fixing any one of them.
    // A ray cuts the sum of three segments when a plane in their unit
    // cube (the transverse coordinate) admits sufficient forward reach.
    internal bool VisitTriple(PourRayTrack b,PourRayTrack c,float x,float y,
        Func<float,float,float,bool> emit,Func<bool> stop)
    {
        if (_maxX+b._maxX+c._maxX<x-Epsilon ||
            _minY+b._minY+c._minY>y+Epsilon || _maxY+b._maxY+c._maxY<y-Epsilon) return false;
        if (stop()) return true;
        float aSize=_left==null ? -1 : _maxX-_minX+_maxY-_minY;
        float bSize=b._left==null ? -1 : b._maxX-b._minX+b._maxY-b._minY;
        float cSize=c._left==null ? -1 : c._maxX-c._minX+c._maxY-c._minY;
        if (aSize>=0 && aSize>=bSize && aSize>=cSize)
            return _right!.VisitTriple(b,c,x,y,emit,stop) || _left!.VisitTriple(b,c,x,y,emit,stop);
        if (bSize>=0 && bSize>=cSize)
            return VisitTriple(b._right!,c,x,y,emit,stop) || VisitTriple(b._left!,c,x,y,emit,stop);
        if (cSize>=0)
            return VisitTriple(b,c._right!,x,y,emit,stop) || VisitTriple(b,c._left!,x,y,emit,stop);
        var need=x-_a.X-b._a.X-c._a.X;
        var side=y-_a.Y-b._a.Y-c._a.Y;
        var ax=_b.X-_a.X;
        var bx=b._b.X-b._a.X;
        var cx=c._b.X-c._a.X;
        var ay=_b.Y-_a.Y;
        var by=b._b.Y-b._a.Y;
        var cy=c._b.Y-c._a.Y;
        // Extreme forward positions of the section occur on one of
        // twelve edges. Work also for a coplanar face or a point track.
        float low=float.PositiveInfinity,high=float.NegativeInfinity;
        (float a,float b,float c) left=default,right=default;
        void Offer(float u,float v,float w)
        {
            if (u<-.0001f || u>1.0001f || v<-.0001f || v>1.0001f || w<-.0001f || w>1.0001f) return;
            u=Math.Clamp(u,0,1); v=Math.Clamp(v,0,1); w=Math.Clamp(w,0,1);
            if (Math.Abs(ay*u+by*v+cy*w-side)>2*Epsilon) return;
            var f=ax*u+bx*v+cx*w;
            if (f<low) { low=f; left=(u,v,w); }
            if (f>high) { high=f; right=(u,v,w); }
        }
        for (int i=0;i<=1;i++)
        for (int j=0;j<=1;j++)
        {
            if (Math.Abs(ay)>1e-9f) Offer((side-i*by-j*cy)/ay,i,j);
            else { Offer(0,i,j); Offer(1,i,j); }
            if (Math.Abs(by)>1e-9f) Offer(i,(side-i*ay-j*cy)/by,j);
            if (Math.Abs(cy)>1e-9f) Offer(i,j,(side-i*ay-j*by)/cy);
        }
        if (high<need-Epsilon) return false;
        var ratio=high-low<1e-8f ? .5f : Math.Clamp((need-low)/(high-low),0,1);
        bool At(float r)
        {
            var a0=left.a+(right.a-left.a)*r;
            var b0=left.b+(right.b-left.b)*r;
            var c0=left.c+(right.c-left.c)*r;
            return emit(_a.Arc+(_b.Arc-_a.Arc)*a0,b._a.Arc+(b._b.Arc-b._a.Arc)*b0,
                c._a.Arc+(c._b.Arc-c._a.Arc)*c0);
        }
        return At(ratio) || high-Math.Max(need,low)>.018f && At((1+ratio)*.5f);
    }
}
