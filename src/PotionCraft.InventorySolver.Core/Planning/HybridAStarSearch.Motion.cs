using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

using Profile = PotionCraftInventorySolver.Core.Planning.IngredientPathProfile;

namespace PotionCraftInventorySolver.Core.Planning;

// All state below is private to a single worker. No Unity object, delegate or curve enters this search.
public sealed partial class HybridAStarSearch
{
    private readonly List<int> _dynamicVortexHits = new List<int>();
    private void ExpandNormalIngredient(Node source, int stockIndex, Profile profile, List<Node> next)
    {
        var prepared = FlushTeleportSegments(source);
        if (prepared == null) return;
        foreach (var template in profile.Templates.OrderByDescending(t => t.Grind))
        {
            CheckBudget();
            var moved = ExpandNormalAt(prepared, stockIndex, profile, template.Grind, next);
            if (moved != null) next.Add(moved);
        }
        PolishLastMaterials(prepared, stockIndex, profile, next);
    }

    private Node? ExpandNormalAt(Node prepared, int stockIndex, Profile profile, float grind, List<Node>? vortexStops = null)
    {
        if (prepared.Stock[stockIndex] <= 0 || !_constraints.MayAdd(prepared.Used, profile.Definition.Id) ||
            ExceedsGoldBound(prepared.RawCost + _prices.Price(profile.Definition.Id), prepared.Cost + 1)) return null;
        var basePending = prepared.Pending.Count > 0 ? prepared.Pending[0].Path : Polyline.Empty;
        var trailing = prepared.Pending.Count > 1 ? prepared.Pending.Skip(1).ToList() : new List<PendingSegment>();
        var child = prepared.Copy(); child.Cost++; child.ZeroDepth = 0;
        child.Consume(stockIndex, profile.Definition.Id, _prices.Price(profile.Definition.Id), _prices.ProtectedPrice(profile.Definition.Id));
        var template = profile.AtGrind(grind);
        var path = basePending.Length > 0.0001f ? basePending.Append(template) : template;
        var moved = TravelNormalSegment(child, path, profile, grind, trailing, vortexStops);
        if (moved != null)
        {
            moved.LastMaterialSource = prepared.Pending.Count == 0 ? prepared : null;
            moved.LastMaterialIndex = stockIndex; moved.LastGrind = grind;
        }
        return moved;
    }

    private void ExpandCrystal(Node source, int stockIndex, Profile profile, List<Node> next)
    {
        var prepared = FlushAllPending(source);
        if (prepared == null) return;
        var testedGrinds = new List<float>();
        foreach (var grind in profile.Templates.Select(t => t.Grind).OrderByDescending(g => g))
        {
            testedGrinds.Add(grind);
            TryCrystalGrind(prepared, stockIndex, profile, grind, next, keepForExpansion: true);
        }
        if (profile.HasCacheDifference) return;
        var full = profile.Full;
        var s0 = profile.Definition.UngroundFraction;
        var crystalOffset = _request.World.Physics.Offset.Rotate(prepared.Angle);
        var vortexStops = VortexEntryArcs(full, prepared.Position, prepared.Angle);
        var terminalStops = TerminalEventArcs(full, prepared.Position);
        terminalStops.AddRange(vortexStops); terminalStops.Sort();
        for (var i = 1; i < full.Points.Count; i++)
        {
            var a = prepared.Position + full.Points[i - 1];
            var b = prepared.Position + full.Points[i];
            var segLen = a.DistanceTo(b);
            if (segLen < 1e-6f) continue;
            foreach (var t in InterestingFractions(a, b, crystalOffset, terminalStops, full.ArcAt(i - 1), segLen))
            {
                var arc = full.ArcAt(i - 1) + segLen * t;
                var landing = a + (b - a) * t;
                var vortexSample = IsVortexArc(vortexStops, arc);
                if (!NearGoalGeometry(landing) && !vortexSample) continue;
                // A real optimum can lie exactly on a sampled vertex. Keep local minima
                // there; discard repeated clamped projections along a monotone segment.
                if ((t <= 0.00001f || t >= 0.99999f) &&
                    !vortexSample && !IsCrystalTerminalVertex(prepared.Position, full, t < 0.5f ? i - 1 : i)) continue;
                var needed = arc / Math.Max(0.0001f, full.Length);
                // Terminal contact is an arc-length intersection, not a 0.5%-quantized
                // material endpoint. Quantization can move a legal III landing into II.
                var grind = Math.Max(0, Math.Min(1, (needed - s0) / Math.Max(0.0001f, 1 - s0)));
                if (testedGrinds.Any(g => Math.Abs(g - grind) < 0.00001f)) continue;
                testedGrinds.Add(grind);
                TryCrystalGrind(prepared, stockIndex, profile, grind, next, keepForExpansion: false);
            }
        }
        PolishCrystalPair(prepared, stockIndex, profile, next);
    }

