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
        // Suffixes are requirements, not certified continuations. Two routes
        // visiting the same vortex or effect may have completely different
        // remaining curves and stock. Join only by rebuilding the controls and
        // replaying from the initial brew, including the entire new suffix.
        internal sealed class Connections
        {
            internal sealed class Tail
            {
                internal readonly Stop[] Path;
                internal readonly int Cut;
                internal readonly bool Payment;
                internal Stop At => Path[Cut];
                internal double Price => Path[^1].Cost-At.Cost;
                internal Tail(Stop[] path,int cut,bool payment=false)
                { Path=path; Cut=cut; Payment=payment; }
            }
            private sealed class Group
            {
                internal readonly List<Stop> Heads=new();
                internal readonly List<Tail> Tails=new();
            }
            private readonly Dictionary<(int,string),Group> _groups=new();
            private readonly List<(Stop head,Tail tail,double rank)> _pending=new();
            private int _dryBids;
            internal void BidResult(bool saved) => _dryBids=saved ? 0 : Math.Min(24,_dryBids+1);

            private void BoundPending()
            {
                if (_pending.Count<=384) return;
                _pending.Sort((a,b)=>a.rank.CompareTo(b.rank));
                _pending.RemoveRange(192,_pending.Count-192);
            }

            // A complete path tells us where a cheaper purchase would have
            // to reconnect. Register only gaps with spending headroom and a
            // known, unconsumed suffix. Share the same small time allowance
            // and replay gate as cross-route joins.
            internal void Demand(EffectTour tour,Stop end,double limit)
            {
                if (tour._ordinary.Length==0 || end.Cost>limit*1.07+.001) return;
                var stack=new Stack<Stop>();
                for (var p=end;p!=null;p=p.Parent) stack.Push(p);
                var route=stack.ToArray();
                double cheapest=tour._ordinary[0].Item.BasePrice;
                var proposals=new List<(Stop head,Tail tail,double rank)>();
                for (int i=0;i<route.Length-2;i++)
                {
                    var head=route[i];
                    if (head.Tail!=null || route[i+1].Step?.Action is not
                        (RecipeAction.Ingredient or RecipeAction.Salt)) continue;
                    for (int j=i+1;j<route.Length-1;j++)
                    {
                        var stop=route[j];
                        if (stop.Step!.Action is RecipeAction.Collect or RecipeAction.Vortex ||
                            stop.Count-head.Count>4) break;
                        if (stop.Tail!=null || route[j+1].Step!.Action is not
                            (RecipeAction.Ingredient or RecipeAction.Collect or RecipeAction.Vortex)) continue;
                        double spent=stop.Cost-head.Cost;
                        double room=limit-end.Cost+spent;
                        if (room<=.001) continue;
                        var gap=tour.Gap(head.At,stop.At);
                        if (j==route.Length-2 && route[j+1].Step!.Action==RecipeAction.Collect &&
                            tour._request.Compound!.Find(route[j+1].Step!.IngredientId) is { Tier:1 } final)
                            gap=Math.Max(0,tour.Gap(head.At,final.Target.Position)-final.Radius-tour._world.Physics.Offset.Length);
                        if (gap>.04f && room<=cheapest+.001) continue;
                        if (gap>2*tour._reach+.04f) continue;
                        // The price is a scheduling estimate only. A large
                        // crystal purchase is worth examining even when the
                        // alternative has more ingredients.
                        double quote=gap<=.04f ? 0 : Math.Max(cheapest,gap*tour._rate);
                        proposals.Add((head,new Tail(route,j,true),end.Cost-spent+quote));
                    }
                }
                _pending.AddRange(proposals.OrderBy(p=>p.rank).Take(20));
                BoundPending();
            }

            private static bool Near(Stop a,Stop b) =>
                a.At.DistanceTo(b.At)<.18f && Math.Abs(TierRules.DeltaAngle(a.Angle,b.Angle))<1 &&
                (a.Tail?.End ?? default).DistanceTo(b.Tail?.End ?? default)<.24f && SimilarBend(a,b);

            // A cheaper arrival may need a completely new middle if one
            // entry bought the following ingredients before the jump.
            internal Stop? OtherArrival(EffectTour tour,Stop old)
            {
                if (old.Step?.Action is not (RecipeAction.Collect or RecipeAction.Vortex)) return null;
                int mask=0;
                for (var p=old;p?.Step!=null;p=p.Parent)
                    if (p.Step.Action==RecipeAction.Collect &&
                        tour._request.Compound!.Find(p.Step.IngredientId) is {} goal)
                        mask|=tour._bits[goal];
                if (!_groups.TryGetValue((mask,old.Step.IngredientId),out var g)) return null;
                Stop? chosen=null;
                double best=double.PositiveInfinity;
                var tip=old.At+(old.Tail?.End ?? default);
                foreach (var h in g.Heads)
                {
                    if (h.Cost>=old.Cost-.25 || h.Collected!=old.Collected || Near(h,old)) continue;
                    double score=h.Cost+.65*tip.DistanceTo(h.At+(h.Tail?.End ?? default))+4*(1-h.Health);
                    if (score>=best) continue;
                    best=score;
                    chosen=h;
                }
                return chosen;
            }

            internal void Record(EffectTour tour,Stop end,bool complete,double limit)
            {
                int mask=0;
                var spec=tour._request.Compound!;
                var path=new List<Stop>();
                for (var p=end;p?.Step!=null;p=p.Parent)
                {
                    if (p.Parent==null) return;
                    path.Add(p);
                }
                path.Reverse();
                var route=complete ? path.ToArray() : Array.Empty<Stop>();
                for (int i=0;i<path.Count-1;i++)
                {
                    var p=path[i];
                    var s=p.Step!;
                    if (s.Action==RecipeAction.Collect)
                    {
                        if (spec.Find(s.IngredientId) is not {} goal) return;
                        mask|=tour._bits[goal];
                    }
                    else if (s.Action==RecipeAction.Pour)
                    {
                        var ray=p.At-tour._home;
                        if (ray.Length<.02f) Save(p,i,"home");
                        else if (s.TravelDistance>=3 && p.Tail==null && p.Parent is { Tail:null } before)
                        {
                            // A long water crossing constrains the bearing,
                            // but its starting radius can be quite different.
                            // Ask for the actual landing from the *pre-pour*
                            // state. The bucket is only a lookup accelerator.
                            int bearing=(int)Math.Round(Math.Atan2(ray.Y,ray.X)*72/Math.PI);
                            string id="draw:"+(bearing+144)%144+":"+(int)(ray.Length/8);
                            if (complete || _groups.ContainsKey((mask,id)))
                                Save(p,i,id,before);
                        }
                        continue;
                    }
                    else if (s.Action!=RecipeAction.Vortex) continue;
                    Save(p,i,s.IngredientId);
                }
                if (!complete && end.Step is { Action:RecipeAction.Collect } last &&
                    spec.Find(last.IngredientId) is {} reached)
                {
                    mask|=tour._bits[reached];
                    Save(end,path.Count-1,last.IngredientId);
                }

                void Save(Stop p,int cut,string id,Stop? from=null)
                {
                    if (p.Cost>=limit) return;
                    var key=(mask,id);
                    if (!_groups.TryGetValue(key,out var g)) _groups[key]=g=new Group();
                    var head=from ?? p;
                    int old=g.Heads.FindIndex(h=>h==head || Near(h,head));
                    if (old<0 || g.Heads[old].Cost>head.Cost+.00001)
                    {
                        if (old>=0) g.Heads.RemoveAt(old);
                        g.Heads.Add(head);
                        g.Heads.Sort((a,b)=>a.Cost.CompareTo(b.Cost));
                        if (g.Heads.Count>5) g.Heads.RemoveAt(5);
                        if (g.Heads.Contains(head)) foreach (var tail in g.Tails) Match(head,tail);
                    }
                    if (!complete) return;
                    var suffix=new Tail(route,cut);
                    old=g.Tails.FindIndex(t=>Near(t.At,p));
                    if (old>=0 && g.Tails[old].Price<=suffix.Price+.00001) return;
                    if (old>=0) g.Tails.RemoveAt(old);
                    g.Tails.Add(suffix);
                    g.Tails.Sort((a,b)=>a.Price.CompareTo(b.Price));
                    if (g.Tails.Count>4) g.Tails.RemoveAt(4);
                    if (g.Tails.Contains(suffix)) foreach (var other in g.Heads) Match(other,suffix);
                }

                void Match(Stop head,Tail tail)
                {
                    if (head==tail.At || head.Cost+tail.Price>=limit-.0001) return;
                    var d=tail.At.Step?.Action==RecipeAction.Pour ? tour.Gap(head.At,tail.At.At) :
                        (head.At+(head.Tail?.End ?? default)).DistanceTo(tail.At.At+(tail.At.Tail?.End ?? default));
                    _pending.Add((head,tail,head.Cost+tail.Price+1.5*d));
                    BoundPending();
                }
            }

            internal IEnumerable<(Stop head,Tail tail)> Take(int count,double limit)
            {
                if (_pending.Count==0) yield break;
                _pending.RemoveAll(p=>p.head.Cost+p.tail.Price>=limit-.00001);
                // Give independently discovered routes first refusal. Bids
                // that repeatedly fail to reduce the full bill get at most
                // one cheap retry per wave, even if their quote looks good.
                int quota=_dryBids<8 ? 6 : _dryBids<24 ? 2 : 1;
                _pending.Sort((a,b)=>a.tail.Payment==b.tail.Payment ? b.rank.CompareTo(a.rank) :
                    b.tail.Payment.CompareTo(a.tail.Payment));
                while (_pending.Count>0 && count-->0)
                {
                    var next=_pending[^1];
                    if (next.tail.Payment && quota--==0) yield break;
                    _pending.RemoveAt(_pending.Count-1);
                    yield return (next.head,next.tail);
                }
            }
        }

        // A successful recombination can improve several parts of the pot.
        // Retain only states observed during its own exact replay. A pending
        // multi-part queue cannot be represented by one Stop, so decline to
        // index such a trace rather than give a later search a fictitious tail.
        internal Stop? FromReplay(RecipeStep[] trace,(float health,Polyline? tail)[] states)
        {
            if (trace.Length!=states.Length || trace.Length==0) return null;
            var brew=_request.Snapshot.Brew!;
            var ledger=new MaterialCostLedger(_request.Snapshot);
            var end=new Stop(brew.Position,brew.Health,angle:brew.Angle);
            for (int i=0;i<trace.Length;i++)
            {
                var step=trace[i];
                var (health,tail)=states[i];
                if (health<=_reserve || step.ExpectedPosition is not {} at ||
                    step.ExpectedRemainingPathLength is not {} left || left!=(tail?.Length ?? 0)) return null;
                double price=step.Action switch
                {
                    RecipeAction.Ingredient => ledger.Price(step.IngredientId),
                    RecipeAction.Salt => ledger.Price(step.IngredientId)*step.Amount,
                    _ => 0
                };
                end=new Stop(at,health,end,step,price,tail);
            }
            return end;
        }

        internal long TryConnections(Connections book,int seed,Func<double> ceiling,Func<bool> expired,
            Func<RecipeStep[],bool> submit,SearchDiagnostics stats)
        {
            var joiner=new LegSearch(this,expired,1,seed,ceiling(),false,true);
            Stop? improved=null;
            foreach (var (head,tail) in book.Take(12,ceiling()))
            {
                if (expired()) break;
                bool draw=!tail.Payment && tail.At.Step?.Action==RecipeAction.Pour && tail.At.At.DistanceTo(_home)>=.02f;
                if (draw) stats.WaterJoinPairs++;
                if (tail.Payment) stats.PaymentBids++;
                else stats.SeamPairs++;
                int wins=stats.PaymentWins;
                joiner.Join(head,tail,ceiling,steps=>
                {
                    if (_cache.BadStarts?.Contains(steps)==true || expired()) return false;
                    var plan=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,
                        steps,"",_request.Compound!.Goals[0].Tier);
                    var trace=new List<RecipeStep>();
                    if (tail.Payment) stats.PaymentProbes++;
                    else stats.SeamProbes++;
                    var states=new (float health,Polyline? tail)[steps.Length];
                    if (!RecipeReplay.RunObserved(_request,plan,trace:trace,correctFinalPour:false,
                        observe:(index,_,_,hp,_)=>states[index].health=hp,
                        observeTail:(index,_,_,_,curve)=>states[index].tail=curve).Success)
                        return false;
                    var actual=trace.ToArray();
                    if (!tail.Payment) stats.SeamMatches++;
                    double prior=ceiling();
                    if (submit(actual))
                    {
                        if (draw) ++stats.WaterJoinWins;
                        if (tail.Payment) ++stats.PaymentWins;
                        else ++stats.SeamWins;
                        if (ceiling()<prior-.00001) improved=FromReplay(actual,states);
                        return true;
                    }
                    if (_cache.Strikes!=null) Retire(steps,_cache.Strikes.FailedLength(actual),stats);
                    return false;
                });
                if (tail.Payment) book.BidResult(stats.PaymentWins>wins);
            }
            // Publish after enumeration so a join cannot trigger repeated
            // work on its own offspring in the same time slice.
            if (improved!=null)
            {
                ++stats.ReusedJoins;
                book.Record(this,improved,true,ceiling());
                book.Demand(this,improved,ceiling());
                if (_cache.Race is {} race)
                    for (var p=improved.Parent;p!=null;p=p.Parent)
                        if (p.Step?.Action==RecipeAction.Collect) ShareArrival(race,p);
            }
            return joiner.Expanded;
        }

        private sealed partial class LegSearch
        {
            // Join at the same event or reach a later payment boundary using
            // the real tail, a free draw or a new affordable purchase. No
            // potion may skip an effect or assume a jump for free.
            internal void Join(Stop from,Connections.Tail tail,Func<double> ceiling,
                Func<RecipeStep[],bool> verify)
            {
                var end=tail.Path[^1];
                bool finished=false;
                bool Offer(Stop prefix,int index)
                {
                    var before=tail.Path[index];
                    if (finished || _expired() || prefix.Cost+end.Cost-before.Cost>=ceiling()-.0001 ||
                        prefix.Count+end.Count-before.Count>_tour._options.MaxIngredients) return false;
                    var steps=prefix.Steps();
                    var joined=new RecipeStep[steps.Length+tail.Path.Length-index-1];
                    Array.Copy(steps,joined,steps.Length);
                    for (int k=index+1;k<tail.Path.Length;++k)
                        joined[steps.Length+k-index-1]=tail.Path[k].Step!;
                    finished=verify(joined);
                    return finished;
                }

                var donor=tail.At;
                if (from.At.DistanceTo(donor.At)<.4f && (from.Tail?.End ?? default)
                    .DistanceTo(donor.Tail?.End ?? default)<.65f && Offer(from,tail.Cut)) return;
                var empty=from.Tail==null ? from : Travel(from,null);
                for (int i=tail.Cut;i<tail.Path.Length && !_expired();i++)
                {
                    if (i>tail.Cut && tail.Payment) break;
                    var to=tail.Path[i];
                    if (i>tail.Cut && (to.Step!.Action is RecipeAction.Collect or RecipeAction.Vortex ||
                        to.Count>donor.Count+3)) break;
                    if (to.Tail!=null || i+1>=tail.Path.Length ||
                        tail.Path[i+1].Step!.Action is not (RecipeAction.Ingredient or RecipeAction.Collect or RecipeAction.Vortex)) continue;
                    double budget=ceiling()-end.Cost+to.Cost;
                    var aim=to.At;
                    var next=tail.Path[i+1].Step!;
                    var reset=next.Action==RecipeAction.Vortex && _tour._request.AllowVortex ?
                        Array.Find(_tour._gates,g=>"vortex:"+g.Id==next.IngredientId) : null;
                    // The final pickup has no future pose to preserve. Any
                    // reachable point of the requested grade can finish it.
                    var final=i==tail.Path.Length-2 && next.Action==RecipeAction.Collect && next.Amount==1 ?
                        _tour._request.Compound!.Find(next.IngredientId) : null;
                    bool Land(Stop? p) => p!=null && (p.At.DistanceTo(aim)<.035f ||
                        final!=null && GradeOneAt(_world,final,p.At,p.Angle)) && Offer(p,i);
                    bool Complete(Stop p) => final!=null && FirstPour(_world,final,p.At,p.Angle,
                        float.MaxValue,out var at,out _) && Land(Pour(p,at));
                    bool Draw(Stop p,Material? material)
                    {
                        var path=material?.Profile.Full ?? p.Tail!;
                        if (WaterEnvelope.NearestDraw(path,p.At,_home,aim,out float arc,out float draw)>.025f ||
                            draw<.01f || arc<.01f && material!=null) return false;
                        var pre=arc<.01f ? p : Travel(p,material,stop:arc);
                        if (pre==null || pre.At.DistanceTo(_home)<draw) return false;
                        var pulled=Pour(pre,pre.At+(_home-pre.At)*(draw/pre.At.DistanceTo(_home)));
                        return pulled!=null && Land(pulled.Tail==null ? pulled : Travel(pulled,null));
                    }
                    if (from.Tail!=null && Draw(from,null)) return;
                    if (empty==null) continue;
                    if (Land(empty) || Complete(empty) || Land(Pour(empty,_tour.ClosestPour(empty.At,aim)))) return;
                    if (empty.Count>=_tour._options.MaxIngredients) return;
                    float gap=_tour.Gap(empty.At,aim);
                    if (final!=null) gap=Math.Min(gap,_tour.Gap(empty.At,final.Target.Position)-
                        final.Radius-_world.Physics.Offset.Length);
                    foreach (var m in _tour._ordinary)
                    {
                        if (empty.Cost+m.Item.BasePrice>=budget || _expired()) break;
                        if (!empty.Available(m)) continue;
                        if (reset!=null)
                        {
                            // An empty-tail vortex fixes the next position.
                            // Any safe entry into the correct collider can
                            // serve the suffix, not just its original point.
                            var center=reset.ColliderCenter-empty.At-_world.Physics.Offset.Rotate(empty.Angle);
                            var reach=reset.ColliderRadius+_world.Physics.Radius-.15f;
                            if (reach>0 && m.Profile.Full.Bounds.Expand(reach).Contains(center))
                                ReachabilitySearch.InsideDisk(m.Profile.Full,center,reach,.015f,m.Profile.Full.Length,
                                    d=>Travel(empty,m,m.Profile.GrindAtArc(d)) is {} at &&
                                        _sim.TouchingVortex(at.At,at.Angle,0)==reset && Offer(at,i));
                            if (finished) return;
                        }
                        if (m.Reach+.02f<gap) continue;
                        if (final!=null && FirstStroke(_world,final,empty.At,empty.Angle,m.Profile.Full,
                            m.Profile.Full.Length,d=>Land(Travel(empty,m,stop:d)))) return;
                        float grind=ReachabilitySearch.Project(m.Profile,aim-empty.At);
                        if ((empty.At+m.Profile.EndAtGrind(grind)).DistanceTo(aim)<.04f &&
                            Land(Travel(empty,m,grind))) return;
                        if (Draw(empty,m)) return;
                        // A shortened grind followed by a draw is different
                        // from cutting the full path and consuming its tail.
                        if (WaterEnvelope.PullThrough(m.Profile.Full,empty.At,_home,final?.Target.Position ?? aim,
                            final==null ? .019f : final.Radius-ContactMargin,m.Profile.PrefixAt(0).Length,
                            null,out var arc,out _) && Travel(empty,m,m.Profile.GrindAtArc(arc)) is {} ground &&
                            (Complete(ground) || Land(Pour(ground,_tour.ClosestPour(ground.At,aim))))) return;
                        if (!WaterEnvelope.BetweenRays(m.Profile.Full,empty.At,_home,aim,
                            m.Profile.PrefixAt(0).Length,_seed%2==0,out var pull,out var cursor,out _)) continue;
                        var dir=_home-empty.At;
                        var pre=Pour(empty,empty.At+dir*(pull/dir.Length));
                        if (pre==null) continue;
                        var mid=Travel(pre,m,m.Profile.GrindAtArc(cursor));
                        if (mid!=null && Land(Pour(mid,_tour.ClosestPour(mid.At,aim)))) return;
                    }
                    if (_expired()) return;
                    BridgeTo(empty,aim,budget,false,Land);
                    if (finished) return;
                }
            }
        }
    }
}
