using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        internal sealed class SameOperations : IEqualityComparer<RecipeStep[]>
        {
            public int GetHashCode(RecipeStep[] trace)
            {
                int hash=trace.Length;
                foreach (var s in trace)
                    hash=unchecked(hash*31+s.IngredientId.GetHashCode()+s.TravelDistance.GetHashCode());
                return hash;
            }
            public bool Equals(RecipeStep[]? a,RecipeStep[]? b)
            {
                if (a==null || b==null) return a==b;
                return a.Length==b.Length && SamePrefix(a,b,a.Length);
            }
            internal static bool SamePrefix(RecipeStep[] a,RecipeStep[] b,int length)
            {
                if (length>a.Length || length>b.Length) return false;
                for (int i=0;i<length;i++)
                {
                    var x=a[i];
                    var y=b[i];
                    if (x.Action!=y.Action || x.IngredientId!=y.IngredientId || x.Amount!=y.Amount ||
                        x.GrindFraction!=y.GrindFraction || x.TravelDistance!=y.TravelDistance ||
                        x.StirToEnd!=y.StirToEnd || x.MinimumGrind!=y.MinimumGrind || x.TargetHeat!=y.TargetHeat ||
                        x.IsTeleportation!=y.IsTeleportation || x.ExpectedAngle!=y.ExpectedAngle ||
                        !Nullable.Equals(x.ExpectedPosition,y.ExpectedPosition) ||
                        x.ExpectedRemainingPathLength!=y.ExpectedRemainingPathLength ||
                        x.AdaptiveStir!=y.AdaptiveStir || x.QueueOnly!=y.QueueOnly ||
                        x.PositionTolerance!=y.PositionTolerance || !object.Equals(x.GrindInterval,y.GrindInterval)) return false;
                }
                return true;
            }
        }

        // A stress failure is evidence about this particular history, not
        // a proof about any nearby geometry. Apply a finite ranking penalty
        // only to descendants of the actual failed action. The parent and
        // its other continuations stay unpenalized.
        internal sealed class WeakBranches
        {
            private RecipeStep[]? _latest;
            private int _length;
            internal void Note(RecipeStep[] trace,int length) { _latest=trace; _length=length; }

            internal bool Flag(Stop end,RecipeStep[] trace)
            {
                if (trace!=_latest || _length<=0 || _length>trace.Length) return false;
                _latest=null;
                int i=trace.Length;
                for (var p=end;p?.Step!=null && i>=_length;p=p.Parent,--i)
                    p.Warnings=Math.Min(10,p.Warnings+1);
                return true;
            }

            internal static double Penalty(Stop? p) => p==null || p.Warnings==0 ? 0 : 9*Math.Log(1+p.Warnings);
        }

        // Per search only. A cold stroke physically failed in a required
        // replay of these exact controls. Changing the suffix cannot fix it.
        // Never infer a bad region from nearby coordinates or a random probe.
        internal sealed class StrokeFailures
        {
            private readonly List<(RecipeStep[] steps,int length)> _blocked=new();
            private int _slot;

            internal bool Contains(RecipeStep[] steps) => FailedLength(steps) != 0;
            internal int FailedLength(RecipeStep[] steps)
            {
                foreach (var row in _blocked)
                    if (SameOperations.SamePrefix(steps,row.steps,row.length)) return row.length;
                return 0;
            }

            internal void Remember(RecipeStep[] steps,int length)
            {
                if (length<=0 || length>steps.Length || steps.Length>256 || Contains(steps)) return;
                if (_blocked.Count<96) _blocked.Add((steps,length));
                else _blocked[_slot++%96]=(steps,length);
            }
        }
    }
}
