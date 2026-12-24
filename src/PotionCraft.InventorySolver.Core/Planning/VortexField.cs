using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal enum VortexAccess { Unknown, Free, Adjust, DeadEnd }

// A local directed flow map. Heat rotates about EntryCenter, contact uses
// ColliderCenter and water points at the actual base, including on oil/wine.
// Repeated alternation is a graph closure; it has no operation-count limit.
internal sealed class VortexField
{
    private const int Half=12, Side=Half*2+1, Count=Side*Side;
    private readonly float _step,_radius;
    private readonly VortexDefinition _gate;
    private readonly VortexAccess[] _access=new VortexAccess[Count];
    private readonly bool[] _out=new bool[Count], _in=new bool[Count], _tele=new bool[Count];
    internal bool CanTeleport { get; }
    internal int FreeCells { get; }
    internal int ReachableCells { get; }
    internal float Resolution => _step;
    internal Point2 Centre(int i) => _gate.ColliderCenter+new Point2(i%Side-Half,i/Side-Half)*_step;
    private int Index(Point2 p)
    {
        var d=p-_gate.ColliderCenter;
        if (d.Length>_radius) return -1;
        int x=Half+(int)MathF.Round(d.X/_step), y=Half+(int)MathF.Round(d.Y/_step);
        return (uint)x<Side && (uint)y<Side ? x+Side*y : -1;
    }
    internal VortexAccess At(Point2 p) { int i=Index(p); return i>=0 ? _access[i] : VortexAccess.Unknown; }
    internal bool CanEnter(Point2 p) { int i=Index(p); return i>=0 && _in[i]; }
    internal bool CanLeave(Point2 p) { int i=Index(p); return i>=0 && _out[i]; }

    // Each raster element stands for an area, not an admissible stopping point.
    // Neighbouring cells coalesce into continuous scanline spans.
    private readonly (Point2 a,Point2 b)[] _strips=Array.Empty<(Point2,Point2)>();
    private IEnumerable<(Point2 a,Point2 b)> ExitStrips()
    {
        for(int i=0;i<Count;i++)
        {
            if(!_out[i]) continue;
            int first=i;
            while(i%Side<Side-1 && _out[i+1]) i++;
            var h=new Point2(_step*.5f,_step*.5f);
            yield return (Centre(first)-h,Centre(i)+h);
        }
    }

    // Invert the whole rotated suffix against continuous exit patches. The
    // exit is goal - R*(C(end)-C(s)); no constraint that simply stirring
    // the discarded prefix from the original entry would stay in the disk.
    // Stream every connected cursor interval. For a fast first proposal also
    // return the widest. Never bridge disconnected patches or cut across holes.
    internal bool TrySuffix(Polyline path,float cursor,float turn,Point2 goal,out float lo,out float hi,
        Action<float,float>? window=null)
    {
        lo=hi=0;
        if (_strips.Length==0 || cursor>=path.Length ||
            goal.DistanceTo(_gate.ColliderCenter)>_radius+path.Length-cursor) return false;
        static bool Clip(float p,float d,float min,float max,ref float a,ref float b)
        {
            if (Math.Abs(d)<1e-8f) return p>=min && p<=max;
            float u=(min-p)/d,v=(max-p)/d;
            a=Math.Max(a,Math.Min(u,v)); b=Math.Min(b,Math.Max(u,v));
            return a<=b;
        }
        var end=path.End;
        Point2 Exit(Point2 p) => goal-(turn==0 ? end-p : (end-p).Rotate(turn));
        var prev=Exit(path.AtDistance(cursor));
        float arc=cursor;
        float begin=-1,until=-1,wideLo=0,wideHi=0;
        void Commit()
        {
            if(begin<0 || until<=begin) return;
            window?.Invoke(begin,until);
            if (until-begin>wideHi-wideLo) {wideLo=begin;wideHi=until;}
        }
        for(int i=path.FirstAfter(cursor,true);i<path.Points.Count;i++)
        {
            var q=Exit(path.Points[i]);
            float len=path.ArcAt(i)-arc;
            var d=q-prev;
            var c=_gate.ColliderCenter;
            if (len>0 && Math.Min(prev.X,q.X)<=c.X+_radius && Math.Max(prev.X,q.X)>=c.X-_radius &&
                Math.Min(prev.Y,q.Y)<=c.Y+_radius && Math.Max(prev.Y,q.Y)>=c.Y-_radius &&
                ReachabilitySearch.CutRange(prev,q,c,c,_radius,0,out var first,out var last))
            {
                // A segment traverses scanlines monotonically. For horizontal
                // boundary segments use the strip containing the midpoint.
                bool backwards=d.Y<0 || d.Y==0 && d.X<0;
                for(int j=0;j<_strips.Length;j++)
                {
                    var (a,b)=_strips[backwards?_strips.Length-1-j:j];
                    if(d.Y==0 && prev.Y==b.Y && b.Y<_gate.ColliderCenter.Y+_radius) continue;
                    float u=first,v=last;
                    if (Clip(prev.Y,d.Y,a.Y,b.Y,ref u,ref v) &&
                        Clip(prev.X,d.X,a.X,b.X,ref u,ref v) && v>u)
                    {
                        float left=arc+len*u, right=arc+len*v;
                        if (left>until) { Commit(); begin=left; }
                        until=Math.Max(until,right);
                    }
                }
            }
            prev=q; arc=path.ArcAt(i);
        }
        Commit();
        lo=wideLo; hi=wideHi;
        return hi>lo;
    }

