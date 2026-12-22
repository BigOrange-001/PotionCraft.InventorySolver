using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class RecipeRouteLibrary
{
    // Read only the requested bucket. No fresh-pot gate or stored-tier equality:
    // these are geometric proposals, never accepted without a live forward replay.
    internal IEnumerable<RecipeStep[]> CompoundTemplates(SearchRequest request, EffectGoal goal,
        int limit, Func<bool> expired)
    {
        Route[] routes;
        lock (_sync)
        {
            if (!_targets.TryGetValue((request.Snapshot.BaseId, goal.Target.EffectId), out var bucket)) yield break;
            routes = bucket.Routes.ToArray();
        }
        var world = request.World;
        var materials = world.Ingredients.ToDictionary(d => d.Id);
        var inventory = request.Snapshot.Inventory.ToDictionary(i => i.Id);
        var rules = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        var collect = new RecipeStep("effect:" + goal.Target.EffectId, goal.Target.Name, 0, "", goal.Target.Position,
            RecipeAction.Collect, goal.Target.Rotation, amount: goal.Tier);
        var signatures = new HashSet<string>();
        var tested = 0;
        foreach (var route in routes.OrderBy(r => r.Cost))
        {
            if (expired() || tested >= limit) yield break;
            if (route.Tier < goal.Tier || route.Start.DistanceTo(world.BasePosition) > 0.01f ||
                Math.Abs(TierRules.DeltaAngle(route.Angle, world.BaseAngle)) > .01f ||
                route.UsesSalt && (!request.AllowRotationSalts || rules.ForbidsSalts) ||
                route.UsesVortex && !request.AllowVortex) continue;
            var prefix = new List<RecipeStep>();
            var position = route.Start;
            var angle = route.Angle;
            var remaining = 0f;
            foreach (var stored in route.Steps)
            {
                if (stored.Action == RecipeAction.Collect) break;
                if (stored.Action == RecipeAction.Ingredient &&
                    (!inventory.TryGetValue(stored.IngredientId, out var stock) || stock.Count <= 0 || rules.Forbidden(stored.IngredientId))) break;
                // Use the active language for both full templates and mid-stroke cuts.
                var step = Localize(stored, inventory);
                var end = step.ExpectedPosition ?? position;
                if (goal.Tier < 3 && remaining < 0.0001f && !step.QueueOnly && !step.IsTeleportation &&
                    (step.Action == RecipeAction.Ingredient || step.Action == RecipeAction.Pour))
                {
                    IngredientPathProfile? profile = null;
                    if (step.Action == RecipeAction.Ingredient)
                    {
                        if (!materials.TryGetValue(step.IngredientId, out var def)) break;
                        profile = IngredientPathProfile.For(def, 1);
                    }
                    var path = profile?.AtGrind(step.GrindFraction);
                    var length = path?.Length ?? position.DistanceTo(end);
                    if (path != null && !step.StirToEnd && step.TravelDistance > 0)
                        length = Math.Min(length, step.TravelDistance);
                    if (length > 0.001f && position.DistanceTo(goal.Target.Position) <= length + goal.Radius + world.Physics.Offset.Length)
                    {
                        Point2 At(float arc) => position + (path == null ? (end - position) * (arc / length) : path.AtDistance(arc));
                        int Grade(float arc)
                        {
                            var pos = At(arc);
                            var rotation = angle + (path == null ? TierRules.DeltaAngle(angle, step.ExpectedAngle) * arc / length : 0);
                            if ((pos + world.Physics.Offset.Rotate(rotation)).DistanceTo(goal.Target.Position) > goal.Radius - .012f) return 0;
                            return world.Tiers.Tier(pos.DistanceTo(goal.Target.Position),
                                Math.Abs(TierRules.DeltaAngle(rotation, goal.Target.Rotation)), float.PositiveInfinity);
                        }
                        // Locate the first crossing on the actual curved path, then leave a small
                        // interior margin. Try an exact grind first so the next leg has no tail.
                        var spacing = goal.Tier == 1 ? .08f : .025f;
                        for (var arc = Math.Max(0, position.DistanceTo(goal.Target.Position) - goal.Radius - world.Physics.Offset.Length - spacing);
                             arc < length + spacing; arc += spacing)
                        {
                            var high = Math.Min(length, arc);
                            if (Grade(high) != goal.Tier) continue;
                            var low = Math.Max(0, high - spacing);
                            for (var j = 0; j < 10; j++)
                            {
                                var mid = (low + high) / 2;
                                if (Grade(mid) == goal.Tier) high = mid; else low = mid;
                            }
                            var stop = Math.Min(length, high + (goal.Tier == 1 ? .035f : .012f));
                            if (Grade(stop) != goal.Tier) stop = high;
                            if (stop < .001f) break;
                            var cut = At(stop);
                            var key = string.Join("|", prefix.Select(s => s.IngredientId + "/" + s.GrindFraction + "/" + s.TravelDistance))
                                + "|" + step.IngredientId + "/" + stop;
                            if (!signatures.Add(key)) break;
                            tested++;
                            if (profile != null)
                            {
                                var grind = profile.GrindAtArc(stop);
                                if (Math.Abs(profile.AtGrind(grind).Length - stop) < .008f)
                                    yield return prefix.Append(new RecipeStep(step.IngredientId, step.Name, grind,
                                        "磨到位后加入，冷锅搅拌到底", cut, RecipeAction.Ingredient, angle, stop)).Append(collect).ToArray();
                            }
                            yield return prefix.Append(new RecipeStep(step.IngredientId, step.Name, step.GrindFraction,
                                profile == null ? "倒基底液至指定坐标停手" : "冷锅搅拌至指定坐标停手，保留余路",
                                cut, step.Action, angle, stop, false)).Append(collect).ToArray();
                            break;
                        }
                    }
                }
                prefix.Add(step);
                position = end; angle = step.ExpectedAngle; remaining = step.ExpectedRemainingPathLength ?? 0;
                if (tested >= limit || expired()) yield break;
            }
            if (route.Tier == goal.Tier && prefix.Count == route.Steps.Length - 1 &&
                EnoughStock(route.Steps, inventory, rules))
            {
                tested++;
                yield return prefix.Append(collect).ToArray();
            }
        }
    }
}
