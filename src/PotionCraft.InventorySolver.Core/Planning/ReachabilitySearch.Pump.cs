using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Given an entry and a desired exit on the same whirlpool, intersect
    // the forward spiral with rays through the inverse spiral. A pour can
    // connect two points on the same ray only in decreasing radius from
    // the base. Return actual angle controls, not points on the chords.
    internal static bool WaterJoint(Point2 from,Point2 to,Point2 center,Point2 origin,
        float radius,float k,Func<float,float,float,bool> emit,Func<bool> stop)
    {
        var initial=from-center;
        var finish=to-center;
        var r=initial.Length;
        var q=finish.Length;
        if (r<.15f || q<.15f || q>radius || k<=0 || from.DistanceTo(to)<.025f) return false;
        var limit=Math.Min((r-.13f)/k,2*MathF.PI);
        var last=Math.Min((radius-q)/k,2*MathF.PI);
        Point2 Forward(float a) => center-origin+
            initial.Rotate(-a*180f/MathF.PI)*(1-k*a/r);
        var samples=new List<(float u,Point2 point)>{(0,from-origin)};
        int n=Math.Max(1,(int)MathF.Ceiling(limit/.155f));
        for (int j=1;j<=n;j++)
        {
            var a=limit*j/n;
            samples.Add((a,Forward(a)));
        }
        int m=Math.Max(1,(int)MathF.Ceiling(last/.26f));
        for (int i=0;i<=m;i++)
        {
            if (stop()) return false;
            float b=last*i/m;
            if (i>0 && b<.03f) continue;
            var second=center-origin+InverseSpiral(finish,k,b);
            float length=second.Length;
            if (length<.05f) continue;
            var ray=second/length;
            var prior=Point2.Cross(ray,samples[0].point);
            for (int j=1;j<samples.Count;j++)
            {
                var cross=Point2.Cross(ray,samples[j].point);
                if (cross*prior<=0 && Math.Abs(cross-prior)>.00001f)
                {
                    float lo=samples[j-1].u,hi=samples[j].u;
                    for (int h=0;h<14;h++)
                    {
                        var mid=(lo+hi)*.5f;
                        if (Point2.Cross(ray,Forward(mid))*prior>0) lo=mid;
                        else hi=mid;
                    }
                    float a=(lo+hi)*.5f;
                    var p=Forward(a);
                    float draw=Point2.Dot(p,ray)-length;
                    if (a>.03f && draw>.02f && emit(a,draw,b)) return true;
                }
                prior=cross;
            }
        }
        return false;
    }

    private bool MatchPourArc(Prefix node,VortexDefinition v,Func<bool> stop)
    {
        if (node.Tail is not { } tail || _hasSwamp ||
            Math.Abs(TierRules.DeltaAngle(node.Angle,_world.BaseAngle))>.0001f ||
            !_order.TerminalMaterialsSatisfied(node.Used)) return false;
        var radius=v.ColliderRadius+_world.Physics.Radius-.045f;
        var path=tail.Oriented;
        var origin=_world.BasePosition;
        float k=_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
        int probes=0;
        bool hit=false;
        var lead=path.AtDistance(tail.Cursor);
        // Try the exact end and points beyond it that can be poured back.
        foreach (float extra in new[]{0f,.65f,1.75f})
        {
            var center=_target+_axis*extra+lead-v.EntryCenter;
            InsideDisk(path,center,radius-.018f,tail.Cursor+.035f,path.Length,t=>
            {
                if (stop() || probes>=6) return true;
                var exit=v.EntryCenter+center-path.AtDistance(t);
                bool Solve(float a,float draw,float b)
                {
                    if (stop() || probes>=6) return true;
                    if (!PredictArc(node.Position,v,a,out _,out var advance)) return false;
                    probes++;
                    _stats.PumpTests++;
                    var first=Bend(new Edge(node,null,0,default,v,0,advance,false),v);
                    if (first==null) return false;
                    var delta=origin-first.Position;
                    if (delta.Length<=draw) return false;
                    var pivot=Pull(first,first.Position+delta*(draw/delta.Length));
                    if (pivot==null) return false;
                    if (b>0)
                    {
                        if (_sim.TouchingVortex(pivot.Position,pivot.Angle,-.014f)!=v ||
                            !PredictArc(pivot.Position,v,b,out _,out var remain)) return false;
                        pivot=Bend(new Edge(pivot,null,0,default,v,0,remain,false),v);
                        if (pivot==null) return false;
                    }
                    if (pivot.Position.DistanceTo(exit)>.085f) return false;
                    if (!CloseTail(pivot,tail))
                    {
                        var end=AdvanceTail(new Edge(pivot,null,0,default,null,t,0,true));
                        if (end==null || !Finish(end.Steps,end.Position,end.Angle)) return false;
                        Publish();
                    }
                    _stats.PumpWins++;
                    hit=true;
                    return true;
                }
                return WaterJoint(node.Position,exit,v.EntryCenter,origin,radius,k,Solve,stop);
            });
            if (hit || stop() || probes>=6) break;
        }
        return hit;
    }
}
