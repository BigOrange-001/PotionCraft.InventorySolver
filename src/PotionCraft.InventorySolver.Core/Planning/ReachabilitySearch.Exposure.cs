using System;
using System.Collections.Generic;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Score the entire trajectory even when its first crossing would
    // already be fatal. A negative value is a health deficit, never a
    // legal state. This grid only ranks proposals and is local to a query.
    internal sealed class Exposure
    {
        private const int Scale=16;
        private readonly WorldSnapshot _world;
        private readonly int _width,_height;
        private readonly Point2 _origin;
        private readonly int[] _cells;
        private readonly object _gate=new();
        private readonly List<ZoneShape> _parts=new();
        private readonly HashSet<int> _seen=new();

        internal Exposure(WorldSnapshot world)
        {
            _world=world;
            var b=world.Map.Bounds;
            _origin=new Point2(b.MinX,b.MinY);
            _width=Math.Clamp((int)MathF.Ceiling((b.MaxX-b.MinX)*Scale)+2,2,4096);
            _height=Math.Clamp((int)MathF.Ceiling((b.MaxY-b.MinY)*Scale)+2,2,4096);
            _cells=new int[_width*_height];
        }

        private float Rate(int x,int y)
        {
            if ((uint)x>=_width || (uint)y>=_height) return -1;
            int key=x+y*_width;
            int value=Volatile.Read(ref _cells[key]);
            if (value!=0) return (value-65536)/16384f;
            lock (_gate)
            {
                var physics=_world.Physics;
                var p=_origin+new Point2(x/(float)Scale,y/(float)Scale);
                _world.SpatialIndex.Query(Bounds2.Segment(p,p).Expand(physics.Radius+physics.BoxSkin),_parts,_seen);
                bool hard=false,strong=false,weak=false,heal=false;
                foreach (var z in _parts)
                {
                    if (!z.IntersectsCircle(p,physics.Radius+(z.Shape==1 && z.Radius==0 ? physics.BoxSkin : 0))) continue;
                    switch (z.Kind)
                    {
                        case ZoneKind.Excluded: case ZoneKind.ForcefieldEdge: hard=true; break;
                        case ZoneKind.Strong: strong=true; break;
                        case ZoneKind.Weak: weak=true; break;
                        case ZoneKind.Heal: heal=true; break;
                    }
                }
                float rate=hard ? -2 : (heal ? physics.Heal : 0)+
                    (strong ? physics.Strong : weak ? physics.Weak : heal ? 0 : physics.Regeneration);
                value=65536+(int)MathF.Round(Math.Clamp(rate,-3,3)*16384);
                Volatile.Write(ref _cells[key],value);
                return (value-65536)/16384f;
            }
        }

        internal float At(Point2 p)
        {
            var v=(p-_origin)*Scale;
            int x=(int)MathF.Floor(v.X),y=(int)MathF.Floor(v.Y);
            float a=v.X-x,b=v.Y-y;
            return (Rate(x,y)*(1-a)+Rate(x+1,y)*a)*(1-b)+
                (Rate(x,y+1)*(1-a)+Rate(x+1,y+1)*a)*b;
        }

        // Invert the regeneration cap as well as damage. A large healing
        // zone near the beginning cannot pay for a later crossing that
        // would require more than a full bottle at the edge of that zone.
        internal float Demand(Point2 from,Polyline path,float length,float required,float reserve)
        {
            var end=from+path.AtDistance(length);
            float arc=length;
            for (int i=path.Points.Count-2;i>=0;i--)
            {
                float t=path.ArcAt(i);
                if (i!=0 && arc-t<.13f) continue;
                var start=from+path.Points[i];
                float distance=arc-t;
                int n=Math.Max(1,(int)MathF.Ceiling(distance/.19f));
                var stride=(start-end)/n;
                for (int j=0;j<n;j++)
                {
                    required=Math.Max(reserve,required-At(end+stride*(j+.5f))*(distance/n));
                    if (required>1.032f) return required;
                }
                arc=t;
                end=start;
            }
            return required;
        }

        internal void Line(Point2 a,Point2 b,float length,ref float hp,ref float worst)
        {
            int count=Math.Max(1,(int)MathF.Ceiling(length/.14f));
            var stride=(b-a)/count;
            for (int j=0;j<count;j++)
            {
                hp=Math.Min(1,hp+At(a+stride*(j+.5f))*(length/count));
                worst=Math.Min(worst,hp);
            }
        }

        internal void Accumulate(Point2 from,Polyline path,float arc,ref float hp,ref float worst,float start=0)
        {
            float previous=start;
            if (start>=arc) return;
            var a=from+path.AtDistance(start);
            for (int i=1;i<path.Points.Count;i++)
            {
                if (path.ArcAt(i)<=start) continue;
                var end=path.ArcAt(i)>=arc;
                var t=end ? arc : path.ArcAt(i);
                if (!end && t-previous<.089f) continue;
                var b=from+(end ? path.AtDistance(arc) : path.Points[i]);
                Line(a,b,t-previous,ref hp,ref worst);
                if (end) break;
                previous=t;
                a=b;
            }
        }
    }
}
