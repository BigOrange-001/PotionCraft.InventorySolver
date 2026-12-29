using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtGeometryFloor
{
    // With no portals or mud, a pour scales every earlier displacement by
    // the same number in [0,1]. A route is a convex combination of suffixes
    // of its stirred strokes. Each suffix is one arbitrary interval of a
    // skirt followed by at most N-1 prefixes. Throw times can overlap.
    internal static int SharedTurnGrains(SearchRequest r,int tier,int lower)
    {
        var w=r.World;
        if (r.ExactSkirts is <2 or >4 || tier!=3 || r.Compound!=null || !SearchRequest.IsFreshPot(r) ||
            r.AllowVortex && w.Map.Vortexes.Count>0 || !(w.PourDegreesPerUnit>=0) ||
            w.Map.Zones.Any(z=>z.Kind==ZoneKind.Swamp) ||
            w.Tiers.Distance.PreWrap is 2 or 4 || w.Tiers.Distance.PostWrap is 2 or 4 ||
            w.Tiers.Angle.PreWrap is 2 or 4 || w.Tiers.Angle.PostWrap is 2 or 4) return 0;
        double unit=Math.Max(Math.Abs(w.Salts.MoonDeltaDegrees),Math.Abs(w.Salts.SunDeltaDegrees));
        if (!(unit>=.001 && unit<179) || lower*unit>=179) return 0;
        var def=w.Ingredients.FirstOrDefault(d=>d.Id==SearchPolicy.PhantomSkirtId);
        if (def==null || def.IsTeleportation) return 0;
        var path=Shapes.GetValue(def,d=>new Shape(d));
        if (path.Edges is <1 or >2048) return 0;
        int n=r.ExactSkirts;
        double delta=TierRules.DeltaAngle(w.BaseAngle,r.Target.Rotation);
        if (!double.IsFinite(delta)) return 0;
        int sign=delta<0 ? -1 : 1;
        var target=r.Target.Position-w.BasePosition;
        double wanted=Math.Atan2(target.Y,target.X);
        double align=Math.Max(0,(SearchRequest.AngleGrainFloor(r,r.Target,3)-1)*unit-.25);
        float peak=w.Tiers.Angle.ValueRange(0,180).Maximum;
        float radius=r.ContactRadius+w.Physics.Offset.Length,lo=0,hi=radius;
        for(int i=0;i<18;i++)
        {
            float mid=(lo+hi)*.5f;
            if (w.Tiers.Distance.ValueRange(mid,radius).Maximum+peak>=.99999f) lo=mid;
            else hi=mid;
        }
        double pad=hi+.065+.04*n+r.Snapshot.Brew!.Position.DistanceTo(w.BasePosition);
        const double rad=Math.PI/180;
        bool Possible(int grains)
        {
            double degrees=grains*unit+.25;
            if (degrees>=179.5) return true;
            // Unwrap at the base. Below half a turn each positive pour
            // undoes an earlier negative turn. Total positive variation
            // is <= B and total negative variation <= B-A if the final
            // signed angle is >= A. If both windings are possible use A=0.
            double a=degrees<360-2*Math.Abs(delta)+align ? Math.Min(degrees,align)*rad : 0;
            double b=degrees*rad;
            double center=sign*a*.5,half=b-a*.5;
            double cos=Math.Cos(half),sin=Math.Sin(half);
            double gap=double.PositiveInfinity,axis=wanted;
            for(int i=-10;i<=10;i++)
            {
                double direction=wanted+i*8*rad;
                double need=target.Length*Math.Cos(i*8*rad)-pad;
                if(need<=0) continue;
                double x=Math.Cos(direction-center),y=Math.Sin(direction-center);
                double prefix=0,interval=0,first=0,rest=0;
                for(int k=0;k<path.Edges;k++)
                {
                    double u=path.Dot[k*Directions],v=path.Cross[k*Directions];
                    double dot=x*u+y*v;
                    double term=dot>=path.Length[k]*cos ? path.Length[k] : dot*cos+Math.Abs(x*v-y*u)*sin;
                    term+=path.Error[k]+.00001;
                    prefix+=term;
                    interval=Math.Max(0,interval+term);
                    first=Math.Max(first,interval);
                    rest=Math.Max(rest,prefix);
                }
                double room=first+(n-1)*rest-need;
                if (room<0) return false;
                if (room<gap) { gap=room; axis=direction; }
            }
            // Axis selection is a heuristic. Rejection always uses a
            // complete support bound, even if this axis was a poor choice.
            if (gap>n*10) return true;
            double threshold=target.X*Math.Cos(axis)+target.Y*Math.Sin(axis)-pad;
            return SharedSupport(path,n,axis,sign,b,b-a,threshold);
        }
        if (Possible(lower)) return 0;
        int bottom=lower,top=(int)Math.Ceiling(179/unit);
        while(top>bottom+1)
        {
            int mid=bottom+(top-bottom)/2;
            if(Possible(mid)) top=mid;
            else bottom=mid;
        }
        return top;
    }

    private static bool SharedSupport(Shape path,int count,double axis,int sign,double forward,double reverse,double need)
    {
        // Inside the stirred parts of all skirts, time intervals are
        // disjoint. Charge changes WITHIN each part, grant arbitrary
        // heading jumps between throws and refund each budget only once.
        // Common-offset stochastic rounding of every heading preserves
        // expected one-sided differences. A sinusoid on each bin has
        // interpolation error <= edge length times step squared / 8.
        const int bins=24;
        double step=(forward+reverse)/bins;
        var x=new double[bins+1]; var y=new double[bins+1];
        var prefix=new double[bins+1]; var interval=new double[bins+1];
        for(int j=0;j<=bins;j++)
        {
            double theta=axis-sign*(j*step-reverse);
            x[j]=Math.Cos(theta);
            y[j]=Math.Sin(theta);
        }
        foreach(var (up,down) in TurnPrices)
        {
            double refund=up*forward+down*reverse;
            if(refund>=need) continue;
            Array.Clear(prefix,0,prefix.Length);
            Array.Clear(interval,0,interval.Length);
            double c1=up*step,c2=down*step;
            double first=0,rest=0;
            for(int k=0;k<path.Edges;k++)
            {
                for(int j=bins-1;j>=0;j--)
                {
                    prefix[j]=Math.Max(prefix[j],prefix[j+1]-c2);
                    interval[j]=Math.Max(interval[j],interval[j+1]-c2);
                }
                double u=path.Dot[k*Directions],v=path.Cross[k*Directions];
                double err=path.Error[k]+path.Length[k]*step*step/8+.00001;
                double p=double.NegativeInfinity,q=double.NegativeInfinity;
                for(int j=0;j<=bins;j++)
                {
                    p=Math.Max(prefix[j],p-c1);
                    q=Math.Max(interval[j],q-c1);
                    double gain=u*x[j]+v*y[j]+err;
                    prefix[j]=p+gain;
                    interval[j]=Math.Max(0,q+gain);
                    first=Math.Max(first,interval[j]);
                    rest=Math.Max(rest,prefix[j]);
                }
                if(first+(count-1)*rest+refund>=need) break;
            }
            if(first+(count-1)*rest+refund<need) return false;
        }
        return true;
    }
    private static readonly (double Up,double Down)[] TurnPrices =
        { (.75,.75), (2.5,2.5), (0,6), (1,4), (5,5) };
}
