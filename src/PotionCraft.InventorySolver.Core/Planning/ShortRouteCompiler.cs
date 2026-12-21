using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Join short or repeated starting paths to an inverse endpoint match. This
// offline pass uses the same replay gate as the general planner.
public static class ShortRouteCompiler
{
    public static void Compile(SearchRequest request, OneStepCapture capture, RecipeRouteLibrary library, int cap, Func<bool> expired)
    {
        if (cap < 1 || !RecipeRouteLibrary.IsFreshPot(request)) return;
        var constraints = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        if (constraints.UnsupportedReason != null || constraints.InitialViolation(request.Snapshot, request.Target, request.RespectOrder) != null) return;
        var world = request.World;
        var origin = world.BasePosition;
        var baseAngle = world.BaseAngle;
        var target = request.Target;
        var stock = request.Snapshot.Inventory.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var prices = new MaterialCostLedger(request.Snapshot);
        var profiles = new Dictionary<string, IngredientPathProfile>(StringComparer.Ordinal);
        foreach (var item in request.Snapshot.Inventory)
        {
            if (!item.IsIngredient || item.Count <= 0 || constraints.Forbidden(item.Id)) continue;
            var def = world.Ingredients.FirstOrDefault(d => d.Id == item.Id);
            if (def != null) profiles[item.Id] = IngredientPathProfile.For(def, item.Count);
        }
        var goal = TargetTierPolicy.GoalTier(constraints.RequiredTier, request.MaxTargetTier);
        var rotation = request.AllowRotationSalts && !constraints.ForbidsSalts ? FinalRotations().OrderBy(s => prices.Price(s.IngredientId) * s.Amount).ToArray() : Array.Empty<RecipeStep>();
        var hits = new OneStepCapture.Hit[96];
        var incumbents = new Dictionary<(int Pieces, string First, string Last), double>();
        Join(origin, Array.Empty<RecipeStep>());
        if (cap < 2) return;
        JoinThroughVortices();
        ReconnectSavedPrefixes();
        var sorted = profiles.Values.OrderBy(p => prices.Price(p.Definition.Id)).ToArray();
        var maxPrefix = constraints.MaxIngredientTypes == 1 ? cap - 1 : 1;
        for (var copies = 1; copies <= maxPrefix; copies++)
        {
            foreach (var profile in sorted)
            {
                if (expired()) return;
                if (copies > profile.Stock) continue;
                foreach (var template in profile.Templates)
                {
                    var position = origin + template.Path.End * copies;
                    if (!world.Map.Contains(position)) continue;
                    var prefix = new RecipeStep[copies];
                    for (var i = 0; i < copies; i++)
                        prefix[i] = Material(profile, template.Grind, origin + template.Path.End * (i + 1), template.Path.Length);
                    Join(position, prefix);
                }
            }
        }

        void Join(Point2 start, RecipeStep[] prefix)
        {
            var prefixMaterials = prefix.Where(s => s.Action == RecipeAction.Ingredient).ToArray();
            var first = prefixMaterials.FirstOrDefault();
            var family = constraints.MaxIngredientTypes == 1 ? first?.IngredientId : null;
            var count = capture.Query(start, hits, family);
            for (var i = 0; i < count; i++)
            {
                if (expired()) return;
                var hit = hits[i];
                if (!profiles.TryGetValue(hit.Id, out var profile) || profile.Stock <= prefixMaterials.Count(s => s.IngredientId == hit.Id)) continue;
                var grind = (float)Math.Round(hit.Grind * 1000) / 1000;
                var path = profile.AtGrind(grind);
                var stop = start + path.End;
                var last = Material(profile, grind, stop, path.Length);
                var key = (prefixMaterials.Length + 1, first?.IngredientId ?? "", last.IngredientId);
                var list = new List<RecipeStep>(prefix.Length + 4);
                list.AddRange(prefix);
                list.Add(last);
                Close(list, stop, key);
                var ray = origin - stop;
                if (Point2.Dot(ray, ray) <= .000001f) continue;
                var amount = Math.Max(0, Math.Min(1, Point2.Dot(target.Position - stop, ray) / Point2.Dot(ray, ray)));
                if (amount <= .000001f) continue;
                var poured = stop + ray * amount;
                list.Add(new RecipeStep("base", "倒基底", 0, "倒基底拉回所示停止点", poured, RecipeAction.Pour, baseAngle,
                    stop.DistanceTo(poured), false));
                Close(list, poured, key);
            }
        }

        void JoinThroughVortices()
        {
            if (!request.AllowVortex || world.Map.Vortexes.Count == 0 || world.Physics.SwampPathDeletion > 0) return;
            var clock = Stopwatch.StartNew();
            var offset = world.Physics.Offset.Rotate(baseAngle);
            var indices = new List<int>();
            foreach (var profile in profiles.Values.OrderBy(p => prices.Price(p.Definition.Id)))
            {
                if (expired() || clock.Elapsed.TotalSeconds > .13) break;
                if (profile.Definition.IsTeleportation) continue;
                var path = profile.Full;
                indices.Clear();
                world.Map.QueryVortexes(path.Bounds.Translate(origin + offset).Expand(world.Physics.Radius), indices);
                foreach (var index in indices.OrderBy(i => world.Map.Vortexes[i].ExitCenter.DistanceTo(target.Position)))
                {
                    var inlet = world.Map.Vortexes[index];
                    var center = inlet.ColliderCenter - origin - offset;
                    var radius = Math.Max(.0001f, inlet.ColliderRadius + world.Physics.Radius - .001f);
                    foreach (var stop in EntryStops(path, center, radius))
                    {
                        if (expired() || clock.Elapsed.TotalSeconds > .13) return;
                        var stopAt = origin + path.Prefix(stop).End;
                        var required = Math.Min(1, (float)Math.Ceiling(profile.GrindAtArc(stop) * 1000) / 1000);
                        foreach (var grind in new[] { required, (float)Math.Round((required + 1) * 500) / 1000, 1f }.Distinct())
                        {
                            var prepared = profile.AtGrind(grind);
                            if (prepared.Length < stop - .0001f) continue;
                            var tail = prepared.TailRelative(stop);
                            var list = new List<RecipeStep>(3)
                            {
                                new RecipeStep(profile.Definition.Id, profile.Definition.Name, grind, "准确研磨后下锅，搅拌到漩涡入口处停手",
                                    stopAt, RecipeAction.Ingredient, baseAngle, stop, false, expectedRemainingPathLength: tail.Length),
                                new RecipeStep("vortex:" + inlet.Id, "完整漩涡跃迁", 0, "持续加热直至传送完成，等待冷却后继续",
                                    inlet.ExitCenter, RecipeAction.Vortex, baseAngle, targetHeat: .45f, expectedRemainingPathLength: tail.Length)
                            };
                            Close(list, inlet.ExitCenter, (1, profile.Definition.Id, ""));
                            var start = inlet.ExitCenter;
                            if (tail.Length > .0001f)
                            {
                                start += tail.End;
                                list.Add(new RecipeStep("", "搅拌已有余路", 0, "冷锅搅到底，保留当前位置",
                                    start, RecipeAction.Stir, baseAngle, tail.Length, expectedRemainingPathLength: 0));
                                Close(list, start, (1, profile.Definition.Id, ""));
                            }
                            Join(start, list.ToArray());
                        }
                    }
                }
            }
        }

        IEnumerable<float> EntryStops(Polyline path, Point2 center, float radius)
        {
            var first = -1f;
            var final = -1f;
            var best = 0f;
            var distance = float.PositiveInfinity;
            for (var i = 1; i < path.Points.Count; i++)
            {
                var from = path.Points[i - 1] - center;
                var delta = path.Points[i] - path.Points[i - 1];
                var square = Point2.Dot(delta, delta);
                if (square <= .00000001f) continue;
                var along = -Point2.Dot(from, delta) / square;
                var closest = from + delta * along;
                var discriminant = radius * radius - Point2.Dot(closest, closest);
                if (discriminant < 0) continue;
                var reach = (float)Math.Sqrt(discriminant / square);
                var lo = Math.Max(0, along - reach);
                var hi = Math.Min(1, along + reach);
                if (hi < lo) continue;
                var start = path.ArcAt(i - 1);
                var length = path.ArcAt(i) - start;
                var entry = start + lo * length;
                if (first >= 0 && entry > final + .0001f)
                {
                    yield return first + Math.Min(.001f, (final - first) * .5f);
                    yield return best;
                    first = -1;
                    distance = float.PositiveInfinity;
                }
                if (first < 0) first = entry;
                final = start + hi * length;
                var t = Math.Clamp(along, lo, hi);
                var near = (from + delta * t).Length;
                if (near < distance) { distance = near; best = start + t * length; }
            }
            if (first >= 0)
            {
                yield return first + Math.Min(.001f, (final - first) * .5f);
                yield return best;
            }
        }

        void ReconnectSavedPrefixes()
        {
            var lookup = Stopwatch.StartNew();
            var saved = library.Find(request, cap, () => expired() || lookup.Elapsed.TotalSeconds >= .09);
            foreach (var candidate in saved.Where(c => c.Plan.PredictedTier == goal).OrderBy(c => c.Plan.MaterialCost!.Added))
            {
                if (expired()) return;
                var additions = candidate.Plan.Steps.TakeWhile(s => s.Action == RecipeAction.Ingredient && s.StirToEnd && !s.QueueOnly).ToArray();
                if (additions.Length != candidate.Plan.IngredientCount || additions.Length < 2) continue;
                var unchanged = additions.Take(additions.Length - 1).ToArray();
                Reconnect(unchanged);
                foreach (var removed in Enumerable.Range(0, unchanged.Length).OrderByDescending(i => prices.Price(unchanged[i].IngredientId)).Take(3))
                    Reconnect(unchanged.Where((_, i) => i != removed));
            }
        }

        void Reconnect(IEnumerable<RecipeStep> original)
        {
            if (expired()) return;
            var prefix = new List<RecipeStep>();
            var position = origin;
            foreach (var step in original)
            {
                if (!profiles.TryGetValue(step.IngredientId, out var profile)) return;
                var path = profile.AtGrind(step.GrindFraction);
                position += path.End;
                if (!world.Map.Contains(position)) return;
                prefix.Add(Material(profile, step.GrindFraction, position, path.Length));
            }
            Join(position, prefix.ToArray());
        }

        bool Close(List<RecipeStep> steps, Point2 position, (int Pieces, string First, string Last) key)
        {
            if (position.DistanceTo(target.Position) > request.ContactRadius + world.Physics.Offset.Length) return false;
            if (TryAngle(steps, position, baseAngle, key)) return true;
            foreach (var salt in rotation)
            {
                steps.Add(new RecipeStep(salt.IngredientId, salt.Name, 0, "加入所示数量的旋转盐并等待对齐", position,
                    RecipeAction.Salt, salt.ExpectedAngle, amount: salt.Amount));
                var success = TryAngle(steps, position, salt.ExpectedAngle, key);
                steps.RemoveAt(steps.Count - 1);
                if (success) return true;
            }
            return false;
        }

        bool TryAngle(List<RecipeStep> steps, Point2 position, float angle, (int Pieces, string First, string Last) key)
        {
            if ((position + world.Physics.Offset.Rotate(angle)).DistanceTo(target.Position) > request.ContactRadius) return false;
            var difference = Math.Abs(TierRules.DeltaAngle(angle, target.Rotation));
            var distance = position.DistanceTo(target.Position);
            if (world.Tiers.Tier(distance, difference, float.PositiveInfinity) != goal) return false;
            var cost = prices.Estimate(steps);
            if (incumbents.TryGetValue(key, out var bound) && cost.Added >= bound) return true;
            steps.Add(new RecipeStep("effect:" + target.EffectId, "收集 " + PlanSummary.Grade(goal) + " 级", 0,
                "确认原版等级后拉风箱收集", position, RecipeAction.Collect, angle));
            var plan = new RecipePlan(request.Snapshot.Sequence, target.Id, steps, "", goal, goalTier: goal,
                mandatoryTier: constraints.MandatoryTier, materialCost: cost, optimization: request.Optimization);
            var success = library.Remember(request, new SearchCandidate(plan, position, angle, world.Tiers.RawPower(distance, difference)));
            steps.RemoveAt(steps.Count - 1);
            if (success) incumbents[key] = cost.Added;
            return success;
        }

        IEnumerable<RecipeStep> FinalRotations()
        {
            var salts = world.Salts;
            foreach (var (id, degrees) in new[] { (salts.SunId, salts.SunDeltaDegrees), (salts.MoonId, salts.MoonDeltaDegrees) })
            {
                if (Math.Abs(degrees) <= .000001f || !stock.TryGetValue(id, out var salt) || salt.Count <= 0) continue;
                var desired = ((target.Rotation - baseAngle) % 360 + 360) % 360;
                if (degrees < 0) desired -= 360;
                var grains = (int)Math.Round(desired / degrees);
                if (grains > 0 && grains <= salt.Count)
                    yield return new RecipeStep(id, salt.Name, 0, "", null, RecipeAction.Salt, baseAngle + grains * degrees, amount: grains);
            }
        }

        RecipeStep Material(IngredientPathProfile material, float grind, Point2 stop, float length) =>
            new RecipeStep(material.Definition.Id, material.Definition.Name, grind,
                material.Definition.IsTeleportation ? "加入材料，搅拌并等待传送完成" : "加入材料，冷锅搅到路径终点",
                stop, RecipeAction.Ingredient, baseAngle, length, isTeleportation: material.Definition.IsTeleportation);
    }
}
