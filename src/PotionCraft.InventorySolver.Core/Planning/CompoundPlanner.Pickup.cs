using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // A pickup followed by a draw and a few fixed throws into a portal
        // often has much more room than its winning position suggests.
        // Defer equality to the next contact, then replay the entire suffix.
        internal static bool OpenPickup(Interval s) =>
            s.Target.Via!=null && s.Target.Goal==null && s.Target.Gate==null &&
            s.Target.Hops.Length==0 && s.Target.Radius>.08f && s.Count>=4 &&
            s.Start.Tail==null && s.Start.Parent!=null && s.Start.Step?.Action==RecipeAction.Pour &&
            s.Route[s.End].Step?.Action==RecipeAction.Pour;

        private sealed partial class LegSearch
        {
            internal bool TriedPickup;

            // Pair two short sequences. A guide from the old path orders the
            // first pair. Geometry of the last stroke screens the second one.
            // The intermediate effect can be anywhere on that stroke.
            private void ThroughPickup(Interval window,double budget,int variant)
            {
                var goal=window.Target.Via!;
                var start=window.Start;
                var before=start.Parent!;
                var herbs=_tour._ordinary;
                double unit=herbs[0].Item.BasePrice;
                if (budget<=4*unit+.001 || _expired()) return;
                TriedPickup=true;
                var pool=herbs.Where(m=>m.Item.BasePrice+3*unit<budget-.001 && start.Available(m))
                    .Take(18).ToArray();
                if (pool.Length==0) return;
                var samples=new[]{1f,.5f+.125f*(variant%4),.875f-.0625f*(variant%5),.3f+.05f*(variant%3)}.Distinct().ToArray();
                var links=pool.SelectMany(m=>samples.Select(g=>
                    (m,g,path:m.Profile.AtGrind(g),price:m.Item.BasePrice))).ToArray();
                var pairs=(from a in links from b in links
                           where (a.g==1 || b.g==1) && a.price+b.price+2*unit<budget-.001
                           select (a,b,delta:a.path.End+b.path.End,cost:a.price+b.price))
                    .OrderBy(z=>z.cost).ToArray();
                if (pairs.Length==0 || _expired()) return;

                Stop? Draw(Stop p,float distance)
                {
                    if (distance<.015f) return p;
                    var ray=_home-p.At;
                    return distance>ray.Length ? null : Pour(p,p.At+ray*(distance/ray.Length));
                }

                // A different draw on the preceding paid remainder can move
                // the next purchase to the opposite side of a narrow gap.
                var entries=new List<Stop>();
                if (before.Step is {Action:RecipeAction.Stir,StirToEnd:true} &&
                    before.Parent is {Step.Action:RecipeAction.Pour} prev && prev.Parent?.Tail!=null)
                {
                    for (int i=0;i<3;++i)
                    {
                        float draw=.25f*((6+variant*5+i*7)%16);
                        var wet=Draw(prev.Parent,draw);
                        if (wet?.Tail!=null && Travel(wet,null) is {} alternative)
                            entries.Add(alternative);
                    }
                }
                entries.Add(before);
                var old=window.Route;
                int middle=start.Count+(window.Count+1)/2;
                var guide=old.Skip(window.Begin+1).Take(window.End-window.Begin)
                    .FirstOrDefault(p=>p.Count>=middle && p.Tail==null)?.At ?? goal.Target.Position;
                int offers=0;
                bool Done()=>_expired() || Changes.Count>=4 || offers>=48;
                bool Join(Stop at)
                {
                    var finish=window.Target;
                    var draw=old[window.End].Step!.TravelDistance;
                    var ideal=at.At.DistanceTo(_tour.ClosestPour(at.At,finish.At));
                    bool found=false;
                    for (int k=0;k<13 && !Done();++k)
                    {
                        float d=k==0 ? ideal : draw+.25f*(k/2)*(k%2==0 ? -1 : 1);
                        if (k>0 && Math.Abs(ideal-d)<.015f) continue;
                        var end=Draw(at,d);
                        if (end==null || end.At.DistanceTo(finish.At)>finish.Radius+1.5f) continue;
                        ++offers;
                        var steps=end.Steps().Concat(old.Skip(window.End+1).Select(p=>p.Step!)).ToArray();
                        ++Fitted;
                        if (CheckInterval(window,end,steps,true,pickup:true)) found=true;
                    }
                    return found;
                }

                bool Pick(Stop p,Material m,float grind,Polyline path)
                {
                    var hits=new List<Stop>(1);
                    return FirstStroke(_world,goal,p.At,p.Angle,path,path.Length,arc=>
                    {
                        if (Done()) return true;
                        // Avoid taking the first pixel of a large contact.
                        // Probe the interior before falling back to the edge.
                        var middle=arc;
                        for (float d=arc+.03f;d<=path.Length && d<=arc+goal.Radius;d+=.03f)
                        {
                            if (!GradeOneAt(_world,goal,p.At+path.AtDistance(d),p.Angle)) break;
                            middle=(arc+d)*.5f;
                        }
                        var at=Travel(p,m,grind,middle) ?? Travel(p,m,grind,arc);
                        if (at==null) return false;
                        hits.Clear();
                        if (!CollectAt(at,goal,null,hits,at.At.DistanceTo(goal.Target.Position),false)) return false;
                        var marked=hits[0];
                        var next=marked.Tail==null ? marked : Travel(marked,null);
                        return next!=null && Join(next);
                    });
                }

                var ordered=pairs.OrderBy(x=>
                    x.cost+1.8*(start.At+x.delta).DistanceTo(guide)+
                    .56*_tour.Gap(start.At+x.delta,goal.Target.Position)).ToArray();
                foreach (var entry in entries)
                {
                    float baseDraw=start.Step!.TravelDistance;
                    foreach (float n in new[]{2*ContactMargin,baseDraw,baseDraw*(.5f+.25f*(variant%5))})
                    {
                        if (Done()) return;
                        if (Draw(entry,n) is not {} first) continue;
                        int cap=Math.Min(96,ordered.Length);
                        for (int i=0;i<cap && !Done();++i)
                        {
                            var left=ordered[(i+variant*37)%ordered.Length];
                            var x=Travel(first,left.a.m,left.a.g);
                            if (x==null || !x.Available(left.b.m)) continue;
                            var y=Travel(x,left.b.m,left.b.g);
                            if (y==null) continue;
                            foreach (var right in pairs)
                            {
                                if (left.cost+right.cost>=budget-.001 || Done()) break;
                                var at=y.At+right.a.path.End;
                                var center=goal.Target.Position-at-_world.Physics.Offset.Rotate(y.Angle);
                                if (!right.b.path.Bounds.Expand(goal.Radius).Contains(center) ||
                                    !y.Available(right.a.m)) continue;
                                var z=Travel(y,right.a.m,right.a.g);
                                if (z!=null && z.Available(right.b.m) &&
                                    Pick(z,right.b.m,right.b.g,right.b.path)) break;
                            }
                        }
                    }
                }
            }
        }
    }
}
