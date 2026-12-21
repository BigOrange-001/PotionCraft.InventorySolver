using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class InverseRouteSearch
{
    private sealed class Stop
    {
        public Stop(Stop? previous, float arc, RecipeStep action)
        {
            Previous = previous;
            Arc = arc;
            Action = action;
            Depth = (previous?.Depth ?? 0) + 1;
        }

        public readonly Stop? Previous;
        public readonly float Arc;
        public readonly RecipeStep Action;
        public readonly int Depth;
    }

    // A stop only translates the remaining curve. At arc a the inverse origin
    // of its tail is exit - P(a), including a partial spiral or a radial pour.
    private void PortalJoins()
    {
        var queue = new Queue<(Material Material, Point2 Start, Stop? Prior)>();
        var seen = new HashSet<(Material Material, int Arc, int X, int Y)>();
        var pulses = 0;
        foreach (var m in _materials)
            if (!m.Def.IsTeleportation && Useful(1, m.Price + _saltFloor))
                queue.Enqueue((m, _origin, null));
        var remaining = _options.BeamWidth * 7;
        while (queue.Count != 0 && remaining-- > 0 && !Done)
        {
            var (m, start, prior) = queue.Dequeue();
            if (!Useful(1, m.Price + _saltFloor)) continue;
            var path = m.Path;
            var step = prior == null ? .19f : .38f;
            for (var arc = (prior?.Arc ?? 0) + step; arc < path.Length; arc += step)
            {
                if (Done) return;
                var point = path.AtDistance(arc);
                var at = start + point;
                if (prior == null)
                {
                    // A pour at a bend can cancel the unhelpful part of a hook.
                    TryTail(m, _origin - point, new Stop(null, arc, new RecipeStep("", "倒基底", 0,
                        "倒回基底中心", _origin, RecipeAction.Pour)), null);
                }
                if (!_request.AllowVortex) continue;
                var v = _sim.TouchingVortex(at, _world.BaseAngle, 0);
                if (v == null) continue;
                Visit(v.ExitCenter, new RecipeStep("vortex:" + v.Id, "漩涡传送", 0,
                    "保持加热直至传送完成，等待冷却", v.ExitCenter, RecipeAction.Vortex, targetHeat: 1));
                if (pulses >= _options.BeamWidth * 3 || prior?.Depth > 3) continue;
                var heat = .14f + (pulses % 13) * .035f;
                pulses++;
                // This is a geometric seed. The assembled path is checked with
                // its actual arrival health, angle and residual arc below.
                var pulse = _sim.SimulateHeatPulse(at, _world.BaseAngle, 1, heat);
                if (pulse.Travel.Success && !pulse.Teleported && pulse.Distance > .01f)
                    Visit(pulse.Position, new RecipeStep("pulse", "有限加热", 0,
                        $"加热至 {heat:P1} 后停火，等待冷却", pulse.Position, RecipeAction.VortexPulse, targetHeat: heat));

                void Visit(Point2 exit, RecipeStep action)
                {
                    var shifted = exit - point;
                    if (!seen.Add((m, (int)(arc * 2), (int)Math.Round(shifted.X * 4), (int)Math.Round(shifted.Y * 4)))) return;
                    var stop = new Stop(prior, arc, action);
                    TryTail(m, shifted, stop, null);
                    if (stop.Depth < 5 && queue.Count < _options.BeamWidth * 8)
                        queue.Enqueue((m, shifted, stop));
                    if (_cap < 2 || stop.Depth > 2) return;
                    var minimum = Math.Max(arc, m.Minimum);
                    foreach (var next in _materials)
                    {
                        if (Done || !Useful(2, m.Price + next.Price + _saltFloor)) break;
                        if (_order.MaxIngredientTypes == 1 && next != m || m == next && m.Profile.Stock < 2) continue;
                        if (Point2.Dot(shifted - _origin, _axis) + m.Ray.MaxForward + next.Ray.MaxForward < _distance - .06f) continue;
                        foreach (var template in m.Profile.Templates)
                        {
                            if (template.Path.Length < minimum) continue;
                            TryTail(m, shifted + template.Path.End, stop, next, template.Path.Length);
                        }
                    }
                }
            }
        }
    }

    private void TryTail(Material first, Point2 shift, Stop last, Material? second, float firstEnd = 0)
    {
        var tail = second ?? first;
        var cut = second == null ? last.Arc : tail.Def.IsTeleportation ? tail.Minimum : 0;
        Span<float> stops = stackalloc float[20];
        var count = tail.Ray.Roots(shift - _origin, _distance, cut, stops);
        Probes++;
        for (var i = 0; i < count && !Done; i++)
        {
            var endArc = second == null ? stops[i] : firstEnd;
            var earliest = last;
            while (earliest.Previous != null) earliest = earliest.Previous;
            var steps = new List<RecipeStep>
            {
                new RecipeStep(first.Def.Id, first.Def.Name, first.Profile.GrindAtArc(endArc), "冷锅搅到标记处停手",
                    null, travelDistance: earliest.Arc, stirToEnd: false)
            };
            Append(last);
            if (endArc > last.Arc + .0001f)
                steps.Add(new RecipeStep("", "继续搅拌", 0, endArc >= first.Minimum ? "冷锅搅到底" : "在标记处停搅",
                    null, RecipeAction.Stir, travelDistance: endArc - last.Arc, stirToEnd: endArc >= first.Minimum));
            if (second != null) steps.Add(Add(second, stops[i], shift + second.Path.AtDistance(stops[i])));
            if (Close(steps)) return;

            void Append(Stop stop)
            {
                if (stop.Previous != null)
                {
                    Append(stop.Previous);
                    steps.Add(new RecipeStep("", "继续搅拌", 0, "在标记处停搅", null, RecipeAction.Stir,
                        travelDistance: stop.Arc - stop.Previous.Arc, stirToEnd: false));
                }
                steps.Add(stop.Action);
            }
        }
    }
}
