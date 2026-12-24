using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Per-search work only. Every checkpoint has the real inventory
        // history, bottle and rotated tail; no synthetic starting positions.
        internal sealed class Checkpoint
        {
            internal readonly Stop State;
            internal readonly EffectGoal[] Order;
            internal readonly int Next;
            internal readonly double Score;
            internal int Visits;
            internal Checkpoint(Stop state,EffectGoal[] order,int next,double score)
            { State=state; Order=order; Next=next; Score=score; }
        }

        // Written only between parallel batches. Reserve independent places
        // for different depths, so even an early long stroke can get a turn.
        internal sealed class LongChainBank
        {
            private readonly List<Checkpoint> _pending=new();
            private int _cursor;
            internal int Count => _pending.Count;
            internal Stop? Finished;
            internal RecipePlan? Draft;
            internal ChainTrace? DraftTrace;
            internal int Repairs;
            internal int Pass;

            internal void Save(Checkpoint candidate)
            {
                var p=candidate.State;
                if (p.Trace?.HasLong!=true) return;
                int same=0,worst=-1;
                for (int i=0;i<_pending.Count;i++)
                {
                    var old=_pending[i];
                    if (old.Next!=candidate.Next || (old.State.Tail==null)!=(p.Tail==null)) continue;
                    same++;
                    if (worst<0 || old.Score>_pending[worst].Score) worst=i;
                    var s=old.State;
                    if (s==p) return;
                    if (candidate.Order[old.Next]!=old.Order[old.Next] ||
                        s.At.DistanceTo(p.At)>.35f || Math.Abs(s.Health-p.Health)>.08f ||
                        Math.Abs(TierRules.DeltaAngle(s.Angle,p.Angle))>1 ||
                        (s.Tail?.End??default).DistanceTo(p.Tail?.End??default)>.35f ||
                        !SimilarBend(s,p)) continue;
                    // Different previous collections may require different
                    // completions, even when sitting in the same place.
                    if (!candidate.Order.Take(old.Next).SequenceEqual(old.Order.Take(old.Next))) continue;
                    if (old.Score<=candidate.Score) return;
                    _pending.RemoveAt(i);
                    same--;
                    break;
                }
                if (same>=3)
                {
                    if (_pending[worst].Score<=candidate.Score) return;
                    _pending.RemoveAt(worst);
                }
                _pending.Add(candidate);
                p.Trace.Mark(Stage.Reserved);
            }

            internal Checkpoint[] Take(int slots)
            {
                if (_pending.Count==0 || slots==0) return Array.Empty<Checkpoint>();
                var selected=new List<Checkpoint>();
                while (_pending.Count>0 && selected.Count<slots)
                {
                    var depths=_pending.Select(s=>s.Next).Distinct().OrderByDescending(i=>i).ToArray();
                    var depth=depths[_cursor++%depths.Length];
                    var best=_pending.Where(s=>s.Next==depth).OrderBy(s=>s.Visits)
                        .ThenBy(s=>(s.State.Tail==null)==(_cursor%2==0) ? 0 : 1)
                        .ThenBy(s=>s.Score).First();
                    _pending.Remove(best);
                    best.Visits++;
                    selected.Add(best);
                }
                // A different search configuration gets a second chance.
                foreach (var c in selected) if (c.Visits<2) _pending.Add(c);
                return selected.ToArray();
            }

            internal void Defer(Checkpoint unused)
            {
                if (unused.Visits==2) _pending.Add(unused);
                unused.Visits--;
            }

            internal void Complete(Stop end,double ceiling)
            {
                if (end.Trace?.HasLong!=true) return;
                end.Trace.Mark(Stage.Complete);
                if (end.Cost>ceiling+.00001) end.Trace.Mark(Stage.OverPrice);
                if (end.Cost>=(Finished?.Cost??double.PositiveInfinity)-.00001 ||
                    end.Cost>=(Draft?.MaterialCost?.Added??double.PositiveInfinity)-.00001) return;
                Finished=end;
            }
        }

        // The first attempt keeps the intended course. For a second one
        // reprice every legal suffix from the actual bottle and paid tail.
        // Quotes rank choices only. Even a quoted free leg must be replayed.
        internal EffectGoal[] ContinuationOrder(Checkpoint start,List<EffectGoal[]> paths)
        {
            int first=start.Next;
            var original=start.Order;
            if (_request.Compound!.FixedOrder || start.Visits<2 || first+1>=original.Length)
                return original;
            var race=_cache.Race;
            var prices=_cache.Prices;
            double Guess(Point2 at,EffectGoal goal)
            {
                var dest=goal.Target.Position;
                float fare=prices?.Price(prices.Source(dest),at)??float.PositiveInfinity;
                return float.IsFinite(fare) ? fare : 2*Gap(at,dest);
            }
            var p=start.State;
            var opening=new Dictionary<EffectGoal,double>();
            double best=double.PositiveInfinity;
            var chosen=original;
            foreach (var path in paths)
            {
                if (path.Length!=original.Length || path.SequenceEqual(original)) continue;
                int k=0;
                while (k<first && path[k]==original[k]) k++;
                if (k<first) continue;
                var next=path[first];
                if (!opening.TryGetValue(next,out double price))
                {
                    price=Guess(p.At,next);
                    if (p.Tail is {} tail)
                    {
                        price=Math.Min(price,Guess(p.At+tail.End,next));
                        var v=next.Target.Position-p.At;
                        if (v.Length>1e-5f)
                        {
                            FreeMotionAtlas.Support(tail,p.At,_home,tail.Length,v/v.Length,out var far);
                            price=Math.Min(price,Guess(far,next));
                        }
                    }
                    opening[next]=price;
                }
                for (int i=first+1;i<path.Length;i++)
                {
                    double guess=Guess(path[i-1].Target.Position,path[i]);
                    if (race!=null)
                    {
                        var key=(_bits[path[i-1]],_bits[path[i]]);
                        double quote=double.PositiveInfinity;
                        if (race.Legs.TryGetValue(key,out var probes)) quote=probes[0].Price;
                        if (race.Observed.TryGetValue(key,out var observed)) quote=Math.Min(quote,observed[0].Price);
                        if (double.IsFinite(quote)) guess=.2*guess+.8*quote;
                    }
                    price+=guess;
                }
                if (price<best) { best=price; chosen=path; }
            }
            return chosen;
        }

        private sealed partial class LegSearch
        {
            private int _leg;
            private EffectGoal[]? _following;
            private Checkpoint? _checkpoint;
            private Checkpoint? _landed;
            internal readonly List<Checkpoint> Protected=new();

            // A whole queue can still be useful before the first collection.
            // Keep the best actual intermediate cut from this leg, in addition
            // to the independently screened post-collection handoff.
            private void Protect(Stop p,double remaining)
            {
                if (_following==null || p.Trace?.HasLong!=true) return;
                double score=p.Cost+2.6*remaining+4*(1-p.Health);
                if (p.Tail==null)
                {
                    if (_landed==null || score<_landed.Score)
                        _landed=new Checkpoint(p,_following,_leg,score);
                }
                else if (_checkpoint==null || score<_checkpoint.Score)
                    _checkpoint=new Checkpoint(p,_following,_leg,score);
            }

            private void KeepHandoff(Stop p,EffectGoal next)
            {
                if (_following==null || p.Trace?.HasLong!=true) return;
                var aim=next.Target.Position;
                float gap=Math.Min(_tour.Gap(p.At,aim),_tour.Gap(p.At+(p.Tail?.End??default),aim));
                Protected.Add(new Checkpoint(p,_following,_leg+1,p.Cost+2.6*gap+4*(1-p.Health)));
            }
        }

        internal static bool HasLongQueue(IEnumerable<RecipeStep> steps)
        {
            int run=0;
            foreach (var s in steps)
            {
                if (s.Action==RecipeAction.Salt) continue;
                if (s.Action!=RecipeAction.Ingredient || !s.QueueOnly || s.IsTeleportation) run=0;
                else if (++run>=5) return true;
            }
            return false;
        }

        // A draft can be more expensive than the incumbent. Its only power
        // is to seed another repair. It never sets a bound, a success status
        // or a result, and cannot bypass the normal Submit verification.
        internal void RefineLong(int round,ParallelOptions parallel,SearchDiagnostics stats,
            Func<bool> stop,Func<bool> expired,Func<RecipeStep[],bool> submit,Func<double> ceiling)
        {
            if (_cache.LongPaths is not {} bank || stop()) return;
            var ledger=new MaterialCostLedger(_request.Snapshot);
            var tier=_request.Compound!.Goals[0].Tier;
            RecipePlan? Plan(RecipeStep[] steps)
            {
                var cost=ledger.Estimate(steps);
                if (!cost.Complete || cost.Added>_options.GoldLimit ||
                    steps.Count(s=>s.Action==RecipeAction.Ingredient)>_options.MaxIngredients) return null;
                return new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,steps,"",tier,
                    saltGrains:steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount),materialCost:cost);
            }
            if (bank.Finished is {} end)
            {
                bank.Finished=null;
                var raw=end.Steps();
                var trace=new List<RecipeStep>();
                // Trace ancestry is a diagnostic. Use actual steps to decide
                // whether a splice still contains the long paid queue.
                if (HasLongQueue(raw) && Plan(raw) is {} proposed)
                {
                    end.Trace!.Mark(Stage.Tried);
                    if (RecipeReplay.Run(_request,proposed,trace:trace,correctFinalPour:false).Success &&
                        Plan(trace.ToArray()) is {} ready)
                    {
                        end.Trace.Mark(Stage.Replayed);
                        end.Trace.Mark(Stage.DeferredReplay);
                        bank.Draft=ready;
                        bank.DraftTrace=end.Trace;
                        bank.Repairs=0;
                        bank.Pass=0;
                        int tenths=(int)Math.Round(ready.MaterialCost!.Added*10);
                        if (_cache.Chains.BestDraftTenths==0 || tenths<_cache.Chains.BestDraftTenths)
                            _cache.Chains.BestDraftTenths=tenths;
                        if (!stop() && submit(trace.ToArray())) end.Trace.Mark(Stage.Accepted);
                    }
                }
            }
            if (bank.Draft is not {} draft || stop()) return;
            bank.DraftTrace!.Mark(Stage.Rebuilding);
            bank.Repairs++;
            bool refit=(bank.Pass++%2)==0;
            bool Consider(RecipeStep[] steps)
            {
                if (expired() || Plan(steps) is not {} plan) return false;
                bool carries=HasLongQueue(steps);
                double price=plan.MaterialCost!.Added;
                // Both optimizers submit a replayed sequence. Edits can
                // accumulate privately before they beat the actual winner.
                bool improved=carries && price<bank.Draft!.MaterialCost!.Added-.00001;
                if (improved)
                {
                    bank.Draft=plan;
                    bank.Repairs=0;
                    _cache.Chains.ImprovedDrafts++;
                    if (refit) _cache.Chains.RefitImprovements++;
                    int tenths=(int)Math.Round(price*10);
                    if (_cache.Chains.BestRefinedTenths==0 || tenths<_cache.Chains.BestRefinedTenths)
                        _cache.Chains.BestRefinedTenths=tenths;
                }
                var prior=ceiling();
                if (price>=prior-.00001) return improved;
                bool accepted=submit(steps);
                if (accepted && price<prior-.00001) _cache.Chains.ImprovedWinner++;
                return improved || accepted;
            }
            // Keep internal edit counts distinct from safe published wins.
            var local=new SearchDiagnostics();
            if (refit)
            {
                _cache.Chains.RefitAttempts++;
                Refit(draft,Consider,expired,local,parallel,stop,round);
            }
            else
            {
                _cache.Chains.RebuildAttempts++;
                Rebuild(draft,round,parallel,local,stop,expired,Consider,privateDraft:true);
            }
            stats.GeometryPrefixes+=local.GeometryPrefixes;
            if (bank.Repairs>=6)
            {
                bank.Draft=null;
                bank.DraftTrace=null;
            }
        }
    }
}
