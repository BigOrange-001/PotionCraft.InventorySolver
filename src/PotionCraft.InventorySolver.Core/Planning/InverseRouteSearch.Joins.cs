using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class InverseRouteSearch
{
    // The inverse of the last ingredient swept back along the entire pour ray.
    // Split at lateral extrema so a hook can have several valid roots.
    private sealed class RayIndex
    {
        private readonly Polyline _path;
        private readonly Point2 _axis;
        private readonly float[] _side;
        private readonly List<(int First, int Last)> _runs = new();
        public readonly float MaxForward;

        public RayIndex(Polyline path, Point2 axis)
        {
            _path = path;
            _axis = axis;
            _side = new float[path.Points.Count];
            var start = 0;
            var sign = 0;
            for (var i = 0; i < _side.Length; i++)
            {
                _side[i] = Point2.Cross(axis, path.Points[i]);
                MaxForward = Math.Max(MaxForward, Point2.Dot(axis, path.Points[i]));
                if (i == 0) continue;
                var slope = Math.Sign(_side[i] - _side[i - 1]);
                if (slope == 0) continue;
                if (sign != 0 && sign != slope)
                {
                    _runs.Add((start, i - 1));
                    start = i - 1;
                }
                sign = slope;
            }
            if (_side.Length > 1) _runs.Add((start, _side.Length - 1));
        }

        public int Roots(Point2 start, float distance, float minArc, Span<float> arcs)
        {
            var need = distance - Point2.Dot(_axis, start);
            if (MaxForward < need - .055f) return 0;
            var side = -Point2.Cross(_axis, start);
            var count = 0;
            foreach (var (first, last) in _runs)
            {
                if (count == arcs.Length) break;
                var lo = first;
                var hi = last;
                if (_path.ArcAt(hi) < minArc || side < Math.Min(_side[lo], _side[hi]) - .055f ||
                    side > Math.Max(_side[lo], _side[hi]) + .055f) continue;
                var ascending = _side[hi] >= _side[lo];
                while (hi - lo > 1)
                {
                    var mid = (lo + hi) / 2;
                    if ((_side[mid] < side) == ascending) lo = mid; else hi = mid;
                }
                var slope = _side[hi] - _side[lo];
                var t = Math.Abs(slope) < .000001f ? 1 : Math.Clamp((side - _side[lo]) / slope, 0, 1);
                var arc = Math.Max(minArc, _path.ArcAt(lo) + t * (_path.ArcAt(hi) - _path.ArcAt(lo)));
                if (Math.Abs(_side[last] - _side[first]) < .0001f) arc = _path.ArcAt(last);
                var p = _path.AtDistance(arc);
                if (Point2.Dot(_axis, p) < need - .055f || Math.Abs(Point2.Cross(_axis, p) - side) > .055f) continue;
                if (count == 0 || Math.Abs(arc - arcs[count - 1]) > .0001f) arcs[count++] = arc;
            }
            return count;
        }
    }

    private void RepeatedMaterials()
    {
        // Enumerate by the exact count and its cheapest possible salt charge.
        var families = from m in _materials
                       from count in Enumerable.Range(1, Math.Min(m.Profile.Stock, _cap))
                       where m.Reach * count >= _distance - .06f && Useful(count, count * m.Price + _saltFloor)
                       orderby count * m.Price, count
                       select (m, count);
        foreach (var (m, count) in families)
        {
            if (Done) return;
            if (m.Ray.MaxForward * count >= _distance - .06f)
                Join(m, count - 1, m, m.Ray, 0, null);
            if (!_turns || !Useful(count, count * m.Price + _saltFloor)) continue;
            var salts = _world.Salts;
            var angle = TierRules.DeltaAngle(_world.BaseAngle, _request.Target.Rotation);
            foreach (var offset in TurnOffsets)
            {
                var rotation = TierRules.DeltaAngle(0, angle + offset);
                var unit = rotation > 0 ? salts.MoonDeltaDegrees : salts.SunDeltaDegrees;
                var id = rotation > 0 ? salts.MoonId : salts.SunId;
                if (Math.Abs(unit) < .000001f) continue;
                var amount = (int)Math.Round(rotation / unit);
                if (amount < 1 || !Useful(count, count * m.Price + amount * _prices.Price(id)) ||
                    !_request.Snapshot.Inventory.Any(s => s.Id == id && s.Count >= amount)) continue;
                rotation = amount * unit;
                var rotated = _axis.Rotate(-rotation);
                var ray = new RayIndex(m.Path, rotated);
                if (ray.MaxForward * count < _distance - .06f) continue;
                Join(m, count - 1, m, ray, rotation, Turn(id, amount, _origin, _world.BaseAngle + rotation));
                if (Done) return;
            }
        }
    }

    private static readonly float[] TurnOffsets = { 0, -10, 10, -4, 4, -1, 1 };

    private void MixedMaterials()
    {
        if (_cap < 2 || _order.MaxIngredientTypes == 1) return;
        var pairs = from a in _materials
                    from b in _materials
                    where a != b && a.Ray.MaxForward + b.Ray.MaxForward >= _distance - .06f
                    orderby a.Price + b.Price
                    select (a, b);
        foreach (var (a, b) in pairs)
        {
            if (Done || !Useful(2, a.Price + b.Price + _saltFloor)) return;
            Join(a, 1, b, b.Ray, 0, null);
            if (a.Profile.Stock >= 2 && _cap >= 3) Join(a, 2, b, b.Ray, 0, null);
        }
    }

    private void Join(Material first, int copies, Material last, RayIndex inverse, float turn, RecipeStep? salt)
    {
        var count = copies + 1;
        var cost = first.Price * copies + last.Price;
        if (salt != null) cost += salt.Amount * _prices.Price(salt.IngredientId);
        var limit = _attempts + 5;
        var samples = copies == 0 ? 0 : (int)Math.Ceiling((first.Path.Length - first.Minimum) / .105f);
        Span<float> arcs = stackalloc float[24];
        for (var i = 0; i <= samples; i++)
        {
            if (Done || _attempts >= limit || !Useful(count, cost)) return;
            var arc = first.Path.Length - (first.Path.Length - first.Minimum) * i / Math.Max(1, samples);
            var pitch = first.Path.AtDistance(arc);
            var prefix = pitch * copies;
            var n = inverse.Roots(prefix, _distance, last.Def.IsTeleportation ? last.Minimum : 0, arcs);
            Probes++;
            for (var j = 0; j < n; j++)
            {
                if (arcs[j] < .0001f) continue;
                var end = _origin + (prefix + last.Path.AtDistance(arcs[j])).Rotate(turn);
                var steps = new List<RecipeStep>(count + 4);
                for (var k = 1; k <= copies; k++)
                    steps.Add(Add(first, arc, salt == null ? _origin + pitch * k : _origin, salt != null));
                steps.Add(Add(last, arcs[j], salt == null ? end : _origin, salt != null));
                if (salt != null)
                {
                    steps.Add(salt);
                    if (last.Def.IsTeleportation)
                    {
                        for (var k = 0; k < count; k++)
                            steps.Add(new RecipeStep("", "传送", 0, "搅拌并等待传送完成", null, RecipeAction.Teleport));
                    }
                    else
                    {
                        var full = arcs[j] >= last.Minimum;
                        steps.Add(new RecipeStep("", "搅拌", 0, full ? "冷锅搅到底" : "在标记处停搅", end,
                            RecipeAction.Stir, salt.ExpectedAngle, arc * copies + arcs[j], full));
                    }
                }
                if (Close(steps) || Done) return;
            }
        }
    }
}
