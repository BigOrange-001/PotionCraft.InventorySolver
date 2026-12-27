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
        // A collection is a constraint along the path. The unstarted back of
        // a batch can sometimes be bought later. Only construct a *different*
        // prefix with the purchases removed. Prices on the original history
        // (including its hard gold limit) never receive a speculative rebate.
        internal static RecipeStep[]? HoldBack(Stop end, out double released)
        {
            released=0;
            if (end.Tail is not { Length: > .01f } left) return null;
            float available=left.Length;
            var last=end;
            int after=0;
            while (last.Parent is {} before && last.Step is {} action)
            {
                if (action.Action==RecipeAction.Ingredient) break;
                if (before.Tail==null || last.Tail==null || last.Angle!=before.Angle) return null;
                if (action.Action==RecipeAction.Stir)
                {
                    if (action.StirToEnd || action.AdaptiveStir) return null;
                }
                else if (action.Action is not (RecipeAction.Pour or RecipeAction.Collect or
                    RecipeAction.Vortex or RecipeAction.VortexArc) ||
                    Math.Abs(last.Tail.Length-before.Tail.Length)>.0002f) return null;
                ++after;
                last=before;
            }
            var cut=last;
            while (cut.Step is { Action:RecipeAction.Ingredient, QueueOnly:true, IsTeleportation:false }
                && cut.Parent is {} parent && cut.Tail!=null)
            {
                float bought=cut.Tail.Length-(parent.Tail?.Length ?? 0);
                // Leave a little room at a partially stirred boundary. An
                // earlier stir-to-end is never shortened by this operation.
                if (bought<.0001f || available-bought<.002f) break;
                available-=bought;
                cut=parent;
            }
            if (cut==last) return null;
            released=last.Cost-cut.Cost;
            var input=cut.Steps();
            var shortened=new RecipeStep[input.Length+after];
            Array.Copy(input,shortened,input.Length);
            for (int n=shortened.Length-1;n>=input.Length;--n)
            {
                shortened[n]=end.Step!;
                end=end.Parent!;
            }
            return shortened;
        }

        // Reconstruct stock, turn, health and the new residual curve by
        // replaying from the initial pot. Neither a tip nor a length is a
        // substitute for the actual queue shape.
        private Stop? Uncommitted(Stop end, SearchRequest query, int tier, BrewingSimulator sim)
        {
            if (HoldBack(end,out double saved) is not {} steps) return null;
            var plan=new RecipePlan(query.Snapshot.Sequence,query.Target.Id,steps,"",tier);
            var trace=new List<RecipeStep>(steps.Length);
            var states=new (float health,Polyline? tail)[steps.Length];
            var check=RecipeReplay.RunObserved(query,plan,simulator:sim,trace:trace,correctFinalPour:false,
                observe:(k,_,_,hp,_)=>states[k].health=hp,observeTail:(k,_,_,_,curve)=>states[k].tail=curve);
            if (!check.Success || check.MinimumHealth<=_reserve ||
                check.Position.DistanceTo(end.At)>.002f ||
                Math.Abs(TierRules.DeltaAngle(end.Angle,check.Angle))>.001f) return null;
            var revised=FromReplay(trace.ToArray(),states);
            return revised!=null && Math.Abs(revised.Cost+saved-end.Cost)<.001 ? revised : null;
        }

        // The cheapest paid-to-date path can have no usable motion left.
        // Reserve places for qualitatively different residual geometry.
        // Only collect comparable quotes within each class, then round-robin
        // between classes. Complete pot submissions retain their exact cost.
        internal static int GeometryClass(Stop s)
        {
            if (s.Tail is not { Length: > .1f } q) return 0;
            if (q.Length<4) return 1;
            if (q.End.Length<q.Length*.36f) return 2;
            return q.Length<12 ? 3 : q.Length<28 ? 4 : 5;
        }

        private static IEnumerable<Stop> ScreenOrder(List<Stop> layer)
        {
            var cheapest=layer.OrderBy(p=>p.Cost).ToArray();
            return layer.Take(1).Concat(cheapest.Take(1))
                .Concat(layer.GroupBy(GeometryClass).Select(g=>g.First()))
                .Concat(cheapest).Distinct();
        }
    }
}
