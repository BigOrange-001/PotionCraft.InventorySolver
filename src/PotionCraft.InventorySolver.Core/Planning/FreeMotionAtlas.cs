using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Only geometry / physics from a single immutable WorldSnapshot. No stock, goals,
// controllers or action sequences. The raster is for ranking, never exclusion.
internal sealed class FreeMotionAtlas
{
    private readonly WorldSnapshot _world;
    internal readonly MapObstacleGrid Grid;
    private readonly float[] _length;
    private readonly Dictionary<VortexDefinition,VortexField> _vortex = new();
    internal readonly Point2 Origin;

    internal FreeMotionAtlas(WorldSnapshot world)
    {
        _world = world;
        Origin = world.BasePosition;
        Grid = ObstaclePotentialCache.GetOrBuildGrid(world, broadClearance:true);
        _length = new float[Grid.CellCount];
        for (int i=0; i<_length.Length; i++)
            _length[i] = Trace(Centre(i), null);
        foreach (var v in world.Map.Vortexes)
            if (!_vortex.ContainsKey(v)) _vortex.Add(v,new VortexField(world,v));
    }

    internal VortexField Field(VortexDefinition v) => _vortex[v];
    internal Point2 Centre(int i) => Grid.Centre(i%Grid.Width,i/Grid.Width);
    internal int Cell(Point2 p)
    {
        int x=(int)Math.Floor((p.X-Grid.Bounds.MinX)/Grid.CellSize);
        int y=(int)Math.Floor((p.Y-Grid.Bounds.MinY)/Grid.CellSize);
        return (uint)x < Grid.Width && (uint)y < Grid.Height ? x+y*Grid.Width : -1;
    }
    internal float Range(int cell) => _length[cell];

    // Ray/grid intersection, without snapping successive pours to cell centres.
    // The broad obstacle mask is intentionally conservative around bone walls.
    // Call once per source, keeping the same direction until the first obstruction.
    internal float Trace(Point2 p, Action<int>? visit)
    {
        int i=Cell(p);
        if (i<0 || Grid.Costs[i]>1) return 0;
        var v=Origin-p;
        float length=v.Length;
        if (length<1e-6f) return 0;
        int w=Grid.Width, x=i%w, y=i/w;
        int dx=Math.Sign(v.X),dy=Math.Sign(v.Y);
        float cell=Grid.CellSize;
        float stepX=dx==0 ? float.PositiveInfinity : cell/Math.Abs(v.X);
        float stepY=dy==0 ? float.PositiveInfinity : cell/Math.Abs(v.Y);
        float tx=dx==0 ? float.PositiveInfinity : (Grid.Bounds.MinX+(x+(dx>0?1:0))*cell-p.X)/v.X;
        float ty=dy==0 ? float.PositiveInfinity : (Grid.Bounds.MinY+(y+(dy>0?1:0))*cell-p.Y)/v.Y;
        while (true)
        {
            float t=Math.Min(tx,ty);
            if (t>=1) return length;
            if (tx==t) { x+=dx; tx+=stepX; }
            if (ty==t) { y+=dy; ty+=stepY; }
            i=x+w*y;
            if ((uint)x>=w || (uint)y>=Grid.Height || Grid.Costs[i]>1)
                return length*Math.Max(0,t);
            visit?.Invoke(i);
        }
    }

