using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Keep both ends of an expensive stretch fixed. Solve the two
        // continuous grind controls jointly, then test the whole bottle.
        // Equal displacement need not mean equal wall or swamp contact.
        internal void Refit(RecipePlan winner, Func<RecipeStep[],bool> submit, Func<bool> expired,
            SearchDiagnostics stats)
        {
            if (winner.SaltGrains != 0 || winner.MaterialCost?.Complete != true || _stock.Length == 0) return;
            var steps = winner.Steps.ToArray();
            var axis = new Point2(1,0);
            var ledger = new MaterialCostLedger(_request.Snapshot);
            var tracks = _stock.ToDictionary(m => m, m => PourRayTrack.Build(m.Profile,axis));
            var pairs = (from a in _stock from b in _stock
                orderby a.Item.BasePrice + b.Item.BasePrice select (a,b)).ToArray();
            var windows = new List<(int Start,int Length,double Price)>();
            for (int start = 0; start < steps.Length; start++)
            {
                if (start > 0 && steps[start-1].ExpectedRemainingPathLength is not <= .0001f) continue;
                double price = 0;
                for (int end = start; end < steps.Length && end < start+3; end++)
                {
                    var s = steps[end];
                    if (s.Action != RecipeAction.Ingredient || s.QueueOnly || !s.StirToEnd || !s.ExpectedPosition.HasValue) break;
                    price += ledger.Price(s.IngredientId);
                    if (price > _stock[0].Item.BasePrice * 2 + .0001 && winner.IngredientCount + 1 - (end-start) <= _options.MaxIngredients)
                        windows.Add((start,end-start+1,price));
                }
            }
            // Apply disjoint edits from right to left, so a change of
            // ingredient count cannot invalidate the remaining indices.
            int right = steps.Length;
            int count = winner.IngredientCount;
            foreach (var (start,length,price) in windows.OrderByDescending(w => w.Start).ThenByDescending(w => w.Price))
            {
                if (expired()) break;
                if (start+length > right || count+2-length > _options.MaxIngredients) continue;
                var before = start == 0 ? _request.Snapshot.Brew!.Position : steps[start-1].ExpectedPosition;
                if (!before.HasValue) continue;
                var need = steps[start+length-1].ExpectedPosition!.Value - before.Value;
                foreach (var (a,b) in pairs)
                {
                    if (expired() || a.Item.BasePrice + b.Item.BasePrice >= price - .0001) break;
                    if (!tracks[a].Overlaps(tracks[b],need.X,need.Y,.0001f)) continue;
                    bool accepted = false;
                    bool Try(float x,float y)
                    {
                        if (expired()) return true;
                        RecipeStep Buy(Material item,float arc) => new(item.Item.Id,item.Item.Name,
                            item.Profile.GrindAtArc(arc),"冷锅搅到底",null,isTeleportation:item.Profile.Definition.IsTeleportation);
                        var proposal = steps.Take(start).Concat(new[] { Buy(a,x), Buy(b,y) })
                            .Concat(steps.Skip(start+length)).ToArray();
                        var trace = new List<RecipeStep>();
                        stats.RefitTrials++;
                        var plan = new RecipePlan(winner.SnapshotSequence,winner.TargetId,proposal,"",winner.PredictedTier);
                        if (!RecipeReplay.Run(_request,plan,trace:trace,correctFinalPour:false).Success) return false;
                        var changed = trace.ToArray();
                        if (!submit(changed)) return false;
                        steps = changed;
                        count += 2-length;
                        stats.RefitWins++;
                        right = start;
                        accepted = true;
                        return true;
                    }
                    tracks[a].VisitPoint(tracks[b],need,axis,Try);
                    if (accepted) break;
                }
            }
        }
    }
}