    private bool IsCrystalTerminalVertex(Point2 origin, Polyline path, int index)
    {
        var point = origin + path.Points[index];
        var error = EndpointError(point); var direct = point.DistanceTo(_request.Target.Position);
        for (var adjacent = Math.Max(0, index - 1); adjacent <= Math.Min(path.Points.Count - 1, index + 1); adjacent++)
        {
            if (adjacent == index) continue;
            var other = origin + path.Points[adjacent]; var otherError = EndpointError(other);
            if (error > otherError + 0.00001f || Math.Abs(error - otherError) <= 0.00001f &&
                direct > other.DistanceTo(_request.Target.Position) + 0.00001f) return false;
        }
        return true;
    }

    private void TryCrystalGrind(Node prepared, int stockIndex, Profile profile, float grind, List<Node> next, bool keepForExpansion)
    {
        CheckBudget();
        if (prepared.Stock[stockIndex] <= 0 || !_constraints.MayAdd(prepared.Used, profile.Definition.Id) ||
            ExceedsGoldBound(prepared.RawCost + _prices.Price(profile.Definition.Id), prepared.Cost + 1)) return;
        var path = profile.AtGrind(grind);
        var destination = prepared.Position + path.End;
        if (!keepForExpansion && !NearGoalGeometry(destination) && !(_vortexActive && _simulator.TouchingVortex(destination, prepared.Angle) != null))
            return;
        var result = _simulator.Teleport(prepared.Position, path, prepared.Angle, prepared.Health);
        _expanded++;
        // Native forcefield correction is suspended during teleportation. This search does
        // not model the post-fade correction, so only continue from stable internal landings.
        if (!result.Success || !_simulator.InitialPositionAllowed(destination)) return;
        var child = prepared.Copy();
        child.Cost++; child.ZeroDepth = 0;
        child.Consume(stockIndex, profile.Definition.Id, _prices.Price(profile.Definition.Id), _prices.ProtectedPrice(profile.Definition.Id));
        child.LastMaterialSource = prepared.Pending.Count == 0 ? prepared : null;
        child.LastMaterialIndex = stockIndex; child.LastGrind = grind;
        child.Position = destination;
        child.Health = result.Health;
        child.Minimum = Math.Min(child.Minimum, result.Minimum);
        child.Distance += path.Length;
        child.Steps.Add(new RecipeStep(profile.Definition.Id, profile.Definition.Name, grind,
            "按指定研磨比例加入一份晶体，触发晶体传送并等待传送完成", destination,
            RecipeAction.Ingredient, child.Angle, path.Length, true, false, true,
            expectedRemainingPathLength: child.Pending.Sum(s => s.Path.Length)));
        Evaluate(child);
        if (_vortexActive && _simulator.TouchingVortex(child.Position, child.Angle, extraClearance: -0.0001f) != null)
        {
            var jumped = TryVortexNode(child);
            if (jumped != null) { Evaluate(jumped); next.Add(jumped); }
        }
        if (keepForExpansion || _vortexActive && _simulator.TouchingVortex(child.Position, child.Angle, extraClearance: -0.0001f) != null) next.Add(child);
    }

