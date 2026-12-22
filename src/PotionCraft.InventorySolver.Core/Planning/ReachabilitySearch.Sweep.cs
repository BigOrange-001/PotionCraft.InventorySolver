using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Treat the end of heating as a whole track, including the translation
    // of any unspent stir after heating. Search the parallelograms swept
    // by this track and the next contour without queuing angular samples.
    private void SweepNext(Prefix node,VortexDefinition v,Material[] choices)
    {
        var radius=node.Position.DistanceTo(v.EntryCenter);
        if (radius<.23f || _world.Physics.Vortex.SpiralThetaPower!=1) return;
        var tail=node.Tail;
        var rest=tail?.Oriented;
        var origin=v.EntryCenter;
        var pending=rest==null ? default : rest.End-rest.AtDistance(tail!.Cursor);
        var residual=rest==null ? 0 : rest.Length-tail!.Cursor;
        if (rest!=null && residual<.02f) return;
        var delta=_target-origin-pending;
        var x=Point2.Dot(_axis,delta);
        var y=Point2.Cross(_axis,delta);
        var pool=_lane.Shared.Pool!;
        var depth=node.Depth+1;
        PourRayTrack? sweep=null;
        var calls=0;
        int bent=0;
        bool variable=tail!=null && rest!=null && residual>.16f && Math.Abs(tail.Rotation)<1e-5f;
        var shift=variable ? _target-origin+rest!.AtDistance(tail!.Cursor) : default;
        var tx=Point2.Dot(_axis,shift);
        var ty=Point2.Cross(_axis,shift);
        foreach (var m in choices)
        {
            if (!WorthTrying(depth,node.Cost+m.Price,pool) || calls>=10) break;
            bool pair=m.Terminal.Overlaps(PourRayTrack.Zero,x,y,radius+.01f);
            bool triple=variable && bent<9 && tail!.Material.Track.Overlaps(m.Terminal,tx,ty,radius+.01f);
            if (!(pair || triple) ||
                !CanAdd(node.Used,m,node.Cost) || !_order.TerminalMaterialsSatisfied(node.Used.Add(m.Id))) continue;
            Check();
            if (sweep==null)
            {
                var chain=new List<PourRayTrack.Vertex>(65) { new(node.Position-origin,_axis,0) };
                for (int k=1;k<=64;k++)
                {
                    if (!PredictArc(node.Position,v,k*.1f,out var end,out var travel)) break;
                    chain.Add(new PourRayTrack.Vertex(end-origin,_axis,travel));
                }
                if (chain.Count<2) return;
                sweep=PourRayTrack.FromArc(chain);
            }
            if (triple)
            {
                var item=tail!.Material;
                int work=0,attempts=0;
                float prior=-1;
                bool Halt()
                {
                    if ((work++&127)==0) Check();
                    return attempts>=3 || work>=2200 || bent>=9;
                }
                // The ingredient was paid for before heating. Sliding its
                // grind does not move the entry as long as it extends beyond
                // the cut. The final item may stop before its minimum grind.
                sweep.VisitTriple(item.Track,m.Terminal,tx,ty,(distance,a,b)=>
                {
                    if (distance<.03f || a<tail.Cursor+.015f || b<.01f ||
                        Math.Abs(prior-distance)<.038f) return false;
                    prior=distance;
                    if (Halt()) return true;
                    attempts++; bent++;
                    _stats.TripleSweeps++;
                    var exit=Bend(new Edge(node,null,0,default,v,0,distance,false),v);
                    if (exit==null) return false;
                    var after=AdvanceTail(new Edge(exit,null,0,default,null,a,0,false));
                    if (after==null) return false;
                    var partial=!m.Path.Definition.IsTeleportation && b<m.Path.Full.Length-.005f;
                    var end=partial ? AdvanceTail(new Edge(after,m,1,default,null,b,0,true))
                        : Advance(after,m,m.Path.GrindAtArc(b));
                    if (end==null || !Finish(end.Steps,end.Position,end.Angle)) return false;
                    if (_hit!=null && pool.Publish(_request,_hit)) _stats.TripleWins++;
                    _hit=null;
                    return true;
                },Halt);
            }
            if (!pair || !sweep.Overlaps(m.Terminal,x,y,.0001f)) continue;
            int tried=0;
            float previous=-1;
            bool Stop() { Check(); return calls>=10 || tried>=3; }
            bool Hit(float distance,float arc)
            {
                if (arc<.01f || distance<.035f || Math.Abs(distance-previous)<.095f) return false;
                previous=distance;
                tried++; calls++;
                _stats.SweepPairs++;
                var after=Bend(new Edge(node,null,0,default,v,0,distance,false),v);
                if (after==null) return false;
                if (rest!=null)
                    after=AdvanceTail(new Edge(after,null,0,default,null,rest.Length,0,false));
                if (after==null) return false;
                var aim=_target-after.Position;
                var a=Point2.Dot(_axis,aim);
                var b=Point2.Cross(_axis,aim);
                bool Attempt(float cursor)
                {
                    if (cursor<.01f) return false;
                    var partial=!m.Path.Definition.IsTeleportation && cursor<m.Path.Full.Length-.005f;
                    var finish=partial ? AdvanceTail(new Edge(after,m,1,default,null,cursor,0,true))
                        : Advance(after,m,m.Path.GrindAtArc(cursor));
                    return finish!=null && Finish(finish.Steps,finish.Position,finish.Angle);
                }
                // The real cooling integrator can miss the ideal spiral by
                // millimetres. Re-intersect after the measured exit.
                if (!Attempt(arc))
                {
                    int attempts=0;
                    m.Terminal.Visit(PourRayTrack.Zero,a,b,0,(s,_)=>Attempt(s),()=>++attempts>64);
                    if (_hit==null) return false;
                }
                Publish();
                _stats.SweepWins++;
                return true;
            }
            sweep.Visit(m.Terminal,x,y,0,Hit,Stop);
        }
    }

    // For a pending path D cut at c, the free endpoint after heating is
    // spiral(theta)+D(s)-D(c). Clip each pair of segments against the
    // target ray. Only the measured pivot is used for the final intersection.
    private bool SweepFinish(Prefix node, VortexDefinition vortex)
    {
        var pool=_lane.Shared.Pool!;
        if (!WorthTrying(node.Depth,node.Cost,pool) || !_order.TerminalMaterialsSatisfied(node.Used)) return false;
        var tail=node.Tail;
        var path=tail?.Oriented;
        var cursor=tail?.Cursor ?? 0;
        var center=vortex.EntryCenter;
        var radius=node.Position.DistanceTo(center);
        if (RayGap(center)>radius+(path?.Length-cursor ?? 0)+.05f || radius<.2f) return false;
        var baseShift=path?.AtDistance(cursor) ?? default;
        var prior=node.Position;
        var tick=.19f;
        int trials=0;
        for (var theta=tick; theta<2*MathF.PI+tick; theta+=tick)
        {
            Check();
            if (!PredictArc(node.Position,vortex,theta,out var next,out _)) break;
            var change=next-prior;
            var rate=Point2.Cross(_axis,change);
            if (Math.Abs(rate)>.0001f)
            {
                int last=path?.Points.Count-1 ?? 0;
                for (int i=last; i>0 || path==null && i==0; --i)
                {
                    var arc=path?.ArcAt(i) ?? 0;
                    if (path!=null && arc<cursor+.015f) break;
                    var offset=prior-_target-baseShift+(path?.Points[i] ?? default);
                    var back=path!=null ? path.Points[i-1]-path.Points[i] : default;
                    var u=-Point2.Cross(_axis,offset)/rate;
                    var du=-Point2.Cross(_axis,back)/rate;
                    var lo=0f;
                    var hi=path==null ? 0 : Math.Min(1,(arc-cursor-.01f)/Math.Max(.00001f,arc-path.ArcAt(i-1)));
                    if (!ClipPositive(u,du,ref lo,ref hi) || !ClipPositive(1-u,-du,ref lo,ref hi) ||
                        !ClipPositive(Point2.Dot(_axis,offset+change*u),Point2.Dot(_axis,back+change*du),ref lo,ref hi))
                        continue;
                    var mid=(lo+hi)*.5f;
                    var radians=theta-tick+tick*Math.Clamp(u+du*mid,0,1);
                    if (radians<.04f || !PredictArc(node.Position,vortex,radians,out var predicted,out var travel)) continue;
                    var pivot=Bend(new Edge(node,null,0,predicted,vortex,0,travel,false),vortex);
                    if (pivot!=null)
                    {
                        if (Finish(pivot.Steps,pivot.Position,pivot.Angle)) { Publish(); return true; }
                        if (tail!=null && CloseTail(pivot,tail)) return true;
                    }
                    if (++trials>=3) return false;
                    break;
                }
            }
            prior=next;
        }
        return false;
    }
}
