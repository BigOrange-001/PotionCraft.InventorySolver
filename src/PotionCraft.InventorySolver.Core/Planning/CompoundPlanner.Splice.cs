using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Local to one search frontier. Index suffixes by the effects they
        // actually collect, even when their source tour never finished.
        internal sealed class SpliceBank
        {
            private sealed class Cut
            {
                internal readonly Stop Site, Last;
                internal readonly double Cost;
                internal readonly int Count, Id;
                internal Cut(Stop site, Stop last, bool prefix, int id)
                {
                    Site=site; Last=last; Id=id;
                    Cost=prefix ? site.Cost : last.Cost-site.Cost;
                    Count=prefix ? site.Count : last.Count-site.Count;
                }
                internal RecipeStep[] Suffix()
                {
                    var result=new List<RecipeStep>();
                    for (var s=Last; s!=Site; s=s.Parent!) result.Add(s.Step!);
                    result.Reverse();
                    return result.ToArray();
                }
            }

            private sealed class Bucket
            {
                internal readonly List<Cut> Front=new(), Back=new();
            }
            private readonly Dictionary<(int mask,string site),Bucket> _slots=new();
            private readonly Dictionary<string,Dictionary<string,List<Cut>>> _bridges=new();
            private readonly HashSet<(int,int,int)> _tried=new();
            private readonly Dictionary<string,int> _bits=new();
            private readonly int _all;
            private int _serial;
            private RecipePlan? _last;

            internal SpliceBank(EffectTour tour, EffectGoal[] goals)
            {
                foreach (var goal in goals)
                {
                    _bits["effect:"+goal.Target.EffectId]=tour._bits[goal];
                    _all|=tour._bits[goal];
                }
            }

            private void Add(int mask, Stop site, Stop last, bool prefix)
            {
                if (mask==0) return;
                var key=(mask,site.Step!.IngredientId);
                if (!_slots.TryGetValue(key,out var bucket))
                {
                    if (_slots.Count>=768) return;
                    _slots[key]=bucket=new Bucket();
                }
                var pool=prefix ? bucket.Front : bucket.Back;
                double cost=prefix ? site.Cost : last.Cost-site.Cost;
                if (pool.Count>=12 && pool[11].Cost<=cost) return;
                for (int i=0;i<pool.Count;++i)
                {
                    var other=pool[i];
                    if (other.Site==site && (prefix || other.Last==last)) return;
                    if (site.At.DistanceTo(other.Site.At)>.09f ||
                        Math.Abs(TierRules.DeltaAngle(site.Angle,other.Site.Angle))>1 ||
                        Math.Abs(site.Health-other.Site.Health)>.12f ||
                        (site.Tail?.Signature ?? 0)!=(other.Site.Tail?.Signature ?? 0)) continue;
                    if (!prefix && (last.At.DistanceTo(other.Last.At)>.2f || last.Step?.IngredientId!=other.Last.Step?.IngredientId)) continue;
                    if (other.Cost<=cost+.00001) return;
                    pool.RemoveAt(i);
                    break;
                }
                int index=0;
                while (index<pool.Count && pool[index].Cost<=cost) ++index;
                pool.Insert(index,new Cut(site,prefix ? site : last,prefix,++_serial));
                if (pool.Count>12) pool.RemoveAt(12);
            }

            // Detached searches never own a legal start. Export the suffix
            // alone, so the borrowed leg must pay for the real approach.
            internal void RecordTransfer(int from,int to,Stop start,Stop last)
            {
                if (start.Step?.Action!=RecipeAction.Collect || last.Step?.Action!=RecipeAction.Collect ||
                    !_bits.TryGetValue(start.Step.IngredientId,out var a) || a!=from ||
                    !_bits.TryGetValue(last.Step.IngredientId,out var b) || b!=to || from==to) return;
                Add(to,start,last,false);
                for (var s=last.Parent; s!=null && s!=start; s=s.Parent)
                    if (s.Step?.Action==RecipeAction.Vortex) Add(to,s,last,false);
            }

            // Movement alone collects no effects. It can be reused between
            // any two cuts with the same outstanding goals. The source
            // marker is excluded from the fragment even for detached probes.
            internal void RecordBridge(Stop exit)
            {
                if (exit.Step?.Action!=RecipeAction.Vortex) return;
                string target=exit.Step.IngredientId;
                int depth=0;
                for (var s=exit.Parent;s?.Step!=null;s=s.Parent)
                {
                    if (s.Step.Action is not (RecipeAction.Collect or RecipeAction.Vortex)) continue;
                    string source=s.Step.IngredientId;
                    if (source==target) break;
                    if (!_bridges.TryGetValue(source,out var next))
                        _bridges[source]=next=new Dictionary<string,List<Cut>>();
                    if (!next.TryGetValue(target,out var candidates)) next[target]=candidates=new List<Cut>();
                    double price=exit.Cost-s.Cost;
                    if (candidates.Count<5 || price<candidates[4].Cost)
                    {
                        int idx=candidates.FindIndex(c=>c.Site.At.DistanceTo(s.At)<.1f &&
                            Math.Abs(TierRules.DeltaAngle(c.Site.Angle,s.Angle))<2 &&
                            (c.Site.Tail?.Signature??0)==(s.Tail?.Signature??0) &&
                            (c.Last.Tail?.Signature??0)==(exit.Tail?.Signature??0));
                        if (idx<0 || candidates[idx].Cost>price+.0001)
                        {
                            if (idx>=0) candidates.RemoveAt(idx);
                            candidates.Add(new Cut(s,exit,false,++_serial));
                            candidates.Sort((a,b)=>a.Cost.CompareTo(b.Cost));
                            if (candidates.Count>5) candidates.RemoveAt(5);
                        }
                    }
                    if (s.Step.Action==RecipeAction.Collect || ++depth>=5) break;
                }
            }

            internal void Record(Stop last)
            {
                if (last.Step?.Action is not (RecipeAction.Collect or RecipeAction.Vortex)) return;
                int visited=0;
                for (var s=last; s?.Step!=null; s=s.Parent)
                {
                    if (s.Step.Action!=RecipeAction.Collect) continue;
                    if (!_bits.TryGetValue(s.Step.IngredientId,out var bit) || (visited&bit)!=0) return;
                    visited|=bit;
                }
                if (last.Step.Action==RecipeAction.Vortex)
                {
                    if (_bits.Count>=4) RecordBridge(last);
                    Add(_all^visited,last,last,true);
                    return;
                }
                int after=0;
                for (var s=last; s?.Step!=null; s=s.Parent)
                {
                    var action=s.Step.Action;
                    if (action!=RecipeAction.Collect && action!=RecipeAction.Vortex) continue;
                    // Forward keys are the still missing effects; backward
                    // keys contain only the part strictly after this cut.
                    Add(_all^(visited^after),s,last,true);
                    Add(after,s,last,false);
                    if (action==RecipeAction.Collect) after|=_bits[s.Step.IngredientId];
                }
            }

            internal void Capture(EffectTour tour, RecipePlan winner)
            {
                if (winner==_last) return;
                _last=winner;
                var request=tour._request;
                var brew=request.Snapshot.Brew!;
                var ledger=new MaterialCostLedger(request.Snapshot);
                var p=new Stop(brew.Position,brew.Health,angle:brew.Angle);
                int unresolved=0;
                var replay=RecipeReplay.RunObserved(request,winner,correctFinalPour:false,observe:(i,at,angle,hp,remaining)=>
                {
                    var step=winner.Steps[i];
                    double price=step.Action==RecipeAction.Salt ? step.Amount*ledger.Price(step.IngredientId) :
                        step.Action==RecipeAction.Ingredient ? ledger.Price(step.IngredientId) : 0;
                    p=new Stop(at,hp,p,step,price);
                    if (remaining>.0001f && step.Action is RecipeAction.Collect or RecipeAction.Vortex)
                        ++unresolved;
                },observeTail:(i,at,angle,hp,path)=>
                {
                    if (p.Step!.Action is not (RecipeAction.Collect or RecipeAction.Vortex)) return;
                    p=new Stop(at,hp,p.Parent,p.Step,tail:path);
                    if (path.Length>.0001f) --unresolved;
                });
                if (unresolved==0 && replay.Success)
                    for (var s=p; s?.Step!=null; s=s.Parent)
                        if (s.Step.Action==RecipeAction.Collect) Record(s);
            }

            private readonly struct Join
            {
                internal readonly Cut Front, Back;
                internal readonly Cut? End;
                internal (int,int,int) Key => (Front.Id,Back.Id,End?.Id??0);
                internal readonly double Rank, Cost;
                internal readonly bool FinishTail, SkipStir, Trim;
                internal Join(Cut a,Cut b,float gap,bool finish,bool skip,bool trim,Cut? end=null)
                {
                    Front=a; Back=b; End=end; FinishTail=finish; SkipStir=skip; Trim=trim;
                    Cost=a.Cost+b.Cost+(end?.Cost??0);
                    Rank=Cost+gap*7+Math.Abs(TierRules.DeltaAngle(a.Site.Angle,b.Site.Angle))*.12+
                        Math.Max(0,b.Site.Health-a.Site.Health)*6;
                }
            }

            private static RecipeStep[]? Replay(EffectTour tour,Join join,Func<bool> stop)
            {
                var start=join.Front.Site;
                var donor=join.Back.Site;
                var tail=join.Back.Suffix();
                if (join.End!=null) tail=tail.Concat(join.End.Suffix()).ToArray();
                var prefix=new List<RecipeStep>(start.Steps());
                int skip=join.SkipStir ? 1 : 0;
                Point2 a=start.At, b=donor.At;
                if (join.Trim)
                {
                    // The receiving segment expects an empty queue. End the
                    // last herb at the entrance itself if the minimum grind
                    // permits that cut. Replay checks the actual jump.
                    var item=prefix[^2];
                    var m=Array.Find(tour._ordinary,x=>x.Item.Id==item.IngredientId);
                    if (m==null || item.TravelDistance<m.Profile.AtGrind(0).Length-.0001f) return null;
                    float entryGrind=m.Profile.GrindAtArc(item.TravelDistance);
                    prefix[^2]=new RecipeStep(item.IngredientId,item.Name,entryGrind,"冷锅搅到底",item.ExpectedPosition,
                        expectedAngle:item.ExpectedAngle,travelDistance:m.Profile.AtGrind(entryGrind).Length);
                }
                if (join.FinishTail)
                {
                    a+=start.Tail!.End;
                    prefix.Add(new RecipeStep("","沿余路搅拌",0,"冷锅搅到底",a,RecipeAction.Stir,
                        start.Angle,start.Tail.Length,true));
                }
                if (join.SkipStir) b+=donor.Tail!.End;
                prefix.AddRange(tail.Skip(skip));
                var request=tour._request;
                var trace=new List<RecipeStep>();
                RecipeStep[]? Test()
                {
                    if (stop()) return null;
                    trace.Clear();
                    var plan=new RecipePlan(request.Snapshot.Sequence,request.Target.Id,prefix,"",request.Compound!.Goals[0].Tier);
                    var replay=RecipeReplay.Run(request,plan,trace:trace,correctFinalPour:false);
                    return replay.Success && replay.MinimumHealth>tour._reserve ? trace.ToArray() : null;
                }
                if (Test() is { } direct) return direct;
                // Translate a displaced junction back toward the donor's
                // first paid endpoint. Re-simulate, never teleport the gap.
                if (stop() || a.DistanceTo(b)<.015f || skip>=tail.Length) return null;
                int pos=prefix.Count-tail.Length+skip;
                var first=tail[skip];
                if (first.Action==RecipeAction.Pour && first.ExpectedPosition is { } tip)
                {
                    var at=tour.ClosestPour(a,tip);
                    if (at.DistanceTo(a)<.01f) return null;
                    prefix[pos]=new RecipeStep(first.IngredientId,first.Name,0,first.Instruction,at,
                        RecipeAction.Pour,start.Angle,at.DistanceTo(a),false);
                    return Test();
                }
                if (first.Action!=RecipeAction.Ingredient || !first.StirToEnd || first.QueueOnly || first.IsTeleportation ||
                    (start.Tail!=null && !join.FinishTail)) return null;
                var material=Array.Find(tour._ordinary,m=>m.Item.Id==first.IngredientId);
                if (material==null) return null;
                var delta=material.Profile.EndAtGrind(first.GrindFraction)+b-a;
                float grind=ReachabilitySearch.Project(material.Profile,delta);
                if (Math.Abs(grind-first.GrindFraction)<.0001f) return null;
                var curve=material.Profile.AtGrind(grind);
                prefix[pos]=new RecipeStep(first.IngredientId,first.Name,grind,first.Instruction,a+curve.End,
                    expectedAngle:start.Angle,travelDistance:curve.Length);
                return Test();
            }

            internal void Search(EffectTour tour, ParallelOptions parallel, Func<bool> stop, Func<bool> expired,
                Func<double> limit, Func<RecipeStep[],bool> submit, SearchDiagnostics stats)
            {
                if (stop()) return;
                var jobs=new List<Join>();
                var ceiling=limit();
                foreach (var bucket in _slots.Values)
                {
                    if (stop()) return;
                    foreach (var front in bucket.Front)
                    foreach (var back in bucket.Back)
                    {
                        if (front.Cost+back.Cost>=ceiling-.0001) break;
                        if (front.Count+back.Count>tour._options.MaxIngredients || front.Site==back.Site ||
                            _tried.Contains((front.Id,back.Id,0))) continue;
                        var a=front.Site;
                        var b=back.Site;
                        bool finish=a.Tail!=null && b.Tail==null;
                        bool skip=a.Tail==null && b.Tail!=null;
                        if (skip)
                        {
                            var head=back.Last;
                            while (head.Parent!=b) head=head.Parent!;
                            if (head.Step!.Action!=RecipeAction.Stir || !head.Step.StirToEnd) continue;
                        }
                        float gap=(a.At+(a.Tail?.End??default)).DistanceTo(b.At+(b.Tail?.End??default));
                        bool trim=finish && a.Step!.Action==RecipeAction.Vortex &&
                            a.Parent?.Step is { Action:RecipeAction.Ingredient, QueueOnly:false, IsTeleportation:false,
                                StirToEnd:false, TravelDistance:>0 } && a.Parent.Parent?.Tail==null &&
                            Array.Find(tour._ordinary,x=>x.Item.Id==a.Parent.Step.IngredientId) is { } m &&
                            a.Parent.Step.TravelDistance>=m.Profile.AtGrind(0).Length-.0001f;
                        if (trim) gap=a.At.DistanceTo(b.At);
                        if (gap>2.8f) continue;
                        jobs.Add(new Join(front,back,gap,finish && !trim,skip,trim));
                    }
                }
                // When two-piece joins dry up, split the missing set.
                // Neither of the two borrowed fragments needs to belong
                // to a complete solution or share the original order.
                if (jobs.Count<90 && !stop())
                foreach (var (key,bucket) in _slots)
                {
                    if (stop()) return;
                    if (bucket.Front.Count==0) continue;
                    int mask=key.mask;
                    for (int sub=(mask-1)&mask; sub>0; sub=(sub-1)&mask)
                    {
                        if (!_slots.TryGetValue((sub,key.site),out var mid)) continue;
                        foreach (var bridge in mid.Back.Take(5))
                        {
                            if (!_slots.TryGetValue((mask^sub,bridge.Last.Step!.IngredientId),out var end)) continue;
                            foreach (var back in end.Back.Take(5))
                            {
                                if ((bridge.Last.Tail?.Signature??0)!=(back.Site.Tail?.Signature??0)) continue;
                                float gap=bridge.Last.At.DistanceTo(back.Site.At);
                                if (gap>1.25f) continue;
                                foreach (var front in bucket.Front.Take(5))
                                {
                                    if (front.Cost+bridge.Cost+back.Cost>=ceiling-.0001) break;
                                    if (front.Count+bridge.Count+back.Count>tour._options.MaxIngredients ||
                                        _tried.Contains((front.Id,bridge.Id,back.Id))) continue;
                                    var a=front.Site; var b=bridge.Site;
                                    if ((a.Tail==null)!=(b.Tail==null)) continue;
                                    float mismatch=(a.At+(a.Tail?.End??default)).DistanceTo(b.At+(b.Tail?.End??default));
                                    if (mismatch>1.8f) continue;
                                    jobs.Add(new Join(front,bridge,mismatch+gap,false,false,false,back));
                                }
                            }
                        }
                    }
                }
                // A cheap region crossing can survive even if neither
                // of the detached search's endpoint effects was reached.
                if (_bridges.Count>0 && !stop())
                foreach (var (key,bucket) in _slots)
                {
                    if (stop() || jobs.Count>2400) break;
                    if (bucket.Front.Count==0 || !_bridges.TryGetValue(key.site,out var options)) continue;
                    foreach (var (target,bridges) in options)
                    {
                        if (!_slots.TryGetValue((key.mask,target),out var end) || end.Back.Count==0 ||
                            bucket.Front[0].Cost+bridges[0].Cost+end.Back[0].Cost>=ceiling-.0001) continue;
                        foreach (var bridge in bridges)
                        foreach (var back in end.Back.Take(5))
                        {
                            if ((bridge.Last.Tail?.Signature??0)!=(back.Site.Tail?.Signature??0)) continue;
                            foreach (var front in bucket.Front.Take(5))
                            {
                                if (front.Cost+bridge.Cost+back.Cost>=ceiling-.0001) break;
                                if (front.Count+bridge.Count+back.Count>tour._options.MaxIngredients ||
                                    _tried.Contains((front.Id,bridge.Id,back.Id))) continue;
                                var a=front.Site;
                                var b=bridge.Site;
                                bool finish=a.Tail!=null && b.Tail==null;
                                bool skip=a.Tail==null && b.Tail!=null;
                                if (skip)
                                {
                                    var first=bridge.Last;
                                    while (first.Parent!=b) first=first.Parent!;
                                    if (first.Step is not {Action:RecipeAction.Stir,StirToEnd:true}) continue;
                                }
                                float gap=(a.At+(a.Tail?.End??default)).DistanceTo(b.At+(b.Tail?.End??default));
                                if (gap>1.8f) continue;
                                jobs.Add(new Join(front,bridge,gap,finish,skip,false,back));
                            }
                        }
                    }
                }
                jobs.Sort((x,y)=>x.Rank.CompareTo(y.Rank));
                stats.SpliceOptions+=jobs.Count;
                int size=Math.Max(1,Math.Min(96,tour._options.Workers*3));
                for (int i=0;i<jobs.Count && !stop();i+=size)
                {
                    int count=Math.Min(jobs.Count-i,size);
                    var results=new RecipeStep[]?[count];
                    var started=new bool[count];
                    Parallel.For(0,count,parallel,k=>
                    {
                        if (stop()) return;
                        started[k]=true;
                        results[k]=Replay(tour,jobs[i+k],stop);
                    });
                    for (int k=0;k<count;++k)
                    {
                        if (!started[k]) continue;
                        var job=jobs[i+k];
                        stats.SpliceTrials++;
                        if (job.End!=null) stats.SpliceTripleTrials++;
                        if (job.End!=null && job.Back.Last.Step?.Action==RecipeAction.Vortex) stats.SpliceBridgeTrials++;
                        if (job.Front.Site.Step!.Action==RecipeAction.Vortex) stats.SplicePortals++;
                        if (job.Front.Site.Tail!=null || job.Back.Site.Tail!=null) stats.SpliceTails++;
                        if (_tried.Count>=100000) _tried.Clear();
                        if (results[k]==null && !stop()) _tried.Add(job.Key);
                        if (results[k]!=null) stats.SpliceReplays++;
                    }
                    foreach (var k in Enumerable.Range(0,count).Where(k=>results[k]!=null).OrderBy(k=>jobs[i+k].Cost))
                    {
                        var job=jobs[i+k];
                        if (expired() || job.Cost>=limit()-.0001) return;
                        stats.SpliceChecks++;
                        bool accepted=submit(results[k]!);
                        if (accepted || !expired()) _tried.Add(job.Key);
                        if (!accepted) continue;
                        stats.SpliceWins++;
                        if (job.End!=null) stats.SpliceTripleWins++;
                        if (job.End!=null && job.Back.Last.Step?.Action==RecipeAction.Vortex) stats.SpliceBridgeWins++;
                        if (_last!=null && double.IsFinite(ceiling)) stats.SpliceSavings+=Math.Max(0,ceiling-limit());
                        return;
                    }
                }
            }
        }
    }
}
