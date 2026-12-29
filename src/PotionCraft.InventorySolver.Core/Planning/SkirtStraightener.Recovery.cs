using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtStraightener
{
    private sealed partial class Guide
    {
        private sealed class RecoveryPoint
        {
            internal readonly Point2 At;
            internal RecoveryPoint? Parent;
            internal float Best=float.PositiveInfinity, Estimate=float.NaN;
            internal bool Closed;
            internal int Gate=-1, Heading;
            internal VortexDefinition? Jump;
            internal float Arc;
            internal RecoveryPoint(Point2 p) { At=p; }
        }

        // On a map with instantaneous regeneration, any two clear
        // points nearer than the full health range can be linked across
        // bones. Keep dense samples near contact boundaries and sparse
        // samples in open areas. Check actual health and walls in Fit.
        internal List<Mark>? Recovery(float cell,float margin,float weight,bool draw)
        {
            if (_expired() || !_physics.InstantRegeneration || _physics.Strong>=-.1f || _physics.Strong< -2 ||
                _world.Map.Zones.Count>60000 || _gates.Count>200) return null;
            var map=_world.Map;
            var b=map.Bounds;
            int w=(int)MathF.Ceiling((b.MaxX-b.MinX)/cell)+1;
            int h=(int)MathF.Ceiling((b.MaxY-b.MinY)/cell)+1;
            if (w<4 || h<4 || w>1800 || h>1800) return null;
            var flags=new byte[w*h];
            var r=_physics.Radius;
            float max=(1-Math.Max(margin,.008f))/-_physics.Strong;
            int touches=0;
            foreach(var z in map.Zones)
            {
                if((++touches&127)==0 && _expired())return null;
                bool wall=z.Kind==ZoneKind.Excluded || z.Kind==ZoneKind.ForcefieldEdge;
                if (!wall && z.Kind!=ZoneKind.Strong)return null;
                float radius=r+Math.Max(wall ? _physics.Clearance : _physics.BoxSkin,margin);
                var box=z.Bounds.Expand(radius);
                int x0=Math.Max(0,(int)MathF.Ceiling((box.MinX-b.MinX)/cell));
                int x1=Math.Min(w-1,(int)MathF.Floor((box.MaxX-b.MinX)/cell));
                int y0=Math.Max(0,(int)MathF.Ceiling((box.MinY-b.MinY)/cell));
                int y1=Math.Min(h-1,(int)MathF.Floor((box.MaxY-b.MinY)/cell));
                byte value=wall ? (byte)2 : (byte)1;
                for(int y=y0;y<=y1;y++)
                {
                    if ((y&255)==255 && _expired()) return null;
                    float py=b.MinY+y*cell;
                    for (int x=x0;x<=x1;x++)
                    {
                        int index=y*w+x;
                        if(flags[index]>=value)continue;
                        var p=new Point2(b.MinX+x*cell,py);
                        if(z.IntersectsCircle(p,radius))flags[index]=value;
                    }
                }
            }
            byte Read(Point2 at)
            {
                int x=(int)MathF.Round((at.X-b.MinX)/cell),y=(int)MathF.Round((at.Y-b.MinY)/cell);
                return (uint)x>=w || (uint)y>=h ? (byte)2 : flags[y*w+x];
            }
            int cols=3+(int)MathF.Ceiling((b.MaxX-b.MinX)/max), rows=3+(int)MathF.Ceiling((b.MaxY-b.MinY)/max);
            if(cols*rows>160000)return null;
            var bins=new List<RecoveryPoint>?[cols*rows];
            int Bin(Point2 p) => 1+(int)((p.X-b.MinX)/max)+cols*(1+(int)((p.Y-b.MinY)/max));
            RecoveryPoint Add(Point2 p)
            {
                var node=new RecoveryPoint(p);
                (bins[Bin(p)]??=new List<RecoveryPoint>()).Add(node);return node;
            }
            if(!b.Contains(_target,r) || !b.Contains(_start,r))return null;
            var target=Add(_target);
            int count=0;
            int stride=Math.Max(1,(int)(max*.33f/cell));
            for(int y=1;y+1<h;y++)
            {
                if((y&31)==0 && _expired())return null;
                for(int x=1;x+1<w;x++)
                {
                    int i=y*w+x;
                    if(flags[i]!=0 || (y%stride!=0 || x%stride!=0) &&
                        flags[i+1]==0 && flags[i-1]==0 && flags[i-w]==0 && flags[i+w]==0) continue;
                    var p=new Point2(b.MinX+x*cell,b.MinY+y*cell);
                    if (!b.Contains(p,r))continue;
                    if (++count>95000)return null;
                    Add(p);
                }
            }
            const int slices=40;
            var exits=new bool[_gates.Count];
            var load=new float[_gates.Count*slices];
            Array.Fill(load,float.PositiveInfinity);
            for(int i=0;i<_gates.Count;i++)
            {
                var g=_gates[i];
                for(int j=0;j<slices;j++)
                {
                    float radial=r+g.ColliderRadius-margin-.018f;
                    var at=g.EntryCenter+new Point2(radial,0).Rotate(j*360f/slices);
                    if(Read(at)!=0 || !b.Contains(at,r)) continue;
                    var spot=Add(at);
                    spot.Gate=i;
                    spot.Heading=j;
                }
            }
            var open=new MinPriorityQueue<RecoveryPoint>();
            var first=new RecoveryPoint(_start){Best=0};
            open.Push(first,0);
            int seen=0;
            while(open.TryPop(out var cur,out _))
            {
                if((++seen&127)==0 && (_expired() || seen>280000))return null;
                if(cur.Closed)continue;
                cur.Closed=true;
                if(cur==target)return Compress(cur,draw,margin);
                var at=cur.At;
                var score=cur.Best;
                if(cur.Gate>=0)
                {
                    int i=cur.Gate;
                    var g=_gates[i];
                    void Land(Point2 exit,float arc)
                    {
                        if(!b.Contains(exit,r))return;
                        var next=new RecoveryPoint(exit){Jump=g,Arc=arc,Parent=cur,Best=score};
                        open.Push(next,score+weight*Left(exit));
                    }
                    if(!exits[i])
                    {
                        exits[i]=true;
                        Land(g.ExitCenter,0);
                    }
                    // The most useful departure on one side can come
                    // from a later entry with less radial loss. Keep the
                    // best remaining reach for each departure direction.
                    float contact=0;
                    for(int k=1;k<slices;k++)
                    {
                        float theta=2*MathF.PI*k/slices;
                        if (!ReachabilitySearch.PredictArc(_physics.Vortex,at,g,theta,out var end,out _)) break;
                        var flag=Read(end);
                        if(flag==2)break;
                        if(flag==1)
                        {
                            contact+=end.DistanceTo(g.EntryCenter)*2*MathF.PI/slices;
                            if(contact>=max)break;
                            continue;
                        }
                        contact=0;
                        int slot=i*slices+(cur.Heading-k+slices)%slices;
                        float reach=score+theta*_physics.Vortex.SpiralStep/(2*MathF.PI);
                        if(reach+.03f>=load[slot])continue;
                        load[slot]=reach;
                        Land(end,theta);
                    }
                }
                int bin=Bin(at);
                var radial=at-_world.BasePosition;
                float len=radial.Length;
                if (len>.1f)radial/=len;
                for(int y=-1;y<=1;y++)
                for(int x=-1;x<=1;x++)
                {
                    var points=bins[bin+x+cols*y];
                    if(points==null)continue;
                    foreach(var next in points)
                    {
                        if(next.Closed || next.Best<=score || next.Gate>=0 && cur.Jump==_gates[next.Gate])continue;
                        var delta=next.At-at;
                        float d2=Point2.Dot(delta,delta);
                        if(d2>max*max)continue;
                        float d=MathF.Sqrt(d2);
                        float towards=-Point2.Dot(radial,delta);
                        // Discount the portion obtainable by first
                        // pouring back along the current radial direction.
                        if(draw && len>.75f && towards>.4f && towards> .38f*d && towards<len-.12f)
                            d=Math.Min(d, Math.Abs(Point2.Cross(radial,delta))+.028f*towards);
                        float cost=score+d+.0003f;
                        if(cost>=next.Best || Read(at+delta*.5f)==2)continue;
                        if(float.IsNaN(next.Estimate))next.Estimate=weight*Left(next.At);
                        next.Best=cost;
                        next.Parent=cur;
                        open.Push(next,cost+next.Estimate);
                    }
                }
            }
            return null;
        }

        private List<Mark> Compress(RecoveryPoint point,bool draw,float margin)
        {
            var path=new List<RecoveryPoint>();
            for(RecoveryPoint? p=point;p!=null;p=p.Parent)path.Add(p);
            path.Reverse();
            var marks=new List<Mark>();
            float health=1;
            int next=0;
            while(next<path.Count && !_expired())
            {
                int start=next;
                while(++next<path.Count && path[next].Jump==null){}
                var jump=next<path.Count ? path[next] : null;
                while(start+1<next && !_expired())
                {
                    var a=path[start].At;
                    int chosen=start+1;
                    for(int end=next-1;end>start;end--)
                    {
                        var c=path[end].At;
                        var from=a;
                        var hp=health;
                        if (draw && a.DistanceTo(_world.BasePosition)>.75f)
                        {
                            var radial=(a-_world.BasePosition)/a.DistanceTo(_world.BasePosition);
                            var amount=Point2.Dot(a-c,radial);
                            if (amount>.4f && amount>.38f*a.DistanceTo(c))
                            {
                                from-=radial*amount;
                                var pull=_sim.Move(a,from,0,hp);
                                if(!pull.Success || pull.Minimum<margin)continue;
                                hp=pull.Health;
                            }
                        }
                        var forward=_sim.Move(from,c,0,hp);
                        if(!forward.Success || forward.Minimum<margin)continue;
                        if (draw && from.DistanceTo(c)>path[end].Best-path[start].Best+.08f && end>start+1)continue;
                        health=forward.Health;
                        chosen=end;
                        break;
                    }
                    start=chosen;
                    marks.Add(start==next-1 && jump!=null ?
                        new Mark(path[start].At,jump.Jump,jump.Arc,jump.At) : new Mark(path[start].At));
                }
                if(jump!=null)health=1;
            }
            return marks;
        }
    }
}
