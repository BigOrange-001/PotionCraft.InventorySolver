using System;
using System.Runtime.CompilerServices;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtGeometryFloor
{
    private static readonly ConditionalWeakTable<WorldSnapshot,Variation> VariationCache=new();

    // Between jumps an endpoint is a convex combination of suffixes of
    // the consumed path. Relax the first skirt in that suffix to any
    // interval and all later skirts to any prefix. Grant each skirt a
    // free initial heading, but charge turns inside its own consumed arc.
    private sealed class Variation
    {
        private const int Bins=32;
        private const double Spacing=2*Math.PI/Bins;
        // Any nonnegative price gives a necessary inequality. Two
        // complementary scales keep the first solve inexpensive.
        private static readonly double[] Prices={.25,3};
        private readonly double _length;
        private readonly double[] _prefix=new double[Prices.Length],_interval=new double[Prices.Length];

        internal Variation(Shape path,double swamp)
        {
            // A representative heading on each edge can be chosen at the
            // best projection actually visited. Their total variation is
            // no greater than that of the continuous controls. Round ALL
            // headings down after adding the SAME uniform fraction of a
            // bin. The expected unwrapped distance for a pair is its true
            // distance; circular distance is no larger. Linear interpolation
            // underestimates a sinusoid by at most L*h^2/8, also for the
            // maximum of the two allowed swamp multipliers. Thus the best
            // grid score plus this error bounds every continuous score.
            var rewards=new double[path.Edges*Bins];
            for (int k=0;k<path.Edges;k++)
                _length+=path.Length[k]*1.001+path.Error[k]+.00001;
            for (int j=0;j<Bins;j++)
            {
                double x=Math.Cos(j*Spacing),y=Math.Sin(j*Spacing);
                for (int k=0;k<path.Edges;k++)
                {
                    int p=k*Directions;
                    double dot=x*path.Dot[p]+y*path.Cross[p];
                    rewards[k*Bins+j]=Math.Max(dot,dot*(1-swamp))+
                        path.Length[k]*(Spacing*Spacing/8+.001)+path.Error[k]+.00001;
                }
            }
            var prefix=new double[Bins];
            var interval=new double[Bins];
            for (int i=0;i<Prices.Length;i++)
            {
                Array.Clear(prefix,0,Bins);
                Array.Clear(interval,0,Bins);
                for (int k=0;k<path.Edges;k++)
                {
                    double cost=Prices[i]*Spacing;
                    Transform(prefix,cost);
                    Transform(interval,cost);
                    for (int j=0;j<Bins;j++)
                    {
                        double gain=rewards[k*Bins+j];
                        prefix[j]+=gain;
                        interval[j]=Math.Max(0,interval[j])+gain;
                        _prefix[i]=Math.Max(_prefix[i],prefix[j]);
                        _interval[i]=Math.Max(_interval[i],interval[j]);
                    }
                }
            }
        }

        // max_i(f[i] - cost * circular_distance(i,j)). First cover
        // direct paths, then the two ways of crossing the seam once.
        private static void Transform(double[] f,double cost)
        {
            for (int j=1;j<Bins;j++) f[j]=Math.Max(f[j],f[j-1]-cost);
            for (int j=Bins-2;j>=0;j--) f[j]=Math.Max(f[j],f[j+1]-cost);
            double left=f[0],right=f[^1];
            for (int j=0;j<Bins;j++)
                f[j]=Math.Max(f[j],Math.Max(left-(Bins-j)*cost,right-(j+1)*cost));
        }

        internal int Grains(double radius,int count,double alignment,double step,double speed)
        {
            // Salt can raise the distance from base angle by at most B.
            // Water always spends that distance, so it contributes at
            // most B-A more turning before a target requiring angle A.
            // Start after the last pour reaching the origin, where the
            // bottle may turn without translating. All subsequent pours
            // contract the radius by at most L-R in total: a stir raises
            // it by at most the consumed arc. An independent allowance for
            // these water turns is therefore speed * (L-R).
            double water=speed*Math.Max(0,_length*count-radius);
            double lower=0;
            for (int i=0;i<Prices.Length;i++)
            {
                double deficit=radius-_interval[i]-(count-1)*_prefix[i];
                if (deficit<=0) continue;
                double variation=deficit/Prices[i]*180/Math.PI;
                lower=Math.Max(lower,Math.Max((variation+alignment)*.5,variation-water));
            }
            return (int)Math.Clamp(Math.Floor((lower-.25)/step),0,1000000);
        }
    }
}
