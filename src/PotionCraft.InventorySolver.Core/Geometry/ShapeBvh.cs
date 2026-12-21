using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Geometry;

// Immutable exact narrow phase. Scratch space stays on the caller's stack.
public sealed class ShapeBvh
{
    private readonly ZoneShape[] _shapes;
    private readonly int[] _order;
    private readonly Node[] _nodes;
    private int _count;
    private readonly struct Node
    {
        public Node(Bounds2 bounds,int start,int count,int left,int right) { Bounds=bounds;Start=start;Count=count;Left=left;Right=right; }
        public readonly Bounds2 Bounds;
        public readonly int Start,Count,Left,Right;
    }
    public ShapeBvh(ZoneShape[] shapes)
    {
        _shapes=shapes; _order=new int[shapes.Length]; _nodes=new Node[Math.Max(1,shapes.Length*2)];
        for(var i=0;i<_order.Length;i++) _order[i]=i;
        if(shapes.Length>0) Build(0,shapes.Length);
    }
    private int Build(int start,int count)
    {
        var b=_shapes[_order[start]].Bounds;
        for(var i=start+1;i<start+count;i++) { var a=_shapes[_order[i]].Bounds;b=new Bounds2(Math.Min(b.MinX,a.MinX),Math.Min(b.MinY,a.MinY),Math.Max(b.MaxX,a.MaxX),Math.Max(b.MaxY,a.MaxY)); }
        var id=_count++;
        if(count<=6) { _nodes[id]=new Node(b,start,count,-1,-1);return id; }
        var x=b.MaxX-b.MinX>=b.MaxY-b.MinY;
        Array.Sort(_order,start,count,Comparer<int>.Create((a,c)=> x?
            (_shapes[a].Bounds.MinX+_shapes[a].Bounds.MaxX).CompareTo(_shapes[c].Bounds.MinX+_shapes[c].Bounds.MaxX):
            (_shapes[a].Bounds.MinY+_shapes[a].Bounds.MaxY).CompareTo(_shapes[c].Bounds.MinY+_shapes[c].Bounds.MaxY)));
        var half=count/2;var left=Build(start,half);var right=Build(start+half,count-half);
        _nodes[id]=new Node(b,start,count,left,right);return id;
    }
    public float SignedDistance(Point2 p,out int shape)
    {
        var best=float.PositiveInfinity;shape=-1;
        if(_shapes.Length==0) return best;
        Span<int> stack=stackalloc int[64];var top=0;stack[top++]=0;
        while(top>0)
        {
            var n=_nodes[stack[--top]];
            if(LowerBound(n.Bounds,p)>best) continue;
            if(n.Left<0)
            {
                for(var i=n.Start;i<n.Start+n.Count;i++) { var index=_order[i];var d=Distance(_shapes[index],p);if(d<best) {best=d;shape=index;} }
            }
            else
            {
                var l=LowerBound(_nodes[n.Left].Bounds,p);var r=LowerBound(_nodes[n.Right].Bounds,p);
                if(l<r) {if(r<=best) stack[top++]=n.Right;if(l<=best) stack[top++]=n.Left;}
                else {if(l<=best) stack[top++]=n.Left;if(r<=best) stack[top++]=n.Right;}
            }
        }
        return best;
    }
    public void Query(Bounds2 bounds,List<int> output)
    {
        output.Clear();if(_shapes.Length==0)return;
        Span<int> stack=stackalloc int[64];var top=0;stack[top++]=0;
        while(top>0)
        {
            var n=_nodes[stack[--top]];if(!n.Bounds.Overlaps(bounds))continue;
            if(n.Left<0) { for(var i=n.Start;i<n.Start+n.Count;i++) if(_shapes[_order[i]].Bounds.Overlaps(bounds))output.Add(_order[i]); }
            else {stack[top++]=n.Left;stack[top++]=n.Right;}
        }
    }
    private static float LowerBound(Bounds2 b,Point2 p)
    {
        if(b.Contains(p))return -Math.Max(b.MaxX-b.MinX,b.MaxY-b.MinY);
        var dx=Math.Max(b.MinX-p.X,Math.Max(0,p.X-b.MaxX));var dy=Math.Max(b.MinY-p.Y,Math.Max(0,p.Y-b.MaxY));
        return (float)Math.Sqrt(dx*dx+dy*dy);
    }
    public static float Distance(ZoneShape s,Point2 p)
    {
        if(s.Shape==0)return (p-s.Center).Length-s.Radius;
        if(s.Shape==1)
        {
            var r=p-s.Center;var dx=Math.Abs(Point2.Dot(r,s.XAxis))-s.Half.X;var dy=Math.Abs(Point2.Dot(r,s.YAxis))-s.Half.Y;
            var x=Math.Max(0,dx);var y=Math.Max(0,dy);
            return (float)Math.Sqrt(x*x+y*y)+Math.Min(0,Math.Max(dx,dy))-s.Radius;
        }
        var best=float.PositiveInfinity;var points=s.Vertices;
        for(var i=0;i<points.Count;i++)
        {
            var a=points[i];var d=points[(i+1)%points.Count]-a;var dd=Point2.Dot(d,d);
            var t=dd>0?Math.Max(0,Math.Min(1,Point2.Dot(p-a,d)/dd)):0;
            best=Math.Min(best,(p-a-d*t).Length);
        }
        return ZoneShape.Inside(points,p)?-best:best;
    }
}
