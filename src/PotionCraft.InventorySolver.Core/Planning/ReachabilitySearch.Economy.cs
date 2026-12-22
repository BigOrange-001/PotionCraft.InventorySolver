using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A reverse cost estimate in units of gold. Walking directions are priced
    // by the convex envelope of *available* ingredient displacements. Radial
    // pulls, free vortex arcs and exits are directed edges. They affect queue
    // order only: this grid proves neither feasibility nor a price bound.
    internal sealed class EconomyField
    {
        private readonly float[] _gold;
        private readonly int[]? _successor;
        private readonly int _width, _height;
        private readonly Point2 _corner;
        private readonly float _scale;

        internal EconomyField(ReachabilitySearch query,bool terrain=false)
        {
            var map=query._world.Map;
            var bounds=map.Bounds;
            var span=new Point2(bounds.MaxX-bounds.MinX,bounds.MaxY-bounds.MinY);
            _corner=new Point2(bounds.MinX,bounds.MinY);
            _scale=Math.Min(2f,320f/Math.Max(1,Math.Max(span.X,span.Y)));
            _width=(int)MathF.Ceiling(span.X*_scale)+1;
            _height=(int)MathF.Ceiling(span.Y*_scale)+1;
            _gold=new float[_width*_height];
            Array.Fill(_gold,float.PositiveInfinity);
            var penalty=Array.Empty<float>();
            if (terrain)
            {
                _successor=new int[_gold.Length];
                Array.Fill(_successor,-1);
                var grid=MapObstacleGrid.ForWorld(query._world);
                penalty=new float[_gold.Length];
                for (int i=0;i<penalty.Length;i++)
                {
                    if ((i&4095)==0) query.Check();
                    var center=Center(i);
                    int x=Math.Clamp((int)((center.X-grid.Bounds.MinX)/grid.CellSize),0,grid.Width-1);
                    int y=Math.Clamp((int)((center.Y-grid.Bounds.MinY)/grid.CellSize),0,grid.Height-1);
                    var weight=grid.Costs[x+y*grid.Width];
                    penalty[i]=float.IsFinite(weight) ? .21f*(weight-1) : 80;
                }
            }
            int Index(Point2 p)
            {
                var q=(p-_corner)*_scale;
                var x=(int)MathF.Round(q.X);
                var y=(int)MathF.Round(q.Y);
                return x<0 || y<0 || x>=_width || y>=_height ? -1 : x+y*_width;
            }
            Point2 Center(int i) => _corner+new Point2(i%_width,i/_width)/_scale;

            var normals=new Point2[32];
            for (int i=0;i<normals.Length;i++)
            {
                query.Check();
                var axis=new Point2(1,0).Rotate(i*360f/normals.Length);
                float reach=.13f;
                foreach (var m in query._materials)
                {
                    var path=m.Path.Full;
                    var price=(float)Math.Max(.1,m.Price);
                    for (int j=1;j<path.Points.Count;j++)
                        reach=Math.Max(reach,Point2.Dot(axis,path.Points[j])/price);
                }
                normals[i]=axis/reach;
            }
            float Price(Point2 delta)
            {
                float cost=0;
                foreach (var n in normals) cost=Math.Max(cost,Point2.Dot(n,delta));
                return cost;
            }
            var directions=new List<(int x,int y,float cost)>();
            for (int y=-2;y<=2;y++)
            for (int x=-2;x<=2;x++)
            {
                if (x%2==0 && y%2==0) continue;
                directions.Add((x,y,Price(new Point2(-x,-y)/_scale)));
            }
            var jumps=new Dictionary<int,List<(int from,float cost)>>();
            void Link(int from,int to,float cost)
            {
                if (from<0 || to<0 || from==to) return;
                if (!jumps.TryGetValue(to,out var list)) jumps[to]=list=new List<(int,float)>();
                list.Add((from,cost));
            }
            if (query._request.AllowVortex)
            foreach (var v in map.Vortexes)
            {
                query.Check();
                var radius=v.ColliderRadius+query._world.Physics.Radius;
                var n=(int)MathF.Ceiling(radius*_scale);
                var exit=Index(v.ExitCenter);
                for (int y=-n;y<=n;y++)
                for (int x=-n;x<=n;x++)
                {
                    var index=Index(v.ColliderCenter+new Point2(x,y)/_scale);
                    if (index<0) continue;
                    var p=Center(index);
                    if (p.DistanceTo(v.ColliderCenter)>radius) continue;
                    Link(index,exit,.25f);
                    for (int j=1;j<=10;j++)
                    {
                        var theta=j*.54f;
                        if (!query.PredictArc(p,v,theta,out var end,out _)) break;
                        Link(index,Index(end),.2f+.09f*theta);
                    }
                }
            }
            var open=new MinPriorityQueue<int>();
            void Lower(int index,float value,int next=-1)
            {
                if (index<0 || _gold[index]<=value) return;
                _gold[index]=value;
                if (_successor!=null) _successor[index]=next;
                open.Push(index,value,0);
            }
            var origin=query._world.BasePosition;
            var target=query._target;
            float exposure=0;
            for (int i=0;i<2*(_width+_height);i++)
            {
                var point=target+query._axis*(i*.45f/_scale);
                var index=Index(point);
                if (index<0) break;
                if (terrain) exposure+=Math.Max(0,penalty[index])*.45f/_scale;
                Lower(index,Price(point-Center(index))+exposure);
            }
            int iteration=0;
            var pulls=new[] {1.6f,3.3f,6.8f,12.5f,22f};
            while (open.TryPop(out int index,out var value))
            {
                if ((++iteration&511)==0) query.Check();
                if (value>_gold[index]) continue;
                int x=index%_width;
                int y=index/_width;
                foreach (var d in directions)
                {
                    var a=x+d.x;
                    var b=y+d.y;
                    if (a<0 || a>=_width || b<0 || b>=_height) continue;
                    var source=a+b*_width;
                    var drag=terrain ? .5f*(penalty[index]+penalty[source]) : 0;
                    Lower(source,value+d.cost*(1+drag),index);
                }
                if (jumps.TryGetValue(index,out var pred))
                    foreach (var edge in pred) Lower(edge.from,value+edge.cost,index);
                var p=Center(index);
                var length=p.DistanceTo(origin);
                if (length<.5f) continue;
                var ray=(p-origin)/length;
                float resistance=0;
                int walked=0;
                foreach (var dist in pulls)
                {
                    var q=p+ray*dist;
                    var parent=Index(q);
                    if (parent<0) break;
                    if (terrain)
                    {
                        // An inward pour is free but cannot tunnel through
                        // a ridge. Charge only the part touching a hazard.
                        while (walked<dist*_scale)
                        {
                            var at=Index(p+ray*(++walked/_scale));
                            if (at<0) { resistance=100; break; }
                            resistance+=Math.Max(0,penalty[at])/_scale;
                        }
                        if (resistance>12) break;
                    }
                    Lower(parent,value+.15f+q.DistanceTo(Center(parent))*1.7f+.014f*dist+resistance,index);
                }
            }
        }

        internal Point2 Waypoint(Point2 p,float reach,Point2 fallback)
        {
            if (_successor==null) return fallback;
            var f=(p-_corner)*_scale;
            int x=(int)MathF.Round(f.X),y=(int)MathF.Round(f.Y);
            if (x<0 || x>=_width || y<0 || y>=_height) return fallback;
            int i=x+y*_width;
            var best=p;
            var distance=0f;
            while (_successor[i]>=0 && distance<reach)
            {
                i=_successor[i];
                var q=_corner+new Point2(i%_width,i/_width)/_scale;
                var d=q-best;
                // A long graph transition is a portal or a radial pull.
                // Aim for its entrance while still approaching on foot.
                if (distance>1.1f && (d.Length>2 || Point2.Dot(d,best-p)<0)) break;
                best=q;
                distance+=d.Length;
            }
            return best.DistanceTo(p)>.1f ? best : fallback;
        }

        internal float At(Point2 p)
        {
            var f=(p-_corner)*_scale;
            int x=(int)MathF.Floor(f.X);
            int y=(int)MathF.Floor(f.Y);
            if (x<0 || x+1>=_width || y<0 || y+1>=_height) return float.PositiveInfinity;
            int i=x+y*_width;
            var dx=f.X-x;
            var dy=f.Y-y;
            var a=_gold[i]*(1-dx)+_gold[i+1]*dx;
            var b=_gold[i+_width]*(1-dx)+_gold[i+_width+1]*dx;
            return a*(1-dy)+b*dy;
        }
    }
}
