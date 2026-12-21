using System;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // For a pending path D cut at c, the free endpoint after heating is
    // spiral(theta)+D(s)-D(c). Clip each pair of segments against the
    // target ray. Only the measured pivot is used for the final intersection.
    private void SweepFinish(Prefix node, VortexDefinition vortex)
    {
        var pool=_lane.Shared.Pool!;
        if (!WorthTrying(node.Depth,node.Cost,pool) || !_order.TerminalMaterialsSatisfied(node.Used)) return;
        var tail=node.Tail;
        var path=tail?.Material.Path.Full;
        var cursor=tail?.Cursor ?? 0;
        var center=vortex.EntryCenter;
        var radius=node.Position.DistanceTo(center);
        if (RayGap(center)>radius+(path?.Length-cursor ?? 0)+.05f || radius<.2f) return;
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
                        if (Finish(pivot.Steps,pivot.Position,pivot.Angle)) { Publish(); return; }
                        if (tail!=null && CloseTail(pivot,tail)) return;
                    }
                    if (++trials>=3) return;
                    break;
                }
            }
            prior=next;
        }
    }
}
