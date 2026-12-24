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
        // A mask identifies a set, not a permutation. Dedicated workers
        // resume only the actual ordered prefix. Other workers can still
        // borrow prefixes across orders and use the splice bank.
        internal sealed class Competition
        {
            internal readonly Dictionary<int,List<Stop>> Prefixes=new();
            internal readonly Dictionary<int,int> Attempts=new();
            internal readonly Dictionary<int,double> Finished=new();
            internal readonly Dictionary<(int,int),List<Transfer>> Legs=new();
            internal readonly Dictionary<(int,int),List<Transfer>> Observed=new();
            internal readonly Dictionary<(int,int),int> Probes=new();
            internal readonly Dictionary<int,string> Labels=new();
            internal readonly Dictionary<int,double> Verified=new();
            internal readonly Dictionary<(int,int),string> Names=new();
            internal int Batch;

            internal sealed class Transfer
            {
                internal readonly Stop From;
                internal readonly RecipeStep[] Steps;
                internal readonly double Price;
                internal Transfer(Stop from,Stop end)
                {
                    From=from;
                    Price=end.Cost-from.Cost;
                    var moves=new List<RecipeStep>();
                    for (var p=end;p!=from;p=p.Parent!) moves.Add(p.Step!);
                    moves.Reverse();
                    Steps=moves.ToArray();
                }
            }

            internal void Save(int key, Stop point)
            {
                if (!Prefixes.TryGetValue(key,out var pool)) Prefixes.Add(key,pool=new List<Stop>());
                var tip=point.At+(point.Tail?.End??default);
                int index=pool.FindIndex(s=>s.At.DistanceTo(point.At)<.13f &&
                    Math.Abs(TierRules.DeltaAngle(s.Angle,point.Angle))<2 &&
                    (s.At+(s.Tail?.End??default)).DistanceTo(tip)<.17f && Math.Abs(s.Health-point.Health)<.08f &&
                    SimilarBend(s,point));
                if (index>=0 && pool[index].Cost<=point.Cost) return;
                if (index>=0) pool.RemoveAt(index);
                KeepPrefix(pool,point,5);
            }

            internal bool Add((int,int) key,Stop from,Stop end,bool observed=false)
            {
                var bank=observed ? Observed : Legs;
                if (!bank.TryGetValue(key,out var list)) bank[key]=list=new List<Transfer>();
                double price=end.Cost-from.Cost;
                int same=list.FindIndex(t=>t.From.At.DistanceTo(from.At)<.16f &&
                    Math.Abs(TierRules.DeltaAngle(t.From.Angle,from.Angle))<2 &&
                    (t.From.Tail?.Signature??0)==(from.Tail?.Signature??0));
                if (same>=0 && list[same].Price<=price+.0001 || same<0 && list.Count==8 && list[7].Price<=price) return false;
                if (same>=0) list.RemoveAt(same);
                list.Add(new Transfer(from,end));
                list.Sort((a,b)=>a.Price.CompareTo(b.Price));
                if (list.Count>8) list.RemoveAt(8);
                return true;
            }

            internal void Report(SearchDiagnostics stats)
            {
                stats.OrderAttempts=Attempts.ToDictionary(k=>Labels[k.Key],k=>k.Value);
                stats.OrderFinishes=Finished.ToDictionary(k=>Labels[k.Key],k=>k.Value);
                stats.OrderVerified=Verified.ToDictionary(k=>Labels[k.Key],k=>k.Value);
                stats.TransferAttempts=Probes.ToDictionary(k=>Names[k.Key],k=>k.Value);
                stats.TransferPrices=Legs.ToDictionary(k=>Names[k.Key],k=>k.Value[0].Price);
            }
        }

        internal int OrderKey(IEnumerable<EffectGoal> goals)
        {
            int code=0;
            foreach (var goal in goals) code=(code<<5)|_bits[goal];
            return code;
        }

        // A general worker may have taken a prefix from another order.
        // Only the collected effects on the real, screened path count.
        internal void ShareArrival(Competition race,Stop end)
        {
            if (end.Step?.Action!=RecipeAction.Collect) return;
            int code=0,shift=0,seen=0;
            Stop origin=end;
            for (var p=end;p!=null;p=p.Parent)
            {
                if (p.Step==null)
                {
                    if (origin==end) origin=p;
                    break;
                }
                if (p.Parent==null) return; // detached boundary marker
                if (p.Step.Action!=RecipeAction.Collect) continue;
                var goal=_request.Compound!.Find(p.Step.IngredientId);
                if (goal==null || (seen&_bits[goal])!=0) return;
                int bit=_bits[goal];
                if (shift==5) origin=p;
                code|=bit<<shift;
                seen|=bit;
                shift+=5;
            }
            if (origin==end) return;
            race.Save(code,end);
            race.Add(((code>>5)&31,code&31),origin,end,observed:true);
        }

        private double Quote(EffectGoal[] order,Competition book)
        {
            int key=0,previous=0;
            double price=0;
            var at=_request.Snapshot.Brew!.Position;
            foreach (var goal in order)
            {
                int bit=_bits[goal];
                key=(key<<5)|bit;
                float raw=_cache.Prices?.Price(_cache.Prices.Source(goal.Target.Position),at)??float.PositiveInfinity;
                double guess=float.IsFinite(raw) ? raw : 2*Gap(at,goal.Target.Position);
                if (book.Legs.TryGetValue((previous,bit),out var links)) guess=.2*guess+.8*links[0].Price;
                price+=guess;
                if (book.Prefixes.TryGetValue(key,out var list)) price=.6*list[0].Cost+.4*price;
                at=goal.Target.Position;
                previous=bit;
            }
            return book.Finished.TryGetValue(key,out var actual) ? .75*price+.25*actual : price;
        }

        // These origins are hypothetical boundary conditions, never
        // inventory-free forward prefixes. Only the movements *after* the
        // origin are borrowed. Full replay supplies the real incoming state.
        private Stop Origin(EffectGoal? source,EffectGoal target,int visit)
        {
            var brew=_request.Snapshot.Brew!;
            if (source==null) return new Stop(brew.Position,brew.Health,angle:brew.Angle);
            var id=_bits[source];
            Stop Marker(Point2 at,float health,float angle,Polyline? tail)=>new Stop(at,health,null,
                new RecipeStep("effect:"+source.Target.EffectId,"",0,"",at,RecipeAction.Collect,angle,amount:source.Tier),tail:tail);
            var race=_cache.Race!;
            if (visit%3==0 && race.Observed.TryGetValue((id,_bits[target]),out var samples))
            {
                var p=samples[visit/3%samples.Count].From;
                return Marker(p.At,p.Health,p.Angle,p.Tail);
            }
            if (race.Prefixes.TryGetValue(id,out var arrivals) && visit%3!=2)
            {
                var p=arrivals[visit%arrivals.Count];
                return Marker(p.At,p.Health,p.Angle,p.Tail);
            }
            var delta=target.Target.Position-source.Target.Position;
            float aim=AimRadius(_world,source,_angle,out _);
            var point=source.Target.Position+delta.Rotate(visit*137.508f)*(aim/Math.Max(.001f,delta.Length));
            return Marker(point,1,_angle,null);
        }

        private sealed partial class LegSearch
        {
            internal int OrderedKey;
            internal int Reused;
            internal (int from,int to) Probe;
            internal Stop? ProbeStart;
            internal List<Stop>? Arrivals;

            // Reconstruct actual ending health, angle and unspent stroke
            // before letting a borrowed movement enter the next search leg.
            private void Borrow(List<Stop> starts,List<Stop> hits,EffectGoal[] order,int i)
            {
                var race=_tour._cache.Race!;
                var key=(i==0?0:_tour._bits[order[i-1]],_tour._bits[order[i]]);
                if (starts.Count==0 || _expired()) return;
                race.Legs.TryGetValue(key,out var detached);
                race.Observed.TryGetValue(key,out var real);
                if (detached==null && real==null) return;
                var paths=(detached??Enumerable.Empty<Competition.Transfer>())
                    .Concat(real??Enumerable.Empty<Competition.Transfer>()).OrderBy(p=>p.Price).ToArray();
                var r=_tour._request;
                var query=new SearchRequest(_world,r.Snapshot,order[0].Target,order[0].Radius,
                    Polyline.Empty,r.RotatePathOnPour,false,r.Revision,allowVortex:r.AllowVortex,
                    allowRotationSalts:r.AllowRotationSalts,maxTargetTier:order[0].Tier,
                    compound:new CompoundSpec(order.Take(i+1)),rainbowCap:r.RainbowCap);
                var ledger=new MaterialCostLedger(r.Snapshot);
                double best=hits.Count==0 ? _limit : Math.Min(_limit,hits.Min(s=>s.Cost));
                int probes=0,accepted=0;
                var options=new List<(Stop start,Competition.Transfer link,int skip,double score)>();
                foreach (var start in starts.OrderBy(s=>s.Cost).Take(5))
                foreach (var link in paths)
                {
                    if (start.Cost+link.Price>best+.001) break;
                    if (Ordinary && link.Steps.Any(s=>s.IsTeleportation)) continue;
                    int skip=0;
                    if (start.Tail==null && link.From.Tail!=null)
                    {
                        if (link.Steps[0].Action!=RecipeAction.Stir || !link.Steps[0].StirToEnd) continue;
                        skip=1;
                    }
                    float gap=(start.At+(start.Tail?.End??default)).DistanceTo(link.From.At+(link.From.Tail?.End??default));
                    if (gap>2) continue;
                    options.Add((start,link,skip,start.Cost+link.Price+10*gap));
                }
                foreach (var (start,link,skip,_) in options.OrderBy(o=>o.score))
                {
                    if (_expired() || probes>=9 || accepted>=2) return;
                    var from=start.Tail!=null && link.From.Tail==null ? Travel(start,null) : start;
                    if (from==null) continue;
                    probes++;
                    var prior=from.Steps();
                    var plan=new RecipePlan(r.Snapshot.Sequence,query.Target.Id,prior.Concat(link.Steps.Skip(skip)),"",order[0].Tier);
                    var trace=new List<RecipeStep>();
                    Polyline? tail=null;
                    var health=new List<float>();
                    var result=RecipeReplay.RunObserved(query,plan,trace:trace,simulator:_sim,correctFinalPour:false,
                        observe:(k,_,_,hp,_)=>health.Add(hp),
                        observeTail:(k,_,_,_,path)=>{ if (k==plan.Steps.Count-1) tail=path; });
                    if (!result.Success || result.MinimumHealth<=_reserve ||
                        trace[^1].ExpectedRemainingPathLength>.0001f && tail==null) continue;
                    var s=from;
                    for (int k=prior.Length;k<trace.Count;++k)
                    {
                        var step=trace[k];
                        double cost=step.Action==RecipeAction.Ingredient ? ledger.Price(step.IngredientId) :
                            step.Action==RecipeAction.Salt ? ledger.Price(step.IngredientId)*step.Amount : 0;
                        s=new Stop(step.ExpectedPosition!.Value,health[k],s,step,cost,k==trace.Count-1?tail:null);
                    }
                    if (s.Count>_tour._options.MaxIngredients) continue;
                    if (hits.Any(h=>h.Cost<=s.Cost && h.At.DistanceTo(s.At)<.03f &&
                        (h.Tail?.Signature??0)==(s.Tail?.Signature??0))) continue;
                    hits.Insert(0,s);
                    Reused++;
                    accepted++;
                }
            }
        }
    }
}
