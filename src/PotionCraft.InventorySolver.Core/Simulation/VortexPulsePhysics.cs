using System;
using System.Collections.Concurrent;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Simulation;

// Rotationally invariant proposal kernel. Exact replay uses VortexFramePosition
// in map coordinates to preserve native rounding, including SignedAngle.
public static class VortexPulsePhysics
{
    public const float Cooling=.08f;
    public const float DefaultFrame=1f/60;
    public const float BellowsHeatPerDegree=.02f;
    private static readonly ConcurrentDictionary<(int Radius,int Q),Point2> Steps=new();
    public static Point2 Step(float radius,float q,float thetaPower=1,float spiralStep=1)
    {
        if (radius <= 0 || q <= 0 || Math.Abs(thetaPower) <= .000001f || spiralStep <= .000001f)
            return new Point2(radius, 0);
        var step=Math.Sign(thetaPower)*spiralStep;
        var phi=(float)Math.Pow(radius*2*Math.PI/step,1/thetaPower);
        var next=phi-q*Math.Sign(thetaPower)*Math.Sign(step);
        next=phi<0?Math.Min(0,next):Math.Max(0,next);
        var r=step/(2*(float)Math.PI)*(float)Math.Pow(next,thetaPower);
        var target=new Point2((float)Math.Cos(next-phi)*r,(float)Math.Sin(next-phi)*r);
        var delta=target-new Point2(radius,0);var distance=delta.Length;
        return distance<=q?target:new Point2(radius,0)+delta*(q/distance);
    }
    public static Point2 Lookup(float radius,float q)
    {
        var ri=(int)Math.Round(radius*1000);var qi=(int)Math.Round(q*100000);
        return Steps.GetOrAdd((ri,qi),key=>Step(key.Radius/1000f,key.Q/100000f));
    }
    public static float Heat(float bellowsDegrees)=>Math.Max(0,Math.Min(1,BellowsHeatPerDegree*bellowsDegrees));
    public static float Drive(float heat)=>2*heat-heat*heat;
}

public readonly struct VortexPulseResult
{
    public VortexPulseResult(TravelResult travel,Point2 position,float distance,bool teleported)
    {Travel=travel;Position=position;Distance=distance;Teleported=teleported;}
    public TravelResult Travel{get;}
    public Point2 Position{get;}
    public float Distance{get;}
    public bool Teleported{get;}
}