    private Node? FlushTeleportSegments(Node source)
    {
        if (!source.Pending.Any(s => s.IsTeleportation)) return source;
        var lastTeleport = -1;
        for (var i = 0; i < source.Pending.Count; i++) if (source.Pending[i].IsTeleportation) lastTeleport = i;
        var cur = source.Copy();
        for (var i = 0; i <= lastTeleport; i++)
        {
            var seg = cur.Pending[0];
            cur.Pending.RemoveAt(0);
            if (seg.IsTeleportation)
            {
                var next = TeleportSegment(cur, seg, cur.Pending);
                if (next == null) return null;
                cur = next;
            }
            else
            {
                var next = TravelNormalSegment(cur, seg.Path, null, 0, cur.Pending, null);
                if (next == null) return null;
                cur = next;
            }
        }
        return cur;
    }

    private Node? FlushAllPending(Node source)
    {
        var cur = source.Copy();
        while (cur.Pending.Count > 0)
        {
            var seg = cur.Pending[0];
            cur.Pending.RemoveAt(0);
            var next = seg.IsTeleportation
                ? TeleportSegment(cur, seg, cur.Pending)
                : TravelNormalSegment(cur, seg.Path, null, 0, cur.Pending, null);
            if (next == null) return null;
            cur = next;
        }
        return cur;
    }

    private Node? TeleportPendingFront(Node source)
    {
        if (source.Pending.Count == 0 || !source.Pending[0].IsTeleportation) return null;
        return TeleportSegment(source, source.Pending[0], source.Pending.Skip(1).ToList());
    }

    private Node? TeleportSegment(Node source, PendingSegment seg, List<PendingSegment> remaining)
    {
        var destination = source.Position + seg.Path.End;
        var result = _simulator.Teleport(source.Position, seg.Path, source.Angle, source.Health);
        _expanded++;
        if (!result.Success || !_simulator.InitialPositionAllowed(destination)) return null;
        var node = source.Copy();
        node.Position = destination;
        node.Health = result.Health;
        node.Minimum = Math.Min(node.Minimum, result.Minimum);
        node.Distance += seg.Path.Length;
        node.Pending = new List<PendingSegment>(remaining);
        node.LastMaterialSource = null;
        node.Steps.Add(new RecipeStep("", "触发锅内晶体传送", 0, "轻搅触发锅内晶体传送并等待传送完成",
            destination, RecipeAction.Teleport, node.Angle, seg.Path.Length, true, false, true,
            expectedRemainingPathLength: node.Pending.Sum(s => s.Path.Length)));
        return node;
    }

