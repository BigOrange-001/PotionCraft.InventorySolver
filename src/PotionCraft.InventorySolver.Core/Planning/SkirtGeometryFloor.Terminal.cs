using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtGeometryFloor
{
    // With one throw and no portals all directions must agree on ONE
    // terminal cursor. A pour scales every preceding displacement by the
    // same fraction. Thus for fixed headings the endpoint is a convex
    // combination of suffixes ending at this cursor, including the empty one.
    internal static int TerminalGrains(SearchRequest r,int goal,int lower)
    {
        if (goal!=3 || r.ExactSkirts!=1 || r.Compound!=null || !SearchRequest.IsFreshPot(r)) return 0;
        var w=r.World;
        if (r.AllowVortex && w.Map.Vortexes.Count!=0 || !(w.PourDegreesPerUnit>=0) ||
            w.Map.Zones.Any(z=>z.Kind==ZoneKind.Swamp) ||
            w.Tiers.Angle.PreWrap is 2 or 4 || w.Tiers.Angle.PostWrap is 2 or 4 ||
            w.Tiers.Distance.PreWrap is 2 or 4 || w.Tiers.Distance.PostWrap is 2 or 4) return 0;
        double unit=Math.Max(Math.Abs(w.Salts.SunDeltaDegrees),Math.Abs(w.Salts.MoonDeltaDegrees));
        if (!(unit>=.001 && unit<179) || unit*lower>=179) return 0;
        var def=w.Ingredients.FirstOrDefault(i=>i.Id==SearchPolicy.PhantomSkirtId);
        if (def==null || def.IsTeleportation) return 0;
        var path=Shapes.GetValue(def,d=>new Shape(d));
        if (path.Edges==0 || path.Edges>2048) return 0;
        double delta=TierRules.DeltaAngle(w.BaseAngle,r.Target.Rotation);
        if (!double.IsFinite(delta)) return 0;
        var target=r.Target.Position-w.BasePosition;
        int sign=delta<0 ? -1 : 1;
        double required=Math.Max(0,(SearchRequest.AngleGrainFloor(r,r.Target,goal)-1)*unit-.015);
        var mask=new bool[path.Edges];
        var slack=new double[path.Edges];
        var tangent=new int[path.Edges];
        const double rad=Math.PI/180;
        bool Possible(int grains)
        {
            // Spend the entire budget on alignment to obtain the largest
            // legal position tolerance. Preserve the full non-monotone
            // envelope, including a possible alignment around the other side.
            double b=grains*unit+.012;
            float peak=w.Tiers.Angle.ValueRange((float)Math.Max(0,Math.Abs(delta)-b),180).Maximum;
            float limit=r.ContactRadius+w.Physics.Offset.Length;
            float lo=0,hi=limit;
            for (int i=0;i<20;i++)
            {
                float mid=(lo+hi)*.5f;
                if (w.Tiers.Distance.ValueRange(mid,limit).Maximum+peak>=.999998f) lo=mid;
                else hi=mid;
            }
            double pad=hi+.0025+r.Snapshot.Brew!.Position.DistanceTo(w.BasePosition);
            // The optional final-pour replay correction can shift the
            // nominal stop only when collecting at the base orientation.
            if (required<=0) pad+=.0251;
            double left=(b<360-2*Math.Abs(delta)+required ? Math.Min(b,required) : 0)-b;
            double half=(b-left)*.5*rad,midAngle=sign*(left+b)*.5*rad;
            double c=Math.Cos(half),s=Math.Sin(half);
            Array.Fill(mask,true);
            Array.Fill(slack,double.PositiveInfinity);
            int active=path.Edges;
            // Each edge is retained if either endpoint's upper bound
            // passes. Interior stops cannot beat both endpoints since
            // the support is a maximum of affine functions on this edge.
            for (int j=0;j<180 && active>0;j++)
            {
                double d=j*2*rad;
                double need=target.X*Math.Cos(d)+target.Y*Math.Sin(d)-pad;
                if (need<=0) continue;
                double x=Math.Cos(d-midAngle),y=Math.Sin(d-midAngle);
                double reach=0;
                for (int k=0;k<path.Edges;k++)
                {
                    double u=path.Dot[k*Directions],v=path.Cross[k*Directions];
                    double dot=u*x+v*y;
                    double edge=dot>=path.Length[k]*c ? path.Length[k] : dot*c+Math.Abs(u*y-v*x)*s;
                    double next=Math.Max(0,reach+edge+path.Error[k]);
                    double gap=Math.Max(reach,next)-need;
                    if (mask[k] && gap<0) { mask[k]=false; active--; }
                    else if (gap<slack[k]) { slack[k]=gap; tangent[k]=j; }
                    reach=next;
                }
            }
            if (active==0) return false;
            if (active>18 || grains==0) return true;
            int tried=0;
            for (int k=0;k<mask.Length;k++)
            {
                if (!mask[k]) continue;
                if (++tried>6) return true;
                double d=tangent[k]*2*rad;
                double need=target.X*Math.Cos(d)+target.Y*Math.Sin(d)-pad;
                ScreenTurns(path,sign,left*rad,b*rad,d,need,mask);
                for (int offset=1;mask[k] && offset<=4;offset++)
                {
                    double refined=d+(offset%2==0 ? -1 : 1)*((offset+1)/2)*rad*.5;
                    double projection=target.X*Math.Cos(refined)+target.Y*Math.Sin(refined)-pad;
                    ScreenTurns(path,sign,left*rad,b*rad,refined,projection,mask);
                }
                if (mask[k]) return true;
            }
            return false;
        }
        // Only failed necessary conditions move the floor up.
        int end=(int)Math.Ceiling(179/unit);
        if (Possible(lower)) return 0;
        int bottom=lower,top=Math.Min(end,lower+8);
        while (top<end && !Possible(top)) { bottom=top; top=Math.Min(end,lower+2*(top-lower)); }
        while (top>bottom+1)
        {
            int mid=(top+bottom)/2;
            if (Possible(mid)) top=mid;
            else bottom=mid;
        }
        return top;
    }

    // Positive changes of heading sum to at most B. A free positive
    // turn can only undo a previous negative one. This holds even if
    // some salt was added before the throw. Penalize positive increments
    // and refund lambda*B. Maximizing the resulting score is an upper
    // bound for ANY series of turns, including turns inside one edge.
    // Common-offset rounding preserves expected positive differences.
    // The interpolation error per edge is at most length*step^2/8.
    private static void ScreenTurns(Shape path,int sign,double low,double b,double axis,double need,bool[] mask)
    {
        const int ticks=132;
        const double price=.5;
        double step=b/ticks;
        int offset=(int)Math.Ceiling(-low/step),size=ticks+offset+1;
        var cost=new double[size];
        var x=new double[size];
        var y=new double[size];
        var score=new double[size];
        for (int j=0;j<size;j++)
        {
            double q=(j-offset)*step;
            x[j]=Math.Cos(axis-sign*q);
            y[j]=Math.Sin(axis-sign*q);
            cost[j]=price*q;
            score[j]=-Math.Max(0,cost[j]);
        }
        double previous=price*b;
        int last=Array.LastIndexOf(mask,true);
        for (int k=0;k<=last;k++)
        {
            double u=path.Dot[k*Directions],v=path.Cross[k*Directions];
            double error=path.Error[k]+path.Length[k]*step*step/8;
            // Running maxima on either side of the current heading
            // evaluate all predecessors in linear time per edge.
            double next=double.NegativeInfinity;
            for (int j=size-2;j>=0;j--) score[j]=Math.Max(score[j],score[j+1]);
            double best=double.NegativeInfinity;
            for (int j=0;j<size;j++)
            {
                best=Math.Max(best,score[j]+cost[j]);
                score[j]=Math.Max(-Math.Max(0,cost[j]),best-cost[j]+u*x[j]+v*y[j]+error);
                next=Math.Max(next,score[j]);
            }
            next+=price*b;
            if (Math.Max(previous,next)<need) mask[k]=false;
            previous=next;
        }
    }
}
