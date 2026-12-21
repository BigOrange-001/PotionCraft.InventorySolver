using System;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Replace a paid interval by one ingredient interrupted by an
    // unpriced action. The best projected cut is only an initial guess.
    // RestoreJoin can move the cut, the free action and earlier grinds.
    private bool ShortcutControl(Material m,Point2 start,Point2 stop,float angle,Func<RecipeStep[],bool> probe)
    {
        if (m.Path.Definition.IsTeleportation) return false;
        var path=m.Path.Full;
        var origin=_world.BasePosition;
        var slice=stop-start;
        var name=m.Path.Definition.Name;
        float cut=0,grind=0,amount=0,gap=1.65f;
        Point2 pivot=default,released=default;
        VortexDefinition? via=null;
        void Consider(float s,float g,Point2 p,Point2 after,float action,VortexDefinition? gate)
        {
            var finish=path.Length*(m.Path.Definition.UngroundFraction+g*(1-m.Path.Definition.UngroundFraction));
            if (s+.035f>=finish) return;
            var error=(m.Path.EndAtGrind(g)+after-p-slice).Length;
            if (error>=gap) return;
            cut=s; grind=g; amount=action; gap=error; pivot=p; released=after; via=gate;
        }
        if (Math.Abs(TierRules.DeltaAngle(_world.BaseAngle,angle))<.001f)
        {
            foreach (int i in m.WaterCuts)
            {
                var p=start+path.Points[i];
                var v=p-origin;
                var sq=Point2.Dot(v,v);
                if (sq<.01f) continue;
                float at=path.ArcAt(i);
                foreach (var t in m.Path.Templates)
                {
                    if (t.Path.Length<=at+.04f) continue;
                    var f=Math.Clamp(Point2.Dot(t.Path.End-slice,v)/sq,0,1);
                    var d=f*v.Length;
                    if (d<.035f || (t.Path.End-slice-v*f).Length>=gap) continue;
                    Consider(at,t.Grind,p,p-v*f,d,null);
                }
            }
        }
        if (_request.AllowVortex)
        {
            var offset=_world.Physics.Offset.Rotate(angle);
            foreach (var gate in _world.Map.Vortexes)
            {
                var target=gate.ColliderCenter-start-offset;
                var radius=gate.ColliderRadius+_world.Physics.Radius-.045f;
                if (!path.Bounds.Expand(radius).Contains(target)) continue;
                Check();
                InsideDisk(path,target,radius,.035f,path.Length-.035f,s=>
                {
                    var p=start+path.AtDistance(s);
                    void After(Point2 pos,float travel)
                    {
                        var wanted=slice+p-pos;
                        if (!path.Bounds.Expand(gap).Contains(wanted)) return;
                        Consider(s,Project(m.Path,wanted),p,pos,travel,gate);
                    }
                    After(gate.ExitCenter,0);
                    foreach (var phi in BendAngles)
                        if (PredictArc(p,gate,phi,out var end,out var travel)) After(end,travel);
                    return gap<.015f;
                });
            }
        }
        if (cut<=0) return false;
        var command=via==null ? new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
            "倒到标记处",released,RecipeAction.Pour,angle,amount) : amount>0 ?
            new RecipeStep("vortex:"+via.Id,"漩涡转向",0,"沿漩涡转至标记处",released,
                RecipeAction.VortexArc,angle,amount) : PortalStep(via,angle);
        var replacement=new[]{
            new RecipeStep(m.Id,name,grind,"搅至标记处",pivot,expectedAngle:angle,
                travelDistance:cut,stirToEnd:false),
            command,
            new RecipeStep(m.Id,name,0,"搅完剩余路径",released+m.Path.EndAtGrind(grind)-(pivot-start),
                RecipeAction.Stir,angle,m.Path.AtGrind(grind).Length-cut,true)
        };
        _stats.DetourTrials++;
        bool improved=probe(replacement);
        if (improved) _stats.DetourWins++;
        return improved;
    }
}
