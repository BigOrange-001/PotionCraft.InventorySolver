using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Choose a radial pull in the middle of the stroke. The water parameter
    // is continuous, even between sampled contour vertices. Store the two
    // cursors on the original path, never on the straight line between stops.
    internal readonly struct Draw
    {
        internal readonly float At, Distance;
        internal Draw(float at,float distance) { At=at; Distance=distance; }
    }

    private Prefix? WaterStroke(Edge edge)
    {
        var first=AdvanceTail(new Edge(edge.Source,edge.Ingredient,1,default,null,edge.Water.At,0,true));
        if (first==null) return null;
        var radial=_world.BasePosition-first.Position;
        var length=radial.Length;
        if (length<.001f || length<edge.Water.Distance-.02f) return null;
        var pulled=Pull(first,first.Position+radial*(Math.Min(length,edge.Water.Distance)/length));
        if (pulled==null) return null;
        return AdvanceTail(new Edge(pulled,null,0,default,null,edge.Cut,0,edge.KeepTail));
    }

    private void WaterChoices(Prefix node,Material m,Point2 aim,Action<float,Point2,bool,Draw> offer)
    {
        if (m.Path.Definition.IsTeleportation ||
            _request.RotatePathOnPour && Math.Abs(TierRules.DeltaAngle(node.Angle,_world.BaseAngle))>.00001f)
            return;
        var path=m.Path.Full;
        var origin=_world.BasePosition;
        var offset=node.Position-origin;
        // Starting on a straight radial path, a mid-stroke pull can only
        // revisit a point already traversed and leave less path for later.
        if (offset.Length<1e-5f && path.Length<=path.End.Length+.00001f) return;
        var goal=aim-origin;
        var near=_request.AllowVortex && _world.Map.Vortexes.Count>0;
        var thorough=node.Depth<2;
        var spacing=thorough ? .42f : 1.15f;
        var min=path.Length*m.Path.Definition.UngroundFraction;
        var cuts=m.WaterCuts;
        // Backsolve a continuous pour even if no selected cut lies on the ray.
        if (FreeMotionAtlas.TryDraw(path,node.Position,origin,path.Length,aim,out var when,out var amount)
            && when>.01f && when<path.Length-.01f && amount>.01f)
            offer(path.Length,aim,false,new Draw(when,amount));
        var next=.05f;
        var last=-1f;
        for (int j=1;j<path.Points.Count;j++)
        {
            var at=path.ArcAt(j);
            var full=j==path.Points.Count-1;
            if (!full && at<next) continue;
            next=at+spacing;
            var p=offset+path.Points[j];
            var best=(p-goal).Length-.09f;
            var checkpoint=0f;
            var pour=0f;
            Point2 chosen=default;
            for (int k=0;k<cuts.Length && cuts[k]<j;k++)
            {
                var i=cuts[k];
                var v=offset+path.Points[i];
                var l2=Point2.Dot(v,v);
                if (l2<.01f) continue;
                var f=Math.Clamp(Point2.Dot(p-goal,v)/l2,0,1);
                if (f<.001f) continue;
                var d=p-v*f;
                var score=(d-goal).Length;
                if (score>=best) continue;
                best=score;
                checkpoint=path.ArcAt(i);
                pour=f*MathF.Sqrt(l2);
                chosen=d+origin;
            }
            if (pour>.05f && at>=min && (full || at-last>1.4f))
            {
                offer(at,chosen,false,new Draw(checkpoint,pour));
                last=at;
            }
        }
        if (!near) return;
        var reach=path.Length;
        var radial=Point2.Dot(offset,offset);
        foreach (var portal in _world.Map.Vortexes)
        {
            var center=portal.ColliderCenter-origin;
            var radius=portal.ColliderRadius+_world.Physics.Radius-.04f;
            var v=offset*Math.Clamp(Point2.Dot(center,offset)/Math.Max(radial,.0001f),0,1);
            if (v.DistanceTo(center)>reach+radius) continue;
            Check();
            var r2=radius*radius;
            last=-1;
            // At each cut s the possible location at t is a segment.
            // Clip that segment against the entry disk. Both ends matter:
            // leaving from a different side changes the next sweep.
            for (int j=1;j<cuts.Length;j++)
            {
                var t=path.ArcAt(cuts[j]);
                if (t-last<1.5f || t>path.Length-.04f) continue;
                var p=offset+path.Points[cuts[j]];
                var delta=p-center;
                if (Point2.Dot(delta,delta)<r2) continue;
                var chosen=0f;
                Point2 dir=default;
                float low=0,high=0;
                for (int k=0;k<j;k++)
                {
                    var s=cuts[k];
                    var d=offset+path.Points[s];
                    var l2=Point2.Dot(d,d);
                    if (l2<.01f) continue;
                    var proj=Point2.Dot(delta,d);
                    if (proj<0) continue;
                    var discriminant=proj*proj-l2*(Point2.Dot(delta,delta)-r2);
                    if (discriminant<=0) continue;
                    var span=MathF.Sqrt(discriminant);
                    var lo=Math.Max(.001f,(proj-span)/l2);
                    var hi=Math.Min(.9999f,(proj+span)/l2);
                    if (hi<=lo || hi-lo<=high-low) continue;
                    low=lo; high=hi; dir=d; chosen=path.ArcAt(s);
                }
                if (chosen<=0) continue;
                var u=low+(high-low)*.12f;
                offer(t,p-dir*u+origin,true,new Draw(chosen,u*dir.Length));
                if (thorough && (high-low)*dir.Length>.65f)
                {
                    u=high-(high-low)*.12f;
                    offer(t,p-dir*u+origin,true,new Draw(chosen,u*dir.Length));
                }
                last=t;
            }
        }
    }

    // At fixed t, arbitrarily many radial pulls leave the endpoint inside
    // the convex hull of P+D(t) and the suffixes D(t)-D(s). Intersect a
    // triangle with the target, then recover physical pours in time order:
    // X = P+D(t) - a(P+D(s)) - b(P+D(u)), a = f1*(1-f2), b = f2.
    private bool TwoPulls(Prefix node,Material m)
    {
        var path=m.Path.Full;
        var points=path.Points;
        var origin=_world.BasePosition;
        var p=node.Position-origin;
        var target=_target-origin;
        var turns=m.WaterCuts;
        var stride=Math.Max(1,turns.Length/24);
        var trials=0;
        for (int j=turns.Length;j>1;j-=stride)
        {
            Check();
            var t=j==turns.Length ? points.Count-1 : turns[j];
            var remaining=p+points[t]-target;
            var stop=path.ArcAt(t);
            for (int h=j-1;h>=1;h-=stride)
            {
                var u=turns[h];
                var v=p+points[u];
                for (int k=0;k<h;k+=stride)
                {
                    var s=turns[k];
                    var w=p+points[s];
                    var det=Point2.Cross(w,v);
                    if (Math.Abs(det)<1e-5f) continue;
                    var a=Point2.Cross(remaining,v)/det;
                    var b=Point2.Cross(w,remaining)/det;
                    if (a<=.002f || b<=.002f || a+b>=.998f) continue;
                    var f=a/(1-b);
                    var from=v-w*f;
                    var first=w.Length*f;
                    var second=from.Length*b;
                    if (first<.02f || second<.02f) continue;
                    var name=m.Path.Definition.Name;
                    var amount=path.ArcAt(s);
                    var middle=path.ArcAt(u);
                    var end=origin+from*(1-b);
                    var steps=Append(node.Steps,
                        new RecipeStep(m.Id,name,1,"搅至加水点",origin+w,expectedAngle:node.Angle,
                            travelDistance:amount,stirToEnd:false),
                        new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒到标记处停手",
                            origin+w*(1-f),RecipeAction.Pour,node.Angle,first),
                        new RecipeStep(m.Id,name,0,"继续搅至加水点",origin+from,RecipeAction.Stir,
                            node.Angle,middle-amount,stirToEnd:false),
                        new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒到标记处停手",
                            end,RecipeAction.Pour,node.Angle,second),
                        new RecipeStep(m.Id,name,0,"搅至药效中心",_target,RecipeAction.Stir,node.Angle,
                            stop-middle,stirToEnd:t==points.Count-1));
                    if (Finish(steps,_target,node.Angle)) return true;
                    if (++trials>=32) return false;
                    // Don't spend every trial on the same second bend.
                    if ((trials&1)==0) break;
                }
            }
        }
        return false;
    }

    private static int[] WaterKnots(IngredientPathProfile profile)
    {
        var path=profile.Full;
        var result=new List<int>();
        var next=.12f;
        for (int i=1;i<path.Points.Count-1;i++)
        {
            var before=path.Points[i]-path.Points[i-1];
            var after=path.Points[i+1]-path.Points[i];
            var at=path.ArcAt(i);
            if (at<next && before.X*after.X>=0 && before.Y*after.Y>=0) continue;
            result.Add(i);
            next=at+.51f;
        }
        return result.ToArray();
    }
}