    private Node? TravelNormalSegment(Node source, Polyline path, Profile? added, float grind, List<PendingSegment> trailing, List<Node>? vortexCollector)
    {
        var node = source.Copy(); var previous = source.Position; var health = source.Health; var minimum = source.Minimum;
        var total = path.Length; var points = path.Points;
        var dynamicVortex = _vortexActive && _request.World.Physics.SwampPathDeletion > 0;
        var contactFree = _simulator.IsContactFree(source.Position, path.Bounds, node.Angle, includeVortices: dynamicVortex);
        var vortexStops = !dynamicVortex && vortexCollector != null ? VortexEntryArcs(path, source.Position, node.Angle) : new List<float>();
        var terminalStops = !dynamicVortex ? TerminalEventArcs(path, source.Position) : new List<float>();
        terminalStops.AddRange(vortexStops); terminalStops.Sort();
        var intermediateNeeded = ExpandGrammarNow(source) && (_constraints.MaxIngredientTypes == 1 || _options.Lane == SearchLane.Vortex && _options.MaxIngredients <= 4 || !_request.World.Physics.InstantRegeneration ||
            _request.World.Physics.SwampPathDeletion > 0 || source.Pending.Count > 0 || _profiles.Length == 1 && !contactFree);
        var stops = vortexCollector != null && intermediateNeeded ? GeometryStopArcs(path) : new List<float>();
        var stopCursor = 0; var boundaryStops = 0;
        var firstIntermediate = vortexCollector?.Count ?? 0;
        if (contactFree && stops.Count == 0 && vortexStops.Count == 0 && !BoundsNearGoal(path.Bounds.Translate(source.Position)))
        {
            var moved = _simulator.MoveContactFree(total, health);
            if (!moved.Success) return null;
            node.Position += path.End; node.Health = moved.Health; node.Minimum = Math.Min(minimum, moved.Minimum);
            node.Pending = new List<PendingSegment>(trailing); node.Distance += total;
            node.Steps.Add(PathStep(added, grind, node, total, true)); _expanded++; Evaluate(node); return node;
        }
        var pendingBefore = added != null && source.Pending.Count > 0 && !source.Pending[0].IsTeleportation ? source.Pending[0].Path.Length : 0;
        var bottleOffset = _request.World.Physics.Offset.Rotate(node.Angle);
        for (var i = 1; i < points.Count; i++)
        {
            if ((i & 31) == 0) CheckBudget();
            var displacement = points[i] - points[i - 1];
            var baseArc = path.ArcAt(i - 1);
            _trace.Clear();
            StirResult stir;
            if (contactFree)
            {
                _trace.Add(new StirSubSegment(previous, previous + displacement, 0, displacement.Length, health, minimum));
                var moved = _simulator.MoveContactFree(displacement.Length, health);
                stir = new StirResult(moved.Success, previous + displacement, moved.Health, moved.Minimum);
            }
            else stir = _simulator.StirSegment(previous, displacement, node.Angle, health, _trace);
            for (var s = 0; s < _trace.Count; s++)
            {
                var sub = _trace[s];
                var subArc = sub.ArcEnd - sub.ArcStart;
                var arcStart = baseArc + sub.ArcStart;
                while (stopCursor < stops.Count && stops[stopCursor] <= arcStart + subArc + 0.00001f)
                {
                    var arc = stops[stopCursor++];
                    if (arc < arcStart || subArc < 0.00001f || vortexCollector == null) continue;
                    var t = Math.Max(0, Math.Min(1, (arc - arcStart) / subArc));
                    var p = sub.A + (sub.B - sub.A) * t;
                    var part = contactFree ? _simulator.MoveContactFree(sub.A.DistanceTo(p), sub.HealthAtA) :
                        _simulator.Move(sub.A, p, node.Angle, sub.HealthAtA);
                    if (part.Success) AddMotionStop(node, added, grind, path, trailing, vortexCollector,
                        p, part.Health, Math.Min(minimum, part.Minimum), arc);
                }
                if (intermediateNeeded && vortexCollector != null && boundaryStops < 2 && _trace.Count > 1)
                {
                    AddMotionStop(node, added, grind, path, trailing, vortexCollector,
                        sub.A, sub.HealthAtA, sub.MinHealthAtA, arcStart); boundaryStops++;
                }
                foreach (var t in InterestingFractions(sub.A, sub.B, bottleOffset, terminalStops, baseArc + sub.ArcStart, subArc, dynamicVortex))
                {
                    var arc = baseArc + sub.ArcStart + subArc * t;
                    if (arc < 0.0001f || added != null && arc <= pendingBefore + 0.0001f) continue;
                    var p = sub.A + (sub.B - sub.A) * t;
                    var nearGoal = NearGoalGeometry(p);
                    var inVortex = (dynamicVortex || IsVortexArc(vortexStops, arc)) && _simulator.TouchingVortex(p, node.Angle, extraClearance: -0.0001f) != null;
                    if (!nearGoal && !inVortex) continue;
                    var part = contactFree ? _simulator.MoveContactFree(sub.A.DistanceTo(p), sub.HealthAtA) :
                        _simulator.Move(sub.A, p, node.Angle, sub.HealthAtA);
                    if (!part.Success) continue;
                    var stop = node.Copy(); stop.Position = p; stop.Health = part.Health;
                    stop.Minimum = Math.Min(minimum, Math.Min(sub.MinHealthAtA, part.Minimum));
                    stop.Distance += arc;
                    stop.Pending = BuildTailPending(path.TailRelative(arc), trailing);
                    if (nearGoal)
                    {
                        // Terminal refinement reuses the cached arc. Even if pouring follows,
                        // the printed grind remains exact and its entire actual tail is retained.
                        var terminal = stop.Copy(); var usedGrind = grind;
                        if (added != null && !added.HasCacheDifference)
                        {
                            var needed = Math.Max(0, arc - pendingBefore) / Math.Max(0.0001f, added.Full.Length);
                            usedGrind = Math.Max(0, Math.Min(1, (float)Math.Ceiling((needed - added.Definition.UngroundFraction) /
                                Math.Max(0.0001f, 1 - added.Definition.UngroundFraction) * 1000) / 1000));
                            var baseP = source.Pending.Count > 0 && !source.Pending[0].IsTeleportation ? source.Pending[0].Path : Polyline.Empty;
                            var refined = baseP.Length > 0.0001f ? baseP.Append(added.AtGrind(usedGrind)) : added.AtGrind(usedGrind);
                            terminal.Pending = BuildTailPending(refined.TailRelative(Math.Min(arc, refined.Length)), trailing);
                        }
                        terminal.Steps.Add(PathStep(added, usedGrind, terminal, arc, total - arc < 0.0002f));
                        Evaluate(terminal);
                    }
                    if (inVortex && vortexCollector != null)
                    {
                        _diagnostics.VortexPrefixCandidates++;
                        // The frontier keeps the exact 0/100% grind and its entire actual tail.
                        // A vortex followed by stirring cannot inherit terminal minimum-grind semantics.
                        stop.Steps.Add(PathStep(added, grind, stop, arc, total - arc < 0.0002f));
                        var jumped = TryVortexNode(stop);
                        if (jumped != null) { Evaluate(jumped); vortexCollector.Add(jumped); }
                        if (_enhancedActions) vortexCollector.Add(stop);
                    }
                }
            }
            _expanded++;
            if (!stir.Success)
            {
                // Preserve a legal fallback before the blocked suffix, including in
                // the lightweight grammar where ordinary intermediate nodes are off.
                if (NearGoalGeometry(previous) && baseArc > 0.0001f)
                {
                    var safe = node.Copy(); safe.Position = previous; safe.Health = health; safe.Minimum = minimum;
                    safe.Pending = BuildTailPending(path.TailRelative(baseArc), trailing); safe.Distance += baseArc;
                    safe.Steps.Add(PathStep(added, grind, safe, baseArc, false)); Evaluate(safe);
                }
                if (intermediateNeeded && vortexCollector != null) AddMotionStop(node, added, grind, path, trailing, vortexCollector,
                    previous, health, minimum, baseArc);
                if (vortexCollector != null)
                    for (var child = firstIntermediate; child < vortexCollector.Count; child++)
                        if (vortexCollector[child].Steps.Count > 0 && vortexCollector[child].Steps[^1].Action != RecipeAction.Vortex)
                            vortexCollector[child].PendingBlocked = true;
                return null;
            }
            health = stir.Health; minimum = Math.Min(minimum, stir.Minimum); previous = stir.EndPosition;
        }
        node.Position = previous; node.Health = health; node.Minimum = minimum;
        node.PendingBlocked = false;
        node.Pending = new List<PendingSegment>(trailing);
        node.Distance += total; node.Steps.Add(PathStep(added, grind, node, total, true)); Evaluate(node); return node;
    }

