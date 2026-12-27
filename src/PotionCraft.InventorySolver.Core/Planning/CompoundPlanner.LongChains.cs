using System;
using System.Collections.Generic;
using System.Linq;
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
            internal readonly bool FromRepair;
            internal Checkpoint(Stop state,EffectGoal[] order,int next,double score,bool fromRepair=false)
            { State=state; Order=order; Next=next; Score=score; FromRepair=fromRepair; }
        }

        // Written only between parallel batches. Reserve independent places
        // for different depths, so even an early long stroke can get a turn.
        internal sealed class LongChainBank
        {
            private readonly List<Checkpoint> _pending=new();
            private int _cursor;
            internal int Count => _pending.Count;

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

            // An unconnected edit has already had a local search. Fund a
            // second global continuation only after it reaches another
            // effect. Surviving children keep their own independent slots.
            internal void ObserveRepair(Checkpoint start,int reached,long expanded)
            {
                if (start.FromRepair && expanded>0 && reached<=start.Next)
                    _pending.Remove(start);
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
            return paths.Where(path => path.Take(first).SequenceEqual(original.Take(first)))
                .OrderBy(path => Estimate(path, start.State, first)).First();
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
    }
}
