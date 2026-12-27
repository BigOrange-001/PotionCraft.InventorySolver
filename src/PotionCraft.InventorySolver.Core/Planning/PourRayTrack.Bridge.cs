using System;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class PourRayTrack
{
    // In coordinates relative to the base, target = f * (start + A(x)) + B(y).
    // f is the fraction of radial distance left after pouring. For a pair of
    // subtrees, clip the same f against both coordinate ranges before descent.
    // The caller checks the actual grind, ownership, walls and order by replay.
    internal bool VisitBridge(PourRayTrack second,Point2 start,Point2 target,
        Func<float,float,float,bool> visit,Func<bool>? stop=null) =>
        Bridge(second,start,target,0,1,visit,stop);

    internal bool MayBridge(PourRayTrack b,Point2 start,Point2 target)
    {
        double lo=0,hi=1;
        return ClipBounds(b,start,target,Epsilon,ref lo,ref hi);
    }

    private bool ClipBounds(PourRayTrack b,Point2 start,Point2 target,float margin,
        ref double low,ref double high) =>
        Bound(start.X+(double)_minX,target.X-(double)b._minX+margin,ref low,ref high) &&
        Bound(-start.X-(double)_maxX,b._maxX-(double)target.X+margin,ref low,ref high) &&
        Bound(start.Y+(double)_minY,target.Y-(double)b._minY+margin,ref low,ref high) &&
        Bound(-start.Y-(double)_maxY,b._maxY-(double)target.Y+margin,ref low,ref high);

    private static bool Bound(double factor,double value,ref double low,ref double high)
    {
        // factor*f <= value. Products are doubles to handle a very short
        // grind interval far from the origin and near-parallel strokes.
        if (factor>0) high=Math.Min(high,value/factor);
        else if (factor<0) low=Math.Max(low,value/factor);
        else if (value < -1e-8) return false;
        return low<=high+1e-9;
    }

    private bool Bridge(PourRayTrack b,Point2 start,Point2 target,double low,double high,
        Func<float,float,float,bool> visit,Func<bool>? stop)
    {
        var margin=_left!=null || b._left!=null ? Epsilon : 0;
        if (!ClipBounds(b,start,target,margin,ref low,ref high)) return false;
        if (_left!=null && (b._left==null || high*(_b.Arc-_a.Arc)>=b._b.Arc-b._a.Arc))
            return _right!.Bridge(b,start,target,low,high,visit,stop) ||
                _left.Bridge(b,start,target,low,high,visit,stop);
        if (b._left!=null)
            return Bridge(b._right!,start,target,low,high,visit,stop) ||
                Bridge(b._left,start,target,low,high,visit,stop);

        // At a leaf the sum of two segments is a parallelogram. Its edge
        // normals plus the two axes cover parallel and point degeneracies.
        // Their support values vary linearly with f, so this is an interval,
        // even for a solution exactly between two sampled water amounts.
        double ax=start.X+(double)_a.X, ay=start.Y+(double)_a.Y;
        double bx=target.X-(double)b._a.X, by=target.Y-(double)b._a.Y;
        double dx=_b.X-(double)_a.X, dy=_b.Y-(double)_a.Y;
        double ex=b._b.X-(double)b._a.X, ey=b._b.Y-(double)b._a.Y;
        double det=dx*ey-dy*ex;
        double p=dx*ay-dy*ax, q=dx*by-dy*bx;
        double r=ex*ay-ey*ax, s=ex*by-ey*bx;
        if (!Bound(p,q-Math.Min(0,det),ref low,ref high) ||
            !Bound(-p,Math.Max(0,det)-q,ref low,ref high) ||
            !Bound(r+Math.Min(0,-det),s,ref low,ref high) ||
            !Bound(-r-Math.Max(0,-det),-s,ref low,ref high)) return false;
        if (stop?.Invoke()==true) return true;
        return Recover(b,start,target,low,high,det,q,p,s,r,visit);
    }

    private bool Recover(PourRayTrack b,Point2 start,Point2 target,double low,double high,
        double det,double q,double p,double s,double r,Func<float,float,float,bool> visit)
    {
        bool Emit(double f)
        {
            float keep=(float)Math.Clamp(f,0,1);
            if (Math.Abs(det)<1e-10 || f<1e-8)
                return b.VisitPoint(this,target-start*keep,new Point2(keep,0),(y,x)=>visit(x,keep,y));
            double u=(f*r-s)/(f*det), v=(q-f*p)/det;
            if (u<-.0001 || u>1.0001 || v<-.0001 || v>1.0001) return false;
            float x=_a.Arc+(float)Math.Clamp(u,0,1)*(_b.Arc-_a.Arc);
            float y=b._a.Arc+(float)Math.Clamp(v,0,1)*(b._b.Arc-b._a.Arc);
            return visit(x,keep,y);
        }
        // Different admissible grinds can cross different walls. Try the
        // interior first, then the two limiting controls on this edge pair.
        if (Emit((low+high)*.5)) return true;
        return high-low>1e-8 && (Emit(high) || Emit(low));
    }
}