    private static List<PendingSegment> BuildTailPending(Polyline tail, List<PendingSegment> trailing)
    {
        var list = new List<PendingSegment>();
        if (tail.Length > 0.0001f) list.Add(new PendingSegment(tail, false));
        list.AddRange(trailing);
        return list;
    }

    private static RecipeStep PathStep(Profile? added, float grind, Node node, float distance, bool toEnd)
    {
        var instruction = added == null ? "仅搅拌锅内已有路径" : "按指定研磨比例加入一份，冷锅搅拌";
        instruction += toEnd ? "至路径终点；停手" : "至指定坐标（保留余路）；立即停手";
        return new RecipeStep(added?.Definition.Id ?? "", added?.Definition.Name ?? "搅拌已有路径", grind, instruction,
            node.Position, added != null ? RecipeAction.Ingredient : RecipeAction.Stir, node.Angle, distance, toEnd, false,
            expectedRemainingPathLength: node.Pending.Sum(s => s.Path.Length));
    }

    private bool BoundsNearGoal(Bounds2 bounds)
    {
        var ray = _request.Target.Position - _request.World.BasePosition;
        var radius = _request.ContactRadius + _request.World.Physics.Offset.Length;
        if (ray.Length < 0.0001f) return bounds.Expand(radius).Contains(_request.Target.Position);
        var direction = ray / ray.Length; var perpendicular = new Point2(-direction.Y, direction.X);
        var centre = new Point2((bounds.MinX + bounds.MaxX) * 0.5f, (bounds.MinY + bounds.MaxY) * 0.5f) - _request.World.BasePosition;
        var half = new Point2((bounds.MaxX - bounds.MinX) * 0.5f, (bounds.MaxY - bounds.MinY) * 0.5f);
        var crossExtent = Math.Abs(perpendicular.X) * half.X + Math.Abs(perpendicular.Y) * half.Y;
        var alongExtent = Math.Abs(direction.X) * half.X + Math.Abs(direction.Y) * half.Y;
        return Math.Abs(Point2.Dot(centre, perpendicular)) <= crossExtent + radius &&
            Point2.Dot(centre, direction) + alongExtent >= ray.Length - radius;
    }

