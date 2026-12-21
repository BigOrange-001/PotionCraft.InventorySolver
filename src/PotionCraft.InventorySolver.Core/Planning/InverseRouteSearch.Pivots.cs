using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class InverseRouteSearch
{
    private readonly struct Pivot
    {
        public readonly float Start, Bend, End;
        public readonly int First, Second;
        public readonly double Cost;

        public Pivot(float start, float bend, float end, int first, int second, double cost)
        { Start = start; Bend = bend; End = end; First = first; Second = second; Cost = cost; }
    }

    // Invert two legs of a single curve. The triangle supplies both rotations.
    // Snap to whole grains, solve again for the two arc stops, then replay all
    // actions. A discarded prefix is physically stirred and poured back first.
    private void SplitTurns()
    {
        if (!_turns || _cap < 1 || _world.Salts.MoonDeltaDegrees <= 0 || _world.Salts.SunDeltaDegrees >= 0) return;
        var salts = _world.Salts;
        var moon = _request.Snapshot.Inventory.FirstOrDefault(s => s.Id == salts.MoonId);
        var sun = _request.Snapshot.Inventory.FirstOrDefault(s => s.Id == salts.SunId);
        int Snap(float a) => (int)Math.Round(a / (a > 0 ? salts.MoonDeltaDegrees : -salts.SunDeltaDegrees));
        float Angle(int n) => n * (n > 0 ? salts.MoonDeltaDegrees : -salts.SunDeltaDegrees);
        double Price(int n) => n == 0 ? 0 : n > 0 && moon != null && n <= moon.Count ? n * moon.BasePrice :
            n < 0 && sun != null && -n <= sun.Count ? -n * sun.BasePrice : double.PositiveInfinity;
        var target = _target - _origin;
        var desired = TierRules.DeltaAngle(_world.BaseAngle, _request.Target.Rotation);
        var degrees = 180f / MathF.PI;
        foreach (var m in _materials)
        {
            if (Done || !Useful(1, m.Price + _saltFloor)) return;
            if (m.Def.IsTeleportation || m.Path.Length < _distance || m.Reach * 4 < _distance) continue;
            var path = m.Path;
            var bins = new Dictionary<(int, int, int, int), Pivot>();
            var stride = Math.Max(.12f, path.Length / 180);
            for (var s = 0f; s < path.Length - _distance; s += Math.Max(.9f, path.Length / 16))
            {
                var start = path.AtDistance(s);
                for (var a = s + stride; a < path.Length; a += stride)
                {
                    if (Done) return;
                    var p = path.AtDistance(a);
                    var head = p - start;
                    var d = head.Length;
                    if (d < .05f || d + path.Length - a < _distance) continue;
                    var center = MathF.Atan2(Point2.Cross(head, target), Point2.Dot(head, target)) * degrees;
                    for (var b = Math.Max(a + stride, Math.Max(m.Minimum, a + _distance - d)); b <= path.Length; b += stride)
                    {
                        var tail = path.AtDistance(b) - p;
                        var cosine = (_distance * _distance + d * d - Point2.Dot(tail, tail)) / (2 * _distance * d);
                        if (Math.Abs(cosine) >= 1) continue;
                        var opening = MathF.Acos(cosine) * degrees;
                        for (var sign = -1; sign <= 1; sign += 2)
                        {
                            var n = Snap(TierRules.DeltaAngle(0, center + sign * opening));
                            var rest = target.Rotate(-Angle(n)) - head;
                            var k = Snap(MathF.Atan2(Point2.Cross(tail, rest), Point2.Dot(tail, rest)) * degrees);
                            if (k == 0) continue;
                            var cost = m.Price + Price(n) + Price(k);
                            if (!Useful(1, cost)) continue;
                            var gap = TierRules.DeltaAngle(Angle(n) + Angle(k), desired);
                            var extra = Math.Max(0, Math.Abs(gap) - _angleTolerance);
                            var finish = Snap(Math.Sign(gap) * extra);
                            var rank = cost + Price(finish);
                            var cell = ((int)s, (int)(a * 2), (int)(b * 2), n / 12);
                            if (!bins.TryGetValue(cell, out var prev) || rank < prev.Cost)
                                bins[cell] = new Pivot(s, a, b, n, k, rank);
                        }
                    }
                }
            }
            var attempts = _attempts;
            foreach (var pivot in bins.Values.OrderBy(p => p.Cost))
            {
                if (Done) return;
                if (_attempts >= attempts + Math.Max(10, _maxTrials / 6) || !Useful(1, pivot.Cost - .11)) break;
                Probes++;
                var a = pivot.Bend;
                var b = pivot.End;
                var start = path.AtDistance(pivot.Start);
                var alpha = Angle(pivot.First);
                var beta = alpha + Angle(pivot.Second);
                Point2 End(float x, float y)
                {
                    var turn = path.AtDistance(x);
                    return (turn - start).Rotate(alpha) + (path.AtDistance(y) - turn).Rotate(beta);
                }
                for (var it = 0; it < 5; it++)
                {
                    var p = End(a, b);
                    var delta = target - p;
                    if (delta.Length < .00005f) break;
                    const float h = .003f;
                    var da = (p - End(a - h, b)) / h;
                    var db = (p - End(a, b - h)) / h;
                    var det = Point2.Cross(da, db);
                    if (Math.Abs(det) < .0001f) break;
                    a += Math.Clamp(Point2.Cross(delta, db) / det, -.25f, .25f);
                    b = Math.Clamp(b + Math.Clamp(Point2.Cross(da, delta) / det, -.25f, .25f), m.Minimum, path.Length);
                }
                if (a <= pivot.Start || b <= a || End(a, b).DistanceTo(target) > .055f) continue;
                var actions = new List<RecipeStep> { Add(m, b, _origin, true) };
                if (pivot.Start > 0)
                {
                    actions.Add(new RecipeStep("", "搅拌", 0, "在标记处停搅", _origin + start,
                        RecipeAction.Stir, travelDistance: pivot.Start, stirToEnd: false));
                    actions.Add(new RecipeStep("", "倒基底", 0, "倒回基底中心", _origin, RecipeAction.Pour));
                }
                var bend = _origin + (path.AtDistance(a) - start).Rotate(alpha);
                if (pivot.First != 0) actions.Add(Turn(pivot.First > 0 ? salts.MoonId : salts.SunId,
                    Math.Abs(pivot.First), _origin, _world.BaseAngle + alpha));
                actions.Add(new RecipeStep("", "搅拌", 0, "在标记处停搅", bend,
                    RecipeAction.Stir, _world.BaseAngle + alpha, a - pivot.Start, false));
                actions.Add(Turn(pivot.Second > 0 ? salts.MoonId : salts.SunId, Math.Abs(pivot.Second), bend, _world.BaseAngle + beta));
                actions.Add(new RecipeStep("", "继续搅拌", 0, "冷锅搅到底", _target, RecipeAction.Stir, _world.BaseAngle + beta));
                Close(actions);
            }
        }
    }
}
