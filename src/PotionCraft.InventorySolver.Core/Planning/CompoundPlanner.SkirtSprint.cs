using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    private sealed partial class SkirtTour
    {
        // For a short tour a few overlong arcs can consume the entire next
        // pickup. Plan contact points on the effect rings, then steer the real
        // remaining curve along each chord. Halving a curved stroke can cost
        // more salt but saves paid length; subsequent passes can trade it back.
        private readonly Random _sprint = new(138187);
        private int _dash;
        private float Noise() => (float)_sprint.NextDouble();

        private Point2[] Landings(Step start,EffectGoal[] order)
        {
            var points=order.Select(g=>g.Target.Position).ToArray();
            for (int sweep=0;sweep<2;sweep++)
            for (int k=0;k<points.Length;k++)
            {
                int i=sweep==0 ? k : points.Length-1-k;
                var goal=order[i];
                if (goal.Tier==3) continue;
                var guide=_guides[goal];
                var from=i==0 ? start.At : points[i-1];
                var aim=guide.Target;
                var next=i+1<points.Length ? _guides[order[i+1]] : null;
                float radius=goal.Tier==2 ? .23f : goal.Radius-.052f;
                float score=float.MaxValue;
                var phase=Noise()*15;
                var ahead=.68f+.72f*Noise();
                for (int j=0;j<24;j++)
                {
                    var v=aim+new Point2(radius,0).Rotate(phase+15*j);
                    var d=guide.Gap(from,v)+ahead*(next?.Distance(v) ?? 0);
                    if (d>=score) continue;
                    score=d;
                    points[i]=v;
                }
            }
            return points;
        }

        // Arrival at the near edge can be followed by a controlled partial
        // orbit. This spends no ingredient length; the heat controller and
        // collision-aware simulator decide the real release point.
        private readonly struct Hop
        {
            internal readonly VortexDefinition? Gate;
            internal readonly Point2 Stop;
            internal readonly float Distance,Theta,Pull;
            internal Hop(Point2 stop,float distance,float pull,VortexDefinition? gate=null,float theta=0)
            { Stop=stop; Distance=distance; Gate=gate; Theta=theta; Pull=pull; }
        }

        private Hop Bridge(Point2 from,Point2 to,float edge)
        {
            float pull=DrawDistance(from,to,_origin);
            var best=new Hop(to,ReachabilityFloor.Gap(from-_origin,to-_origin),pull);
            foreach (var gate in _gates)
            {
                float radius=gate.ColliderRadius+_world.Physics.Radius-edge;
                var center=gate.EntryCenter;
                float first=ReachabilityFloor.Gap(from-_origin,center-_origin);
                if (first<=radius || first-radius>best.Distance) continue;
                float draw=DrawDistance(from,center,_origin);
                var near=from;
                if (draw>.01f) near+=(_origin-from)*(draw/from.DistanceTo(_origin));
                var enter=center+(near-center)*(radius/first);
                float jump=first-radius+ReachabilityFloor.Gap(gate.ExitCenter-_origin,to-_origin);
                if (jump+.025f<best.Distance) best=new Hop(enter,jump,draw,gate);
                float second=ReachabilityFloor.Gap(center-_origin,to-_origin);
                if (second+first-2*radius>best.Distance-.01f) continue;
                float theta=-Angle(enter-center,to-center);
                if (theta<0) theta+=360;
                theta*=MathF.PI/180;
                if (!ReachabilitySearch.PredictArc(_world.Physics.Vortex,enter,gate,theta,out var leave,out _)) continue;
                float arc=first-radius+ReachabilityFloor.Gap(leave-_origin,to-_origin);
                if (arc+.01f<best.Distance) best=new Hop(enter,arc,draw,gate,theta);
            }
            if (best.Theta==0 && best.Gate is {} portal && _dash%5!=1)
            {
                var radial=best.Stop-portal.EntryCenter;
                var offset=radial.Rotate(95*(Noise()-.5f))*(.62f+.38f*Noise());
                return new Hop(portal.EntryCenter+offset,best.Distance,best.Pull,portal);
            }
            if (best.Theta>0 && best.Gate is {} orbit && _dash%6!=1)
            {
                float entry=(Noise()-.5f)*36;
                float exit=(Noise()-.5f)*36;
                var at=orbit.EntryCenter+(best.Stop-orbit.EntryCenter).Rotate(entry);
                float radians=best.Theta+(entry-exit)*MathF.PI/180;
                if (radians>.06f) return new Hop(at,best.Distance,best.Pull,orbit,radians);
            }
            return best;
        }

        private Step? Straight(Step p,Point2 to,float bend)
        {
            while (!_expired() && p.Grains<_limit())
            {
                var dir=to-p.At;
                float distance=dir.Length;
                if (distance<.015f) return p;
                if (p.Tail.Length<.005f && p.Count<_request.RemainingSkirts) p=Throw(p,1);
                var tail=p.Tail;
                if (tail.Length<.005f) return distance<.038f ? p : null;
                float cut=Cut(tail,distance);
                if (cut<.005f || cut-distance>bend)
                {
                    float lo=Math.Min(.065f,Math.Min(tail.Length,distance)),hi=Math.Min(tail.Length,distance);
                    for (int i=0;i<9;i++)
                    {
                        float mid=(lo+hi)*.5f;
                        if (mid-tail.AtDistance(mid).Length<=bend) lo=mid;
                        else hi=mid;
                    }
                    cut=lo;
                }
                int dose=Dose(Angle(tail.AtDistance(cut),dir));
                if (Turn(p,dose) is not {} pivot || Stir(pivot,cut) is not {} next ||
                    next.At.DistanceTo(to)>distance-.001f) return null;
                p=next;
            }
            return null;
        }

        private Step? Detour(Step p, Point2 to,float bend)
        {
            var direct=Straight(p,to,bend);
            if (direct!=null) return direct;
            var d=to-p.At;
            var room=Remaining(p)-d.Length;
            if (room<.025f || d.Length<1) return null;
            var normal=new Point2(d.Y,-d.X)/d.Length;
            var amplitude=Math.Min(3f,.45f*MathF.Sqrt(room*(2*d.Length+room)));
            var t=.32f+.4f*Noise();
            var offset=amplitude*(.37f+.63f*Noise());
            if (Noise()<.5f) offset=-offset;
            for (int i=0;i<2;i++,offset=-offset)
            {
                var mark=p.At+d*t+normal*offset;
                if (Straight(p,mark,bend) is {} near && Straight(near,to,bend) is {} stop)
                    return stop;
            }
            return null;
        }

        // A cheap approach to one effect can end on the wrong side of the
        // next crossing. Preserve the intermediate portal exits in the main
        // beam, where ordinary steering and full jumps can reuse them.
        private void Relay(Step p,Guide guide,Guide? next,Action<Step> offer,Func<bool> stop)
        {
            ++_dash;
            var target=guide.Target;
            if (guide.Goal.Tier==1)
            {
                var ray=p.At-target;
                if (next!=null && Noise()<.55f) ray=next.Target-target;
                if (ray.Length>.1f)
                    target+=ray.Rotate((Noise()-.5f)*110)*((guide.Radius+.04f-.24f*Noise())/ray.Length);
            }
            else if (guide.Goal.Tier==2)
                target+=new Point2(.25f*Noise(),0).Rotate(Noise()*360);
            var bend=.003f+.041f*Noise();
            float edge=.02f+.11f*Noise();
            var previous=-1;
            for (int leg=0;leg<5 && !_expired() && !stop();leg++)
            {
                var hop=Bridge(p.At,target,edge);
                float direct=hop.Distance;
                if (leg<4 && _dash%3!=1)
                {
                    int winner=-1,index=0;
                    foreach (var (g,r,d) in guide.Gates)
                    {
                        ++index;
                        if (previous==index || d>=direct) continue;
                        float distance=guide.Gap(p.At,g.ColliderCenter);
                        float cost=Math.Max(0,distance-r)+d+(guide.Goal.Tier==1 ? .74f : 0);
                        if (cost+.05f>=direct || distance<.35f || p.At.DistanceTo(g.ExitCenter)<.17f) continue;
                        float pull=DrawDistance(p.At,g.ColliderCenter,_origin);
                        var from=p.At;
                        if (pull>.015f) from+=(_origin-from)*(pull/from.DistanceTo(_origin));
                        var dir=(from-g.ColliderCenter)/distance;
                        float radius=Math.Min(distance,r*(.74f+.32f*Noise()));
                        var entry=g.ColliderCenter+dir.Rotate((Noise()-.5f)*55)*radius;
                        hop=new Hop(entry,cost,pull,g);
                        winner=index;
                        direct=cost;
                    }
                    previous=winner;
                }
                if (direct>Remaining(p)+.45f) return;
                if (hop.Pull>.04f && Draw(p,hop.Pull) is {} wet) p=wet;
                if (Detour(p,hop.Stop,bend) is not {} stopAt) return;
                p=stopAt;
                if (hop.Gate is not {} gate)
                {
                    offer(p);
                    return;
                }
                if (hop.Theta>0)
                {
                    if (Orbit(p,gate,hop.Theta) is not {} moved) return;
                    p=moved;
                }
                else
                {
                    if (Jump(p,gate) is not {} jumped) return;
                    p=jumped;
                }
                offer(p);
            }
        }

        private Step? Orbit(Step p,VortexDefinition g,float theta)
        {
            if (!ReachabilitySearch.PredictArc(_world.Physics.Vortex,p.At,g,theta,out _,out var distance)) return null;
            var moved=_sim.FollowArc(g,p.At,p.Angle,p.Health,distance);
            if (!moved.Success || moved.Minimum<=_reserve) return null;
            return new Step(moved.EndPosition,p.Angle,moved.Health,p.Tail,p,
                new RecipeStep("vortex:"+g.Id,"漩涡转向",0,"沿漩涡转至标记处",moved.EndPosition,
                    RecipeAction.VortexArc,p.Angle,distance,expectedRemainingPathLength:p.Tail.Length));
        }

        private void Sprint(Step start,EffectGoal[] goals)
        {
            _dash++;
            var marks=Landings(start,goals);
            float edge=.018f+.085f*Noise();
            float bend=(_dash%5) switch {0=>.0025f,1=>.014f,2=>.04f,3=>.11f,_=>.28f};
            var p=start;
            for (int i=0;i<goals.Length;i++)
            {
                var guide=_guides[goals[i]];
                if (goals[i].Tier==2 && _dash%2!=0)
                    marks[i]=guide.Target+new Point2(.22f*Noise(),0).Rotate(Noise()*360);
                var hop=Bridge(p.At,marks[i],edge);
                if (hop.Distance>Remaining(p)+.04f) return;
                if (Remaining(p)-hop.Distance<.65f && hop.Theta>0)
                    bend=Math.Min(bend,.002f+.005f*Noise());
                if (hop.Pull>.04f && Draw(p,hop.Pull) is {} wet) p=wet;
                if (Detour(p,hop.Stop,bend) is not {} stop) return;
                p=stop;
                if (hop.Gate is {} g)
                {
                    if (hop.Theta==0)
                    {
                        if (Jump(p,g) is not {} jumped) return;
                        p=jumped;
                    }
                    else
                    {
                        if (Orbit(p,g,hop.Theta) is not {} moved) return;
                        p=moved;
                    }
                    float pull=DrawDistance(p.At,marks[i],_origin);
                    if (pull>.04f && Draw(p,pull) is {} drawn) p=drawn;
                    if (Detour(p,marks[i],bend) is not {} landed) return;
                    p=landed;
                }
                if (Collect(p,guide.Goal) is not {} hit) return;
                ++Reached[i+1];
                p=hit;
            }
            if (!_expired() && p.Count==_request.RemainingSkirts && !p.Unstirred) Submit(p);
        }
    }
}
