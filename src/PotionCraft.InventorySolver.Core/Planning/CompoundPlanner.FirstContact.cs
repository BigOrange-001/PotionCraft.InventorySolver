using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    // Tier I only needs collision and the correct grade. Leave a small
    // tolerance for the spoon and frame timing. The ordinary drift tests
    // still have to accept the complete plan before it can be published.
    internal const float ContactMargin=.03f;
    internal static bool GradeOneAt(WorldSnapshot world,EffectGoal goal,Point2 at,float angle)
    {
        if (goal.Tier!=1 || (at+world.Physics.Offset.Rotate(angle)).DistanceTo(goal.Target.Position)>
            goal.Radius-ContactMargin+.0001f) return false;
        return world.Tiers.Tier(at.DistanceTo(goal.Target.Position),
            TierRules.DeltaAngle(angle,goal.Target.Rotation),float.PositiveInfinity)==1;
    }

    // Clip each actual edge against the collider in path order. The entry
    // can fall inside a segment even when both vertices are outside.
    internal static bool FirstStroke(WorldSnapshot world,EffectGoal goal,Point2 start,float angle,
        Polyline path,float max,Func<float,bool> visit)
    {
        if (goal.Tier!=1 || max<.015f) return false;
        var center=goal.Target.Position-start-world.Physics.Offset.Rotate(angle);
        float radius=goal.Radius-ContactMargin;
        if (radius<=0 || !path.Bounds.Expand(radius).Contains(center)) return false;
        float last=-1;
        for (int i=1;i<path.Points.Count;i++)
        {
            float left=path.ArcAt(i-1);
            if (left>=max) break;
            float length=path.ArcAt(i)-left;
            if (length<1e-6f) continue;
            var u=(path.Points[i]-path.Points[i-1])/length;
            var v=center-path.Points[i-1];
            var side=Point2.Cross(u,v);
            var disc=radius*radius-side*side;
            if (disc<0) continue;
            var half=MathF.Sqrt(disc);
            var mid=left+Point2.Dot(u,v);
            var entry=Math.Max(.015f,Math.Max(left,mid-half));
            var exit=Math.Min(max,Math.Min(left+length,mid+half));
            if (entry>exit || entry<=last+.0001f) continue;
            last=entry;
            // A stroke can begin inside tier II and leave through tier I.
            if (!GradeOneAt(world,goal,start+path.AtDistance(entry),angle))
            {
                if (!GradeOneAt(world,goal,start+path.AtDistance(exit),angle)) continue;
                var inside=entry;
                var outside=exit;
                for (int n=0;n<12;n++)
                {
                    float d=.5f*(inside+outside);
                    if (GradeOneAt(world,goal,start+path.AtDistance(d),angle)) outside=d;
                    else inside=d;
                }
                entry=Math.Min(exit,outside+ContactMargin);
            }
            if (visit(entry)) return true;
        }
        return false;
    }

    internal static bool FirstPour(WorldSnapshot world,EffectGoal goal,Point2 start,float angle,
        float max,out Point2 at,out float heading)
    {
        at=start;
        heading=angle;
        var line=world.BasePosition-start;
        if (goal.Tier!=1 || line.Length<=.015f || max<=.015f) return false;
        var u=line/line.Length;
        // A rotating offset follows a curve. Use an inscribed disk in
        // that case and check the actual angle at the proposed stop.
        bool rotating=world.PourDegreesPerUnit>0 && Math.Abs(TierRules.DeltaAngle(angle,world.BaseAngle))>.0001f;
        var v=goal.Target.Position-start-(rotating ? default : world.Physics.Offset.Rotate(angle));
        float radius=goal.Radius-ContactMargin-(rotating ? world.Physics.Offset.Length : 0);
        float cross=Point2.Cross(u,v);
        if (radius<=0 || Math.Abs(cross)>=radius) return false;
        float d=Point2.Dot(v,u)-MathF.Sqrt(radius*radius-cross*cross);
        if (d<.015f || d>Math.Min(line.Length,max)) return false;
        at=start+u*d;
        heading=angle+BrewingSimulator.PourRotation(start,at,world.BasePosition,angle,
            world.BaseAngle,world.PourDegreesPerUnit);
        return GradeOneAt(world,goal,at,heading);
    }
}
