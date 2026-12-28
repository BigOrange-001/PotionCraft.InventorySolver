using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // All entries are local to this pot and have passed Submit. Retain a
        // second recipe for a crossing only if the shopping list changes
        // substantially. Tiny adjustments to grind, salt or pour do not count.
        internal sealed class Routes
        {
            private readonly Dictionary<string, SearchCandidate> _winners = new();
            private readonly Dictionary<string, SearchCandidate> _mixes = new();
            internal int Count => _winners.Count;
            private static IEnumerable<string> Milestones(IEnumerable<RecipeStep> steps) =>
                steps.Where(s => s.Action == RecipeAction.Collect || s.Action == RecipeAction.Vortex ||
                    s.Action == RecipeAction.Ingredient && s.IsTeleportation).Select(s=>s.IngredientId);
            internal static string Key(IEnumerable<RecipeStep> steps) => string.Join("|",Milestones(steps));

            // Keep the objective winner first. A second offer should differ
            // early in the trip, ideally in the order itself. Changes to the
            // last grind do not count as an alternative crossing.
            internal static SearchCandidate? Different(SearchCandidate best,IEnumerable<SearchCandidate> choices)
            {
                var main=best.Plan;
                if (main.Optimization!=OptimizationMode.CostFirst || !double.IsFinite(main.RankedCost)) return null;
                var goals=main.Steps.Where(s=>s.Action==RecipeAction.Collect).ToArray();
                if (goals.Length<4 || goals.Any(g=>g.Amount!=1)) return null;
                var path=Milestones(main.Steps).ToArray();
                double top=double.PositiveInfinity;
                SearchCandidate? result=null;
                foreach(var other in choices)
                {
                    if (best==other || other.Plan.RankedCost>main.RankedCost*1.15+.00001) continue;
                    var next=Milestones(other.Plan.Steps).ToArray();
                    int i=0;
                    while (i<next.Length && i<path.Length && next[i]==path[i]) ++i;
                    if (i==path.Length && i==next.Length) continue;
                    bool reorder=!goals.Select(g=>g.IngredientId).SequenceEqual(
                        other.Plan.Steps.Where(s=>s.Action==RecipeAction.Collect).Select(s=>s.IngredientId));
                    double score=other.Plan.RankedCost/Math.Max(.00001,main.RankedCost)+
                        .13*i/path.Length-(reorder ? .17 : 0);
                    if (score>=top) continue;
                    top=score; result=other;
                }
                return result;
            }

            internal static bool DifferentMix(IReadOnlyList<RecipeStep> a,IReadOnlyList<RecipeStep> b)
            {
                // Count repeated purchases as well as distinct kinds. Adding
                // redundant material to a cheaper list is not an alternative.
                var counts=new Dictionary<string,int>(StringComparer.Ordinal);
                int left=0,right=0,shared=0;
                foreach (var step in a)
                    if (step.Action==RecipeAction.Ingredient)
                    {
                        ++left;
                        counts[step.IngredientId]=counts.GetValueOrDefault(step.IngredientId)+1;
                    }
                foreach (var step in b)
                    if (step.Action==RecipeAction.Ingredient)
                    {
                        ++right;
                        if (counts.GetValueOrDefault(step.IngredientId)==0) continue;
                        --counts[step.IngredientId];
                        ++shared;
                    }
                int shorter=Math.Min(left,right);
                return shorter>0 && 4*shared<=3*shorter;
            }

            internal bool Improves(IReadOnlyList<RecipeStep> steps, double cost)
            {
                var key=Key(steps);
                if (!_winners.TryGetValue(key,out var old) || old.Plan.RankedCost>cost+.00001) return true;
                return cost<=old.Plan.RankedCost*1.15+.00001 &&
                    (!_mixes.TryGetValue(key,out var mix) || mix.Plan.RankedCost>cost+.00001) &&
                    DifferentMix(old.Plan.Steps,steps);
            }

            internal void Add(SearchCandidate candidate)
            {
                var key = Key(candidate.Plan.Steps);
                if (!_winners.TryGetValue(key,out var old)) _winners[key]=candidate;
                else
                {
                    var primary=CandidateVerification.Compare(candidate,old)<0 ? candidate : old;
                    var other=primary==candidate ? old : candidate;
                    _winners[key]=primary;
                    if (_mixes.TryGetValue(key,out var saved) &&
                        (saved.Plan.RankedCost>primary.Plan.RankedCost*1.15+.00001 ||
                         !DifferentMix(primary.Plan.Steps,saved.Plan.Steps))) _mixes.Remove(key);
                    if (Improves(other.Plan.Steps,other.Plan.RankedCost)) _mixes[key]=other;
                }
                if (_winners.Count > 24)
                {
                    var evicted=_winners.OrderByDescending(p=>p.Value.Plan.RankedCost).First().Key;
                    _winners.Remove(evicted);
                    _mixes.Remove(evicted);
                }
            }

            internal IEnumerable<SearchCandidate> WithAlternatives(List<SearchCandidate> frontier)
            {
                if (frontier.Count == 0 || Count == 0) return frontier;
                var best=frontier.OrderBy(p=>p,CandidateVerification.ByCost).First();
                var ceiling=best.Plan.RankedCost*1.15+.00001;
                var pool=frontier.Concat(_winners.Values.Where(p=>p.Plan.RankedCost<=ceiling))
                    .OrderBy(p=>p,CandidateVerification.ByCost).ToArray();
                var first=new List<SearchCandidate>{best};
                if (Different(best,pool) is {} alternate) first.Add(alternate);
                var seen=new HashSet<string>(first.Select(p=>Key(p.Plan.Steps)));
                foreach (var candidate in pool)
                {
                    if (first.Count==4 || candidate.Plan.RankedCost>ceiling) break;
                    if (seen.Add(Key(candidate.Plan.Steps))) first.Add(candidate);
                }
                if (first.Count<4)
                    foreach (var mix in _mixes.Values.OrderBy(c=>c,CandidateVerification.ByCost))
                    {
                        if (first.Count==4 || mix.Plan.RankedCost>ceiling) break;
                        if (first.All(c=>DifferentMix(c.Plan.Steps,mix.Plan.Steps))) first.Add(mix);
                    }
                return first.Concat(frontier.Where(p=>!first.Contains(p)).OrderBy(p=>p,CandidateVerification.ByCost));
            }
        }

        internal sealed class Trial
        {
            internal readonly Checkpoint Start;
            internal int Visits;
            private double _idle;
            private double _best = double.PositiveInfinity;
            internal PaidFront? Pending;
            internal bool UseQueue, FromBottle, Detour;
            internal int Resumptions;
            internal double Opportunity;
            internal Trial(Checkpoint start) => Start = start;

            // Measure work in typical visits. Only improvements to this
            // branch's own verified bottle reset the charge. A promising
            // but new start never needs to beat a polished pot to earn time.
            internal void Spend(double work) => _idle += work;
            internal void Delivered(double price)
            {
                if (price >= _best - .05) return;
                _best = price;
                _idle = 0;
            }

            internal double Priority(double unit)
            {
                var observed = double.IsFinite(_best) ? .35*Math.Clamp(_best-Start.Score,-2*unit,5*unit) : 0;
                var discount = .45*Math.Min(8*unit,Opportunity)/Math.Sqrt(1+_idle);
                return Start.Score + WeakBranches.Penalty(Start.State) + observed - discount
                    + unit*(Math.Log(1+_idle) - (Visits==0 ? 1 : 0));
            }
        }

        // A goal can be collected in the middle of a purchase. Keep competing
        // approaches *before* the next payment as well as immediately after a
        // jump. Their exact inventory, rotation and tail stay attached.
        internal sealed class RaceStarts
        {
            private readonly Dictionary<(int mask, int goal, string via),List<Trial>> _groups = new();
            private readonly List<Trial> _active = new();
            private int _wave;
            private long _work, _visits;
            private readonly List<Trial> _unfinished=new();

            // Long workers can be interrupted inside an approach. Keep a
            // simulated purchase and its actual order. The quote schedules
            // a retry only. It cannot certify a prefix or lower its cost.
            internal void Suspend(EffectTour tour,Trial prior,Checkpoint stop)
            {
                var p=stop.State;
                if (prior.Resumptions>=4 || p.Count<=prior.Start.State.Count ||
                    stop.Next<prior.Start.Next || p.Collected!=stop.Next || stop.Next>=stop.Order.Length ||
                    stop.Order.Length!=prior.Start.Order.Length ||
                    p.Count>=tour._options.MaxIngredients) return;
                var trial=new Trial(stop) { Resumptions=prior.Resumptions+1 };
                if (_unfinished.Count>=24) _unfinished.RemoveAt(0);
                _unfinished.Add(trial);
            }

            internal void NoteWork(Trial trial,long expanded)
            {
                _work += Math.Max(1,expanded);
                var average = _work/(double)++_visits;
                // Even a visit that found no eligible purchase used a slot.
                trial.Spend(Math.Max(.25,expanded/average));
            }

            // Only completed, admitted programs provide the reference bill.
            // Compare that bill with a restart at each *payment*, including
            // those before any collection and those with a loaded curve.
            // A large gap earns an experiment, never a discount or a cut.
            private readonly List<Trial> _restarts=new();
            private readonly List<Trial> _detours=new();
            private int _choice;
            internal void RecordBottle(EffectTour tour,Stop[] route)
            {
                var spec=tour._request.Compound!;
                var order=route.Where(p=>p.Step?.Action==RecipeAction.Collect)
                    .Select(p=>spec.Find(p.Step!.IngredientId)!).ToArray();
                if (order.Length!=spec.Goals.Count || order.Any(g=>g==null)) return;
                var starts=new List<Trial>();
                var detours=new List<Trial>();
                var cheap=tour._ordinary.Length==0 ? double.PositiveInfinity : tour._ordinary[0].Item.BasePrice;
                for (int i=1;i<route.Length;++i)
                {
                    var s=route[i].Step!;
                    if (s.Action is not (RecipeAction.Salt or RecipeAction.Ingredient)) continue;
                    var p=route[i-1];
                    if (p.Collected>=order.Length) break;
                    double quote=tour.Estimate(order,p,p.Collected)-WeakBranches.Penalty(p);
                    double opportunity=route[^1].Cost-quote;
                    // A crystal can cross a barrier before the inexpensive
                    // approach has finished. Try backing up several actual
                    // purchases, keeping the old rotation and paid tail.
                    if (s.Action==RecipeAction.Ingredient && cheap>0 && double.IsFinite(cheap) &&
                        !(p.Tail==null && p.Step?.ExpectedRemainingPathLength>.01f))
                    {
                        for (int j=i;j<route.Length && route[j].Count-p.Count<=7;++j)
                        {
                            if (!route[j].Step!.IsTeleportation || route[j].Cost-route[j-1].Cost<5*cheap)
                                continue;
                            double excess=route[j].Cost-route[j-1].Cost-3*cheap;
                            var restart=new Trial(new Checkpoint(p,order,p.Collected,quote))
                            {
                                FromBottle=true,Detour=true,Opportunity=Math.Max(opportunity,excess)
                            };
                            detours.Add(restart);
                            break;
                        }
                    }
                    if (opportunity<=0) continue;
                    starts.Add(new Trial(new Checkpoint(p,order,p.Collected,quote))
                        { Opportunity=opportunity, FromBottle=true });
                }
                // Different positions on the same program get independent
                // chances. Repeated near-duplicates cannot reset their work.
                foreach (var t in detours.OrderBy(x=>x.Priority(cheap))
                    .GroupBy(x=>x.Start.State.Count/2).Select(g=>g.First()).Take(6))
                {
                    var p=t.Start.State;
                    if (_detours.Any(x=>x.Start.Next==t.Start.Next && x.Start.Order.SequenceEqual(order) &&
                        x.Start.State.At.DistanceTo(p.At)<.35f && Math.Abs(x.Start.State.Cost-p.Cost)<.05 &&
                        SimilarBend(p,x.Start.State))) continue;
                    _detours.Insert(0,t);
                }
                if (_detours.Count>32) _detours.RemoveRange(32,_detours.Count-32);
                var cuts=starts.OrderByDescending(t=>t.Opportunity)
                    .GroupBy(t=>(t.Start.State.Count/4,GeometryClass(t.Start.State))).Select(g=>g.First());
                foreach (var t in cuts.Take(6))
                {
                    var p=t.Start.State;
                    bool known=_restarts.Any(r=>r.Start.Next==t.Start.Next &&
                        r.Start.Order.SequenceEqual(t.Start.Order) && r.Start.State.At.DistanceTo(p.At)<.32f &&
                        Math.Abs(Simulation.TierRules.DeltaAngle(r.Start.State.Angle,p.Angle))<1 &&
                        Math.Abs(r.Start.State.Cost-p.Cost)<.01 && SimilarBend(p,r.Start.State) &&
                        (p.Tail?.End ?? default).DistanceTo(r.Start.State.Tail?.End ?? default)<.3f);
                    if (!known) _restarts.Insert(0,t);
                }
                if (_restarts.Count>48) _restarts.RemoveRange(48,_restarts.Count-48);
            }

            internal void Observe(EffectTour tour, Stop end, List<EffectGoal[]> orders,
                SearchDiagnostics stats)
            {
                if (end.Step?.Action != RecipeAction.Collect) return;
                var spec = tour._request.Compound!;
                int code=0, mask=0, depth=0;
                var goal=spec.Find(end.Step.IngredientId)!;
                Stop? gate=null, previous=null;
                for (var p=end.Parent; p?.Step!=null; p=p.Parent)
                {
                    if (p.Step.Action==RecipeAction.Vortex && previous==null) gate ??= p;
                    if (p.Step.Action!=RecipeAction.Collect) continue;
                    previous ??= p;
                    int bit=tour._bits[spec.Find(p.Step.IngredientId)!];
                    code |= bit << (depth*5);
                    mask |= bit;
                    ++depth;
                }
                int id=tour._bits[goal];
                int prefix=(code<<5)|id;
                // Only the remaining suffix is undecided. Never substitute a
                // prefix from a different order just because its mask matches.
                EffectGoal[]? order=null;
                double best=double.PositiveInfinity;
                foreach (var path in orders)
                {
                    if (path[depth]!=goal) continue;
                    int key=0;
                    for (int k=0;k<=depth;++k) key=(key<<5)|tour._bits[path[k]];
                    if (key!=prefix) continue;
                    double price=depth+1==path.Length ? 0 : tour.Estimate(path,end,depth+1);
                    if (price<best) { best=price; order=path; }
                }
                if (order==null) return;
                // Only the caller holding the final replay verdict may credit
                // a worker. A new pickup and a lower estimate pay no reward.
                if (gate!=null) Save(gate, gate.Step!.IngredientId);
                if (previous!=null) Save(previous,previous.Step!.IngredientId);

                // A collection may happen well after the decision that
                // made a route expensive. Find the transaction with the
                // largest excess over downstream progress. Also consider an
                // earlier fork when a whole sequence is expensive in total.
                if (tour._cache.Paid.ContainsKey(goal))
                {
                    Stop? fork=null,early=null;
                    double waste=0,gap=0;
                    double after=depth+1==order.Length ? end.Cost : tour.Estimate(order,end,depth+1);
                    for (var p=end.Parent;p?.Parent!=null && p!=previous;p=p.Parent)
                    {
                        if (p.Step!.Action is not (RecipeAction.Ingredient or RecipeAction.Salt)) continue;
                        var before=p.Parent;
                        if (before==gate || before==previous) continue;
                        double quote=tour.Fare(before.At,goal,before.Tail,before.Angle);
                        double regret=p.Cost-before.Cost+tour.Fare(p.At,goal,p.Tail,p.Angle)-quote;
                        if (regret>waste) { waste=regret; fork=before; }
                        // A queue bought early only looks expensive until
                        // the unused suffix is allowed to cover later travel.
                        double deficit=after-tour.Estimate(order,before,depth);
                        if (deficit>gap) { gap=deficit; early=before; }
                    }
                    if (fork!=null) Save(fork,"pay",waste);
                    if (early!=null && early!=fork) Save(early,"sequence",gap);
                }

                void Save(Stop point, string via,double opportunity=0)
                {
                    var key=(mask,id,via);
                    if (!_groups.TryGetValue(key,out var set)) _groups[key]=set=new List<Trial>();
                    double value=tour.Estimate(order,point,depth)-WeakBranches.Penalty(point);
                    int twin=set.FindIndex(t=>t.Start.State==point ||
                        (t.Start.State.At.DistanceTo(point.At)<.25f &&
                         Math.Abs(t.Start.State.Health-point.Health)<.05f &&
                         Math.Abs(Simulation.TierRules.DeltaAngle(t.Start.State.Angle, point.Angle))<2 &&
                         (t.Start.State.Tail?.End ?? default).DistanceTo(point.Tail?.End ?? default)<.25f &&
                         SimilarBend(t.Start.State,point) && tour.Supply(t.Start.State)==tour.Supply(point)));
                    if (twin>=0)
                    {
                        if (set[twin].Start.Score<=value+.00001)
                        {
                            set[twin].Opportunity=Math.Max(set[twin].Opportunity,opportunity);
                            return;
                        }
                        set.RemoveAt(twin);
                    }
                    var trial=new Trial(new Checkpoint(point,order,depth,value)) { Opportunity=opportunity };
                    set.Add(trial);
                    set.Sort((a,b)=>a.Start.Score.CompareTo(b.Start.Score));
                    if (set.Count>4) set.RemoveAt(4);
                    if (set.Contains(trial)) ++stats.PaidCrossings;
                }
            }

            internal Trial[] Take(EffectTour tour, int count, double limit, SearchDiagnostics stats)
            {
                if (count==0) return Array.Empty<Trial>();
                var shortlist=new List<Trial>();
                var unit=tour._ordinary.Length==0 ? 1 : tour._ordinary[0].Item.BasePrice;
                foreach (var set in _groups.Values)
                {
                    if (tour._cache.BadStarts is {} bad)
                        stats.ExcludedDepartures+=set.RemoveAll(t=>bad.Contains(t.Start.State.Steps()));
                    // Price estimates guide scheduling, not admissibility.
                    Trial? best=null;
                    double score=double.PositiveInfinity;
                    foreach(var t in set)
                    {
                        if (t.Start.State.Cost>limit+.00001) continue;
                        var rate=t.Priority(unit);
                        if (rate<score) { best=t; score=rate; }
                    }
                    if (best!=null) shortlist.Add(best);
                }
                // Let young routes compete on the same initial work allowance.
                // Subsequent passes favor good forecasts and proven continuations.
                var ordered=shortlist.OrderBy(t=>t.Priority(unit)).ToArray();
                var anchors=ordered.Where(t=>t.Opportunity<=0).ToArray();
                var paid=anchors.Where(t=>t.Start.State.Step?.Action==RecipeAction.Vortex)
                    .GroupBy(t=>t.Start.Next).Select(g=>g.First());
                var forks=ordered.Where(t=>t.Opportunity>0)
                    .GroupBy(t=>t.Start.Next).Select(g=>g.First()).Take(Math.Max(1,count/4));
                var fresh=anchors.Where(t=>t.Visits==0).Take(2);
                var spread=anchors.GroupBy(t=>t.Start.Next).Select(g=>g.First());
                var queue=forks.Concat(paid).Concat(fresh).Concat(spread).Concat(ordered).Distinct().Take(count).ToArray();
                if (queue.Length!=0 && ++_wave%3==0)
                {
                    var choices=ordered.Where(t=>t.Visits<2 && !queue.Contains(t)).Take(12).ToArray();
                    if (choices.Length>0) queue[queue.Length-1]=choices[_wave/3%choices.Length];
                }
                if (_wave%3!=1 && _restarts.Count!=0)
                {
                    _restarts.RemoveAll(r=>r.Visits>=3 || r.Start.State.Cost>limit+.001 ||
                        tour._cache.BadStarts?.Contains(r.Start.State.Steps())==true);
                    var selected=_restarts.OrderBy(t=>t.Priority(unit))
                        .GroupBy(t=>tour.OrderKey(t.Start.Order)).Select(g=>g.First())
                        .Take(Math.Max(1,count/4)).ToArray();
                    if (selected.Length>0)
                        queue=selected.Concat(queue).Take(count).ToArray();
                }
                if (_detours.Count>0 && ++_choice%3!=0)
                {
                    _detours.RemoveAll(r=>r.Visits>=4 || r.Start.State.Cost>limit+.001 ||
                        tour._cache.BadStarts?.Contains(r.Start.State.Steps())==true);
                    var candidates=_detours.OrderBy(r=>r.Priority(unit)+2*unit*r.Visits).Take(6).ToList();
                    if (candidates.Count>0) queue=new[]{candidates[_choice/2%candidates.Count]}
                        .Concat(queue).Take(count).ToArray();
                }
                if (_unfinished.Count!=0 && (count>1 || queue.Length==0 || !queue[0].Detour && _wave%2==0))
                {
                    _unfinished.RemoveAll(t=>t.Start.State.Cost>limit*1.12+.001 ||
                        tour._cache.BadStarts?.Contains(t.Start.State.Steps())==true);
                    // Keep most slots for fresh orders and distinct entrants.
                    int places=Math.Max(1,count/3);
                    var pending=_unfinished.OrderBy(t=>t.Priority(unit))
                        .GroupBy(t=>tour.OrderKey(t.Start.Order)).Select(g=>g.First())
                        .Take(places).ToArray();
                    foreach (var trip in pending) _unfinished.Remove(trip);
                    if (pending.Length!=0) queue=pending.Concat(queue).Take(count).ToArray();
                }
                int n=0;
                foreach (var trial in queue)
                {
                    trial.UseQueue=trial.Resumptions==0 && !trial.FromBottle && tour._options.MemoryMiB>=1024 && trial.Visits%4!=2 && n<6 &&
                        tour._cache.Paid.ContainsKey(trial.Start.Order[trial.Start.Next]);
                    if (!trial.UseQueue) continue;
                    ++n;
                    _active.Remove(trial);
                    _active.Add(trial);
                    if (trial.Pending==null || trial.Pending.Full || trial.Pending.Empty)
                        trial.Pending=new PaidFront(1.45f+.32f*(trial.Visits%5));
                }
                // Release inactive searches, including roots which have
                // since been displaced by a cheaper starting state.
                while (_active.Count>Math.Min(14,tour._options.MemoryMiB/128))
                {
                    _active[0].Pending=null;
                    _active.RemoveAt(0);
                }
                return queue;
            }
        }

        // The replay trace carries actual stop positions/remaining lengths;
        // the search tree carries the requested controls. Cache the two forms
        // separately. Compare the *exact* raw operations through the failed
        // stir, never a quantized cell or a perturbation failure.
        private void Retire(RecipeStep[] raw, int length, SearchDiagnostics stats)
        {
            if (_cache.Race is not { } race || length == 0) return;
            var bad = _cache.BadStarts ??= new StrokeFailures();
            if (bad.Contains(raw)) return;
            bad.Remember(raw, length);
            void Filter<TKey>(Dictionary<TKey,List<Stop>> groups) where TKey : notnull
            {
                foreach (var key in groups.Keys.ToArray())
                {
                    var pool = groups[key];
                    stats.ExcludedDepartures += pool.RemoveAll(p =>
                        SameOperations.SamePrefix(raw, p.Steps(), length));
                    if (pool.Count == 0) groups.Remove(key);
                }
            }
            Filter(race.Prefixes);
            Filter(_cache.Bank);
            Filter(_cache.Ordinary);
        }
    }
}
