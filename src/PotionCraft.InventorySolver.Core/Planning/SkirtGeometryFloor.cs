using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Outer reachability bounds only. No candidate generation, obstacle
// sampling, order, resource availability or search timeout is a proof.
internal static partial class SkirtGeometryFloor
{
    private const int Directions=16;
    private const int Block=24;
    private static readonly double[] X=new double[Directions], Y=new double[Directions];
    private static readonly ConditionalWeakTable<IngredientDefinition,Shape> Shapes=new();

    static SkirtGeometryFloor()
    {
        // Test the perpendicular axes first to reject remote disks cheaply.
        int[] order={0,8,4,12,2,10,6,14,1,9,5,13,3,11,7,15};
        for (int j=0;j<Directions;j++)
        {
            double angle=order[j]*2*Math.PI/Directions;
            X[j]=Math.Cos(angle);
            Y[j]=Math.Sin(angle);
        }
    }

    internal static int Grains(SearchRequest request,int goal)
    {
        if (request.ExactSkirts<=0 || request.SkirtViolation!=null || !SearchRequest.IsFreshPot(request) ||
            request.Compound is {Auto:true} or {Goals.Count:0}) return 0;
        var world=request.World;
        double step=Math.Max(Math.Abs(world.Salts.SunDeltaDegrees),Math.Abs(world.Salts.MoonDeltaDegrees));
        if (!double.IsFinite(step) || step<.0001 || step>=179 || !(world.PourDegreesPerUnit>=0) ||
            !(world.Physics.SwampPathDeletion is >=0 and <=1)) return 0;
        if (request.AllowVortex && world.Map.Vortexes.Count!=0 &&
            (world.Physics.Vortex.SpiralThetaPower!=1 || !(world.Physics.Vortex.SpiralStep>0))) return 0;
        var definition=world.Ingredients.FirstOrDefault(i=>i.Id==SearchPolicy.PhantomSkirtId);
        if (definition==null || definition.IsTeleportation) return 0;
        var shape=Shapes.GetValue(definition,d=>new Shape(d));
        if (shape.Edges==0) return 0;
        double alignment=0,sign=0,other=0;
        if (request.Compound==null)
        {
            double delta=TierRules.DeltaAngle(world.BaseAngle,request.Target.Rotation);
            if (!double.IsFinite(delta)) return 0;
            alignment=Math.Max(0,(SearchRequest.AngleGrainFloor(request,request.Target,goal)-1)*step-.25);
            sign=Math.Sign(delta);
            other=360-2*Math.Abs(delta)+alignment;
        }
        var solver=new Envelope(request,goal,shape);
        // Below half a turn unwrap at the base angle. If the skirt was
        // thrown at angle a, all later angles lie in [min(0,a),max(0,a)]
        // expanded by salt spent since that throw. Water contracts this
        // interval. Its distance from a is at most the WHOLE salt budget,
        // including salt spent before the throw. This works for queues too.
        int low=0,high=(int)Math.Ceiling(179/step);
        bool Possible(int grains)
        {
            // If only a positive final heading >= A is affordable, any
            // negative excursion between throwing and stirring loses that
            // much progress. Crossing zero also spends negative salt.
            // Thus the cone is [A-B,B], mirrored for a negative goal.
            // Once both windings are affordable allow both cones again.
            double budget=grains*step+.25;
            double bias=budget<other ? sign*Math.Min(budget,alignment)*.5 : 0;
            return solver.Reachable(budget-Math.Abs(bias),bias);
        }
        if (Possible(0)) high=0;
        while (low+1<high)
        {
            int mid=(low+high)/2;
            if (Possible(mid)) high=mid;
            else low=mid;
        }
        return Math.Max(high,solver.VariationFloor(request,shape,alignment,step));
    }

    // Every grind ends on a native edge. Include every sampled path
    // cache, even caches selected by a single four-decimal grind key.
    // The maximum difference in edge vector is an upper bound on the
    // projection difference under every rotation and partial cut.
    private sealed class Shape
    {
        internal readonly int Edges;
        internal readonly double[] Length, Dot, Cross, Error;
        internal Shape(IngredientDefinition d)
        {
            Length=Dot=Cross=Error=Array.Empty<double>();
            if (d.NativePoints==null && (d.Curves.Count==0 || !(d.Spacing>0))) return;
            var main=d.NativePoints ?? PathGeometry.Reconstruct(d.Curves,d.Spacing);
            var paths=new List<Polyline>{main};
            foreach (var c in d.Caches) paths.Add(c.Path);
            int n=paths.Max(p=>p.Points.Count)-1;
            if (n<=0 || n>8192) return;
            var edges=new Point2[n];
            Length=new double[n];
            Error=new double[n];
            Dot=new double[n*Directions];
            Cross=new double[n*Directions];
            int seen=0;
            Point2 Map(Point2 p) => d.AxisX*p.X+d.AxisY*p.Y;
            foreach (var p in paths)
            {
                var previous=Map(p.Points[0]);
                if (!(previous.Length<=.0001f)) return;
                for (int k=0;k+1<p.Points.Count;k++)
                {
                    var next=Map(p.Points[k+1]);
                    var edge=next-previous;
                    if (!float.IsFinite(edge.Length)) return;
                    if (k>=seen) edges[seen++]=edge;
                    else Error[k]=Math.Max(Error[k],edge.DistanceTo(edges[k]));
                    previous=next;
                }
            }
            for (int k=0;k<n;k++)
            {
                double x=edges[k].X,y=edges[k].Y;
                Length[k]=Math.Sqrt(x*x+y*y);
                for (int j=0;j<Directions;j++)
                {
                    Dot[k*Directions+j]=X[j]*x+Y[j]*y;
                    Cross[k*Directions+j]=X[j]*y-Y[j]*x;
                }
            }
            Edges=n;
        }
    }

    // For a fixed direction, u[k] bounds the signed projection of
    // traversing edge k. A swamp may shorten even an adverse displacement.
    // Subsequent pours multiply its contribution by a nondecreasing
    // sequence in [0,1]. Such a weighted sum is a convex combination of
    // suffix sums, including the empty suffix. Keep prefix, suffix and
    // subarray maxima so a throw or a gate can split ANY edge of a block.
    private struct SpanBound
    {
        internal double Total, Prefix, Suffix, Anywhere;
        internal void Add(double value)
        {
            Total+=value;
            Prefix=Math.Max(Prefix,Total);
            Suffix=Math.Max(0,Suffix+value);
            Anywhere=Math.Max(Anywhere,Suffix);
        }
    }

    private static void Project(Shape shape,double degrees,double bias,double swamp,SpanBound[] result)
    {
        Array.Clear(result,0,result.Length);
        double cos=Math.Cos(degrees*Math.PI/180),sin=Math.Sin(degrees*Math.PI/180);
        double cb=Math.Cos(bias*Math.PI/180),sb=Math.Sin(bias*Math.PI/180);
        for (int k=0;k<shape.Edges;k++)
        {
            int offset=(k/Block)*Directions;
            double length=shape.Length[k];
            for (int j=0;j<Directions;j++)
            {
                int at=k*Directions+j;
                double dot=shape.Dot[at]*cb-shape.Cross[at]*sb;
                double cross=shape.Dot[at]*sb+shape.Cross[at]*cb;
                // Maximum over the entire continuous cone, not just the
                // two boundary headings. Round the estimate outwards.
                double upper=dot>=length*cos ? length : dot*cos+Math.Abs(cross)*sin;
                upper+=shape.Error[k]+.00001+length*.001;
                result[offset+j].Add(upper<0 ? upper*(1-swamp) : upper);
            }
        }
    }
}
