using System;
using PotionCraftInventorySolver.Core.Simulation;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private readonly List<int> _pourVortexes=new();
    private static float MaximumReach(IngredientPathProfile profile)
    {var reach=0f;foreach(var p in profile.Full.Points)reach=Math.Max(reach,p.Length);return reach;}
    private float[] GeometricPourStops(Node node)
    {
        var fractions=new List<float>();var delta=_request.World.BasePosition-node.Position;var length2=Point2.Dot(delta,delta);
        void Add(float f){if(f<=.00001f||f>1||float.IsNaN(f))return;foreach(var v in fractions)if(Math.Abs(v-f)<.0001f)return;fractions.Add(f);}
        Add(1);
        var relative=TierRules.DeltaAngle(node.Angle,_request.World.BaseAngle);
        var target=TierRules.DeltaAngle(node.Angle,_request.Target.Rotation);
        var slope=Math.Sign(relative)*Math.Min(Math.Abs(relative),_request.World.PourDegreesPerUnit*(float)Math.Sqrt(length2));
        if(Math.Abs(slope)>.00001f)Add(target/slope);
        if(length2>.00001f)
        {
            Add(Point2.Dot(_request.Target.Position-node.Position,delta)/length2);
            var ray=_request.Target.Position-_request.World.BasePosition;
            var divisor=Point2.Cross(delta,ray);var future=node.Position;
            foreach(var segment in node.Pending)
            {
                future+=segment.Path.End;
                Add(Point2.Dot(_request.Target.Position - future, delta) / length2);
                if(Math.Abs(divisor)>.00001f)Add(-Point2.Cross(future-_request.World.BasePosition,ray)/divisor);
            }
            _request.World.Map.QueryVortexes(Bounds2.Segment(node.Position,_request.World.BasePosition).Expand(_request.World.Physics.Radius+_request.World.Physics.Offset.Length),_pourVortexes);
            foreach(var index in _pourVortexes)
            {
                var vortex=_request.World.Map.Vortexes[index];var r=vortex.ColliderRadius+_request.World.Physics.Radius;
                var a=node.Position-vortex.ColliderCenter;var b=2*Point2.Dot(a,delta);var c=Point2.Dot(a,a)-r*r;
                var discriminant=b*b-4*length2*c;if(discriminant<0)continue;
                var root=(float)Math.Sqrt(discriminant);var lo=(-b-root)/(2*length2);var hi=(-b+root)/(2*length2);
                Add(lo+.0001f);Add((lo+hi)*.5f);Add(hi-.0001f);
            }
        }
        else if(Math.Abs(relative)>.001f)Add(Math.Abs(target/relative));
        fractions.Sort();return fractions.ToArray();
    }
}