    // A base-centred fan for fast potential propagation. One transit node
    // per crossed cell on a ray. Travelling down a ray is free, but switching
    // rays at a rounded intermediate point is impossible. Memory is linear
    // in the area instead of storing every pair of collinear cells.
    internal sealed class Rays
    {
        internal readonly int[] Head, Cell, Sibling, Inward, Outward;
        internal Rays(int[] head, List<int> cell, List<int> sibling, List<int> inward, List<int> outward)
        {
            Head=head; Cell=cell.ToArray(); Sibling=sibling.ToArray();
            Inward=inward.ToArray(); Outward=outward.ToArray();
        }
    }
    private readonly object _lock=new();
    private volatile Rays? _rays;
    internal Rays? WaterEdges(Func<bool> stop)
    {
        if (stop()) return null;
        if (_rays!=null) return _rays;
        lock (_lock)
        {
            if (_rays!=null) return _rays;
            var grid=Grid;
            int n=grid.CellCount;
            var head=new int[n];
            Array.Fill(head,-1);
            var cell=new List<int>();
            var sibling=new List<int>();
            var inward=new List<int>();
            var outward=new List<int>();
            int home=Cell(Origin);
            if (home<0) return null;
            int w=grid.Width;
            int x0=home%w,y0=home/w;
            var lower=(Origin-new Point2(grid.Bounds.MinX,grid.Bounds.MinY))/grid.CellSize;
            float rx=Math.Max(lower.X,w-lower.X), ry=Math.Max(lower.Y,grid.Height-lower.Y);
            int rays=(int)Math.Ceiling(2*Math.PI*Math.Sqrt(rx*rx+ry*ry));
            for(int k=0;k<rays;k++)
            {
                if ((k&31)==0 && stop()) return null;
                double angle=2*Math.PI*k/rays;
                double dx=Math.Cos(angle),dy=Math.Sin(angle);
                int ix=Math.Sign(dx),iy=Math.Sign(dy);
                double sx=1/Math.Abs(dx),sy=1/Math.Abs(dy);
                double tx=dx==0?double.PositiveInfinity:(x0+(ix>0?1:0)-lower.X)/dx;
                double ty=dy==0?double.PositiveInfinity:(y0+(iy>0?1:0)-lower.Y)/dy;
                int x=x0,y=y0, prev=-1;
                while ((uint)x<w && (uint)y<grid.Height)
                {
                    int i=x+w*y;
                    if (grid.Costs[i]>1) prev=-1;
                    else
                    {
                        int id=cell.Count;
                        if (id>=1500000) return null;
                        cell.Add(i); sibling.Add(head[i]); head[i]=id;
                        inward.Add(prev); outward.Add(-1);
                        if (prev>=0) outward[prev]=id;
                        prev=id;
                    }
                    double t=Math.Min(tx,ty);
                    if (tx==t) { x+=ix; tx+=sx; }
                    if (ty==t) { y+=iy; ty+=sy; }
                }
            }
            if(stop()) return null;
            return _rays=new Rays(head,cell,sibling,inward,outward);
        }
    }

    // Continuous pull range including the rotation of the paid suffix.
    internal Point2 Pour(Point2 at,float heading,float distance,out float spin)
    {
        var delta=Origin-at;
        float radius=delta.Length;
        float d=Math.Clamp(distance,0,Trace(at,null));
        var to=radius>0 ? at+delta*(d/radius) : at;
        spin=BrewingSimulator.PourRotation(at,to,Origin,heading,_world.BaseAngle,_world.PourDegreesPerUnit);
        return to;
    }

    // Analytic projection onto a target or a gate on the inward ray.
    internal Point2 Closest(Point2 p,Point2 aim)
    {
        var delta=Origin-p;
        float radius=delta.Length;
        if (radius<1e-5f) return p;
        var unit=delta/radius;
        return p+unit*Math.Clamp(Point2.Dot(aim-p,unit),0,Trace(p,null));
    }

    // In a fixed frame each prefix point A gives a possible displacement
    // reduction f*(A-origin), 0<=f<=1. A segment sweeps a filled triangle.
    // Invert its barycentric coordinates instead of sampling pour positions.
    internal static bool TryDraw(Polyline path,Point2 start,Point2 origin,float end,
        Point2 goal,out float cursor,out float distance)
    {
        cursor=distance=0;
        var delta=start+path.AtDistance(end)-goal;
        var offset=start-origin;
        if (delta.Length<1e-5f) return false;
        float best=-1;
        for(int i=1;i<path.Points.Count;i++)
        {
            float lo=path.ArcAt(i-1), hi=Math.Min(end,path.ArcAt(i));
            if (lo>=end) break;
            var a=offset+path.Points[i-1];
            var b=offset+(hi==end ? path.AtDistance(end) : path.Points[i]);
            float det=Point2.Cross(a,b);
            if (Math.Abs(det)<1e-7f) continue; // radial strokes use the ordinary endpoint pull
            float u=Point2.Cross(delta,b)/det, v=Point2.Cross(a,delta)/det;
            float f=u+v;
            if (u<0 || v<0 || f<1e-6f || f>1) continue;
            float slack=Math.Min(1-f,Math.Min(u,v));
            if (slack<=best) continue;
            cursor=lo+(hi-lo)*v/f;
            best=slack;
        }
        distance=delta.Length;
        return best>=0;
    }

    // Exact support in an arbitrary direction of the fixed-heading, unobstructed
    // envelope at cursor s: C(s)+conv({start} U {origin-C(t) : 0<=t<=s}).
    // The prefix may end inside an edge. Never use it as a collision certificate.
    internal static float Support(Polyline path,Point2 start,Point2 origin,float s,Point2 direction,out Point2 point)
    {
        var end=path.AtDistance(s);
        point=Point2.Dot(start+end-origin,direction)>0 ? start+end : origin;
        float best=Point2.Dot(point,direction);
        for(int i=0;i<path.Points.Count && path.ArcAt(i)<s;i++)
        {
            var q=origin+end-path.Points[i];
            float gain=Point2.Dot(q,direction);
            if (gain>best) { best=gain; point=q; }
        }
        return best;
    }
}
