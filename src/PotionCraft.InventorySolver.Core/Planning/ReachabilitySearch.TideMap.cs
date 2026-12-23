using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // This field orders probes only. It never decides that a real move is safe.
    // A fine bit of obstacle occupancy and a coarse vortex index are shared by
    // workers of this request. Keep the exact disk test independent of the grid.
    internal sealed class TideMap
    {
        private readonly Point2 _origin;
        private readonly int _w,_h,_stride;
        private readonly float _scale,_radius;
        private readonly byte[] _wall;
        private readonly int[] _gate;
        private readonly MapGeometry _map;

        internal TideMap(WorldSnapshot world,Action check)
        {
            _map=world.Map;
            var bounds=_map.Bounds;
            _origin=new Point2(bounds.MinX,bounds.MinY);
            float width=bounds.MaxX-bounds.MinX,height=bounds.MaxY-bounds.MinY;
            _scale=Math.Min(32,4094/Math.Max(1,Math.Max(width,height)));
            _w=(int)MathF.Ceiling(width*_scale)+2;
            _h=(int)MathF.Ceiling(height*_scale)+2;
            _wall=new byte[_w*_h];
            _stride=(_w+7)/8;
            _gate=new int[_stride*((_h+7)/8)];
            _radius=world.Physics.Radius;
            int n=0;
            foreach (var shape in _map.Zones)
            {
                if ((n++&63)==0) check();
                if (shape.Kind!=ZoneKind.Strong && shape.Kind!=ZoneKind.Excluded &&
                    shape.Kind!=ZoneKind.ForcefieldEdge) continue;
                var radius=_radius+(shape.Shape==1 && shape.Radius==0 ? world.Physics.BoxSkin : 0);
                var b=shape.Bounds.Expand(radius);
                int x0=Math.Max(0,(int)((b.MinX-_origin.X)*_scale));
                int y0=Math.Max(0,(int)((b.MinY-_origin.Y)*_scale));
                int x1=Math.Min(_w-1,(int)((b.MaxX-_origin.X)*_scale)+1);
                int y1=Math.Min(_h-1,(int)((b.MaxY-_origin.Y)*_scale)+1);
                byte type=shape.Kind==ZoneKind.Strong ? (byte)1 : (byte)2;
                for(int y=y0;y<=y1;y++)
                {
                    if ((y&63)==0) check();
                    for(int x=x0;x<=x1;x++)
                    {
                        int at=x+y*_w;
                        if (_wall[at]<type && shape.IntersectsCircle(_origin+new Point2(x/_scale,y/_scale),radius))
                            _wall[at]=type;
                    }
                }
            }
            for(int i=0;i<_map.Vortexes.Count;i++)
            {
                var v=_map.Vortexes[i];
                var center=(v.ColliderCenter-_origin)*_scale;
                float r=(v.ColliderRadius+_radius+.1f)*_scale+1;
                for(int y=Math.Max(0,(int)(center.Y-r)>>3);y<=Math.Min((_h-1)>>3,(int)(center.Y+r)>>3);y++)
                for(int x=Math.Max(0,(int)(center.X-r)>>3);x<=Math.Min((_w-1)>>3,(int)(center.X+r)>>3);x++)
                {
                    int j=x+y*_stride;
                    _gate[j]=_gate[j]==0 ? i+1 : -1;
                }
            }
        }

        internal int Zone(Point2 p)
        {
            int x=(int)((p.X-_origin.X)*_scale+.5f),y=(int)((p.Y-_origin.Y)*_scale+.5f);
            return (uint)x>=(uint)_w || (uint)y>=(uint)_h ? 2 : _wall[x+y*_w];
        }

        internal VortexDefinition? Gate(Point2 p) => Gate(p,out _);

        // Report a nearby disk as well as an actual hit. A short chord
        // can enter and leave a disk with both endpoints outside.
        internal VortexDefinition? Gate(Point2 p,out VortexDefinition? near)
        {
            near=null;
            int x=(int)((p.X-_origin.X)*_scale),y=(int)((p.Y-_origin.Y)*_scale);
            if ((uint)x>=(uint)_w || (uint)y>=(uint)_h) return null;
            var i=_gate[(x>>3)+(y>>3)*_stride];
            if (i==0) return null;
            var v=i<0 ? _map.ClosestVortex(p,_radius+.1f) : _map.Vortexes[i-1];
            if(v==null)return null;
            float gap=p.DistanceTo(v.ColliderCenter)-(v.ColliderRadius+_radius);
            if(gap<=.1f)near=v;
            return gap<=0 ? v : null;
        }
    }

    // The two directions tangent to the contact circle bound an interval
    // of useful salt doses. Intersect with integral grains, then recheck
    // the actual rotated point (roundoff at a tangent is not admission).
    internal static bool ContactDoses(Point2 arm,Point2 center,float radius,float degrees,
        int max,out int first,out int last)
    {
        first=last=0;
        var r=arm.Length;
        var c=center.Length;
        if (max<=0 || radius<=0 || r<.0001f || c<.0001f || Math.Abs(degrees)<.00001f ||
            Math.Abs(r-c)>radius) return false;
        float a=MathF.Atan2(Point2.Cross(arm,center),Point2.Dot(arm,center))*Math.Sign(degrees);
        float half=MathF.Acos(Math.Clamp((r*r+c*c-radius*radius)/(2*r*c),-1,1));
        float step=Math.Abs(degrees)*(MathF.PI/180);
        if (a+half<0) a+=2*MathF.PI;
        first=Math.Max(1,(int)MathF.Ceiling((a-half)/step-.0001f));
        last=Math.Min(max,(int)MathF.Floor((a+half)/step+.0001f));
        while(first<=last && arm.Rotate(first*degrees).DistanceTo(center)>radius) first++;
        while(last>=first && arm.Rotate(last*degrees).DistanceTo(center)>radius) last--;
        return last>=first;
    }
}
