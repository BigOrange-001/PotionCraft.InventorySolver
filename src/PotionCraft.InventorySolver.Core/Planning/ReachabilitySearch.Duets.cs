using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Distribute the salt needed by a rotated target over two ingredients.
    // If both are queued at the start, the first rotation applies to both.
    // If the second enters later, it starts from its ordinary orientation.
    // In the first ingredient's frame the two free grind controls satisfy
    // A(s) + R(b-a) B(t) = R(-a) (goal-position).
    private void RotatedPairs(Prefix node,Material first,Material second,bool deep)
    {
        var pool=_lane.Shared.Pool!;
        var degree=TierRules.DeltaAngle(node.Angle,_request.Target.Rotation);
        var delta=_target-node.Position;
        if (Math.Abs(degree)<1 || delta.Length > first.Path.Full.Length+second.Path.Full.Length+.001f) return;
        var salts=_world.Salts;
        var paid=node.Cost+first.Price+second.Price;
        int count=node.Depth+2;
        foreach (var item in _request.Snapshot.Inventory)
        {
            var unit=item.Id==salts.SunId ? salts.SunDeltaDegrees : item.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
            if (item.Count<1 || Math.Abs(unit)<.00001f || unit*degree<0 && Math.Abs(degree)<179.99f) continue;
            var turn=Math.Abs(degree)*Math.Sign(unit);
            int hi=Math.Min(item.Count,(int)Math.Round(turn/unit));
            if (hi<1 || _world.Tiers.RawPower(.0015f,turn-hi*unit)<1) continue;
            int lo=0;
            while (lo+1<hi)
            {
                var mid=(lo+hi)/2;
                if (_world.Tiers.RawPower(.0015f,turn-mid*unit)>=1) hi=mid;
                else lo=mid;
            }
            for (int n=Math.Max(1,hi-1);n<=Math.Min(hi+(deep?3:0),item.Count);n++)
            {
                if (!WorthTrying(count,paid+item.BasePrice*n,pool)) break;
                if (_world.Tiers.RawPower(.0001f,turn-n*unit)<1) continue;
                Check();
                var denom=Math.Min(n,deep?10:3);
                for (int split=0;split<=denom;split++)
                {
                    var x=(int)Math.Round((double)split*n/denom);
                    if (Attempt(x,false,n)) return;
                    if (x>0 && !first.Path.Definition.IsTeleportation && !second.Path.Definition.IsTeleportation &&
                        Attempt(x,true,n)) return;
                }

                // Reserve some of the mandatory salt for the bottle after
                // the last stir. The path may need a much smaller turn than
                // the effect itself. The final dose is solved by TryStop.
                if (deep && n==hi && n>2)
                {
                    int parts=Math.Min(22,n);
                    for (int j=1;j<parts;j++)
                    {
                        Check();
                        int used=(int)Math.Round((double)j*n/parts);
                        if (Attempt(0,false,used) || Attempt(used,false,used)) return;
                        if (!first.Path.Definition.IsTeleportation && !second.Path.Definition.IsTeleportation &&
                            (Attempt(used,true,used) || Attempt(used/2,true,used))) return;
                    }
                }

                bool Attempt(int x,bool together,int used)
                {
                    var a=x*unit;
                    var b=(together ? used : used-x)*unit;
                    var direction=_axis.Rotate(a);
                    var need=new Point2(Point2.Dot(direction,delta),Point2.Cross(direction,delta));
                    var rotation=new Point2(1,0).Rotate(b-a);
                    var trials=0;
                    bool done=false;
                    first.Track.VisitPoint(second.Terminal,need,rotation,(s,t)=>
                    {
                        if (s<.005f || t<.005f) return false;
                        if (++trials>4) return true;
                        _stats.GeometryIntersections++;
                        var entries=new List<RecipeStep>(node.Steps);
                        var p=node.Position;
                        float angle=node.Angle;
                        void Add(Material m,float grind) => entries.Add(new RecipeStep(m.Id,m.Path.Definition.Name,
                            grind,"投料后先不搅拌",p,expectedAngle:angle,isTeleportation:m.Path.Definition.IsTeleportation,queueOnly:true));
                        void Pay(int grains)
                        {
                            if (grains<1) return;
                            angle+=grains*unit;
                            entries.Add(new RecipeStep(item.Id,item.Name,0,"旋转剩余路径",p,RecipeAction.Salt,angle,amount:grains));
                        }
                        void Move(Material m,float arc,float spin,bool finish)
                        {
                            p+=m.Path.Full.AtDistance(arc).Rotate(spin);
                            var crystal=m.Path.Definition.IsTeleportation;
                            entries.Add(new RecipeStep(m.Id,m.Path.Definition.Name,0,crystal?"等待传送完成":"搅至标记处",p,
                                crystal?RecipeAction.Teleport:RecipeAction.Stir,angle,arc,finish,isTeleportation:crystal));
                        }
                        bool full=second.Path.Definition.IsTeleportation || t>=second.Path.Full.Length-.005f;
                        var grind=full ? second.Path.GrindAtArc(t) : 1;
                        Add(first,first.Path.GrindAtArc(s));
                        if (together) Add(second,grind);
                        Pay(x);
                        Move(first,s,a,!together);
                        if (!together) Add(second,grind);
                        Pay(used-x);
                        Move(second,t,b,full);
                        if (!Finish(entries.ToArray(),p,angle)) return false;
                        if (_hit!=null && _lane.Shared.Pool!.Publish(_request,_hit)) _stats.RotatedPairWins++;
                        _hit=null;
                        _stats.GeometrySolved=true;
                        done=true;
                        return true;
                    });
                    return done;
                }
            }
        }
    }
}