    internal IEnumerable<(Point2 point,bool enter,bool leave,bool teleport)> Patches()
    {
        for (int i=0;i<Count;i++)
            if (_in[i] || _out[i] || _tele[i])
                yield return (Centre(i),_in[i],_out[i],_tele[i]);
    }

    internal VortexField(WorldSnapshot world,VortexDefinition gate)
    {
        _gate=gate;
        _radius=Math.Max(.001f,gate.ColliderRadius+world.Physics.Radius);
        _step=_radius/Half;
        var edges=new List<int>[Count];
        var back=new List<int>[Count];
        var open=new bool[Count];
        var shapes=new List<ZoneShape>();
        var margin=world.Physics.Radius+world.Physics.Offset.Length+world.Physics.Clearance;
        world.SpatialIndex.Query(gate.ColliderBounds.Expand(_radius+margin+world.Physics.BoxSkin),shapes,new HashSet<int>());
        for(int i=0;i<Count;i++)
        {
            edges[i]=new List<int>(); back[i]=new List<int>();
            var p=Centre(i);
            if (Index(p)<0 || !world.Map.Bounds.Contains(p)) continue;
            open[i]=true;
            foreach(var shape in shapes)
            {
                if (shape.Kind==ZoneKind.Heal || shape.Kind==ZoneKind.Swamp) continue;
                if (!shape.IntersectsCircle(p,margin+(shape.Shape==1 && shape.Radius==0?world.Physics.BoxSkin:0))) continue;
                open[i]=false;
                if (shape.Kind==ZoneKind.Excluded || shape.Kind==ZoneKind.ForcefieldEdge)
                    _access[i]=VortexAccess.DeadEnd;
            }
        }
        var setting=world.Physics.Vortex;
        var pitch=setting.SpiralStep/(2*MathF.PI);
        if (pitch<=0 || setting.SpiralThetaPower!=1 || setting.MovementSpeed<=0) return;

        void Edge(int a,int b)
        {
            if (a==b || edges[a].Contains(b)) return;
            edges[a].Add(b); back[b].Add(a);
        }
        var centres=new List<int>();
        for (int i=0;i<Count;i++)
        {
            if (!open[i]) continue;
            var p=Centre(i);
            var arm=p-gate.EntryCenter;
            var r=arm.Length;
            var water=world.BasePosition-p;
            float len=water.Length;
            if (len>1e-6f)
            {
                var unit=water/len;
                for(float d=_step*.35f;d<=Math.Min(len,2*_radius);d+=_step*.35f)
                {
                    int j=Index(p+unit*d);
                    if (j<0 || !open[j]) break;
                    if (Centre(j).DistanceTo(world.BasePosition)<len) Edge(i,j);
                }
            }
            if (r<=_step*.75f) { centres.Add(i); continue; }
            // Keep heat-only edges strictly inward. A cycle necessarily uses water.
            float dt=_step*.35f/(r+pitch);
            for (float a=dt;a<=r/pitch;a+=dt)
            {
                float b=r-a*pitch;
                var q=gate.EntryCenter+arm.Rotate(-a*180/MathF.PI)*(b/r);
                int j=Index(q);
                if(j<0 || !open[j]) break;
                if(Centre(j).DistanceTo(gate.EntryCenter)<r-1e-5f) Edge(i,j);
                if(b<_step*.65f) { centres.Add(i); break; }
                if(a>2*MathF.PI) break; // longer arcs compose through inward cells
            }
        }
        static void Flood(List<int>[] graph,IEnumerable<int> from,bool[] mark)
        {
            var queue=new Queue<int>();
            foreach(int i in from) if(!mark[i]) { queue.Enqueue(i); mark[i]=true; }
            while(queue.Count!=0)
                foreach(var j in graph[queue.Dequeue()])
                    if(!mark[j]) { queue.Enqueue(j); mark[j]=true; }
        }
        Flood(back,centres,_tele);

        // Find the largest mutually reachable component. Do not fill across
        // walls or conflate an entrance with an exit or a one-way flight.
        var seen=new bool[Count];
        var order=new List<int>();
        void Visit(int i)
        {
            if(seen[i]) return;
            seen[i]=true;
            foreach(int j in edges[i]) Visit(j);
            order.Add(i);
        }
        for (int i=0;i<Count;i++) if(open[i]) Visit(i);
        Array.Clear(seen,0,Count);
        var core=new List<int>();
        for(int k=order.Count-1;k>=0;k--)
        {
            int root=order[k];
            if(seen[root]) continue;
            var part=new List<int>{root};
            seen[root]=true;
            for(int m=0;m<part.Count;m++)
                foreach(int j in back[part[m]])
                    if(!seen[j]) { seen[j]=true; part.Add(j); }
            if(part.Count>core.Count) core=part;
        }
        if(core.Count>1)
        {
            Flood(back,core,_in);
            Flood(edges,core,_out);
            FreeCells=core.Count;
            CanTeleport=_tele[core[0]];
            _strips=new List<(Point2,Point2)>(ExitStrips()).ToArray();
        }
        for(int i=0;i<Count;i++)
        {
            if(!open[i]) continue;
            if(_out[i]) ReachableCells++;
            _access[i]=_in[i] && _out[i] ? VortexAccess.Free :
                _in[i] || _tele[i] || edges[i].Count>0 ? VortexAccess.Adjust : VortexAccess.Unknown;
        }
    }
}
