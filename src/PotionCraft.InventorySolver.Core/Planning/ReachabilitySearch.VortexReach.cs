using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Intersect the actual continuous stroke with the entry disk. For any
    // cursor s inside it, a jump followed by all the paid remainder ends at
    // exit + P(length) - P(s). A turn instead of a jump translates that
    // locus by a displacement within the entry disk. Return intervals, not
    // just crossings: a failed trajectory does not invalidate its neighbors.
    internal static void DepartureWindows(Polyline path, float start, Point2 entry, float radius,
        Point2 idealCursor, Action<float,float,float> visit, float end=float.PositiveInfinity)
    {
        if (radius <= 0 || start >= path.Length) return;
        for (int i=1; i<path.Points.Count; i++)
        {
            float lo=path.ArcAt(i-1), hi=path.ArcAt(i);
            if (lo>=end) break;
            if (hi<=start || hi<=lo) continue;
            var a=path.Points[i-1];
            var d=path.Points[i]-a;
            var z=entry-a;
            var sq=Point2.Dot(d,d);
            if (sq<=1e-12f) continue;
            var center=Point2.Dot(z,d)/sq;
            var side=Point2.Cross(z,d);
            var h2=(radius*radius-side*side/sq)/sq;
            if (h2<0) continue;
            var half=MathF.Sqrt(h2);
            var left=Math.Max(Math.Max(0,(start-lo)/(hi-lo)),center-half);
            var right=Math.Min(Math.Min(1,(end-lo)/(hi-lo)),center+half);
            if (left>right) continue;
            float u=Math.Clamp(Point2.Dot(idealCursor-a,d)/sq,left,right);
            visit(lo+left*(hi-lo),lo+u*(hi-lo),lo+right*(hi-lo));
        }
    }

    // Maximum ordered displacement towards another gate after discarding
    // an arbitrary leading portion of a paid suffix. Both extrema of each
    // segment are at its ends. The running minimum respects traversal order.
    internal static float PaidAdvance(Polyline path,float start,Point2 direction)
    {
        var low=Point2.Dot(path.AtDistance(start),direction);
        float span=0;
        for (int j=path.FirstAfter(start,true);j<path.Points.Count;j++)
        {
            var at=Point2.Dot(path.Points[j],direction);
            if (at<low) low=at;
            else span=Math.Max(span,at-low);
        }
        return span;
    }

    private float PortalPotential(Polyline path,float start,Point2 p,VortexDefinition current,float heading)
    {
        float room=path.Length-start;
        if (room<.7f) return float.PositiveInfinity;
        float best=float.PositiveInfinity;
        float gap=RayGap(p);
        foreach (var next in _world.Map.Vortexes)
        {
            if (next==current) continue;
            var delta=next.EntryCenter-current.EntryCenter;
            float span=delta.Length;
            float needed=span-current.ColliderRadius-next.ColliderRadius-2*_world.Physics.Radius;
            if (needed>room || span<.01f) continue;
            var after=RayGap(next.ExitCenter);
            if (after>Math.Min(4f,gap*.5f)) continue;
            float reach=PaidAdvance(path,start,(delta/span).Rotate(-heading));
            if (reach+1.2f<needed) continue;
            best=Math.Min(best,after+1.8f+Math.Max(0,needed+.4f-reach)*1.25f);
        }
        return best;
    }

    // Invert the next teleport on the same paid stroke. If the remaining
    // contour is C, choosing the next entry cursor t translates its entry
    // disk by C(start)-C(t). Find where that disk meets the current spiral.
    private void LinkPaidTail(Prefix node,VortexDefinition gate)
    {
        var tail=node.Tail!;
        var path=tail.Oriented;
        var start=tail.Cursor;
        var head=path.AtDistance(start);
        var radial=node.Position-gate.EntryCenter;
        var displacement=_world.Physics.Offset.Rotate(node.Angle);
        if (radial.Length<.2f || path.Length-start<1f) return;
        var budget=Math.Min(_options.GoldLimit,_lane.Shared.Pool!.GoalGold(_goal));
        if (node.Cost>=budget-.00001) return;
        foreach (var dest in _world.Map.Vortexes)
        {
            if (dest==gate || RayGap(dest.ExitCenter)>path.Length-start+.01f) continue;
            var relative=dest.ColliderCenter-displacement-gate.EntryCenter+head;
            float radius=dest.ColliderRadius+_world.Physics.Radius-.04f;
            if (!path.Bounds.Expand(radial.Length+radius).Contains(relative)) continue;
            var room=RayGap(dest.ExitCenter);
            var limit=path.Length-Math.Max(.025f,room-.02f);
            float best=float.PositiveInfinity,bend=0;
            Point2 stop=default;
            void Aim(float arc)
            {
                var wanted=relative-path.AtDistance(arc);
                float theta=MathF.Atan2(Point2.Cross(wanted,radial),Point2.Dot(wanted,radial));
                if (theta<0) theta+=2*MathF.PI;
                if (!PredictArc(node.Position,gate,theta,out var leave,out var travel)) return;
                float gap=(leave-gate.EntryCenter).DistanceTo(wanted);
                if (gap>radius+.005f || arc+.06f*gap>=best) return;
                best=arc+.06f*gap;
                bend=travel;
                stop=leave;
            }
            DepartureWindows(path,start+.022f,relative,radius+radial.Length,relative,(lo,t,hi)=>
            {
                if (lo>=limit || lo>=best) return;
                Aim(lo);
                if (t<limit && t>lo+.001f) Aim(t);
                if (hi<limit && hi>t+.001f) Aim(hi);
            });
            if (bend<=0) continue;
            var pivot=Bend(new Edge(node,null,0,stop,gate,0,bend,false),gate);
            if (pivot==null) continue;
            var center=dest.ColliderCenter-displacement+head-pivot.Position;
            float earliest=-1;
            DepartureWindows(path,start+.022f,center,radius,center,(lo,_,_)=>{if(earliest<0) earliest=lo;});
            if (earliest<0 || earliest>=limit) continue;
            var reach=AdvanceTail(new Edge(pivot,null,0,default,null,earliest,0,true));
            if (reach==null) continue;
            var exit=ThroughPortal(reach,dest);
            if (exit!=null && CloseTail(exit,exit.Tail!)) return;
        }
    }
    // Solve the native pour law in the direction of the base heading.
    // Only one draw is inverted here, not the total allowed in a vortex.
    internal static float DrawForTurn(float radius, float degreesToBase, float requested, float speed)
    {
        if (radius<=0 || speed<=0 || degreesToBase*requested<=0) return 0;
        var rate=Math.Min(speed,Math.Abs(degreesToBase)/radius);
        return Math.Min(radius,Math.Abs(requested)/rate);
    }

    // A draw toward the near rim buys rotation. Spiral onto the far side
    // to replenish the draw distance, keeping the paid tail in the queue.
    // No action-count limit: each cycle must reduce angular error.
    internal Prefix? DrawInGate(Prefix start, VortexDefinition gate, float turn,
        Func<Prefix,bool>? stopAfterDraw = null)
    {
        var node=start;
        var origin=_world.BasePosition;
        var outward=gate.EntryCenter-origin;
        if (outward.Length<.1f || !_request.AllowVortex || _world.PourDegreesPerUnit<=0) return null;
        var radius=gate.ColliderRadius+_world.Physics.Radius-_world.Physics.Offset.Length-.06f;
        var remaining=Math.Abs(turn);
        while (remaining>.08f)
        {
            Check();
            var delta=TierRules.DeltaAngle(node.Angle,_world.BaseAngle);
            if (delta*turn<=0 || Math.Abs(delta)<.08f) break;
            var from=node.Position;
            var inward=origin-from;
            var distance=inward.Length;
            if (distance<=.05f) break;
            inward/=distance;
            var z=gate.ColliderCenter-from;
            var side=Point2.Cross(z,inward);
            var room=Point2.Dot(z,inward)+MathF.Sqrt(Math.Max(0,radius*radius-side*side));
            var need=DrawForTurn(distance,delta,Math.Sign(turn)*remaining,_world.PourDegreesPerUnit);
            Prefix? drawn=null;
            for (float d=Math.Min(room,need);d>.018f;d*=.55f)
            {
                var trial=Pull(node,from+inward*d);
                if (trial!=null && _sim.TouchingVortex(trial.Position,trial.Angle,-.02f)==gate)
                { drawn=trial; break; }
            }
            if (drawn==null)
            {
                // A rim start or a partly blocked draw may need a turn first.
                if (node.Steps.Length>0 && node.Steps[^1].Action==RecipeAction.VortexArc) break;
            }
            else
            {
                var gained=TierRules.DeltaAngle(node.Angle,drawn.Angle)*Math.Sign(turn);
                if (gained<=.001f) break;
                node=drawn;
                remaining-=gained;
                if (stopAfterDraw?.Invoke(node)==true || remaining<=.08f) break;
            }
            var radial=node.Position-gate.EntryCenter;
            var theta=MathF.Atan2(Point2.Cross(outward,radial),Point2.Dot(outward,radial));
            if (theta<0) theta+=2*MathF.PI;
            Prefix? rotated=null;
            for (float a=theta;a>.04f;a*=.63f)
            {
                if (!PredictArc(node.Position,gate,a,out var end,out var arc)) continue;
                var trial=Bend(new Edge(node,null,0,end,gate,0,arc,false),gate);
                if (trial==null || _sim.TouchingVortex(trial.Position,trial.Angle,-.02f)!=gate ||
                    trial.Position.DistanceTo(origin)<=node.Position.DistanceTo(origin)+.035f) continue;
                rotated=trial;
                break;
            }
            if (rotated==null) break;
            node=rotated;
        }
        return Math.Abs(turn)-remaining>.05f ? node : null;
    }

    // The inverse model proposes launches. Only simulated pours, arcs,
    // paid motion and jumps enter the normal search; Finish replays all.
    private void TryDepartures(Prefix node,VortexDefinition gate,Point2 aim,Action<Prefix> launch)
    {
        var tail=node.Tail!;
        var path=tail.Oriented;
        float cursor=tail.Cursor, length=path.Length;
        if (length-cursor<.2f || _hasSwamp || tail.Material.Path.Definition.IsTeleportation) return;
        var lead=path.AtDistance(cursor);
        var limit=ReachableCut(path,node.Position-lead+_world.Physics.Offset.Rotate(node.Angle),cursor,length,.002f);
        var radius=gate.ColliderRadius+_world.Physics.Radius-.045f;
        var center=gate.ColliderCenter-node.Position+lead-_world.Physics.Offset.Rotate(node.Angle);
        var offset=path.End-lead;
        var forward=aim-node.Position;
        if (forward.Length<.15f) forward=_target-node.Position;
        if (forward.Length<.01f) return;
        forward/=forward.Length;
        var local=gate.EntryCenter+forward*Math.Max(length-cursor,1);
        // Project the desired far endpoint backwards to the point whose
        // unspent suffix is best aligned. Retain separate alternatives for
        // leaving the disk and taking the jump.
        for (int jump=0;jump<2;jump++)
        {
            var pivot=jump==0 ? gate.EntryCenter : gate.ExitCenter;
            var wanted=jump==0 ? local : _target;
            var ideal=path.End+pivot-wanted;
            var baseline=ideal.DistanceTo(lead);
            float best=baseline-.08f, cut=-1, left=0, right=0;
            DepartureWindows(path,cursor+.06f,center,radius,ideal,(lo,s,hi)=>
            {
                if (s>=length-.035f) return;
                float value=ideal.DistanceTo(path.AtDistance(s));
                if (value>=best) return;
                best=value; cut=s; left=lo; right=hi;
            },limit);
            if (cut<0) { _stats.EnvelopePrunes++; continue; }
            _stats.VortexTargets++;
            bool Try(float s)
            {
                var consumed=AdvanceTail(new Edge(node,null,0,default,null,s,0,true));
                if (consumed==null || _sim.TouchingVortex(consumed.Position,consumed.Angle,-.01f)!=gate) return false;
                Prefix? stop;
                if (jump!=0) stop=ThroughPortal(consumed,gate);
                else
                {
                    var desired=wanted-(path.End-path.AtDistance(s))-gate.EntryCenter;
                    var radial=consumed.Position-gate.EntryCenter;
                    float theta=MathF.Atan2(Point2.Cross(desired,radial),Point2.Dot(desired,radial));
                    if (theta<0) theta+=2*MathF.PI;
                    if (!PredictArc(consumed.Position,gate,theta,out var end,out var travel)) return false;
                    stop=Bend(new Edge(consumed,null,0,end,gate,0,travel,false),gate);
                }
                if (stop==null) return false;
                _stats.VortexArrivals++;
                launch(stop);
                return true;
            }
            if (!Try(cut) && right-left>.018f) Try(left+.5f*(right-left));
        }
        if (!_request.RotatePathOnPour || offset.Length<.35f) return;
        float towardBase=TierRules.DeltaAngle(node.Angle,_world.BaseAngle);
        if (Math.Abs(towardBase)<.25f) return;
        float desiredTurn=MathF.Atan2(Point2.Cross(offset,forward),Point2.Dot(offset,forward))*180/MathF.PI;
        if (desiredTurn*towardBase<=0) return;
        float turn=Math.Sign(towardBase)*Math.Min(Math.Abs(towardBase),Math.Abs(desiredTurn));
        if (Math.Abs(turn)<.25f) return;
        _stats.VortexTargets++;
        var draw=DrawInGate(node,gate,turn);
        if (draw!=null) { _stats.VortexArrivals++; launch(draw); }
    }
}
