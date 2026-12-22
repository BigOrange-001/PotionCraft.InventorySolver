using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // If the pour starts inside segment AB, pulling by fraction f subtracts
    // u*A + v*B, where u,v >= 0 and u+v=f <= 1. On the later stroke CD,
    // solve C+t(D-C)-goal = u*A + v*B. Both weights are affine in t.
    // Thus clipping just one interval finds interior stops on BOTH segments.
    internal static bool InteriorDraws(Polyline path,float cursor,Point2 position,Point2 goal,
        Func<float,float,float,bool> visit,Action? check=null)
    {
        var offset=position-path.AtDistance(cursor);
        var points=path.Points;
        var q=offset-goal;
        for (int j=points.Count-1;j>=2;j--)
        {
            if (path.ArcAt(j)<=cursor+.02f) break;
            if ((j&7)==0) check?.Invoke();
            var c=q+points[j-1];
            var step=points[j]-points[j-1];
            var d=c+step;
            var xmin=Math.Min(c.X,d.X);
            var xmax=Math.Max(c.X,d.X);
            var ymin=Math.Min(c.Y,d.Y);
            var ymax=Math.Max(c.Y,d.Y);
            for (int i=j-1;i>0;i--)
            {
                if (path.ArcAt(i)<=cursor+.008f) break;
                var b=offset+points[i];
                var start=Math.Max(cursor+.008f,path.ArcAt(i-1));
                var a=offset+(start==path.ArcAt(i-1) ? points[i-1] : path.AtDistance(start));
                if (xmin>Math.Max(0,Math.Max(a.X,b.X)) || xmax<Math.Min(0,Math.Min(a.X,b.X)) ||
                    ymin>Math.Max(0,Math.Max(a.Y,b.Y)) || ymax<Math.Min(0,Math.Min(a.Y,b.Y))) continue;
                double det=(double)a.X*b.Y-(double)a.Y*b.X;
                if (Math.Abs(det)<1e-7) continue;
                double U(Point2 p) => ((double)p.X*b.Y-(double)p.Y*b.X)/det;
                double V(Point2 p) => ((double)a.X*p.Y-(double)a.Y*p.X)/det;
                var u=U(c); var du=U(step);
                var v=V(c); var dv=V(step);
                double lo=0, hi=1;
                bool Positive(double baseValue,double slope)
                {
                    if (Math.Abs(slope)<1e-11) return baseValue>=0;
                    var t=-baseValue/slope;
                    if (slope>0) lo=Math.Max(lo,t); else hi=Math.Min(hi,t);
                    return lo<=hi;
                }
                if (!Positive(u,du) || !Positive(v,dv) || !Positive(1-u-v,-du-dv)) continue;
                var at=(lo+hi)*.5;
                var pull=u+v+(du+dv)*at;
                if (pull<.0001 || pull>1.00001) continue;
                var portion=(float)Math.Clamp((v+dv*at)/pull,0,1);
                var cut=start+(path.ArcAt(i)-start)*portion;
                var stop=path.ArcAt(j-1)+(path.ArcAt(j)-path.ArcAt(j-1))*(float)at;
                var distance=(a+(b-a)*portion).Length*(float)pull;
                if (distance>.006f && stop>cut+.01f && visit(cut,stop,distance)) return true;
            }
        }
        return false;
    }

    private bool DrawToGoal(Prefix node,Material m,Remainder? tail=null)
    {
        if (Math.Abs(TierRules.DeltaAngle(node.Angle,_world.BaseAngle))>1e-5f) return false;
        var cursor=tail?.Cursor ?? 0;
        var path=tail?.Oriented ?? m.Path.Full;
        var origin=_world.BasePosition;
        if (RayGap(node.Position)>path.Length-cursor+.06f) return false;
        var fee=tail==null ? m.Price : 0;
        if (!WorthTrying(node.Depth+(tail==null?1:0),node.Cost+fee,_lane.Shared.Pool!)) return false;
        var trials=0;
        bool won=false;
        var start=node.Position-path.AtDistance(cursor);
        InteriorDraws(path,cursor,node.Position-origin,_target-origin,(cut,stop,amount)=>
        {
            var anchor=start+path.AtDistance(cut);
            var vector=origin-anchor;
            if (vector.Length<=.0001f) return false;
            var pulled=anchor+vector*(amount/vector.Length);
            var end=pulled+path.AtDistance(stop)-path.AtDistance(cut);
            var name=m.Path.Definition.Name;
            var steps=Append(node.Steps,
                new RecipeStep(m.Id,name,tail==null ? 1 : 0,"搅至加水点",anchor,
                    tail==null ? RecipeAction.Ingredient : RecipeAction.Stir,node.Angle,cut-cursor,false),
                new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒至标记处",pulled,
                    RecipeAction.Pour,node.Angle,amount),
                new RecipeStep(m.Id,name,0,"搅至药效中心",end,RecipeAction.Stir,node.Angle,stop-cut,
                    stop>=path.Length-.003f));
            _stats.GeometryIntersections++;
            if (Finish(steps,end,node.Angle)) { won=true; return true; }
            return ++trials>=5;
        },Check);
        return won;
    }
}
