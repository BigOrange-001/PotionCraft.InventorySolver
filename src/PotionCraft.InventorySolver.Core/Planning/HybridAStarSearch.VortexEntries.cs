using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private readonly Dictionary<(VortexDefinition Vortex, Point2 Position, float Angle, float Health, float Heat),
        (TravelResult Result, float Distance)> _vortexPhysics = new();
    private readonly List<int> _nearbyVortexes = new List<int>();
    private float VortexFutureH(Node node, VortexDefinition vortex)
    {
        if(PendingMayFinish(node,vortex.ExitCenter)) return 0;
        var future=vortex.ExitCenter;
        var remaining = PendingGuidance(node, future);
        foreach(var part in node.Pending) future+=part.Path.End;
        if(node.Family>=0)
        {
            var profile=_profiles[node.Family];var reach=0f;
            foreach(var p in profile.Full.Points) reach=Math.Max(reach,p.Length);
            var unit=_optimization==OptimizationMode.CountFirst?1f:(float)(_prices.Price(profile.Definition.Id)/_priceScale);
            return remaining * unit / Math.Max(1,reach);
        }
        var radial=PendingMaxRadial(node);
        if(!float.IsNegativeInfinity(radial)) radial+=Point2.Dot(vortex.ExitCenter-node.Position,_radialDir);
        return Math.Min(EstimateDistanceH(future,node.Stock,node.VortexCount+1,radial), remaining * _costPerDistance + .04f);
    }

    private float PendingGuidance(Node node, Point2 origin)
    {
        var best = GuidanceDistance(origin);
        foreach (var part in node.Pending)
        {
            var path = part.Path;
            if (!part.IsTeleportation && path.Length > 0.25f)
                for (var i = 1; i <= 3; i++) best = Math.Min(best, GuidanceDistance(origin + path.AtDistance(path.Length * i * .25f)));
            origin += path.End;
            best = Math.Min(best, GuidanceDistance(origin));
        }
        return best;
    }

    private bool ShouldTryFullVortex(Node node)
    {
        if(_enhancedActions) return true;
        var vortex=_simulator.TouchingVortex(node.Position,node.Angle,extraClearance:-0.0001f);
        if(vortex==null) return false;
        if(PendingMayFinish(node,vortex.ExitCenter)) return true;
        var future=node.Position;foreach(var part in node.Pending) future+=part.Path.End;
        var ordinary=EstimateDistanceH(future,node.Stock,node.VortexCount,PendingMaxRadial(node));
        if(node.PendingBlocked) ordinary=Math.Max(ordinary,EstimateDistanceH(node.Position,node.Stock,node.VortexCount));
        return VortexFutureH(node,vortex)+0.08f<ordinary;
    }

    private bool PendingMayFinish(Node node, Point2 origin)
    {
        if(origin.DistanceTo(_request.Target.Position)<=_request.ContactRadius+_request.World.Physics.Offset.Length) return true;
        foreach(var segment in node.Pending)
        {
            if(!segment.IsTeleportation&&BoundsNearGoal(segment.Path.Bounds.Translate(origin))) return true;
            origin+=segment.Path.End;
        }
        return false;
    }

    // One connected crossing is an action event, not one full heating simulation for
    // every equidistant curve vertex. Preserve entry, closest approach and departure;
    // separate re-entries remain separate, and enhanced geometric stops remain available.
    private List<float> VortexEntryArcs(Polyline path, Point2 origin, float angle)
    {
        var result = new List<float>();
        if (!_vortexActive || path.Length < 0.00001f) return result;
        _diagnostics.VortexPathQueries++;
        var offset = origin + _request.World.Physics.Offset.Rotate(angle);
        var bounds = path.Bounds.Translate(offset).Expand(_request.World.Physics.Radius);
        var map = _request.World.Map;
        _nearbyVortexes.Clear();
        map.QueryVortexes(bounds, _nearbyVortexes);
        foreach (var index in _nearbyVortexes)
        {
            var vortex = map.Vortexes[index];
            var radius = Math.Max(0, vortex.ColliderRadius + _request.World.Physics.Radius - 0.0002f);
            var first = -1f; var last = -1f; var closest = -1f; var distance = float.PositiveInfinity;
            for (var i = 1; i < path.Points.Count; i++)
            {
                if ((i & 127) == 0) CheckBudget();
                var a = offset + path.Points[i-1] - vortex.ColliderCenter;
                var d = path.Points[i]-path.Points[i-1]; var length2 = Point2.Dot(d,d);
                if (length2 < 1e-12f) continue;
                var b = 2*Point2.Dot(a,d); var c = Point2.Dot(a,a)-radius*radius;
                var discriminant = b*b-4*length2*c;
                if (discriminant < 0) continue;
                var root = (float)Math.Sqrt(discriminant);
                var lo = Math.Max(0,(-b-root)/(2*length2)); var hi = Math.Min(1,(-b+root)/(2*length2));
                if (lo > hi) continue;
                var arc = path.ArcAt(i-1); var length = path.ArcAt(i)-arc;
                var enter = arc+lo*length; var exit = arc+hi*length;
                if (first >= 0 && enter > last+0.0001f) Emit();
                if (first < 0) first = enter;
                last = exit;
                var t = Math.Max(lo,Math.Min(hi,-Point2.Dot(a,d)/length2));
                var squared = Point2.Dot(a+d*t,a+d*t);
                if (squared < distance) { distance=squared; closest=arc+t*length; }
            }
            Emit();
            void Emit()
            {
                if (first < 0) return;
                var inset = Math.Min(0.002f,(last-first)*0.01f);
                result.Add(first+inset); result.Add(closest); result.Add(last-inset);
                if (_options.Lane == SearchLane.Vortex && last - first > .2f)
                {
                    result.Add(first + (last - first) * .25f);
                    result.Add(first + (last - first) * .75f);
                }
                first=-1; last=-1; closest=-1; distance=float.PositiveInfinity;
            }
        }
        result.Sort();
        for (var i=result.Count-1;i>0;i--) if(Math.Abs(result[i]-result[i-1])<0.00001f) result.RemoveAt(i);
        return result;
    }

    private static bool IsVortexArc(List<float> arcs, float arc)
    {
        var index = arcs.BinarySearch(arc);
        if(index>=0) return true;
        index=~index;
        return index<arcs.Count&&Math.Abs(arcs[index]-arc)<0.00003f || index>0&&Math.Abs(arcs[index-1]-arc)<0.00003f;
    }
}
