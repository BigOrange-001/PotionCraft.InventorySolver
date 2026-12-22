using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // At a fixed cut s during A, the remainder of A and all of B
    // translate together. Their grinds and the amount of water span
    // three line segments. A later cut during B instead scales the
    // completed A. Fix its endpoint and intersect B with that segment.
    private void PullPairs(Prefix node,Material first)
    {
        var pool=_lane.Shared.Pool!;
        int count=node.Depth+2;
        if (!CanAdd(node.Used,first,node.Cost)) return;
        var used=node.Used.Add(first.Id);
        double fee=node.Cost+first.Price;
        var a=first.Path.Full;
        var origin=_world.BasePosition;
        var offset=node.Position-origin;
        var delta=_target-node.Position;
        var x=Point2.Dot(_axis,delta);
        var y=Point2.Cross(_axis,delta);
        var low=first.Terminal.Rear+Point2.Dot(_axis,offset);
        var forward=first.Track.Forward;
        var min=a.Length*first.Path.Definition.UngroundFraction;
        var pulls=new List<(float cut,Point2 radial,PourRayTrack draw)>();
        PourRayTrack DrawLine(Point2 v) => PourRayTrack.FromArc(new[]
        {
            new PourRayTrack.Vertex(default,_axis,0),
            new PourRayTrack.Vertex(default(Point2)-v,_axis,1)
        });
        if (!first.Path.Definition.IsTeleportation)
            foreach (int i in first.WaterCuts)
            {
                var v=offset+a.Points[i];
                if (v.Length>.04f) pulls.Add((a.ArcAt(i),v,DrawLine(v)));
            }
        foreach (var second in _materials)
        {
            Check();
            if (!WorthTrying(count,fee+second.Price,pool)) break;
            var b=second.Path.Full;
            var reach=x-second.Terminal.Forward;
            bool early=pulls.Count>0 && forward-Math.Min(low,0)>=reach-.001f;
            bool late=!second.Path.Definition.IsTeleportation &&
                Math.Max(forward,-Point2.Dot(_axis,offset)-second.Terminal.Rear)>=reach-.001f;
            if ((!early && !late) || !CanAdd(used,second,fee) ||
                !_order.TerminalMaterialsSatisfied(used.Add(second.Id))) continue;
            var seen=new HashSet<(int,int,int,int)>();
            int tested=0,visits=0;
            bool won=false;
            bool Stop() => won || tested>=32 || ++visits>26000;
            bool Try(float s,float t,float cut,Point2 v,float f,bool before)
            {
                var amount=f*v.Length;
                if (amount<.015f || (before ? s : t)<cut+.015f || t<.01f) return false;
                var shift=v*f;
                var cell=((int)(shift.X*6),(int)(shift.Y*6),(int)(s*3),(int)(t*2));
                if (!seen.Add(cell)) return false;
                Check();
                tested++;
                _stats.PullPairTests++;
                var p=node.Position+a.AtDistance(s);
                var end=p+b.AtDistance(t)-shift;
                var here=origin+v;
                var draw=new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒到标记处停手",
                    here-shift,RecipeAction.Pour,node.Angle,amount);
                var g=first.Path.GrindAtArc(s);
                var last=second.Path.Definition;
                RecipeStep[] steps;
                if (before)
                {
                    var partial=!last.IsTeleportation && t<b.Length-.005f;
                    steps=Append(node.Steps,
                        new RecipeStep(first.Id,first.Path.Definition.Name,g,"搅至加水点",here,
                            expectedAngle:node.Angle,travelDistance:cut,stirToEnd:false),
                        draw,new RecipeStep(first.Id,first.Path.Definition.Name,0,"搅完第一件材料",p-shift,
                            RecipeAction.Stir,node.Angle,s-cut),
                        partial ? new RecipeStep(second.Id,last.Name,1,"搅至标记处",end,
                            expectedAngle:node.Angle,travelDistance:t,stirToEnd:false)
                            : second.Step(second.Path.GrindAtArc(t)));
                }
                else
                {
                    steps=Append(node.Steps,first.Step(g),
                        new RecipeStep(second.Id,last.Name,1,"搅至加水点",here,
                            expectedAngle:node.Angle,travelDistance:cut,stirToEnd:false),draw,
                        new RecipeStep(second.Id,last.Name,0,"继续搅至标记处",end,RecipeAction.Stir,
                            node.Angle,t-cut,t>=b.Length-.003f));
                }
                if (!Finish(steps,end,node.Angle)) return tested>=32;
                won=true;
                if (_hit!=null && pool.Publish(_request,_hit)) _stats.PullPairWins++;
                _hit=null;
                return true;
            }
            if (early)
                foreach (var (cut,v,line) in pulls)
                {
                    if (Stop()) break;
                    if (forward-Math.Min(0,Point2.Dot(_axis,v))<reach-.001f) continue;
                    int local=0;
                    first.Track.VisitTriple(second.Terminal,line,x,y,(s,t,f)=>
                        Try(s,t,cut,v,f,true) || ++local>=24,Stop);
                }
            if (!late || won) continue;
            visits=0;
            tested=0;
            int stride=Math.Max(1,first.WaterCuts.Length/12);
            for (int k=first.WaterCuts.Length;k>=0 && !Stop();k-=stride)
            {
                var s=k==first.WaterCuts.Length ? a.Length : a.ArcAt(first.WaterCuts[k]);
                if (s<min) break;
                var initial=a.AtDistance(s);
                var sx=x-Point2.Dot(_axis,initial);
                var sy=y-Point2.Cross(_axis,initial);
                foreach (int j in second.WaterCuts)
                {
                    if (Stop()) break;
                    var v=offset+initial+b.Points[j];
                    if (v.Length<.02f || second.Terminal.Forward-Math.Min(0,Point2.Dot(_axis,v))<sx-.001f) continue;
                    var cut=b.ArcAt(j);
                    int local=0;
                    second.Terminal.Visit(DrawLine(v),sx,sy,0,(t,f)=>
                        Try(s,t,cut,v,f,false) || ++local>=16,Stop);
                }
            }
        }
    }
}
