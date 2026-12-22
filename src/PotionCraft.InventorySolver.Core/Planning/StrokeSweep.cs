using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal static class StrokeSweep
{
    private sealed class Stroke
    {
        internal readonly InventoryEntry Item;
        internal readonly IngredientPathProfile Profile;
        internal readonly float Reach;
        internal readonly float Forward, Left, Right;
        internal Stroke(InventoryEntry item, IngredientPathProfile profile, Point2 axis)
        {
            Item = item;
            Profile = profile;
            // Every linear projection is bounded by the vertices. Include
            // the exact unground endpoint of the first usable segment.
            var path = profile.Full;
            var min = path.Length * profile.Definition.UngroundFraction;
            var start = path.AtDistance(min);
            Reach = start.Length;
            Forward = Point2.Dot(start, axis);
            Left = Right = Point2.Cross(start, axis);
            for (int i = path.Points.Count - 1; i >= 0 && path.ArcAt(i) >= min; i--)
            {
                var p = path.Points[i];
                Reach = Math.Max(Reach, p.Length);
                Forward = Math.Max(Forward, Point2.Dot(p, axis));
                var side = Point2.Cross(p, axis);
                Left = Math.Min(Left, side);
                Right = Math.Max(Right, side);
            }
        }
        internal RecipeStep Step(float grind) => new(Item.Id, Item.Name, grind, "冷锅搅到底", null);
    }

    // With the bottle upright, a final pour can land at any point between
    // home and the end of the chain. Slide one grind on its actual curve,
    // optionally translating the entire next stroke, to intersect that ray.
    // This is only a proposal generator. Accept replays every action.
    internal static int Find(SearchRequest request, EffectGoal goal, SearchOptions limits,
        BrewingSimulator simulator, Func<bool> expired, Func<RecipeStep[], Point2, Point2, bool> accept,
        int hitLimit = 8, int maxDepth = 5, bool canTurnAtEnd = false)
    {
        var brew = request.Snapshot.Brew!;
        var world = request.World;
        var home = world.BasePosition;
        var target = goal.Target.Position;
        var direction = target - home;
        if (limits.MaxIngredients < 1 || direction.Length < .001f ||
            Math.Abs(TierRules.DeltaAngle(brew.Angle, world.BaseAngle)) > .0001f) return 0;
        var radius = CompoundPlanner.AimRadius(world, goal, canTurnAtEnd ? goal.Target.Rotation : brew.Angle, out var outer);
        if (radius < .0001f) return 0;
        var rules = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        var axis = direction / direction.Length;
        var stock = request.Snapshot.Inventory.Where(i => i.IsIngredient && i.Count > 0 && !rules.Forbidden(i.Id))
            .ToDictionary(i => i.Id);
        var materials = world.Ingredients.Where(d => !d.IsTeleportation && stock.ContainsKey(d.Id) &&
                (limits.IngredientFamily == null || limits.IngredientFamily == d.Id))
            .OrderBy(d => stock[d.Id].BasePrice).Take(24)
            .Select(d => new Stroke(stock[d.Id], IngredientPathProfile.For(d, stock[d.Id].Count), axis)).ToArray();
        if (materials.Length == 0) return 0;
        var normal = new Point2(-axis.Y, axis.X);
        var offsets = goal.Tier == 3 ? new[] { 0f } : new[] { -radius * .6f, radius * .6f, 0f, radius, -radius };
        var layer = new List<(Point2 At, float Health, RecipeStep[] Steps, double Cost)>
            { (brew.Position, brew.Health, Array.Empty<RecipeStep>(), 0) };
        var offers = new List<(double Cost, int Parent, Stroke A, float Grind, Stroke? B, bool Reverse, Point2 End, Point2 Stop)>();
        int examined = 0;
        int depth = Math.Min(maxDepth, limits.MaxIngredients);
        var canTranslate = world.Physics.SwampPathDeletion == 0 || !world.Map.Zones.Any(z => z.Kind == ZoneKind.Swamp);
        var estimate = materials.Min(m => m.Item.BasePrice / Math.Max(.01f, m.Reach));
        double ceiling = limits.GoldLimit;
        for (int k = 0; k < depth && layer.Count != 0; k++)
        {
            var moves = new List<(int Parent, Stroke Material, double Score)>();
            for (int j = 0; j < layer.Count; j++)
            {
                var node = layer[j];
                foreach (var a in materials)
                {
                    if (expired()) return examined;
                    var cost = node.Cost + a.Item.BasePrice;
                    if (cost > ceiling) break;
                    var end = node.At + a.Profile.Full.End;
                    if (k + 1 < depth)
                        moves.Add((j, a, cost + estimate * 1.25 * end.DistanceTo(target)));
                    TryFinish(null, cost);
                    if (k + 2 <= depth)
                        foreach (var b in materials)
                        {
                            if (cost + b.Item.BasePrice > ceiling) break;
                            TryFinish(b, cost + b.Item.BasePrice);
                        }

                    void TryFinish(Stroke? b, double price)
                    {
                        var start = node.At + (b?.Profile.Full.End ?? default);
                        var delta = target - start;
                        // Offset rays diverge beyond the effect. Bound their
                        // width at the farthest possible end of this stroke.
                        var forward = Point2.Dot(delta, axis);
                        if (forward > a.Forward + .002f) return;
                        var side = Point2.Cross(delta, axis);
                        var slack = goal.Tier == 3 ? .0001f :
                            radius * (1 + (a.Forward - forward) / direction.Length) + .0001f;
                        if (side < a.Left - slack || side > a.Right + slack) return;
                        examined++;
                        var path = a.Profile.Full;
                        var min = path.Length * a.Profile.Definition.UngroundFraction;
                        foreach (var offset in offsets)
                        {
                            var aim = target + normal * offset;
                            var ray = aim - home;
                            var previous = Point2.Cross(start + path.End - home, ray);
                            for (int i = path.Points.Count - 1; i > 0 && path.ArcAt(i) >= min; i--)
                            {
                                var cross = Point2.Cross(start + path.Points[i - 1] - home, ray);
                                var prior = previous;
                                previous = cross;
                                if (cross * prior > 0 || Math.Abs(cross - prior) < 1e-8f) continue;
                                var arc = path.ArcAt(i) + (path.ArcAt(i - 1) - path.ArcAt(i)) * (prior / (prior - cross));
                                if (arc < min) continue;
                                var grind = a.Profile.GrindAtArc(arc);
                                var finish = start + a.Profile.EndAtGrind(grind);
                                var distance = (finish - home).Length - ray.Length;
                                if (offset == 0 && goal.Tier < 3) distance -= radius;
                                if (offset != 0 && Math.Abs(offset) < radius)
                                    distance -= .7f * outer;
                                if (distance < -.001f) continue;
                                var at = finish - (finish - home) * (Math.Max(0, distance) / Math.Max(.001f, (finish - home).Length));
                                // Swapping the two strokes preserves their sum but
                                // changes wall contacts and the available suffix.
                                if (b != null) offers.Add((price, j, a, grind, b, true, finish, at));
                                offers.Add((price, j, a, grind, b, false, finish, at));
                                break;
                            }
                        }
                    }
                }
            }
            int hits = 0;
            double best = double.PositiveInfinity;
            var sorted = offers.OrderBy(x => request.Optimization == OptimizationMode.CountFirst
                ? (x.B == null ? 1 : 2) : x.Cost).ThenBy(x => x.Cost);
            foreach (var offer in sorted.Take(48))
            {
                if (expired()) return examined;
                var prefix = layer[offer.Parent].Steps;
                bool Available(Stroke m, int need) => m.Item.Count >= k + need ||
                    m.Item.Count >= need + prefix.Count(s => s.IngredientId == m.Item.Id);
                if (!Available(offer.A, offer.B == offer.A ? 2 : 1) ||
                    offer.B != null && !Available(offer.B, 1)) continue;
                var steps = new RecipeStep[k + (offer.B == null ? 1 : 2)];
                prefix.CopyTo(steps, 0);
                steps[offer.Reverse ? k + 1 : k] = offer.A.Step(offer.Grind);
                if (offer.B != null) steps[offer.Reverse ? k : k + 1] = offer.B.Step(1);
                if (!accept(steps, offer.End, offer.Stop)) continue;
                best = Math.Min(best, offer.Cost);
                if (++hits >= hitLimit) break;
            }
            if (k + 2 >= depth) break;
            if (hits > 0)
            {
                if (request.Optimization == OptimizationMode.CountFirst || hitLimit == 1) break;
                // Another cheap stroke may avoid an expensive two-item
                // finish. Only end this sweep when it cannot beat the price.
                ceiling = best - .000001;
                if ((k + 2) * materials[0].Item.BasePrice > ceiling) break;
            }
            // If every intersection failed replay, a wall may be
            // blocking the cheap prefixes. Start checking the next
            // strokes before they can crowd out reachable detours.
            if (hits == 0 && offers.Count > 0) canTranslate = false;
            offers.Clear();
            var next = new List<(Point2 At, float Health, RecipeStep[] Steps, double Cost)>();
            foreach (var move in moves.OrderBy(m => m.Score))
            {
                if (expired()) return examined;
                var parent = layer[move.Parent];
                var m = move.Material;
                if (parent.Cost + m.Item.BasePrice + materials[0].Item.BasePrice > ceiling) continue;
                if (m.Item.Count <= k && parent.Steps.Count(s => s.IngredientId == m.Item.Id) >= m.Item.Count) continue;
                // On dry ground, collisions can invalidate a chain but do
                // not translate surviving strokes. Defer those checks to
                // the complete replay. Swamps can erase path as we stir.
                var at = parent.At + m.Profile.Full.End;
                var hp = parent.Health;
                if (!canTranslate)
                {
                    var stir = RecipeReplay.Stir(world.Physics, simulator, parent.At, m.Profile.Full, brew.Angle, hp, null);
                    if (!stir.Success) continue;
                    at = stir.EndPosition;
                    hp = stir.Health;
                }
                next.Add((at, hp, parent.Steps.Append(m.Step(1)).ToArray(), parent.Cost + m.Item.BasePrice));
                if (next.Count >= 24) break;
            }
            layer = next;
        }
        return examined;
    }
}
