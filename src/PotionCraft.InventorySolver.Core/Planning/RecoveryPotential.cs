using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Reverse search between regeneration points. Cross a strip of bones only
// when one full bottle can reach the next clear cell. Proposal heuristic only.
public sealed class RecoveryPotential
{
    readonly MapObstacleGrid grid;
    readonly float[] dist;
    readonly int[] next;
    readonly float crossing;
    readonly int width;
    readonly Point2 goal;
    public RecoveryPotential(WorldSnapshot w,Point2 goal,float floor,Func<bool> stop)
    {
        this.goal=goal;
        grid=MapObstacleGrid.ForWorld(w);
        width=grid.Width;
        dist=new float[grid.CellCount];
        next=new int[dist.Length];
        Array.Fill(dist,float.PositiveInfinity);
        Array.Fill(next,-1);
        crossing=Math.Min(6,(1-floor)/Math.Max(.01f,Math.Abs(w.Physics.Strong)));
        var queue=new RadixDistanceQueue();
        void Relax(int i,int to,float d)
        {
            if(d>=dist[i])return;
            dist[i]=d;next[i]=to;queue.Push(i,d);
        }
        var gates=new Dictionary<int,List<int>>();
        foreach(var g in w.Map.Vortexes)
        {
            var exit=Cell(g.ExitCenter);
            if (exit<0) continue;
            var entries=new List<int>();
            ForCircle(g.ColliderCenter,g.ColliderRadius+w.Physics.Radius-.1f,entries.Add);
            ForCircle(g.ExitCenter,grid.CellSize*1.45f,i=>gates[i]=entries);
        }
        ForCircle(goal,.6f,i=>Relax(i,-1,Point(i).DistanceTo(goal)));
        int count=0;
        while(queue.TryPop(out var at,out var d))
        {
            if((count++&1023)==0 && stop()) break;
            if(d>dist[at])continue;
            if(gates.TryGetValue(at,out var nearby))
                foreach(var g in nearby) Relax(g,at,d+.3f);
            int x=at%width,y=at/width;
            var p=Point(at);
            for(int dx=-1;dx<=1;dx++)
            for(int dy=-1;dy<=1;dy++)
            {
                if(dx==0 && dy==0)continue;
                float hop=grid.CellSize*(dx*dy==0?1:1.41421356f);
                for(int k=1;(k-1)*hop<crossing-.03f;k++)
                {
                    int xx=x+k*dx,yy=y+k*dy;
                    if((uint)xx>=width || (uint)yy>=grid.Height)break;
                    var i=xx+yy*width;
                    if(float.IsInfinity(grid.Costs[i])) break;
                    if(grid.Costs[i]>1) continue;
                    if(dist[i]<=d)break;
                    var radial=Point(i)-w.BasePosition;
                    var delta=Point(i)-p;
                    float arc=k*hop;
                    float lateral=Math.Abs(Point2.Cross(radial,delta))/Math.Max(.001f,radial.Length);
                    float paid=Point2.Dot(radial,delta)>0?.18f*arc+.82f*lateral:arc;
                    float ratio=(k-1)*hop/crossing;
                    Relax(i,at,d+paid+ratio*ratio*1.5f);
                    break;
                }
            }
        }
    }
    int Cell(Point2 p)
    {
        int x=(int)Math.Floor((p.X-grid.Bounds.MinX)/grid.CellSize);
        int y=(int)Math.Floor((p.Y-grid.Bounds.MinY)/grid.CellSize);
        return (uint)x<width && (uint)y<grid.Height?x+y*width:-1;
    }
    Point2 Point(int i)=>grid.Centre(i%width,i/width);
    void ForCircle(Point2 p,float r,Action<int> emit)
    {
        int i=Cell(p);
        if(i<0)return;
        int size=(int)Math.Ceiling(r/grid.CellSize);
        for(int dy=-size;dy<=size;dy++)
        for(int dx=-size;dx<=size;dx++)
        {
            var at=i+dx+width*dy;
            if((uint)at<dist.Length && grid.Costs[at]<=1 && Point(at).DistanceTo(p)<=r)emit(at);
        }
    }
    int Closest(Point2 p,float health,out float gap)
    {
        int at=Cell(p);
        gap=float.PositiveInfinity;
        if(at<0)return -1;
        if(float.IsFinite(dist[at])) {gap=dist[at];return at;}
        int best=-1;
        for(int k=1;k*grid.CellSize<=crossing+.2f;k++)
        {
            for(int j=0;j<8;j++)
            {
                int dx=j==0||j==4?0:j<4?k:-k;
                int dy=j==2||j==6?0:j>2&&j<6?k:-k;
                int i=at+dx+width*dy;
                if((uint)i>=dist.Length || !float.IsFinite(dist[i]))continue;
                var d=p.DistanceTo(Point(i));
                var score=dist[i]+d+Math.Max(0,d-health*crossing)*8;
                if(score<gap) {best=i;gap=score;}
            }
        }
        return best;
    }
    public float Distance(Point2 p,float health)
    {
        Closest(p,health,out var d);
        return d;
    }

    // Sweep the radial corridor with a translated suffix. Use the grid only
    // to suggest an interval. A failed or inaccurate estimate cannot reject
    // a branch. Actual rotation, health and arc length come from simulation.
    internal float SuggestedPull(Point2 from,Point2 home,float hp,Point2 suffix)
    {
        var axis=home-from;
        float length=axis.Length;
        if(length<grid.CellSize) return 0;
        var u=axis/length;
        float budget=crossing*hp,step=grid.CellSize;
        float best=float.PositiveInfinity,pull=0;
        for(float d=step;d<length;d+=step)
        {
            var at=from+u*d;
            int i=Cell(at);
            if(i<0 || float.IsInfinity(grid.Costs[i])) break;
            if(grid.Costs[i]>1)
            {
                budget-=step;
                if(budget<0)break;
            }
            else budget=crossing;
            int tip=Cell(at+suffix);
            if(tip<0 || !float.IsFinite(dist[tip])) continue;
            float score=dist[tip]+.025f*d+Math.Max(0,1-budget);
            if(score<best){best=score;pull=d;}
        }
        return pull;
    }
    public Point2 Aim(Point2 p,float health,float distance)
    {
        int i=Closest(p,health,out _);
        if(i<0)return goal;
        while(next[i]>=0 && distance>0)
        {
            float step=Point(i).DistanceTo(Point(next[i]));
            if(step>crossing+1)break;
            distance-=step;i=next[i];
        }
        return Point(i);
    }
}
