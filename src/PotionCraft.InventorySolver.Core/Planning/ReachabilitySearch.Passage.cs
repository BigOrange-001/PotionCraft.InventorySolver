using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // On an instant-recovery map a thin bone belt may be an excellent
    // shortcut. A thick one cannot be crossed by paying a bigger penalty.
    // Work backwards with a health requirement until reaching clear ground.
    // The resulting prices are guidance only. Never reject a stroke based
    // on the raster: it can miss very narrow pockets of clear ground.
    internal sealed class PassageField
    {
        private const int Levels=25;
        private readonly int _w,_h;
        private readonly Point2 _corner;
        private readonly float _spacing;
        private readonly float[] _loss,_cost;
        private readonly int[] _next;
        private Point2 Center(int i) => _corner+new Point2(i%_w,i/_w)*_spacing;
        private int Cell(Point2 p)
        {
            var d=(p-_corner)/_spacing;
            int x=(int)MathF.Round(d.X),y=(int)MathF.Round(d.Y);
            return (uint)x>=_w || (uint)y>=_h ? -1 : x+_w*y;
        }

        internal PassageField(WorldSnapshot world,Point2 goal,bool vortices,IReadOnlyList<Material> stock,Action check)
        {
            var grid=MapObstacleGrid.ForWorld(world);
            var physics=world.Physics;
            var b=grid.Bounds;
            _spacing=Math.Max(.4f,Math.Max(b.MaxX-b.MinX,b.MaxY-b.MinY)/408);
            _corner=new Point2(b.MinX+.5f*_spacing,b.MinY+.5f*_spacing);
            _w=Math.Max(1,(int)Math.Ceiling((b.MaxX-b.MinX)/_spacing));
            _h=Math.Max(1,(int)Math.Ceiling((b.MaxY-b.MinY)/_spacing));
            _loss=new float[_w*_h];
            _cost=new float[_w*_h*Levels];
            _next=new int[_cost.Length];
            Array.Fill(_cost,float.PositiveInfinity);
            Array.Fill(_next,-1);
            for (int i=0;i<_loss.Length;i++)
            {
                if ((i&4095)==0) check();
                var v=Center(i);
                int x=Math.Clamp((int)((v.X-b.MinX)/grid.CellSize),0,grid.Width-1);
                int y=Math.Clamp((int)((v.Y-b.MinY)/grid.CellSize),0,grid.Height-1);
                var w=grid.Costs[x+y*grid.Width];
                _loss[i]=!float.IsFinite(w) ? 100 : w>=29 ? Math.Abs(physics.Strong) :
                    w>1 ? Math.Abs(physics.Weak) : 0;
            }

            var normals=new Point2[24];
            for (int j=0;j<normals.Length;j++)
            {
                check();
                var unit=new Point2(1,0).Rotate(j*360f/normals.Length);
                float reach=.18f;
                foreach (var m in stock)
                {
                    var path=m.Path.Full;
                    var price=Math.Max(.05f,(float)m.Price);
                    for (int i=1;i<path.Points.Count;i++)
                        reach=Math.Max(reach,Point2.Dot(unit,path.Points[i])/price);
                }
                normals[j]=unit/reach;
            }
            var walk=new List<(int dx,int dy,float length,float price)>();
            for (int x=-2;x<=2;x++)
            for (int y=-2;y<=2;y++)
            {
                if (x%2==0 && y%2==0) continue;
                var step=new Point2(-x,-y)*_spacing;
                float gold=0;
                foreach (var n in normals) gold=Math.Max(gold,Point2.Dot(n,step));
                walk.Add((x,y,step.Length,gold));
            }

            // A gate has many possible entrances and exactly one exit.
            // Also retain free partial arcs. Crossing a wall on a heated
            // arc remains subject to the actual simulator.
            var links=new Dictionary<int,List<(int from,float fare)>>();
            void Link(int from,int to,float fare)
            {
                if (from<0 || to<0 || from==to || _loss[from]>1) return;
                if (!links.TryGetValue(to,out var list)) links.Add(to,list=new());
                list.Add((from,fare));
            }
            if (vortices)
            foreach (var v in world.Map.Vortexes)
            {
                check();
                var limit=v.ColliderRadius+physics.Radius-.024f;
                int side=(int)Math.Ceiling(limit/_spacing);
                int exit=Cell(v.ExitCenter);
                for (int i=-side;i<=side;i++)
                for (int j=-side;j<=side;j++)
                {
                    int from=Cell(v.ColliderCenter+new Point2(i,j)*_spacing);
                    if (from<0 || Center(from).DistanceTo(v.ColliderCenter)>limit) continue;
                    var delta=Center(from)-v.EntryCenter;
                    var r=delta.Length;
                    Link(from,exit,.35f+_loss[from]*5);
                    float k=physics.Vortex.SpiralStep/360;
                    for (int angle=30;angle<=330 && r-k*angle>.2f;angle+=30)
                    {
                        var end=v.EntryCenter+delta.Rotate(-angle)*(1-k*angle/r);
                        Link(from,Cell(end),.11f+.0018f*angle+_loss[from]*4);
                    }
                }
            }

            var queue=new RadixDistanceQueue();
            void Add(int cell,int demand,float price,int to)
            {
                if (cell<0 || demand>=Levels || _loss[cell]>1) return;
                if (_loss[cell]==0) demand=0;
                int index=cell*Levels+demand;
                if (_cost[index]<=price) return;
                for (int i=index;i<(cell+1)*Levels && _cost[i]>price;i++)
                {
                    _cost[i]=price;
                    _next[i]=to;
                }
                queue.Push(index,price);
            }
            Add(Cell(goal),0,0,-1);
            var origin=world.BasePosition;
            int visits=0;
            while (queue.TryPop(out int state,out var score))
            {
                if ((visits++&2047)==0) check();
                if (_cost[state]<score) continue;
                int at=state/Levels, demand=state%Levels;
                if (demand!=0 && _cost[state-1]<=score) continue;
                var x=at%_w;
                var y=at/_w;
                foreach (var edge in walk)
                {
                    if ((uint)(x+edge.dx)>=_w || (uint)(y+edge.dy)>=_h) continue;
                    int from=at+edge.dx+edge.dy*_w;
                    int h=demand+(int)MathF.Round((_loss[at]+_loss[from])*(.5f*Levels*edge.length));
                    if (h>=Levels) continue;
                    Add(from,h,score+edge.price+.015f*(h-demand),state);
                }
                if (links.TryGetValue(at,out var previous))
                {
                    foreach (var (from,fare) in previous)
                        Add(from,demand,score+fare,state);
                }
                var ray=Center(at)-origin;
                if (ray.Length<.5f) continue;
                var unit=ray/ray.Length;
                // Pouring can never cross a thicker belt than a regular
                // stroke. Only consider short local pulls through a hazard.
                int req=demand;
                var before=at;
                for (int j=1;j<=5;j++)
                {
                    int from=Cell(origin+ray+unit*(j*_spacing));
                    if (from<0 || _loss[from]>1) break;
                    if (before==from) continue;
                    req+=(int)MathF.Round((_loss[before]+_loss[from])*(.5f*Levels*Center(before).DistanceTo(Center(from))));
                    if (req>=Levels) break;
                    var miss=Center(from)-origin-ray-unit*(j*_spacing);
                    Add(from,req,score+.07f+.015f*j+miss.Length*1.6f,state);
                    if (_loss[from]==0) req=0;
                    before=from;
                }
            }
        }

        private int State(Point2 p,float hp) => Cell(p)*Levels+Math.Clamp((int)(hp*Levels),0,Levels-1);
        internal float At(Point2 p,float hp=1)
        {
            int key=State(p,hp);
            return key<0 ? float.PositiveInfinity : _cost[key];
        }
        internal Point2 Aim(Point2 p,float hp,float ahead,Point2 fallback)
        {
            var state=State(p,hp);
            if (state<0 || !float.IsFinite(_cost[state])) return fallback;
            var q=p;
            float travel=0;
            while (travel<ahead && _next[state]>=0)
            {
                int next=_next[state];
                var pos=Center(next/Levels);
                var length=pos.DistanceTo(q);
                if (length>1.65f && travel>.8f) break;
                q=pos;
                travel+=length;
                state=next;
            }
            return q.DistanceTo(p)>.1f ? q : fallback;
        }
    }
}
