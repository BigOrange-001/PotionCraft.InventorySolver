using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        private sealed class Window
        {
            internal readonly int Start, End, Count;
            internal readonly double Price;
            internal readonly RecipeStep? Collect;
            internal readonly List<Stop> Edits = new();
            internal int Trials;
            internal VortexDefinition? Gate;
            internal Point2 Entry;

            internal Window(int start, int end, int count, double price, RecipeStep? collect)
            { Start = start; End = end; Count = count; Price = price; Collect = collect; }
        }

        // Search all windows on the same immutable trace. A worker can
        // propose a local edit but cannot approve or publish a recipe.
        internal void Refit(RecipePlan winner, Func<RecipeStep[],bool> submit, Func<bool> expired,
            SearchDiagnostics stats, ParallelOptions parallel, Func<bool> stopProbing, int round = 0)
        {
            if (winner.MaterialCost?.Complete != true || _stock.Length == 0) return;
            var steps = winner.Steps.ToArray();
            var axis = new Point2(1,0);
            var ledger = new MaterialCostLedger(_request.Snapshot);
            var tracks = _stock.ToDictionary(m => m, m => PourRayTrack.Build(m.Profile,axis));
            var byId = _stock.ToDictionary(m => m.Item.Id);
            var pairs = (from a in _stock from b in _stock
                orderby a.Item.BasePrice + b.Item.BasePrice select (a,b)).ToArray();
            var windows = new List<Window>();
            var health = new float[steps.Length + 1];
            health[0] = _request.Snapshot.Brew!.Health;
            if (!RecipeReplay.Run(_request, winner, correctFinalPour:false,
                observe:(i,_,_,hp,_) => health[i+1] = hp).Success) return;

            for (int start = 0; start < steps.Length; start++)
            {
                if (steps[start].Action != RecipeAction.Ingredient ||
                    start > 0 && (steps[start-1].QueueOnly ||
                        steps[start-1].ExpectedRemainingPathLength is not <= .0001f)) continue;
                double price = 0;
                int count = 0;
                RecipeStep? collect = null;
                for (int end = start; end < steps.Length; end++)
                {
                    var s = steps[end];
                    // A queue cannot be cut open, but a fully consumed queue
                    // is replaceable as a whole. Turns and portals still
                    // terminate the window and each edit gets a full replay.
                    if (!s.ExpectedPosition.HasValue) break;
                    if (s.Action == RecipeAction.Ingredient)
                    {
                        if (++count > 8) break;
                        price += ledger.Price(s.IngredientId);
                    }
                    else if (s.Action == RecipeAction.Collect && collect == null && s.Amount == 1) collect = s;
                    else if (s.Action != RecipeAction.Stir && s.Action != RecipeAction.Pour) break;
                    if (s.QueueOnly || s.Action == RecipeAction.Collect || s.ExpectedRemainingPathLength is not <= .0001f ||
                        count > 4 && (collect != null || (round+start+count)%3!=0)) continue;
                    if (collect == null && count <= 5 && end + 1 < steps.Length)
                    {
                        int portal = end + 1;
                        var incoming = steps[portal];
                        if (incoming.Action == RecipeAction.Ingredient && !incoming.QueueOnly &&
                            !incoming.AdaptiveStir && incoming.ExpectedPosition.HasValue) portal++;
                        if (portal < steps.Length && steps[portal].Action == RecipeAction.Vortex &&
                            _gates.FirstOrDefault(g => "vortex:" + g.Id == steps[portal].IngredientId) is { } gate)
                        {
                            var shift = steps[portal-1].ExpectedPosition!.Value - s.ExpectedPosition.Value;
                            var center = gate.ColliderCenter - _world.Physics.Offset.Rotate(s.ExpectedAngle) - shift;
                            windows.Add(new Window(start,end,count,price,null) { Gate = gate, Entry = center });
                        }
                    }
                    if (price > _stock[0].Item.BasePrice * 2 + .0001 && winner.IngredientCount + 2 - count <= _options.MaxIngredients)
                        windows.Add(new Window(start,end,count,price,collect));
                }
            }

            Parallel.ForEach(windows.OrderByDescending(w => w.Price / w.Count).ToArray(), parallel, window =>
            {
                if (stopProbing()) return;
                var pos = window.Start == 0 ? _request.Snapshot.Brew!.Position : steps[window.Start-1].ExpectedPosition;
                if (!pos.HasValue) return;
                var root = new Stop(pos.Value, health[window.Start], angle:window.Start==0 ? _angle : steps[window.Start-1].ExpectedAngle);
                var goal = steps[window.End].ExpectedPosition!.Value;
                var local = new LegSearch(this, stopProbing, 0, 0, window.Price, false, false);
                if (window.Gate is { } gate)
                {
                    local.FitEntry(root,window,window.Entry,gate.ColliderRadius + _world.Physics.Radius - .18f,round);
                    return;
                }
                if (window.Collect == null && window.Count >= 3 && (window.Count>4 || round%2==1))
                    Stitch(steps,root,window,local,tracks,pairs,byId,round,stopProbing);
                if (window.Count>4 || stopProbing()) return;
                // A pour leaves fraction f of the first displacement from home.
                // Solve B(y) + f*A(x) = end - home - f*(start - home).
                // The exact segment intersection determines both grinds.
                var distance = pos.Value.DistanceTo(_home);
                var pulls = new[] { 0f, .55f, 1.6f, 3.8f, 7.5f, distance * .45f, distance };
                var rays = new Dictionary<Material, PourRayTrack>();
                foreach (var (a,b) in pairs)
                {
                    var cost = a.Item.BasePrice + b.Item.BasePrice;
                    if (stopProbing() || cost >= window.Price - .0001 || window.Edits.Count >= 3) break;
                    if (a == b && a.Item.Count < 2) continue;
                    bool Propose(float x, float f, float y)
                    {
                        if (stopProbing()) return true;
                        if (f < 0 || f > 1) return false;
                        window.Trials++;
                        var change = local.Connect(root, a, x, f, b, y, window.Collect);
                        if (change == null || change.At.DistanceTo(goal) > .01f) return false;
                        window.Edits.Add(change);
                        return true;
                    }
                    // With A ground fully, the pull itself is a continuous
                    // segment. Intersect it with the entire second track.
                    var radial = pos.Value - _home + a.Profile.Full.End;
                    if (goal.DistanceTo(_home) <= radial.Length + b.Reach + .001f)
                    {
                        if (!rays.TryGetValue(a, out var ray))
                            rays[a] = ray = PourRayTrack.FromArc(new[] {
                                new PourRayTrack.Vertex(default, axis, 0), new PourRayTrack.Vertex(radial, axis, 1) });
                        if (tracks[b].VisitPoint(ray, goal-_home, axis, (y,f) => Propose(a.Profile.Full.Length,f,y))) continue;
                    }
                    foreach (var pull in pulls)
                    {
                        float f = 1 - pull / (distance + 1);
                        if (f <= 0) continue;
                        var need = goal - _home - (pos.Value - _home) * f;
                        if (need.Length > a.Reach * f + b.Reach + .001f) continue;
                        if (tracks[b].VisitPoint(tracks[a], need, new Point2(f,0), (y,x) => Propose(x,f,y))) break;
                    }
                }
            });
            stats.RefitTrials += windows.Sum(w => w.Trials);

            // Prefer the largest savings first. Earlier edits can change
            // residual health and inventory, so replay the entire pot each
            // time, including all collects and any later portal crossings.
            var applied = new List<(Window Window,int Delta)>();
            int countNow = winner.IngredientCount;
            foreach (var (window, edit) in windows.SelectMany(w => w.Edits.Select(e => (w,e)))
                .OrderByDescending(pair => pair.w.Price - pair.e.Cost))
            {
                if (expired()) break;
                if (countNow + edit.Count - window.Count > _options.MaxIngredients ||
                    applied.Any(a => a.Window.Start <= window.End && a.Window.End >= window.Start)) continue;
                int offset = applied.Where(a => a.Window.End < window.Start).Sum(a => a.Delta);
                var replacement = edit.Steps();
                var proposal = steps.Take(window.Start+offset).Concat(replacement)
                    .Concat(steps.Skip(window.End+1+offset)).ToArray();
                var trace = new List<RecipeStep>();
                var plan = new RecipePlan(winner.SnapshotSequence,winner.TargetId,proposal,"",winner.PredictedTier);
                if (!RecipeReplay.Run(_request, plan, trace:trace, correctFinalPour:false).Success) continue;
                var changed = trace.ToArray();
                if (!submit(changed)) continue;
                steps = changed;
                countNow += edit.Count-window.Count;
                if (edit.Count>2) stats.StitchWins++;
                if (window.Gate != null)
                {
                    stats.GateRefitWins++;
                    stats.GateRefitSavings += window.Price - edit.Cost;
                }
                stats.RefitWins++;
                applied.Add((window, replacement.Length - (window.End+1-window.Start)));
            }
        }

        private sealed partial class LegSearch
        {
            // Unlike an ordinary splice, a teleport erases the entry error.
            // Match a safe disk, not the exact point of the previous plan.
            // A partial last stroke stays unchanged outside the window, so
            // the paid remainder after the portal is still exactly the same.
            internal void FitEntry(Stop root, Window window, Point2 center, float radius, int round)
            {
                if (radius <= 0) return;
                bool Accept(Stop? s)
                {
                    if (s == null || s.At.DistanceTo(center) > radius + .0001f) return false;
                    window.Edits.Add(s);
                    return true;
                }
                Accept(root);
                Accept(Pour(root, _tour.ClosestPour(root.At, center)));
                var first = new List<Stop>();
                float reach = _tour._stock.Max(m => m.Reach);
                var starts = new List<Stop> { root };
                float home = root.At.DistanceTo(_home);
                if (home > .2f)
                {
                    var dir = (_home - root.At) / home;
                    float near = Math.Clamp(Point2.Dot(center - root.At, dir), 0, home);
                    foreach (var pull in new[]{ near, Math.Max(0,near-3), Math.Min(home,near+2) })
                        if (pull > .05f && Pour(root, root.At + dir * pull) is { } start)
                            starts.Add(start);
                }
                bool Finish(Stop p, Material item)
                {
                    var path = item.Profile.Full;
                    if (p.At.DistanceTo(center) > item.Reach + radius) return false;
                    float min = path.Length * item.Profile.Definition.UngroundFraction;
                    return ReachabilitySearch.InsideDisk(path, center - p.At, radius, min, path.Length, arc =>
                    {
                        window.Trials++;
                        return Accept(Travel(p, item, item.Profile.GrindAtArc(arc)));
                    });
                }
                foreach (var item in _tour._stock)
                {
                    if (_expired() || window.Edits.Count >= 6) return;
                    if (item.Item.BasePrice >= window.Price - .0001) break;
                    foreach (var start in starts)
                        if (Finish(start, item)) break;
                    // A full first stroke followed by a pull can reach the
                    // disk directly or shift a second stroke into its chord.
                    foreach (var grind in new[]{ 1f, (round % 7 + 1) / 8f })
                    {
                        var end = root.At + item.Profile.EndAtGrind(grind);
                        var aim = _tour.ClosestPour(end, center);
                        if (aim.DistanceTo(center) > radius + reach) continue;
                        var at = Travel(root, item, grind);
                        if (at == null) continue;
                        if (at.At.DistanceTo(center) <= radius) continue;
                        if (at.At.DistanceTo(aim) > .03f && Pour(at, aim) is { } bent && !Accept(bent))
                            first.Add(bent);
                        first.Add(at);
                    }
                }
                foreach (var p in first)
                    foreach (var item in _tour._stock)
                    {
                        if (_expired() || window.Edits.Count >= 10) return;
                        if (p.Cost + item.Item.BasePrice >= window.Price - .0001) break;
                        if (p.Available(item)) Finish(p, item);
                    }
            }

            // Allow a collect on either ingredient, including a point
            // before its minimum grind. The unspent suffix is still paid.
            internal Stop? Connect(Stop root, Material a, float x, float fraction, Material b, float y, RecipeStep? collect)
            {
                var goal = collect == null ? null : _tour._request.Compound!.Find(collect.IngredientId);
                Stop? Stroke(Stop p, Material m, float arc, bool take)
                {
                    var grind = m.Profile.GrindAtArc(arc);
                    if (!take) return Travel(p,m,grind);
                    if (goal == null || collect == null || m.Profile.Definition.IsTeleportation) return null;
                    float radius = AimRadius(_world, goal, p.Angle, out _);
                    Stop? found = null;
                    ReachabilitySearch.InsideDisk(m.Profile.Full, goal.Target.Position - p.At, radius, .02f, arc, cut =>
                    {
                        var at = Travel(p,m,grind,cut);
                        if (at == null || Math.Abs(at.At.DistanceTo(goal.Target.Position)-radius) > .04f ||
                            _sim.TouchingVortex(at.At, at.Angle) != null) return false;
                        var stop = new Stop(at.At, at.Health, at, collect, tail:at.Tail);
                        found = stop.Tail == null ? stop : Travel(stop,null);
                        return found != null;
                    });
                    return found != null && found.Tail == null ? found : null;
                }
                Stop? Join(bool first)
                {
                    var mid = Stroke(root,a,x,first);
                    if (mid != null && fraction < 1)
                        mid = Pour(mid,_home + (mid.At - _home)*fraction);
                    return mid == null ? null : Stroke(mid,b,y,collect != null && !first);
                }
                return Join(false) ?? (collect == null ? null : Join(true));
            }
        }
    }
}
