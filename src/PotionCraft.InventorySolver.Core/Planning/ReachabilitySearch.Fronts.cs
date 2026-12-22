using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Preserve dedicated low-price terrain lanes on large inventories. With
    // only the starter herbs, explore a second contact cadence at the gate.
    private int GateLane => _materials.Length <= 4 && _lane.Count > 10 ? 10 : _lane.Count > 11 ? 11 : 3;
    private bool IsFrontLane => _lane.Index == (_lane.Count > 8 && _materials.Length > 4 ? 8 : 1) ||
        _lane.Index == 5 || (_lane.Index == GateLane && _request.AllowVortex && _world.Map.Vortexes.Count != 0);

    // A small, independent opening search. Store actual forward stops and
    // possible starts of suffixes. No representative closes a cell in Wave.
    // A gap need not match a sampled endpoint: solve two continuous arcs
    // jointly at the seam, with a separate check for each traversal order.
    private void JoinFronts(Prefix root)
    {
        var timer = Stopwatch.StartNew();
        double budget = Math.Min(.55, _options.BudgetSeconds * .19);
        bool Expired() => timer.Elapsed.TotalSeconds >= budget || _expired();
        var pool = _lane.Shared.Pool!;
        int cap = Math.Min(_options.MaxIngredients, SharedParetoPool.MaxCount);
        bool fast = _lane.Index == 5;
        bool gates = _lane.Index == GateLane && _request.AllowVortex;
        int width = fast ? 5 : 10;
        var items = _materials.Take(24).Concat(_materials.Skip(24).Where(m => m.Path.Definition.IsTeleportation)).ToArray();
        var reach = items.Max(m => m.Path.Full.Points.Max(p => p.Length)) + .001f;
        var offsets = new List<(Material Item, float Grind, Point2 Delta)>();
        foreach (var m in items)
        {
            var end = m.Path.Full.End;
            offsets.Add((m, 1, end));
            if (!fast)
            {
                var g = Project(m.Path, _axis * 15);
                if (g < .98f) offsets.Add((m, g, m.Path.EndAtGrind(g)));
                float fraction = gates ? .44f : .74f;
                offsets.Add((m, fraction, m.Path.EndAtGrind(fraction)));
            }
        }
        var pairs = (from a in items from b in items
                     orderby fast && !(a.Path.Definition.IsTeleportation || b.Path.Definition.IsTeleportation), a.Price + b.Price
                     select (a, b)).ToArray();
        var start = root.Position;
        var forward = new List<Prefix> { root };
        var reverse = new List<Backward> { new(_target) };
        var heads = new List<Prefix>(forward);
        var tails = new List<Backward>(reverse);
        var seenF = new HashSet<(int, int)>();
        var seenR = new HashSet<(int, int)>();
        static (int, int) Cell(Point2 p) => ((int)MathF.Round(p.X * .8f), (int)MathF.Round(p.Y * .8f));
        double Weight(double price) => fast ? Math.Min(1.6, price * .07) : price * .34;
        double Score(Point2 p, Point2 aim, double cost) => p.DistanceTo(aim) + Weight(cost);

        List<Prefix> AdvanceHeads()
        {
            var moves = new List<(double Rank, Edge Move)>();
            foreach (var p in forward)
            {
                if (Expired()) break;
                foreach (var (item, grind, delta) in offsets)
                {
                    if (!CanAdd(p.Used, item, p.Cost)) continue;
                    var position = p.Position + delta;
                    if (!seenF.Contains(Cell(position)))
                        moves.Add((Score(position, _target, p.Cost + item.Price),
                            new Edge(p, item, grind, position, null, 0, 0, false)));
                }
                if (!gates) continue;
                foreach (var v in _world.Map.Vortexes)
                {
                    if (Expired()) break;
                    var need = v.ColliderCenter - p.Position - _world.Physics.Offset.Rotate(p.Angle);
                    var radius = v.ColliderRadius + _world.Physics.Radius - .08f;
                    if (need.Length > reach + radius) continue;
                    foreach (var m in items)
                    {
                        if (!CanAdd(p.Used, m, p.Cost)) continue;
                        var path = m.Path.Full;
                        float min = path.Length * m.Path.Definition.UngroundFraction;
                        // Only a stir can be interrupted. A crystal enters a
                        // portal at its landing point or not at all.
                        bool crystal = m.Path.Definition.IsTeleportation;
                        InsideDisk(path, need, radius, crystal ? min : .01f, path.Length, arc =>
                        {
                            void Add(float grind, bool carry)
                            {
                                var end = v.ExitCenter;
                                if (carry)
                                {
                                    var ground = m.Path.AtGrind(grind);
                                    if (ground.Length <= arc + .01f) return;
                                    end += ground.End - ground.AtDistance(arc);
                                }
                                if (seenF.Contains(Cell(end))) return;
                                moves.Add((Score(end, _target, p.Cost + m.Price),
                                    new Edge(p, m, grind, end, v, carry ? arc : 0, 0, false)));
                            }
                            if (arc >= min) Add(m.Path.GrindAtArc(arc), false);
                            if (!crystal)
                            {
                                // Stir to s, fly, then resume the same path to t.
                                // s can be BEFORE the minimum grind endpoint.
                                Add(1, true);
                                var g = Project(m.Path, _target - v.ExitCenter + path.AtDistance(arc));
                                if (g < .99999f) Add(g, true);
                            }
                            return true;
                        });
                    }
                }
            }
            var result = new List<Prefix>();
            foreach (var (_, move) in moves.OrderBy(m => m.Rank))
            {
                if (Expired() || result.Count == width) break;
                if (seenF.Contains(Cell(move.End))) continue;
                var next = move.Cut > 0 ? Bend(move, move.Portal!) :
                    Advance(move.Source, move.Ingredient!, move.Grind);
                if (next != null && move.Portal != null && move.Cut <= 0) next = ThroughPortal(next, move.Portal);
                if (next == null || !seenF.Add(Cell(next.Position))) continue;
                result.Add(next);
                _lane.Shared.Samples?.Record(next);
            }
            return result;
        }

        List<Backward> RetreatTails()
        {
            var moves = new List<(double Rank, Backward Tail, Material M, float Grind, Point2 P)>();
            foreach (var tail in reverse)
            foreach (var (m, grind, delta) in offsets)
            {
                var p = tail.Start - delta;
                if (seenR.Contains(Cell(p))) continue;
                moves.Add((Score(p, start, tail.Price + m.Price), tail, m, grind, p));
            }
            var result = new List<Backward>();
            foreach (var (_, tail, m, grind, p) in moves.OrderBy(m => m.Rank))
            {
                if (Expired() || result.Count == width) break;
                if (seenR.Contains(Cell(p)) || !_sim.InitialPositionAllowed(p)) continue;
                // A backwards step is only a proposal. Replay this stroke
                // forwards, then verify the joined recipe with actual health.
                var path = m.Path.AtGrind(grind);
                if (m.Path.Definition.IsTeleportation)
                {
                    if (!_sim.Teleport(p, path, root.Angle, 1).Success) continue;
                }
                else
                {
                    var stir = RecipeReplay.Stir(_world.Physics, _sim, p, path, root.Angle, 1, Check);
                    if (!stir.Success || stir.EndPosition.DistanceTo(tail.Start) > .01f) continue;
                }
                seenR.Add(Cell(p));
                result.Add(new Backward(p, m, grind, tail));
            }
            return result;
        }

        bool Connect(Prefix head, Backward tail)
        {
            var delta = tail.Start - head.Position;
            var need = new Point2(Point2.Dot(_axis, delta), Point2.Cross(_axis, delta));
            int depth = head.Depth + tail.Depth + 2;
            int tried = 0;
            foreach (var (a, b) in pairs)
            {
                if (Expired() || tried >= 10) return false;
                var cost = head.Cost + tail.Price + a.Price + b.Price;
                if (!WorthTrying(depth, cost, pool))
                {
                    if (!fast) break;
                    continue;
                }
                if (!a.Track.Overlaps(b.Track, need.X, need.Y, .0001f)) continue;
                bool Offer(float s, float t)
                {
                    if (Expired() || tried >= 10) return true;
                    tried++;
                    var first = a.Path.GrindAtArc(s);
                    var second = b.Path.GrindAtArc(t);
                    _stats.JoinOffers++;
                    // Reject a blocked seam before replaying the long prefix.
                    if (!CanAdd(head.Used, a, head.Cost)) return false;
                    var mid = Advance(head, a, first);
                    if (mid == null || !CanAdd(mid.Used, b, mid.Cost)) return false;
                    var at = Advance(mid, b, second);
                    if (at == null || at.Position.DistanceTo(tail.Start) > .002f) return false;
                    var end = at.Position + (_target - tail.Start);
                    var steps = new RecipeStep[at.Steps.Length + tail.Depth];
                    at.Steps.CopyTo(steps, 0);
                    int i = at.Steps.Length;
                    for (var part = tail; part?.Item != null; part = part.Next)
                        steps[i++] = part.Item.Step(part.Grind);
                    return TryStop(steps, end, root.Angle, end);
                }
                a.Track.VisitPoint(b.Track, need, new Point2(1, 0), Offer);
                if (_hit == null) continue;
                Publish();
                _stats.JoinHits++;
                return true;
            }
            return false;
        }

        // Grow one side at a time. Test new nodes against earlier layers on
        // the opposite side as well, so the split can fall anywhere.
        for (int round = 0; round < cap - 2 && !Expired(); round++)
        {
            bool grow = reverse.Count == 0 || forward.Count > 0 && round % 2 == 0;
            if (grow) forward = AdvanceHeads();
            else reverse = RetreatTails();
            if (grow)
                foreach (var p in forward)
                {
                    if (Expired()) return;
                    if (RayGap(p.Position) > _request.ContactRadius || !WorthTrying(p.Depth, p.Cost, pool) ||
                        !Finish(p.Steps, p.Position, p.Angle)) continue;
                    Publish();
                    _stats.JoinHits++;
                    return;
                }
            if (forward.Count == 0 && reverse.Count == 0) break;
            var gaps = from a in grow ? forward : heads
                       from b in grow ? tails : reverse
                       let gap = a.Position.DistanceTo(b.Start)
                       where a.Depth + b.Depth + 2 <= cap && gap <= 2 * reach
                       orderby Math.Abs(gap - 9) + .12 * (a.Cost + b.Price)
                       select (a, b);
            foreach (var (a, b) in gaps.Take(48))
            {
                if (Expired() || Connect(a, b)) return;
            }
            if (grow) heads.AddRange(forward);
            else tails.AddRange(reverse);
        }
    }
}
