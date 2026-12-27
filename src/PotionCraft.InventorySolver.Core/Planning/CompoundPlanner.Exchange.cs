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
        // Combine programs at a purchase or a position with a reusable
        // suffix. Two programs need not end their common set of effects at
        // the same effect, portal, or even in the same collection order.
        // The mask is only a compatibility check. A candidate competes on
        // the cost of executing both pieces and the actual connector.
        internal sealed class RecipeExchange
        {
            internal sealed class Offer
            {
                internal readonly Stop From;
                internal readonly Connections.Tail Suffix;
                internal readonly double Outside, Limit, Merit;
                internal readonly bool Crossing;
                internal readonly int Key;
                internal Offer(Stop from,Stop[] path,int end,double limit,double merit,int key,bool crossing)
                {
                    From=from;
                    Suffix=new Connections.Tail(path,end,true);
                    Outside=from.Cost+Suffix.Price;
                    Crossing=crossing;
                    Limit=limit;
                    Merit=merit;
                    Key=key;
                }
            }

            private sealed class Program
            {
                internal readonly Stop[] Path;
                internal readonly int[] Mask;
                internal readonly int[] Signature;
                internal readonly List<int> Starts=new(), Ends=new();
                internal double Price => Path[^1].Cost;
                internal Program(EffectTour tour, Stop[] path)
                {
                    Path=path;
                    Mask=new int[path.Length];
                    Signature=new int[path.Length];
                    int mask=0,signature=0;
                    for (int i=0;i<path.Length-1;++i)
                    {
                        var at=path[i];
                        var next=path[i+1].Step!;
                        if (at.Step?.Action==RecipeAction.Collect)
                            mask|=tour._bits[tour._request.Compound!.Find(at.Step.IngredientId)!];
                        Mask[i]=mask;
                        if (at.Step is {} step && step.Action is RecipeAction.Salt or RecipeAction.Ingredient)
                            signature=HashCode.Combine(signature,step.IngredientId,step.Amount);
                        Signature[i]=signature;
                        if (next.Action is RecipeAction.Ingredient or RecipeAction.Salt ||
                            at.Step?.Action is RecipeAction.Vortex or RecipeAction.VortexArc or RecipeAction.Collect ||
                            at.Tail==null && next.Action==RecipeAction.Pour)
                            Starts.Add(i);
                        if (i>0 && next.Action is (RecipeAction.Ingredient or RecipeAction.Collect or RecipeAction.Vortex)
                            && at.Tail==null) Ends.Add(i);
                    }
                }
            }

            private readonly List<RecipePlan> _fresh=new();
            private readonly List<Program> _programs=new();
            private readonly List<Offer> _work=new();
            // Collisions only suppress redundant proposals, never certify a
            // splice, restrict the ordinary search, or affect stock checks.
            private readonly HashSet<int> _scheduled=new();
            private int _turn;
            internal void Note(RecipePlan plan)
            {
                if (plan.Steps.Count>512 || plan.MaterialCost==null) return;
                _fresh.Add(plan);
                if (_fresh.Count>8)
                    _fresh.Remove(_fresh.OrderByDescending(q=>q.MaterialCost!.Added).First());
            }

            private void Pair(EffectTour tour, Program a, Program b, double ceiling, Func<bool> expired)
            {
                var cross=a!=b;
                var own=Math.Min(a.Price,b.Price);
                double limit=Math.Min(own,ceiling*1.10);
                if (limit<=0 || tour._ordinary.Length==0) return;
                var cheapest=tour._ordinary[0].Item.BasePrice;
                int count=0;
                foreach (var j in b.Ends)
                {
                    var target=b.Path[j];
                    double back=b.Price-target.Cost;
                    if (back>=limit-.001) continue;
                    foreach (var i in a.Starts)
                    {
                        if ((++count&127)==0 && expired()) return;
                        if (a.Mask[i]!=b.Mask[j] || !cross && i>=j) continue;
                        var from=a.Path[i];
                        double room=limit-back-from.Cost;
                        if (room<.001 || from.Count+b.Path[^1].Count-target.Count>tour._options.MaxIngredients) continue;
                        // This operator fits unrotated links. Other operators
                        // handle turns and carries with multiple pending paths.
                        if (Math.Abs(TierRules.DeltaAngle(from.Angle,target.Angle))>.08f) continue;
                        float gap=tour.Gap(from.At,target.At);
                        float remaining=from.Tail?.Length ?? 0;
                        if (gap>remaining+2*tour._reach+.02f) continue;
                        var tip=from.At+(from.Tail?.End ?? default);
                        float miss=tour.Gap(tip,target.At);
                        if (room<=cheapest+.001 && miss>.07f && remaining<.01f) continue;
                        if (room<=2*cheapest+.001 && gap>remaining+tour._reach+.1f) continue;
                        if (!cross && room<=cheapest+.001 && from.Tail==null && miss>.04f) continue;
                        // Prefer small total bills and cuts where the remaining
                        // curve can cover much of the approach without paying.
                        var guess=Math.Min(miss,Math.Max(0,gap-remaining)+.24*miss);
                        double gain=room-1.85*guess;
                        if (gain< -12) continue;
                        double score=Math.Clamp(gain,-12,17) - .36*guess + (cross ? 2 : 0)
                            + (miss<.06f ? 8 : 0) + (from.Tail!=null ? 1.4 : 0)
                            - .32*Math.Max(0,limit-ceiling);
                        int key=HashCode.Combine(a.Signature[i],b.Signature[j],a.Mask[i],
                            (int)Math.Round(from.At.X*4),(int)Math.Round(from.At.Y*4),
                            (int)Math.Round(target.At.X*4),(int)Math.Round(target.At.Y*4),
                            HashCode.Combine((int)Math.Round(remaining*4),b.Path[j+1].Step!.IngredientId));
                        if (!_scheduled.Add(key)) continue;
                        _work.Add(new Offer(from,b.Path,j,limit,score,key,cross));
                    }
                }
            }

            internal Offer[] Take(EffectTour tour,int slots,double limit,Func<bool> expired)
            {
                if (slots<=0 || expired()) return Array.Empty<Offer>();
                _work.RemoveAll(x=>x.Outside>=limit*1.10-.001);
                if (_fresh.Count>0)
                {
                    var plan=_fresh.OrderBy(q=>q.MaterialCost!.Added).First();
                    _fresh.Remove(plan);
                    if (plan.MaterialCost!.Added<=limit*1.18+.001 && tour.Index(plan) is {} path)
                    {
                        // Reach every earlier purchase in an uninterrupted queue
                        // too, whenever moving it preserves a replayable bottle.
                        var split=expired() ? null : tour.DeferPurchases(path);
                        tour._cache.Tuning.Add(tour,path,expired);
                        tour._cache.Sailing.Add(split ?? path);
                        if (tour._cache.Race!=null && !expired())
                            tour._cache.Starts.RecordBottle(tour,split ?? path);
                        var curr=new Program(tour,split ?? path);
                        Pair(tour,curr,curr,limit,expired);
                        foreach (var other in _programs)
                        {
                            if (expired()) break;
                            Pair(tour,curr,other,limit,expired);
                            Pair(tour,other,curr,limit,expired);
                        }
                        _programs.Insert(0,curr);
                        if (_programs.Count>8)
                        {
                            var old=_programs[8].Path;
                            _programs.RemoveAt(8);
                            var heads=new HashSet<Stop>(old);
                            _work.RemoveAll(j=>j.Suffix.Path==old || heads.Contains(j.From));
                        }
                    }
                }
                if (_work.Count==0) return Array.Empty<Offer>();
                _work.Sort((a,b)=>b.Merit.CompareTo(a.Merit));
                if (_work.Count>320) _work.RemoveRange(320,_work.Count-320);
                if (_scheduled.Count>24000)
                {
                    _scheduled.Clear();
                    foreach (var job in _work) _scheduled.Add(job.Key);
                }
                var chosen=new List<Offer>();
                var seen=new HashSet<Stop>();
                foreach (var job in _work)
                {
                    if (!seen.Add(job.Suffix.At)) continue;
                    chosen.Add(job);
                    if (chosen.Count==slots) break;
                }
                if (chosen.Count<slots)
                    chosen.AddRange(_work.Where(j=>!chosen.Contains(j)).Take(slots-chosen.Count));
                // A different pot must still be able to displace a busy winner.
                if (slots>=2 && ++_turn%2==0 && !chosen.Any(q=>q.Crossing) &&
                    _work.FirstOrDefault(q=>q.Crossing) is {} fresh)
                    chosen[^1]=fresh;
                foreach (var job in chosen) _work.Remove(job);
                return chosen.ToArray();
            }

            internal void Defer(Offer offer) => _work.Add(offer);
        }

        internal sealed class ExchangeResult
        {
            internal RecipeStep[]? Steps;
            internal double Price;
            internal int Checks;
            internal long Expanded;
        }

        internal ExchangeResult Exchange(RecipeExchange.Offer job,int seed,Func<bool> expired,double ceiling)
        {
            var result=new ExchangeResult();
            var limit=Math.Min(job.Limit,ceiling);
            if (expired() || job.Outside>=limit-.001) return result;
            var solver=new LegSearch(this,expired,1,seed,limit,false,true);
            solver.Join(job.From,job.Suffix,()=>limit,steps=>
            {
                if (expired() || result.Checks>=9) return true;
                ++result.Checks;
                if (_cache.BadStarts?.Contains(steps)==true || _cache.Strikes?.Contains(steps)==true) return false;
                var plan=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,steps,"",_request.Compound!.Goals[0].Tier);
                var trace=new List<RecipeStep>(steps.Length);
                var check=RecipeReplay.Run(_request,plan,trace:trace,correctFinalPour:false);
                if (!check.Success || check.MinimumHealth<=_reserve) return false;
                var price=new MaterialCostLedger(_request.Snapshot).Estimate(trace).Added;
                if (price>=limit-.001) return false;
                result.Price=price;
                result.Steps=trace.ToArray();
                return true;
            });
            result.Expanded=solver.Expanded;
            return result;
        }
    }
}