    private SegmentStops InterestingFractions(Point2 a, Point2 b, Point2 offset, List<float> vortexArcs, float arcStart, float arcLength, bool dynamicVortex = false) =>
        new SegmentStops(this, a, b, offset, vortexArcs, arcStart, arcLength, dynamicVortex);
    private readonly struct SegmentStops
    {
        private readonly HybridAStarSearch _owner;
        private readonly Point2 _a, _b, _offset;
        private readonly bool _dynamic;
        private readonly List<float> _arcs;
        private readonly float _start, _length;
        public SegmentStops(HybridAStarSearch owner, Point2 a, Point2 b, Point2 offset, List<float> arcs, float start, float length, bool dynamicVortex)
        { _owner=owner; _a=a; _b=b; _offset=offset; _arcs=arcs; _start=start; _length=length; _dynamic=dynamicVortex; }
        public Enumerator GetEnumerator() => new Enumerator(_owner,_a,_b,_offset,_arcs,_start,_length,_dynamic);
        public struct Enumerator
        {
            private readonly HybridAStarSearch _owner;
            private readonly Point2 _a, _d, _offset;
            private readonly bool _dynamic;
            private readonly List<float> _arcs;
            private readonly float _length2, _start, _length;
            private int _phase, _index, _vortexIndex, _vortexPhase;
            private bool _vortexQuery;
            private float _enter, _closest;
            public Enumerator(HybridAStarSearch owner, Point2 a, Point2 b, Point2 offset, List<float> arcs, float start, float length, bool dynamicVortex)
            { _owner=owner; _a=a; _d=b-a; _offset=offset; _dynamic=dynamicVortex; _length2=Point2.Dot(_d,_d); _arcs=arcs; _start=start; _length=length; _phase=dynamicVortex?0:2; _index=0; _vortexIndex=0; _vortexPhase=0; _vortexQuery=false; _enter=0; _closest=0; Current=0; }
            public float Current { get; private set; }
            public bool MoveNext()
            {
                if (_length2<1e-10f) return false;
                if (_phase==0) { _phase++; Current=Math.Max(0,Math.Min(1,Point2.Dot(_owner._request.Target.Position-_a,_d)/_length2)); return true; }
                if (_phase==1)
                {
                    _phase++;
                    var ray=_owner._request.Target.Position-_owner._request.World.BasePosition;
                    var divisor=Point2.Cross(_d,ray);
                    if(Math.Abs(divisor)>1e-8f)
                    { var t=Point2.Cross(_owner._request.World.BasePosition-_a,ray)/divisor; if(t>=0&&t<=1) { Current=t; return true; } }
                }
                while(_index<_arcs.Count)
                {
                    var arc=_arcs[_index++];
                    if(arc<_start-0.00001f) continue;
                    if(arc>_start+_length+0.00001f) return false;
                    Current=Math.Max(0,Math.Min(1,(arc-_start)/Math.Max(0.000001f,_length))); return true;
                }
                if (!_dynamic) return false;
                if (_vortexPhase==1)
                { _vortexPhase=0; if(Math.Abs(_closest-_enter)>0.0001f) {Current=_closest;return true;} }
                var world=_owner._request.World;
                if (!_vortexQuery)
                {
                    var bounds=Bounds2.Segment(_a+_offset,_a+_d+_offset).Expand(world.Physics.Radius+world.Physics.Clearance);
                    world.Map.QueryVortexes(bounds, _owner._dynamicVortexHits);
                    _vortexQuery = true;
                }
                while (_vortexIndex < _owner._dynamicVortexHits.Count)
                {
                    var v = world.Map.Vortexes[_owner._dynamicVortexHits[_vortexIndex++]];
                    var rel=_a+_offset-v.ColliderCenter;
                    var radius=v.ColliderRadius+world.Physics.Radius+world.Physics.Clearance;
                    var bc=2*Point2.Dot(rel,_d);var cc=Point2.Dot(rel,rel)-radius*radius;
                    var disc=bc*bc-4*_length2*cc;
                    if(disc<0) continue;
                    var root=(float)Math.Sqrt(disc);
                    var lo=Math.Max(0,(-bc-root)/(2*_length2));var hi=Math.Min(1,(-bc+root)/(2*_length2));
                    if(lo>hi) continue;
                    _enter=Math.Min(hi,lo+Math.Min(.02f,(hi-lo)*.25f));
                    _closest=Math.Max(lo,Math.Min(hi,-Point2.Dot(rel,_d)/_length2));
                    _vortexPhase=1;Current=_enter;return true;
                }

                return false;
            }
        }
    }

