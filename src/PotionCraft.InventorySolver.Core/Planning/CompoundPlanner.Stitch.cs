using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // A(x) and B(y) are the two free grinds. Keep an arbitrary block
        // between them, deleting or replacing some of its ingredients.
        // A radial pull after A scales its displacement and the offset of
        // the start. The whole block translates by the same vector.
        private void Stitch(RecipeStep[] steps, Stop root, Window window, LegSearch local,
            Dictionary<Material, PourRayTrack> tracks, (Material a, Material b)[] pairs,
            Dictionary<string, Material> byId, int round, Func<bool> stop)
        {
            var end = steps[window.End].ExpectedPosition!.Value;
            var axis = new Point2(1, 0);
            var original = new List<(Material m, float grind)>();
            for (int i = window.Start; i <= window.End; i++)
                if (steps[i].Action == RecipeAction.Ingredient)
                {
                    if (!byId.TryGetValue(steps[i].IngredientId, out var m)) return;
                    original.Add((m, steps[i].GrindFraction));
                }
            var best = window.Price;
            var start = root.At - _home;
            var delta = end - root.At;
            // Try a single deletion, an exchange, and chains built from
            // cheap strides. Cost is an ordering rule, never a wall test.
            var bodies = new List<(Material m, float grind)[]>();
            if (original.Count >= 4)
            {
                var body = original.Skip(1).Take(original.Count - 2).ToArray();
                double most = body.Max(x => x.m.Item.BasePrice);
                int remove = round % 2 == 0 ? Array.FindIndex(body, t => t.m.Item.BasePrice == most)
                    : round % body.Length;
                bodies.Add(body.Where((_, i) => i != remove).ToArray());
                bodies.Add(body);
                if (body.Length > 1) bodies.Add(body.Reverse().ToArray());
            }
            double merit(Material m)
            {
                var reach = m.Profile.Full.End;
                return m.Item.BasePrice + 2.2 * (delta - reach).Length;
            }
            foreach (var item in _ordinary.Where(m => m.Item.BasePrice + 2 * _stock[0].Item.BasePrice < window.Price)
                .OrderBy(merit).Take(8))
            {
                bodies.Add(new[] { (item, 1f) });
                var residual = delta - item.Profile.Full.End;
                if (residual.Length < 8) continue;
                var other = _ordinary.OrderBy(m => m.Item.BasePrice + 2.5 * (residual - m.Profile.Full.End).Length).First();
                bodies.Add(new[] { (item, 1f), (other, 1f) });
            }
            foreach (var body in bodies)
            {
                if (stop()) return;
                double fixedCost = body.Sum(x => x.m.Item.BasePrice);
                if (fixedCost + 2 * _stock[0].Item.BasePrice >= best - .0001) continue;
                var offset = default(Point2);
                foreach (var part in body) offset += part.m.Profile.EndAtGrind(part.grind);
                var need = end - _home - offset;
                float scale = Math.Max(.05f, 1 - ((round % 5) + 1) * .68f / Math.Max(start.Length, 1));
                int probes = 0;
                foreach (var (a, b) in pairs)
                {
                    double total = fixedCost + a.Item.BasePrice + b.Item.BasePrice;
                    if (total >= best - .0001 || ++probes > 360 || stop()) break;
                    if ((need - start).Length > a.Reach + b.Reach + (1 - scale) * start.Length + .001f) continue;
                    bool Probe(float f)
                    {
                        var gap = need - start * f;
                        if (gap.Length > f * a.Reach + b.Reach + .001f) return false;
                        return tracks[b].VisitPoint(tracks[a], gap, new Point2(f, 0), (y, x) =>
                        {
                            if (stop()) return true;
                            window.Trials++;
                            var edit = local.Translate(root, a, x, f, body, b, y);
                            if (edit == null || edit.At.DistanceTo(end) > .003f) return false;
                            best = total;
                            window.Edits.Add(edit);
                            return true;
                        });
                    }
                    if (Probe(1) || Probe(scale)) break;
                }
            }
        }

        private sealed partial class LegSearch
        {
            internal Stop? Translate(Stop root, Material a, float x, float f,
                (Material m, float grind)[] block, Material b, float y)
            {
                var p = Travel(root, a, a.Profile.GrindAtArc(x));
                if (p != null && f < 1) p = Pour(p, _home + (p.At - _home) * f);
                foreach (var part in block)
                {
                    if (p == null || !p.Available(part.m)) return null;
                    p = Travel(p, part.m, part.grind);
                }
                return p == null || !p.Available(b) ? null : Travel(p, b, b.Profile.GrindAtArc(y));
            }
        }
    }
}
