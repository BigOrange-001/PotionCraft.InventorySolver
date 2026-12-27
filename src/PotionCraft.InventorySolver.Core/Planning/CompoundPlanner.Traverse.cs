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
        private sealed partial class LegSearch
        {
            // Search freely between two certified states. The old route
            // supplies a cost-to-go estimate, not a list of required moves.
            // Price is charged at purchase and a collector can be visited
            // before or after a portal without ending the interval.
            internal void Traverse(Interval window, int capacity, double budget)
            {
                var target=window.Target;
                var start=window.Start;
                double limit=start.Cost+budget;
                var herb=_tour._ordinary;
                double unit=herb[0].Item.BasePrice;
                var layer=new List<Stop>();
                var points=new List<(double score,Stop node)>();
                int width=8+_seed%8;
                var targetAt=target.At;
                bool Need(Stop p) => target.Via!=null && p.Collected==start.Collected;
                var anchors=new List<(Point2 at,int collected,double fare)>();
                var turns=new List<VortexDefinition>();
                for (int i=window.Begin;i<=window.End;++i)
                {
                    var s=window.Route[i];
                    if (s.Step?.Action==RecipeAction.VortexArc && turns.Count<4 &&
                        Array.Find(_tour._gates,g=>"vortex:"+g.Id==s.Step.IngredientId) is {} turn &&
                        !turns.Contains(turn)) turns.Add(turn);
                    var rest=s.Tail?.End ?? default;
                    double future=window.Route[window.End].Cost-s.Cost;
                    anchors.Add((s.At,s.Collected,future+Math.Min(14,rest.Length*1.2)));
                    if (s.Tail!=null) anchors.Add((s.At+rest,s.Collected,future));
                }

                double Quote(Point2 at,int collected)
                {
                    double best=double.PositiveInfinity;
                    var ray=_home-at;
                    float size=Math.Max(1e-5f,Point2.Dot(ray,ray));
                    foreach (var a in anchors)
                    {
                        if (collected!=a.collected || a.fare>best) continue;
                        var delta=a.at-at;
                        var free=ray*Math.Clamp(Point2.Dot(delta,ray)/size,0,1);
                        double q=a.fare+1.72*(delta-free).Length+.16*delta.Length;
                        if (q<best) best=q;
                    }
                    return best;
                }

                Stop? Gather(Stop? p)
                {
                    if (p==null || !Need(p) || !GradeOneAt(_world,target.Via!,p.At,p.Angle)) return null;
                    var hits=new List<Stop>(1);
                    CollectAt(p,target.Via!,null,hits,p.At.DistanceTo(target.Via!.Target.Position),false);
                    return hits.FirstOrDefault();
                }

                bool Done() => _expired() || Changes.Count!=0 || Fitted>=28;
                bool Land(Stop? p)
                {
                    if (p==null || Need(p) || p.Cost>=limit-.001 || Done()) return false;
                    if (target.Goal!=null)
                    {
                        if (!GradeOneAt(_world,target.Goal,p.At,p.Angle) ||
                            _sim.TouchingVortex(p.At,p.Angle)!=null) return false;
                    }
                    else
                    {
                        if (!SimilarBend(p,window.Route[window.End])) return false;
                        if (target.Gate!=null)
                        {
                            if (_sim.TouchingVortex(p.At,p.Angle,0)!=target.Gate) return false;
                        }
                        else if (p.At.DistanceTo(targetAt)>Math.Max(.085f,target.Radius)) return false;
                    }
                    var steps=window.Connect(p,null);
                    if (steps==null) return false;
                    ++Fitted;
                    return CheckInterval(window,p,steps,true);
                }

                void Offer(Stop? p)
                {
                    if (p==null || Done() || p.Cost>=limit-.001) return;
                    p=Gather(p) ?? p;
                    if (Land(p)) return;
                    var goal=Need(p) ? target.Via : target.Goal;
                    if (goal!=null && FirstPour(_world,goal,p.At,p.Angle,float.MaxValue,out var edge,out _))
                    {
                        var draw=Pour(p,edge);
                        if (Need(p))
                        {
                            if (Gather(draw) is {} marked) Offer(marked);
                        }
                        else if (Land(draw)) return;
                    }
                    if (p.Tail!=null) return;
                    var aim=goal?.Target.Position ?? targetAt;
                    var pulled=_tour.ClosestPour(p.At,aim);
                    if (goal==null && pulled.DistanceTo(aim)<target.Radius+_world.Physics.Radius &&
                        Land(Pour(p,pulled))) return;
                    if (p.Cost+unit>=limit-.001) return;
                    double score=p.Cost+Quote(p.At,p.Collected)+2*(1-p.Health);
                    if (_seed%2==0) score+=.22*_tour.Gap(p.At,aim);
                    points.Add((score,p));
                }

                // The next paid action requires an empty queue. At a
                // landmark we can also resume midway down the inherited tail.
                void Resume(Stop? p)
                {
                    if (p==null || Done()) return;
                    Offer(p);
                    if (p.Tail==null) return;
                    Offer(Travel(p,null));
                    var goal=Need(p) ? target.Via : target.Goal;
                    if (goal!=null) FirstStroke(_world,goal,p.At,p.Angle,p.Tail,p.Tail.Length,arc=>
                    {
                        var hit=Travel(p,null,stop:arc);
                        if (!Need(p)) return Land(hit);
                        if (Gather(hit) is {} pick)
                            Offer(pick.Tail==null ? pick : Travel(pick,null));
                        return Done();
                    });
                    var aim=goal?.Target.Position ?? targetAt;
                    var dest=_tour.ClosestPour(p.At,aim-p.Tail.End);
                    if (Pour(p,dest) is {} pre) Offer(Travel(pre,null));
                    foreach (float n in new float[]{.4f,1.6f,3.4f})
                    {
                        var ray=_home-p.At;
                        if (ray.Length>n && Pour(p,p.At+ray*(n/ray.Length)) is {} wet) Offer(Travel(wet,null));
                    }
                }

                void Step(Stop? p)
                {
                    if (p==null || Done()) return;
                    Resume(p);
                    if (_tour._request.AllowVortex && _sim.TouchingVortex(p.At,p.Angle,0) is {} g)
                    {
                        Resume(Teleport(p,g));
                        var aim=Need(p) ? target.Via!.Target.Position : targetAt;
                        Steer(p,g,aim,false,Resume);
                    }
                }

                var moves=new List<(double rank,Material m,float grind)>();
                var tested=new HashSet<Material>();
                // An orbit used for steering may have a very poor exit.
                // Look for contact inside a cheaper stroke independently
                // of the teleport price. Both halves retain the actual tail.
                void TurnAtContact(Stop p,Material m,Point2 aim)
                {
                    var path=m.Profile.Full;
                    foreach (var g in turns)
                    {
                        if (Done()) return;
                        var center=g.ColliderCenter-_world.Physics.Offset.Rotate(p.Angle);
                        float r=g.ColliderRadius+_world.Physics.Radius-.14f;
                        if (_tour.Gap(p.At,center)>m.Reach+r) continue;
                        bool SteerAt(Stop? at)
                        {
                            if (at==null || _sim.TouchingVortex(at.At,at.Angle,0)!=g) return false;
                            int before=points.Count;
                            Steer(at,g,aim,false,Resume);
                            return Done() || points.Count>before;
                        }
                        if (ReachabilitySearch.InsideDisk(path,center-p.At,r,.025f,path.Length,
                            arc=>Done() || SteerAt(Travel(p,m,stop:arc)))) continue;
                        if (WaterEnvelope.PullThrough(path,p.At,_home,center,r,.025f,null,out var cut,out var draw) &&
                            Travel(p,m,stop:cut) is {} pivot)
                        {
                            var ray=_home-pivot.At;
                            if (ray.Length>draw) SteerAt(Pour(pivot,pivot.At+ray*(draw/ray.Length)));
                        }
                    }
                }
                void Branch(Stop p, int depth)
                {
                    var goal=Need(p) ? target.Via : target.Goal;
                    var aim=goal?.Target.Position ?? targetAt;
                    float tolerance=goal==null ? target.Gate==null ? target.Radius :
                        target.Radius+_world.Physics.Radius-.12f : Math.Max(.02f,goal.Radius-ContactMargin);
                    moves.Clear();
                    foreach (var m in herb)
                    {
                        double spent=p.Cost+m.Item.BasePrice;
                        if (spent>=limit-.001 || Done()) break;
                        if (!p.Available(m)) continue;
                        var path=m.Profile.Full;
                        if (_tour.Gap(p.At,aim)<=m.Reach+tolerance+.15)
                        {
                            if (goal!=null)
                                FirstStroke(_world,goal,p.At,p.Angle,path,path.Length,arc=>
                                {
                                    var hit=Travel(p,m,stop:arc);
                                    if (!Need(p)) return Land(hit);
                                    if (Gather(hit) is {} pick) Resume(pick);
                                    return Done();
                                });
                            if (WaterEnvelope.PullThrough(path,p.At,_home,aim,tolerance,
                                m.Profile.PrefixAt(0).Length,null,out float cut,out _) &&
                                Travel(p,m,m.Profile.GrindAtArc(cut)) is {} close) Step(close);
                            if (goal==null && target.Gate==null)
                            {
                                float needed=ReachabilitySearch.Project(m.Profile,aim-p.At);
                                if ((p.At+m.Profile.EndAtGrind(needed)).DistanceTo(aim)<.08f)
                                    Step(Travel(p,m,needed));
                            }
                        }
                        if (depth==capacity || spent+unit>=limit-.001) continue;
                        foreach (var t in m.Profile.Templates)
                        {
                            var q=p.At+t.Path.End;
                            double score=spent+Quote(q,p.Collected);
                            moves.Add((score,m,t.Grind));
                        }
                        float g=.06f+.9f*((_seed*37+depth*13+moves.Count*7)%97)/97;
                        moves.Add((spent+Quote(p.At+m.Profile.EndAtGrind(g),p.Collected),m,g));
                    }
                    if (Done()) return;
                    moves.Sort((a,b)=>a.rank.CompareTo(b.rank));
                    tested.Clear();
                    int tries=0;
                    foreach (var move in moves)
                    {
                        if (Done() || tries>38) break;
                        bool first=tested.Add(move.m);
                        if (tries>=17 && !first) continue;
                        ++tries;
                        var step=Travel(p,move.m,move.grind);
                        Step(step);
                        if (!first) continue;
                        if (turns.Count!=0 && tries<=12 && _seed%4==1)
                            TurnAtContact(p,move.m,aim);
                        if (target.Hops.Length>0)
                            StirIntoGate(p,move.m,target.Hops,q=>Quote(q,p.Collected),aim,Resume);
                        if (WaterEnvelope.NearestDraw(move.m.Profile.Full,p.At,_home,aim,out float cursor,
                            out float water)<Math.Max(.1f,tolerance) && water>.025f && cursor>.02f &&
                            Travel(p,move.m,stop:cursor) is {} part)
                        {
                            var axis=_home-part.At;
                            if (axis.Length>water) Resume(Pour(part,part.At+axis*(water/axis.Length)));
                        }
                        if (step==null) continue;
                        var ray=_home-step.At;
                        var len=ray.Length;
                        if (len>.5f)
                        {
                            var preferred=_tour.ClosestPour(step.At,aim);
                            if (preferred.DistanceTo(step.At)>.025f) Step(Pour(step,preferred));
                            float shift=.14f+.34f*((tries*11+_seed+depth)%11);
                            if (len>shift) Step(Pour(step,step.At+ray*(shift/len)));
                        }
                    }
                }

                var cells=new HashSet<((int,int,int),int)>();
                void Select()
                {
                    points.Sort((a,b)=>a.score.CompareTo(b.score));
                    layer.Clear();
                    cells.Clear();
                    foreach (var entry in points)
                    {
                        var p=entry.node;
                        if (!cells.Add((StateCell(p.At,.85f+(_seed%4)*.33f,p.Angle),p.Collected))) continue;
                        layer.Add(p);
                        if (layer.Count>=width) break;
                    }
                    points.Clear();
                }

                Step(start);
                // A long pull just before the first throw is still a free
                // variable. Retain the original start while moving it along
                // the actual water ray. Recompute rotation before buying.
                if (start.Step?.Action==RecipeAction.Pour && start.Step.TravelDistance>.5f &&
                    start.Parent is {} dry && !Done())
                {
                    var ray=_home-dry.At;
                    var len=ray.Length;
                    if (len>.05f)
                    {
                        var unitRay=ray/len;
                        var delta=.24f+.14f*(_seed%5);
                        foreach (int scale in new[]{-1,1,-4,4,-9,9})
                        {
                            var draw=start.Step.TravelDistance+scale*delta;
                            if (draw>.02f && draw<len) Step(Pour(dry,dry.At+unitRay*draw));
                        }
                    }
                }
                Select();
                for (int depth=1;depth<=capacity && layer.Count!=0 && !Done();++depth)
                {
                    foreach (var p in layer)
                    {
                        if (Done()) return;
                        Branch(p,depth);
                    }
                    Select();
                    if (depth<capacity && layer.Count!=0 && !Need(layer[0]) && target.Gate==null &&
                        target.Goal==null && _tour.Gap(layer[0].At,targetAt)<15 && !Done())
                        BridgeTo(layer[0],targetAt,limit,false,p=>Done() || Land(p));
                }
            }
        }
    }
}
