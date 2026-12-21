using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Deferred edges have no authority to claim a location. Only a physical
    // traversal can close a cell. Other approaches to a failed corner stay open.
    internal readonly struct Edge
    {
        internal readonly Prefix Source;
        internal readonly Material? Ingredient;
        internal readonly Point2 End;
        internal readonly bool KeepTail;
        internal readonly float Grind, Cut, Sweep;
        internal readonly VortexDefinition? Portal;
        internal Edge(Prefix source, Material? ingredient, float grind, Point2 end, VortexDefinition? portal, float cut, float sweep, bool keepTail)
        { KeepTail = keepTail; Cut = cut; Sweep = sweep; Source = source; Ingredient = ingredient; Grind = grind; End = end; Portal = portal; }
    }

    internal sealed class Wave
    {
        internal MinPriorityQueue<Edge> Open = new();
        internal readonly Dictionary<(int,int,int,int),float> Seen = new();
        internal bool Started, Trimmed;
        internal float BestDistance = float.PositiveInfinity;
        internal int Expanded;
    }

    private bool WorthTrying(int depth, double cost, SharedParetoPool pool)
    {
        // Pareto dominance needs BOTH no more ingredients and no higher cost.
        return cost <= _options.GoldLimit && cost + 1e-6 < pool.GoalGold(_goal, depth);
    }

    private Prefix? Pull(Prefix parent, Point2 end)
    {
        var distance = parent.Position.DistanceTo(end);
        if (distance < .0001f) return null;
        var result = _sim.Pour(parent.Position, end, _world.BasePosition, parent.Angle,
            _world.BaseAngle, _world.PourDegreesPerUnit, parent.Health, out var angle);
        if (!result.Success) return null;
        var step = new RecipeStep("base:" + _request.Snapshot.BaseId, "倒基底", 0, "倒到标记处停手",
            end, RecipeAction.Pour, angle, distance);
        return new Prefix(end, Append(parent.Steps, step), parent.Used, parent.Cost, result.Health, angle, parent.Depth,parent.Tail);
    }

    private void Publish()
    {
        if (_hit == null) return;
        _lane.Shared.Pool!.Publish(_request, _hit);
        _stats.GeometrySolved = true;
        _hit = null;
    }

    private void SearchWave(Prefix root)
    {
        var wave = _lane.Work ??= new Wave();
        var pool = _lane.Shared.Pool!;
        var cap = Math.Min(_options.MaxIngredients, SharedParetoPool.MaxCount);
        var lane = _lane.Index;
        var costLane = lane % 3 != 0;
        var priceWeight = (lane % 5) switch { 0 => .4f, 1 => .2f, 2 => .62f, 3 => .12f, _ => .33f };
        EconomyField? prices=null;
        if (costLane && lane%4!=1 && _options.BudgetSeconds>=1 && _materials.Length>=3)
        {
            lock (_lane.Shared.FieldGate)
            {
                Check();
                prices=_lane.Shared.Prices ??= new EconomyField(this);
            }
        }
        var arcs = _lane.Count == 1 || lane % 5 != 0;
        var controls = _request.AllowVortex && _world.Map.Vortexes.Count > 0 &&
            Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle)) < .00001f &&
            (_lane.Count == 1 || lane % 5 != 3);
        var signatures = _order.MaxIngredientTypes.HasValue || _order.RequiredIngredients.Any() ||
            _request.RespectOrder && _request.Snapshot.Order != null;
        var scale = (lane % 4) switch { 0 => 2f, 1 => 3.5f, 2 => 5f, _ => 1.4f };
        var share = _options.MemoryMiB * 1048576L / _lane.Count / (_options.EnableHybridAStar ? 2 : 1);
        var capacity = (int)Math.Max(128, share / 320);
        var shortest = (float)_materials.Min(m => m.Price);
        var maxReach = _materials.Max(m => m.Path.Full.Length);
        var mapOrigin = _world.BasePosition;
        var axis = _axis;
        var stats = _stats;
        stats.CheckpointStates = wave.Open.Count;
        float Spent(double price, int depth) => costLane ? (float)price * priceWeight + depth * .12f :
            depth * (lane % 2 == 0 ? 2.6f : 4.2f) + (float)price * .001f;
        float Guide(Point2 end)
        {
            var gap = RayGap(end);
            var d = _field?.DistanceAt(end) ?? gap;
            if (prices!=null)
            {
                var budget=prices.At(end);
                if (float.IsFinite(budget))
                {
                    var distance=Math.Min(d,gap+12);
                    var terrain=(lane%4) switch {0 => .08f, 2=>.35f, _=>.65f};
                    return .59f*budget*(1-terrain) + terrain*distance + .03f*gap;
                }
            }
            if (float.IsInfinity(d)) return gap + 100;
            if (lane % 6 == 0) return gap * .96f + Math.Min(5, d) * .04f;
            return d + gap * (lane % 3 == 2 ? .08f : .006f);
        }
        (int,int,int,int) Cell(Point2 point, float health, IngredientUsage used, Remainder? tail = null)
        {
            int family = signatures ? StringComparer.Ordinal.GetHashCode(_order.StateSignature(used)) : 0;
            if (tail != null) family ^= HashCode.Combine(tail.Material.Id, (int)(tail.Cursor*1.8f));
            return ((int)MathF.Floor(point.X * scale), (int)MathF.Floor(point.Y * scale),
                (int)(health * 3), family);
        }
        void Offer(Prefix node, Material? m, float grind, Point2 end, VortexDefinition? portal = null, float cut = 0, float sweep = 0, bool keep = false)
        {
            var depth = node.Depth + (m == null ? 0 : 1);
            var paid = node.Cost + (m?.Price ?? 0);
            if (!WorthTrying(depth, paid, pool)) return;
            var spent = Spent(paid, depth);
            if (!keep && node.Tail == null && !signatures && !_hasSwamp && wave.Seen.TryGetValue(Cell(end, 1, node.Used), out var old) && old <= spent) return;
            var score = spent + Guide(end) + (sweep > 0 ? .04f + sweep * .012f : 0);
            if ((keep || node.Tail != null && cut <= 0) && (m ?? node.Tail?.Material) is { } pending)
            {
                var path = pending.Path.Full;
                var cursor = cut > 0 ? cut : node.Tail!.Cursor;
                var predicted = end + path.End - path.AtDistance(cursor);
                // The unused tail has already been paid for. Estimate its most
                // useful displacement without treating that estimate as a hit.
                score = Math.Min(score, spent + Guide(predicted) + .22f);
                score += .045f*node.Steps.Length;
            }
            if (_request.AllowVortex && portal == null && _sim.TouchingVortex(end, node.Angle, -.008f) is { } v)
                score = Math.Min(score, spent + Guide(v.ExitCenter) + .12f);
            if (wave.Open.Count >= capacity)
            {
                stats.MemoryLimited = true;
                if (wave.Trimmed || !wave.Open.TryPeek(out _,out var best) || score > best + 1.5f) return;
                float Rank(Edge e) => Spent(e.Source.Cost + (e.Ingredient?.Price ?? 0),
                    e.Source.Depth + (e.Ingredient == null ? 0 : 1)) + Guide(e.End);
                wave.Open.Rebuild(Rank, e => Rank(e) < best + 4);
                wave.Trimmed = wave.Open.Count >= capacity * .9;
                if (wave.Open.Count >= capacity) return;
            }
            wave.Open.Push(new Edge(node, m, grind, end, portal, cut, sweep,keep), score, paid);
        }
        void Expand(Prefix node)
        {
            var p = node.Position;
            var spent = Spent(node.Cost, node.Depth);
            var key = Cell(p, node.Health, node.Used, node.Tail);
            if (wave.Seen.TryGetValue(key, out var prior) && prior <= spent + .0001f) return;
            wave.Seen[key] = spent;
            stats.GeometryPrefixes++;
            wave.Expanded++;
            wave.BestDistance = Math.Min(wave.BestDistance, Guide(p));
            stats.GeometryDepth = Math.Max(stats.GeometryDepth, node.Depth);
            if (node.Depth > 0 && _order.TerminalMaterialsSatisfied(node.Used) && Finish(node.Steps, p, node.Angle))
                Publish();
            if (_request.AllowVortex && _sim.TouchingVortex(p, node.Angle, -.008f) is { } v)
            {
                Offer(node, null, 0, v.ExitCenter, v);
                if (arcs && (node.Steps.Length == 0 || node.Steps[^1].Action != RecipeAction.VortexArc))
                {
                    if (lane % 3 != 2 && (node.Tail != null || RayGap(p)<5)) SweepFinish(node,v);
                    foreach (var theta in BendAngles)
                        if (PredictArc(p, v, theta, out var end, out var travel))
                            Offer(node,null,0,end,v,0,travel);
                }
            }
            var aim = _field?.TurningWaypoint(p, 3.5f + lane % 4) ?? _target;
            var radial = mapOrigin - p;
            var length = radial.Length;
            var direction = radial / Math.Max(length, .00001f);
            var canPull = length > .1f && (node.Steps.Length == 0 || node.Steps[^1].Action != RecipeAction.Pour);
            if (canPull)
            {
                // A radial segment may project onto a corner or cross a portal, even
                // when neither endpoint of the original ingredient lies in it.
                void Water(float d)
                {
                    if (d > .05f && d < length) Offer(node, null, 0, p + direction * d);
                }
                Water(Point2.Dot(aim - p, direction));
                Water(.33f + .15f * (lane % 4)); Water(1.17f); Water(2.3f); Water(4.2f);
                if (_request.AllowVortex)
                    foreach (var portal in _world.Map.Vortexes)
                    {
                        var delta = portal.EntryCenter - p;
                        var side = Point2.Cross(delta,direction);
                        var radius = portal.ColliderRadius + _world.Physics.Radius - .035f;
                        if (Math.Abs(side) >= radius) continue;
                        var nearest = Point2.Dot(delta,direction);
                        Water(nearest);
                        if (!controls) continue;
                        var half = MathF.Sqrt(radius*radius-side*side);
                        // Entry and exit of the radial segment through the disk
                        // give very different free displacements on the next sweep.
                        Water(nearest - half);
                        Water(nearest + half);
                    }
            }
            if (node.Tail != null)
            {
                ContinueTail(node, node.Tail, aim, (cursor,end,keep) => Offer(node,null,0,end,cut:cursor,keep:keep));
                return;
            }
            if (node.Depth >= cap || !WorthTrying(node.Depth + 1, node.Cost + shortest, pool)) return;
            var deltaTarget = _target - p;
            var x = Point2.Dot(axis, deltaTarget);
            var y = Point2.Cross(axis, deltaTarget);
            var near = RayGap(p) <= maxReach + .1f;
            // Different heuristics need access to low-cost openings even when
            // they did not own the corresponding initial pair-intersection job.
            var sharedStart = _lane.Count > 2 && _materials.Length >= 8;
            foreach (var m in node.Depth == 0 && !sharedStart ? _openings : _materials)
            {
                Check();
                if (sharedStart && node.Depth == 0 && m.Price > shortest * (costLane ? 2.4 : 3.6) &&
                    Array.IndexOf(_openings,m) < 0) continue;
                if (!CanAdd(node.Used, m, node.Cost) || !WorthTrying(node.Depth+1, node.Cost + m.Price, pool)) continue;
                if (near && node.Depth > 0 && m.Track.Overlaps(PourRayTrack.Zero,x,y,_joinMargin) &&
                    _order.TerminalMaterialsSatisfied(node.Used.Add(m.Id)) && Join(node,m,null,x,y)) Publish();
                if (node.Depth > 0 && (near || _request.AllowVortex && node.Depth < 3) &&
                    (node.Depth < 2 || lane % 2 == 0) && _order.TerminalMaterialsSatisfied(node.Used.Add(m.Id)) &&
                    ControlFinish(node, m, node.Depth == 1 && lane % 3 == 1)) Publish();
                if (near && node.Depth > 0 && node.Depth <= 3 && lane % 4 == 2 &&
                    m.Price <= shortest*2.3 && (node.Position-_target).Length < 10)
                    TurnInPlace(node,m,false);
                foreach (var template in m.Path.Templates)
                    Offer(node, m, template.Grind, p + template.Path.End);
                var g = Project(m.Path, aim - p);
                if (g > .001f && g < .999f) Offer(node, m, g, p + m.Path.EndAtGrind(g));
                if (_request.AllowVortex)
                {
                    var bounds = m.Path.Full.Bounds.Translate(p);
                    foreach (var portal in _world.Map.Vortexes)
                    {
                        if (!bounds.Overlaps(portal.ColliderBounds.Expand(_world.Physics.Radius))) continue;
                        if (!m.Path.Definition.IsTeleportation && (node.Depth == 0 || lane % 3 != 2))
                        {
                            var path = m.Path.Full;
                            var margin = portal.ColliderRadius + _world.Physics.Radius - .025f;
                            var next = .03f;
                            for (int i=1; i<path.Points.Count-1; i++)
                            {
                                var cut = path.ArcAt(i);
                                if (cut < next) continue;
                                var entry = p + path.Points[i];
                                if (entry.DistanceTo(portal.ColliderCenter) > margin) continue;
                                next = cut + (node.Depth == 0 ? .52f : 1.45f);
                                var tail = path.End - path.Points[i];
                                if (tail.Length < .05f) continue;
                                if (controls) Offer(node,m,1,entry,cut:cut,keep:true);
                                Offer(node,m,1,portal.ExitCenter+tail,portal,cut);
                                if (!arcs) continue;
                                foreach (var theta in BendAngles)
                                    if (PredictArc(entry,portal,theta,out var stop,out var travel))
                                        Offer(node,m,1,stop+tail,portal,cut,travel);
                            }
                        }
                        g = Project(m.Path, portal.EntryCenter - p);
                        if (g > .001f && g < .999f) Offer(node, m, g, p + m.Path.EndAtGrind(g));
                    }
                }
            }
        }

        if (!wave.Started)
        {
            // Re-open the source only if a previous slice ended during expansion.
            wave.Seen.Remove(Cell(root.Position,root.Health,root.Used));
            Expand(root);
            wave.Started = true;
        }
        while (wave.Open.TryPeek(out var edge, out _))
        {
            Check();
            if (wave.Seen.Count > capacity)
            {
                // Re-admit only on a different, finer or coarser lane instead of
                // letting a small-memory search renew cold cycles indefinitely.
                stats.MemoryLimited = true;
                wave.Open = new MinPriorityQueue<Edge>();
                break;
            }
            if (wave.Open.Count < capacity * .6) wave.Trimmed = false;
            stats.FrontierBytes = Math.Max(stats.FrontierBytes, wave.Open.Count * 200L + wave.Seen.Count * 96L);
            var src = edge.Source;
            var depth = src.Depth + (edge.Ingredient == null ? 0 : 1);
            var paid = src.Cost + (edge.Ingredient?.Price ?? 0);
            if (WorthTrying(depth, paid, pool) &&
                (edge.KeepTail || src.Tail != null || signatures || _hasSwamp || !wave.Seen.TryGetValue(Cell(edge.End,1,src.Used), out var old) || old > Spent(paid,depth)))
            {
                var child = edge.Portal != null ? Bend(edge, edge.Portal) :
                    edge.Cut > 0 ? AdvanceTail(edge) :
                    edge.Ingredient != null ? Advance(src, edge.Ingredient, edge.Grind) : Pull(src, edge.End);
                wave.Open.TryPop(out _, out _);
                if (child != null) Expand(child);
            }
            else wave.Open.TryPop(out _, out _);
        }
    }
}
