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
        // Replace a purchase interval without pretending that the two
        // adjoining bottles are equal. The consumer must replay the entire
        // proposed sequence, including its unchanged suffix.
        internal sealed class Interval
        {
            internal readonly Stop[] Route;
            internal readonly int Begin, End;
            internal readonly Landing Target;
            internal readonly Stop Start;
            internal bool Borrowed => Start!=Route[Begin];
            private readonly int _prefixLength;
            internal double Price => Route[End].Cost - Start.Cost;
            internal double Outside => Route[^1].Cost - Price;
            internal int Count => Route[End].Count - Route[Begin].Count;
            internal int OutsideCount => Start.Count+Route[^1].Count-Route[End].Count;
            internal int Group => (Count>=5 ? 5 : 0) + (Target.Via!=null ? 4 :
                Target.Hops.Length>0 ? 3 : Target.Gate!=null ? 2 : Target.Goal!=null ? 1 : 0);
            internal Interval(Stop[] route, int begin, int end, Landing target,Stop? prefix=null)
            {
                Route = route;
                Begin = begin;
                End = end;
                Target = target;
                Start=prefix ?? route[begin];
                if (prefix==null) _prefixLength=begin;
                else for (var p=prefix;p?.Step!=null;p=p.Parent) ++_prefixLength;
            }

            // Interior pours split the stroke into many pieces. Only adjacent
            // stirs are coalesced. A variable last grind must be applied to
            // the original throw, before all subsequent turns and draws.
            internal RecipeStep[]? Connect(Stop node, IngredientPathProfile? flexible, RecipeStep[]? shorter = null)
            {
                var prefix = shorter ?? node.Steps();
                var last = Array.FindLastIndex(prefix, s => s.Action == RecipeAction.Ingredient);
                var finalStir = Array.FindLastIndex(prefix, s => s.Action == RecipeAction.Stir);
                float excess=(node.Tail?.Length ?? 0)-(Target.Carry?.Length ?? 0);
                bool cut = End<Route.Length-2 && excess>(Target.Carry==null ? .0001f : .002f);
                if (cut)
                {
                    if (flexible == null || last < _prefixLength || !prefix[last].QueueOnly ||
                        prefix[last].IngredientId != flexible.Definition.Id || finalStir <= last) return null;
                    var s = prefix[last];
                    float arc = flexible.PrefixAt(s.GrindFraction).Length - excess;
                    if (arc < flexible.PrefixAt(0).Length - .001f) return null;
                    prefix[last] = new RecipeStep(s.IngredientId,s.Name,flexible.GrindAtArc(arc),s.Instruction,
                        s.ExpectedPosition,expectedAngle:s.ExpectedAngle,queueOnly:true);
                }
                var joined = new List<RecipeStep>(prefix.Length+Route.Length-End);
                for (int i=0; i<prefix.Length; ++i)
                {
                    var s = prefix[i];
                    if (i>=_prefixLength && s.Action==RecipeAction.Stir)
                    {
                        float distance = s.TravelDistance;
                        while (i+1<prefix.Length && prefix[i+1].Action==RecipeAction.Stir)
                        {
                            s=prefix[++i];
                            distance+=s.TravelDistance;
                        }
                        bool full = s.StirToEnd || cut && Target.Carry==null && i==finalStir;
                        s=new RecipeStep(s.IngredientId,s.Name,0,full ? "冷锅搅到底" : s.Instruction,
                            s.ExpectedPosition,RecipeAction.Stir,s.ExpectedAngle,distance,full);
                    }
                    joined.Add(s);
                }
                for (int k=End+1;k<Route.Length;++k) joined.Add(Route[k].Step!);
                return joined.ToArray();
            }
        }

        internal sealed class Repairs
        {
            internal sealed class Request
            {
                internal readonly Interval Span;
                internal readonly double Merit;
                internal int Visits;
                internal bool Challenger;
                internal Request(Interval span, double merit)
                {
                    Span = span;
                    Merit = merit;
                }
            }

            private readonly List<RecipePlan> _fresh = new();
            private readonly List<Request> _pool = new();
            internal bool HasWork => _fresh.Count>0 || _pool.Count>0;
            private readonly double[] _work = new double[10], _savings = new double[10];
            private double _meanSeconds=.8;

            // A failed projection can be over in milliseconds whereas a
            // difficult replacement can take its full slice. Budget about
            // one sixth of worker time, keeping the other route searches
            // runnable even if every estimate turns out to be expensive.
            internal int BatchSize(int lanes,double waveSeconds)
            {
                int size=(int)Math.Ceiling(lanes*waveSeconds/(6*Math.Max(.05,_meanSeconds)));
                return Math.Clamp(size,Math.Max(1,lanes/4),Math.Max(1,lanes*7/10));
            }

            // Each class earns credit only once the whole bottle passed
            // normal admission. Charge failed trials too. A small prior and
            // a bounded log adjustment keep rare, expensive edits in play.
            internal void Spent(RefitResult trial)
            {
                _work[trial.Group]+=trial.Seconds;
                _meanSeconds+=.06*(trial.Seconds-_meanSeconds);
            }
            internal void Accepted(Change change) => _savings[change.Span.Group]+=
                Math.Clamp(change.Span.Route[^1].Cost-change.Cost,0,10);
            private double Yield(int group) => Math.Clamp(2.4*Math.Log(
                (1+_savings[group])/(1+_work[group]/12)),-4,4);

            // Called by the normal acceptance gate, never by parallel workers.
            internal void Note(RecipePlan plan)
            {
                if (plan.Steps.Count>512) return;
                _fresh.Add(plan);
                if (_fresh.Count>6) _fresh.RemoveAt(0);
            }

            internal Request[] Take(EffectTour tour, int size, double limit, Func<bool> expired)
            {
                if (size<1 || tour._ordinary.Length==0) return Array.Empty<Request>();
                if (_fresh.Count>0 && !expired())
                {
                    var best=_fresh.OrderBy(x=>x.MaterialCost!.Added).First();
                    _fresh.Remove(best);
                    var route=tour.Index(best);
                    if (route!=null && route[^1].Cost<limit*1.12+.001)
                    {
                        Record(tour,route);
                        if (!expired() && tour.DeferPurchases(route) is {} split)
                        {
                            Record(tour,split);
                            if (tour._cache.Race!=null) tour._cache.Joins.Record(tour,split[^1],true,limit);
                        }
                        if (tour._cache.Race is {} race)
                        {
                            tour._cache.Joins.Record(tour,route[^1],true,limit);
                            foreach (var node in route)
                                if (node.Step?.Action==RecipeAction.Collect) tour.ShareArrival(race,node);
                        }
                    }
                }
                _pool.RemoveAll(r=>r.Span.Route[^1].Cost>limit*1.12+.001);
                double Merit(Request r) => r.Merit-10*Math.Log(1+r.Visits)-r.Visits*.48+Yield(r.Span.Group);
                double Rank(Request r) => Merit(r)-Math.Min(26,(r.Span.Route[^1].Cost-limit)*.87);
                _pool.Sort((a,b)=>Rank(b).CompareTo(Rank(a)));
                if (_pool.Count>320) _pool.RemoveRange(320,_pool.Count-320);
                var eligible=_pool.Where(r=>r.Span.Outside+tour._ordinary[0].Item.BasePrice<limit-.001);
                var result=new List<Request>();
                // Do not use every worker for overlapping prefixes of the
                // very same ending. Reuse spare lanes when necessary.
                foreach (var job in eligible)
                {
                    var s=job.Span;
                    if (result.Exists(x=>x.Span.Target.At.DistanceTo(s.Target.At)<1 &&
                        x.Span.Start.At.DistanceTo(s.Start.At)<8)) continue;
                    result.Add(job);
                    if (result.Count==size) break;
                }
                if (result.Count<size)
                    result.AddRange(eligible.Where(x=>!result.Contains(x)).Take(size-result.Count));
                foreach (var job in result) job.Challenger=false;
                // A different route may need several successful edits before
                // beating the overall price. Give a share of attempts their
                // own cost limit. Complete replay and normal admission apply.
                if (size>=3)
                {
                    var alternates=_pool.Where(r=>r.Span.Route[^1].Cost>limit+.001 && !result.Contains(r))
                        .OrderByDescending(r=>Merit(r)-.22*(r.Span.Route[^1].Cost-limit))
                        .GroupBy(r=>r.Span.Route).Select(g=>g.First()).Take(Math.Max(1,size/5)).ToArray();
                    int keep=Math.Min(result.Count,size-alternates.Length);
                    if (keep<result.Count) result.RemoveRange(keep,result.Count-keep);
                    foreach (var alternate in alternates)
                    {
                        alternate.Challenger=true;
                        result.Add(alternate);
                    }
                }
                foreach (var job in result) ++job.Visits;
                return result.ToArray();
            }

            // Pull a disk back through a fixed-distance draw. Moving toward
            // home contracts tangential errors and does not amplify radial
            // errors. This is a proposal only. The walls, actual angles and
            // exact grades of the complete suffix still have to pass replay.
            internal static Point2 BeforeDraw(Point2 home,Point2 desired,float distance)
            {
                var axis=desired-home;
                return axis.Length<=.00001f ? home : desired+axis*(distance/axis.Length);
            }

            internal static (Point2 at,float radius) Approach(EffectTour tour, Stop[] route, int cut)
            {
                var first=route[cut];
                Point2 Back(int last,Point2 at)
                {
                    for (int k=last;k>cut;--k)
                    {
                        var step=route[k].Step!;
                        if (step.Action==RecipeAction.Pour)
                            at=BeforeDraw(tour._home,at,step.TravelDistance);
                        else at+=route[k-1].At-route[k].At;
                    }
                    return at;
                }
                for (int i=cut+1;i<route.Length && route[i].Count<=first.Count+3;++i)
                {
                    var step=route[i].Step!;
                    if (step.AdaptiveStir || step.IsTeleportation) break;
                    if (step.Action is RecipeAction.Ingredient or RecipeAction.Stir) continue;
                    if (step.Action==RecipeAction.Pour && step.TravelDistance>0 &&
                        route[i].At.DistanceTo(tour._home)>.001f &&
                        Math.Abs(TierRules.DeltaAngle(route[i-1].Angle,tour._world.BaseAngle))<.00001f) continue;
                    if (step.Action is RecipeAction.Vortex or RecipeAction.VortexArc &&
                        Array.Find(tour._gates,g=>"vortex:"+g.Id==step.IngredientId) is {} gate)
                    {
                        var p=route[i-1];
                        var at=Back(i-1,gate.ColliderCenter-tour._world.Physics.Offset.Rotate(p.Angle));
                        return (at,Math.Max(.035f,gate.ColliderRadius+tour._world.Physics.Radius-.12f));
                    }
                    if (step.Action==RecipeAction.Collect &&
                        tour._request.Compound!.Find(step.IngredientId) is {} goal)
                    {
                        var p=route[i-1];
                        var at=Back(i-1,goal.Target.Position-tour._world.Physics.Offset.Rotate(p.Angle));
                        return (at,Math.Max(.035f,goal.Radius-ContactMargin));
                    }
                    break;
                }
                return (first.At,.032f);
            }

            private void Record(EffectTour tour, Stop[] route)
            {
                var tasks=new List<Request>();
                for (int j=1;j+1<route.Length;++j)
                {
                    var at=route[j];
                    var next=route[j+1].Step!;
                    bool finish=j==route.Length-2 && next.Action==RecipeAction.Collect;
                    if (!finish && (at.Tail!=null && next.Action!=RecipeAction.Vortex ||
                        next.Action is not (RecipeAction.Ingredient or RecipeAction.Vortex or RecipeAction.Collect))) continue;
                    var goal=next.Action==RecipeAction.Collect ? tour._request.Compound!.Find(next.IngredientId) : null;
                    // Higher grades have a tighter angle and position test.
                    // Preserve the donor pose and let replay check the tier.
                    if (goal!=null && goal.Tier!=1)
                    {
                        if (at.Tail!=null && !finish) continue;
                        goal=null;
                    }
                    var gate=next.Action==RecipeAction.Vortex ?
                        Array.Find(tour._gates,g=>"vortex:"+g.Id==next.IngredientId) : null;
                    var (arrival,tolerance)=next.Action==RecipeAction.Ingredient ? Approach(tour,route,j) : (at.At,.032f);
                    EffectGoal? via=null;
                    var jumps=new List<VortexDefinition>();
                    for (int i=j-1;i>=0;--i)
                    {
                        var start=route[i];
                        var action=route[i+1].Step!.Action;
                        int count=at.Count-start.Count;
                        if (count>12) break;
                        if (action==RecipeAction.Collect)
                        {
                            if (via!=null) break;
                            via=tour._request.Compound!.Find(route[i+1].Step!.IngredientId);
                            if (via==null || via.Tier!=1) break;
                        }
                        if (action==RecipeAction.Vortex)
                        {
                            if (jumps.Count>=3) break;
                            var id=route[i+1].Step!.IngredientId;
                            if (Array.Find(tour._gates,g=>"vortex:"+g.Id==id) is not {} jump) break;
                            jumps.Insert(0,jump);
                        }
                        if (count<1 || count==1 && at.Cost-start.Cost<tour._ordinary[0].Item.BasePrice*1.6)
                            continue;
                        bool special=i==0 || start.Step!.Action is RecipeAction.Collect or RecipeAction.Vortex;
                        if (!special && action!=RecipeAction.Ingredient) continue;
                        var target=new Landing(goal?.Target.Position ?? gate?.ColliderCenter ?? arrival,gate,goal,via,
                            jumps.ToArray(),gate==null ? null : at.Tail,tolerance);
                        var span=new Interval(route,i,j,target);
                        double reach=tour.Gap(start.At+(start.Tail?.End ?? default),target.Guide(0));
                        double potential=span.Price-1.2*reach;
                        double bonus=finish ? 8 : gate!=null ? 7 : goal!=null ? 4 : tolerance>.05f ? 5 :
                            at.Step!.Action==RecipeAction.Pour ? Math.Min(10,at.Step.TravelDistance) : 0;
                        double merit=Math.Clamp(potential,-5,14) + bonus + (special ? 6 : 0)
                            - .92*Math.Abs(count-4) - jumps.Count*3 - (via==null ? 0 : 3)
                            - (target.Carry==null ? 0 : 3);
                        if (OpenPickup(span)) merit+=8;
                        tasks.Add(new Request(span,merit));
                    }
                }
                foreach (var task in tasks.OrderByDescending(t=>t.Merit).Take(100))
                {
                    var s=task.Span;
                    int index=_pool.FindIndex(t=>t.Span.Start.At.DistanceTo(s.Start.At)<.08f &&
                        t.Span.Target.At.DistanceTo(s.Target.At)<.08f &&
                        t.Span.Target.Goal==s.Target.Goal && t.Span.Target.Gate==s.Target.Gate &&
                        t.Span.Target.Via==s.Target.Via &&
                        SimilarBend(t.Span.Route[t.Span.End],s.Route[s.End]) &&
                        t.Span.Count==s.Count && SimilarBend(t.Span.Start,s.Start) &&
                        Math.Abs(TierRules.DeltaAngle(t.Span.Start.Angle,s.Start.Angle))<1);
                    if (index>=0)
                    {
                        var old=_pool[index];
                        if (old.Span.Outside<s.Outside-.001 || old.Span.Outside<=s.Outside+.001 &&
                            old.Span.Route[^1].Cost<=s.Route[^1].Cost+.001) continue;
                        task.Visits=old.Visits;
                        _pool[index]=task;
                    }
                    else _pool.Add(task);
                }
            }
        }

        internal Stop[]? Index(RecipePlan plan) => Index(plan, _request);

        internal Stop[]? Index(RecipePlan plan, SearchRequest source)
        {
            var trace=new List<RecipeStep>(plan.Steps.Count);
            var states=new (float health,Polyline? tail)[plan.Steps.Count];
            if (!RecipeReplay.RunObserved(source,plan,trace:trace,correctFinalPour:false,
                observe:(k,_,_,hp,_)=>states[k].health=hp,
                observeTail:(k,_,_,_,curve)=>states[k].tail=curve).Success) return null;
            var end=FromReplay(trace.ToArray(),states);
            if (end==null) return null;
            var route=new Stop[trace.Count+1];
            for (int i=trace.Count; i>=0; --i)
            {
                route[i]=end!;
                end=end!.Parent;
            }
            return route;
        }

        // A batch thrown before a long stir hides all intermediate buying
        // decisions. Expose a second set of cut points by buying each next
        // curve when needed, only while no operation changes the queued
        // geometry. Keep the original index as well. A re-indexed sequence
        // must survive replay before it can propose any replacement.
        internal Stop[]? DeferPurchases(Stop[] route, SearchRequest? source = null)
        {
            var steps=new List<RecipeStep>(route.Length);
            int pending=0,last=-1;
            float left=0;
            bool changed=false;
            bool Ordinary(int i) => i<route.Length && route[i].Step is
                {Action:RecipeAction.Ingredient,QueueOnly:true,IsTeleportation:false};
            void Flush()
            {
                while (pending<=last) steps.Add(route[pending++].Step!);
            }
            for (int i=1;i<route.Length;++i)
            {
                var s=route[i].Step!;
                if (pending<=last)
                {
                    if (s.Action==RecipeAction.Stir && !s.AdaptiveStir)
                    {
                        float distance=s.TravelDistance;
                        while (pending<=last && distance>=left-.0001f && left>.02f)
                        {
                            steps.Add(new RecipeStep("","",0,"冷锅搅到底",s.ExpectedPosition,
                                RecipeAction.Stir,s.ExpectedAngle,left,true));
                            changed=true;
                            distance-=left;
                            var item=route[pending].Step!;
                            var material=Array.Find(_ordinary,m=>m.Item.Id==item.IngredientId);
                            if (material==null) return null;
                            left=material.Profile.PrefixAt(item.GrindFraction).Length;
                            steps.Add(item);
                            ++pending;
                        }
                        if (distance<=.0001f) continue;
                        if (pending<=last && distance>=left) Flush();
                        left-=distance;
                        steps.Add(new RecipeStep(s.IngredientId,s.Name,0,s.Instruction,s.ExpectedPosition,
                            RecipeAction.Stir,s.ExpectedAngle,distance,s.StirToEnd));
                        continue;
                    }
                    // Even a water draw can reorient everything that is in
                    // the pot. Restore outstanding throws before that draw.
                    if (s.Action is not (RecipeAction.Pour or RecipeAction.Collect or
                        RecipeAction.Vortex or RecipeAction.VortexArc) ||
                        Math.Abs(TierRules.DeltaAngle(route[i-1].Angle,route[i].Angle))>.00001f ||
                        Math.Abs((route[i-1].Tail?.Length ?? 0)-(route[i].Tail?.Length ?? 0))>.001f)
                        Flush();
                }
                steps.Add(s);
                if (route[i-1].Tail==null && Ordinary(i) && Ordinary(i+1) && route[i].Tail is {} path)
                {
                    left=path.Length;
                    pending=i+1;
                    while (Ordinary(i+1)) ++i;
                    last=i;
                }
            }
            if (!changed || pending<=last) return null;
            source ??= _request;
            return Index(new RecipePlan(source.Snapshot.Sequence,source.Target.Id,steps,"",
                source.Compound!.Goals[0].Tier), source);
        }

        internal sealed class Change
        {
            internal readonly Interval Span;
            internal readonly RecipeStep[] Steps;
            internal readonly double Cost;
            internal readonly int Before, After;
            internal readonly bool Via, Jump, Traverse, Pickup;
            internal readonly int SavedSteps;
            internal Change(RecipeStep[] steps,double cost,Interval window,int after,bool traverse,int saved,bool pickup)
            {
                Span=window; Steps=steps; Cost=cost; Before=window.Count; After=after;
                Via=window.Target.Via!=null;
                Jump=window.Target.Hops.Length!=0;
                Traverse=traverse;
                Pickup=pickup;
                SavedSteps=saved;
            }
        }

        internal sealed class RefitResult
        {
            internal readonly IReadOnlyList<Change> Changes;
            internal readonly int Drifts, Fitted;
            internal readonly long Expanded;
            internal readonly int Group;
            internal readonly bool Borrowed, TriedPickup;
            internal readonly double Seconds;
            internal readonly Checkpoint? Retry;
            internal RefitResult(IReadOnlyList<Change> changes,int drifts,int fitted,long expanded,int group,
                double seconds,Checkpoint? retry,bool borrowed,bool triedPickup)
            {
                Changes=changes; Drifts=drifts; Fitted=fitted; Expanded=expanded; Group=group;
                Seconds=seconds; Retry=retry; Borrowed=borrowed;
                TriedPickup=triedPickup;
            }
        }

        internal RefitResult Refit(Repairs.Request job,Func<bool> expired,double limit)
        {
            var timer=System.Diagnostics.Stopwatch.StartNew();
            var worker=new LegSearch(this,expired,2,Math.Max(0,job.Visits-1),limit,true,true);
            var donor=job.Span;
            if (job.Visits%3==2 && _cache.Joins.OtherArrival(this,donor.Start) is {} head)
            {
                var swap=new Interval(donor.Route,donor.Begin,donor.End,donor.Target,head);
                if (swap.OutsideCount<_options.MaxIngredients)
                    job=new Repairs.Request(swap,job.Merit) {Visits=job.Visits,Challenger=job.Challenger};
            }
            worker.Rework(job);
            Checkpoint? retry=null;
            if (worker.Changes.Count==0 && worker.Detour is {} s)
            {
                var order=job.Span.Route.Where(p=>p.Step?.Action==RecipeAction.Collect)
                    .Select(p=>_request.Compound!.Find(p.Step!.IngredientId)!).ToArray();
                if (job.Span.Borrowed)
                    order=s.Steps().Where(step=>step.Action==RecipeAction.Collect)
                        .Select(step=>_request.Compound!.Find(step.IngredientId)!)
                        .Concat(order.Skip(s.Collected)).ToArray();
                if (s.Collected<order.Length)
                {
                    var next=order[s.Collected];
                    double score=s.Cost+Fare(s.At,next,s.Tail,s.Angle)+4*(1-s.Health);
                    retry=new Checkpoint(s,order,s.Collected,score,fromRepair:true);
                }
            }
            return new RefitResult(worker.Changes,worker.Drifts,worker.Fitted,worker.Expanded,job.Span.Group,
                timer.Elapsed.TotalSeconds,retry,job.Span.Borrowed,worker.TriedPickup);
        }
    }
}