    private bool NearGoalGeometry(Point2 p)
    {
        var nearest = NearestPourPoint(p); var error = nearest.DistanceTo(_request.Target.Position);
        _bestProjection = Math.Min(_bestProjection, error);
        return error <= _request.ContactRadius + _request.World.Physics.Offset.Length;
    }
    private Point2 NearestPourPoint(Point2 position)
    {
        var ray = position - _request.World.BasePosition; var length2 = Point2.Dot(ray, ray);
        var alpha = length2 > 1e-10f ? Math.Max(0, Math.Min(1, Point2.Dot(_request.Target.Position - _request.World.BasePosition, ray) / length2)) : 0;
        return _request.World.BasePosition + ray * alpha;
    }

    private Node? PourNode(Node source, float fraction, float extraDistanceAtBase = 0)
    {
        var node = source.Copy(); var point = source.Position + (_request.World.BasePosition - source.Position) * fraction;
        var move = _simulator.Pour(source.Position, point, _request.World.BasePosition, source.Angle, _request.World.BaseAngle,
            _request.World.PourDegreesPerUnit, source.Health, out var angle, extraDistanceAtBase);
        _expanded++; if (!move.Success) return null;
        node.Position = point; node.Angle = angle; node.Health = move.Health; node.Minimum = Math.Min(node.Minimum, move.Minimum);
        node.Distance += source.Position.DistanceTo(point);
        node.LastMaterialSource = null;
        node.PendingBlocked = false;
        if (!HasMotionProgress(source, node)) return null;
        if (_request.RotatePathOnPour) node.Pending = RotatePending(node.Pending, TierRules.DeltaAngle(source.Angle, angle));
        var baseName = string.IsNullOrEmpty(_request.Snapshot.BaseName) ? _request.Snapshot.BaseId : _request.Snapshot.BaseName;
        node.Steps.Add(new RecipeStep("base:" + _request.Snapshot.BaseId, "缓慢倒" + baseName, 0,
            extraDistanceAtBase > 0 ? "已在基底，继续慢倒" + baseName + "调整角度；到指定角度立即停倒" :
            "缓慢倒入" + baseName + "，沿直线拉向基底；到指定坐标立即停倒", point,
            RecipeAction.Pour, angle, source.Position.DistanceTo(point), false));
        return node;
    }

