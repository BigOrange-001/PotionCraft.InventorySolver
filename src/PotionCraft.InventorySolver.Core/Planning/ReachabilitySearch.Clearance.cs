using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Let J map controls to the endpoint and g measure movement away
    // from an earlier contact. Use the component of g in the null space
    // of J. Damping handles parallel grinders and almost singular poses.
    internal static bool Slide(Point2[] jac,float[] g,float[] motion,float target)
    {
        float xx=.0005f,xy=0,yy=.0005f;
        Point2 v=default;
        float moved=0;
        for (int j=0;j<jac.Length;j++)
        {
            var d=jac[j];
            xx+=d.X*d.X;
            xy+=d.X*d.Y;
            yy+=d.Y*d.Y;
            v+=d*g[j];
            moved+=motion[j]*g[j];
        }
        var det=xx*yy-xy*xy;
        if (!(det>1e-10f)) return false;
        var correction=new Point2(yy*v.X-xy*v.Y,xx*v.Y-xy*v.X)/det;
        float gain=.002f;
        for (int j=0;j<g.Length;j++)
        {
            var p=g[j]-Point2.Dot(jac[j],correction);
            gain+=p*p;
        }
        if (!(gain>.0022f)) return false;
        var factor=(target-moved)/gain;
        for (int j=0;j<g.Length;j++)
            motion[j]+=factor*(g[j]-Point2.Dot(jac[j],correction));
        return true;
    }

    private ShapeBvh HazardTree()
    {
        var shared=_lane.Shared;
        lock (shared.ContactGate)
            return shared.Hazards ??= new ShapeBvh(_world.Map.Zones.Where(z=>
                z.Kind is ZoneKind.Strong or ZoneKind.Excluded or ZoneKind.ForcefieldEdge).ToArray());
    }

    private bool Avoid(RecipeReplayResult failure,RecipeStep rejected,int attempt,
        out Point2 normal,out float distance)
    {
        var p=failure.Position;
        normal=default;
        distance=0;
        if (rejected.Action is RecipeAction.Vortex or RecipeAction.VortexArc)
        {
            // An edited prefix can miss the trigger, even when the rest
            // of the plan would land exactly. Restore entry slack first.
            var gate=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==rejected.IngredientId);
            if (gate==null) return false;
            var to=gate.ColliderCenter-p-_world.Physics.Offset.Rotate(failure.Angle);
            distance=to.Length-gate.ColliderRadius-_world.Physics.Radius+.08f;
            if (distance<=0 || to.Length<.001f) return false;
            normal=to/to.Length;
            return true;
        }
        if (rejected.Action is not (RecipeAction.Stir or RecipeAction.Ingredient or RecipeAction.Pour)) return false;
        var tree=HazardTree();
        p+=_world.Physics.Offset.Rotate(failure.Angle);
        float Clearance(Point2 x) => tree.SignedDistance(x,out _)-_world.Physics.Radius;
        var c=Clearance(p);
        if (!float.IsFinite(c) || c>.2f) return false;
        const float h=.035f;
        var a=new Point2(h,0);
        var b=new Point2(0,h);
        normal=new Point2(Clearance(p+a)-Clearance(p-a),Clearance(p+b)-Clearance(p-b));
        if (normal.Length<1e-6f) return false;
        normal/=normal.Length;
        distance=Math.Clamp(.12f-c+.07f*attempt,.12f,1.25f);
        return true;
    }
}