    private Node? TryVortexNode(Node source)
    {
        CheckBudget();
        var vortex = _simulator.TouchingVortex(source.Position, source.Angle, extraClearance: -0.0001f);
        if (vortex == null) return null;
        // Full suction is expensive. Once a verified vortex recipe is ahead
        // on every primary objective, keep looking for cheaper/shorter entries
        // and non-vortex alternatives, not more equal-cost heating positions.
        if (_options.SharedPool is { } pool && pool.CoversVortex(_goalTier, source.Cost,
                source.RawCost, source.SaltGrains, source.Minimum))
        { _diagnostics.VortexPruned++; return null; }
        var targetHeat = _request.World.Physics.Vortex.HeatDependence.Evaluate(0.45f) > 0.05f ? 0.45f : 0.8f;
        var key=(vortex,source.Position,source.Angle,source.Health,targetHeat);
        if(!_vortexPhysics.TryGetValue(key,out var cached))
        {
            var result=_simulator.SimulateVortex(vortex,source.Position,source.Angle,source.Health,targetHeat,out var distance);
            cached=(result,distance);_vortexPhysics[key]=cached;_diagnostics.VortexSimulations++;
        }
        else _diagnostics.VortexCacheHits++;
        var sim=cached.Result;var spiralDist=cached.Distance;
        _expanded++;
        if (!sim.Success || !_simulator.InitialPositionAllowed(vortex.ExitCenter)) return null;
        var vNode = source.Copy();
        vNode.Position = vortex.ExitCenter;
        vNode.PendingBlocked = false;
        vNode.Health = sim.Health;
        vNode.Minimum = Math.Min(vNode.Minimum, sim.Minimum);
        vNode.Distance += spiralDist + vortex.EntryCenter.DistanceTo(vortex.ExitCenter);
        vNode.VortexCount++; vNode.ZeroDepth = source.ZeroDepth + 1;
        _diagnostics.VortexTransitions++;
        vNode.LastMaterialSource = null;
        if (!HasMotionProgress(source, vNode)) return null;
        var heatPct = Math.Round(targetHeat * 100);
        vNode.Steps.Add(new RecipeStep("vortex:" + vortex.Id, "漩涡热驱动传送", 0,
            "持续拉风箱加热并维持约 " + heatPct.ToString(CultureInfo.InvariantCulture) + "% 热度，直到传送完成；等待锅冷却后继续",
            vortex.ExitCenter, RecipeAction.Vortex, vNode.Angle, spiralDist, true, false, true, 1, targetHeat));
        return vNode;
    }

}
