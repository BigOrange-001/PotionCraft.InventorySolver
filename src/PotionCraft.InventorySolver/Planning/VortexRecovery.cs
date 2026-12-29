using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Planning;

// Worker-side only. Replay the unspent inputs against the live pot, including
// its actual remaining curve. Never replay or debit a completed ingredient.
internal static class VortexRecovery
{
    // A native curve can round differently from the offline evaluator. Give
    // the game more than one option, always considering free corrections first.
    internal static SearchCandidate[] Choices(SearchRequest live, RecipePlan original, int completed,
        float frame, CancellationToken cancellation, SearchRequest initial, bool allowGrain, bool allowFree,
        float minimumPour = 0)
    {
        var options = new List<SearchCandidate>();
        var first = Recover(live, original, completed, frame, cancellation, initial, allowGrain, allowFree, options, minimumPour);
        if (first != null && options.Count == 0) options.Add(first);
        return options.ToArray();
    }

    internal static SearchCandidate? Recover(SearchRequest live, RecipePlan original, int completed,
        float frame, CancellationToken cancellation, SearchRequest? initial = null, bool allowGrain = false,
        bool allowFree = true, List<SearchCandidate>? options = null, float minimumPour = 0)
    {
        live = CustomerBonuses.Apply(live);
        var brew = live.Snapshot.Brew!;
        var anchor = completed > 0 ? original.Steps[completed - 1] : null;
        var suffix = original.Steps.Skip(completed).ToArray();
        var sim = new BrewingSimulator(live.World.Map, live.World.Physics, cancellation, live.AllowVortex, useAtlas: false);
        var trace = new List<RecipeStep>(suffix.Length + 1);
        float Frame(int step, int tick) => frame;
        RecipePlan Tail(IEnumerable<RecipeStep> steps, float hp = 1) =>
            new RecipePlan(live.Snapshot.Sequence, original.TargetId, steps, "", original.PredictedTier, hp);

        SearchCandidate? Try(RecipeStep[] steps, bool adjustPour = true)
        {
            cancellation.ThrowIfCancellationRequested();
            trace.Clear();
            var result = RecipeReplay.Run(live, Tail(steps), simulator: sim, trace: trace,
                checkpoint: cancellation.ThrowIfCancellationRequested, nominalStart: anchor?.ExpectedPosition, pulseDelta: Frame,
                correctFinalPour: false);
            if (!result.Success)
            {
                // A radial pull that used to hit the effect may need a different
                // length, or a new pull if the original stop was already centred.
                if (!adjustPour || result.Failure != "Collect" || trace.Count == 0) return null;
                var collect = trace.Count - 1;
                var target = live.Compound?.Find(steps[collect].IngredientId)?.Target ?? live.Target;
                var start = collect > 0 && steps[collect - 1].Action == RecipeAction.Pour ? collect - 1 : collect;
                var from = start == 0 ? brew.Position : trace[start - 1].ExpectedPosition!.Value;
                var delta = live.World.BasePosition - from;
                if (delta.Length < .0001f) return null;
                var fraction = Math.Clamp(Point2.Dot(target.Position - from, delta) / Point2.Dot(delta, delta), 0f, 1f);
                var distance = fraction * delta.Length;
                if (distance < .0001f && start == collect) return null;
                var adjusted = new List<RecipeStep>(steps.Take(start));
                if (distance >= .0001f)
                    adjusted.Add(new RecipeStep("", "加水", 0, $"加水回拉 {distance:F3}", from + delta * fraction,
                        RecipeAction.Pour, target.Rotation, distance));
                adjusted.AddRange(steps.Skip(collect));
                return Try(adjusted.ToArray(), false);
            }
            // Freeze each replayed command. Old grind intervals were certified
            // from another start and are no longer a promise about this route.
            var bound = RecipeReplay.BindCommands(steps, trace);
            var position = brew.Position;
            var angle = brew.Angle;
            foreach (var step in trace)
            {
                if (step.Action == RecipeAction.VortexPulse && sim.TouchingVortex(position, angle, 0) == null) return null;
                if (step.Action == RecipeAction.Stir && !(step.TravelDistance > 0)) return null;
                position = step.ExpectedPosition!.Value;
                angle = step.ExpectedAngle;
            }
            var check = RecipeReplay.Run(live, Tail(bound), simulator: sim,
                checkpoint: cancellation.ThrowIfCancellationRequested, pulseDelta: Frame, correctFinalPour: false);
            if (!check.Success || check.Position.DistanceTo(result.Position) > .0001f ||
                Math.Abs(TierRules.DeltaAngle(check.Angle, result.Angle)) > .0001f) return null;

            if (live.SafeOnly && !RecipeReplay.SafeToReplay(live, Tail(bound, check.MinimumHealth),
                cancellation.ThrowIfCancellationRequested)) return null;
            var all = anchor == null ? bound : original.Steps.Take(completed - 1)
                .Append(Copy(anchor, brew.Position, brew.Angle, brew.Motion!.RemainingPathLength)).Concat(bound).ToArray();
            int grains = all.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount);
            if (initial != null)
            {
                var order = CustomerBonuses.Apply(initial);
                if (!new OrderConstraints(order.Snapshot.Order, order.RespectOrder).Accepts(order, all, original.PredictedTier)) return null;
            }
            var plan = new RecipePlan(original.SnapshotSequence, original.TargetId, all, PlanSummary.Consumption(all),
                original.PredictedTier, Math.Min(original.MinimumHealth, check.MinimumHealth), original.MeetsOrder,
                grains, original.UsesVortex, original.GoalTier, original.MandatoryTier,
                materialCost: initial == null ? original.MaterialCost : new MaterialCostLedger(initial.PricingSnapshot).Estimate(all),
                optimization: original.Optimization, rankBySalt: original.RankBySalt);
            var power = live.World.Tiers.RawPower(check.Position.DistanceTo(live.Target.Position),
                Math.Abs(TierRules.DeltaAngle(check.Angle, live.Target.Rotation)));
            return new SearchCandidate(plan, check.Position, check.Angle, power);
        }

        // The game has already rejected this exact stop. Never accept an
        // unchanged simulated success in preference to the live tier.
        if (suffix[0].Action == RecipeAction.Collect)
        {
            var target = live.Compound?.Find(suffix[0].IngredientId)?.Target ?? live.Target;
            var free = allowFree ? Nudges(live, target.Position, minimumPour).ToArray() : Array.Empty<RecipeStep[]>();
            foreach (var move in free)
            {
                var corrected = Try(move.Concat(suffix).ToArray(), false);
                if (corrected == null) continue;
                if (options == null) return corrected;
                options.Add(corrected);
                if (options.Count >= 3) break;
            }
            if (!allowGrain || !live.AllowRotationSalts || initial == null || !initial.AllowRotationSalts) return null;
            int paid = 0;
            var salts = live.World.Salts;
            var choices = new[] { (salts.SunId, salts.SunName, salts.SunDeltaDegrees),
                                  (salts.MoonId, salts.MoonName, salts.MoonDeltaDegrees) };
            foreach (var (id, name, delta) in choices.OrderBy(s =>
                Math.Abs(TierRules.DeltaAngle(brew.Angle + s.Item3, target.Rotation))))
            {
                if (id.Length == 0 || delta == 0) continue;
                var turn = new RecipeStep(id, name, 0, $"补 {name} 1 粒", brew.Position, RecipeAction.Salt,
                    brew.Angle + delta, amount: 1);
                // Only spend after all free options failed. Any subsequent stir
                // must use the rotated path. Never queue a grain AFTER a nudge
                // that could already have reached the right tier in game.
                var after = allowFree ? Nudges(live, target.Position, minimumPour, delta) : Array.Empty<RecipeStep[]>();
                foreach (var move in after.Prepend(Array.Empty<RecipeStep>()))
                {
                    var corrected = Try(move.Prepend(turn).Concat(suffix).ToArray(), false);
                    if (corrected == null) continue;
                    if (options == null) return corrected;
                    options.Add(corrected);
                    if (++paid >= 2) return null;
                }
            }
            return null;
        }
        var direct = Try(suffix);
        if (direct != null) return direct;

        // Slide the next partial stir on the live curve and vary the next pulse.
        // Never change the ingredient list, crystal order, salts or effect tiers.
        var first = suffix[0];
        var pulseIndex = Array.FindIndex(suffix, s => s.Action == RecipeAction.VortexPulse || s.Action == RecipeAction.Collect);
        var pulse = pulseIndex >= 0 && suffix[pulseIndex].Action == RecipeAction.VortexPulse ? suffix[pulseIndex] : null;
        var stirs = new List<RecipeStep> { first };
        if (first.Action == RecipeAction.Stir && !first.StirToEnd && live.RemainingPath.Length > .0001f)
        {
            var path = live.RemainingPath;
            var nearest = Project(path, first.ExpectedPosition!.Value - brew.Position);
            var miss = anchor?.ExpectedPosition?.DistanceTo(brew.Position) ?? 0;
            foreach (var distance in new[] { nearest, first.TravelDistance - miss, first.TravelDistance + miss,
                first.TravelDistance - miss / 2, first.TravelDistance + miss / 2 })
            {
                if (!(distance > .0001f && distance < path.Length - .0001f) ||
                    stirs.Any(s => Math.Abs(s.TravelDistance - distance) < .0001f)) continue;
                stirs.Add(new RecipeStep(first.IngredientId, first.Name, 0, $"搅拌 {distance:F3}",
                    brew.Position + path.AtDistance(distance), RecipeAction.Stir, brew.Angle, distance, stirToEnd: false));
            }
        }
        foreach (var offset in new[] { 0f, -.001f, .001f, -.0025f, .0025f, -.005f, .005f, -.01f, .01f, -.02f, .02f, -.04f, .04f })
        {
            if (offset != 0 && pulse == null) break;
            foreach (var stir in stirs)
            {
                if (offset == 0 && stir == first) continue;
                suffix[0] = stir;
                if (pulse != null)
                {
                    var heat = pulse.TargetHeat + offset;
                    if (!(heat > 0 && heat <= 1)) continue;
                    suffix[pulseIndex] = new RecipeStep(pulse.IngredientId, pulse.Name, 0, $"加热至 {heat:P2}",
                        pulse.ExpectedPosition, RecipeAction.VortexPulse, pulse.ExpectedAngle, targetHeat: heat);
                }
                var repaired = Try(suffix);
                if (repaired != null) return repaired;
            }
        }
        return null;
    }

    private static RecipeStep Copy(RecipeStep s, Point2? position = null, float? angle = null, float? remaining = null) =>
        new RecipeStep(s.IngredientId, s.Name, s.GrindFraction, s.Instruction, position ?? s.ExpectedPosition, s.Action,
            angle ?? s.ExpectedAngle, s.TravelDistance, s.StirToEnd, s.MinimumGrind, s.IsTeleportation, s.Amount,
            s.TargetHeat, remaining ?? s.ExpectedRemainingPathLength, positionTolerance: s.PositionTolerance,
            adaptiveStir: s.AdaptiveStir, queueOnly: s.QueueOnly);

    private static IEnumerable<RecipeStep[]> Nudges(SearchRequest live, Point2 goal, float minimumPour, float rotation = 0)
    {
        var brew = live.Snapshot.Brew!;
        RecipeStep? Pull(Point2 from)
        {
            var delta = live.World.BasePosition - from;
            if (delta.Length < .0001f) return null;
            var t = Math.Clamp(Point2.Dot(goal - from, delta) / Point2.Dot(delta, delta), 0f, 1f);
            var d = t * delta.Length;
            if (d < .0001f || d <= minimumPour * .5f) return null;
            d = Math.Min(delta.Length, Math.Max(minimumPour, d));
            return new RecipeStep("", "加水", 0, $"加水回拉 {d:F5}", from + delta * (d / delta.Length),
                RecipeAction.Pour, brew.Angle + rotation, d);
        }
        if (Pull(brew.Position) is { } direct) yield return new[] { direct };
        if (live.PendingSegments.Count == 0 || live.PendingSegments[0].IsTeleportation) yield break;
        // Only the current ordinary segment is available for a free correction.
        var path = live.PendingSegments[0].Path;
        if (path.Length < .0001f) yield break;
        if (rotation != 0) path = path.Rotate(rotation);
        var nearest = Project(path, goal - brew.Position);
        foreach (var d in new[] { nearest, .0005f, .001f, .002f, .005f, .01f, .025f, .05f }.Distinct())
        {
            if (d < .0001f || d > path.Length) continue;
            var end = brew.Position + path.AtDistance(d);
            var step = new RecipeStep("", "搅拌", 0, $"搅拌 {d:F5}", end, RecipeAction.Stir, brew.Angle, d,
                stirToEnd: d >= path.Length - .00001f);
            yield return new[] { step };
            if (Pull(end) is { } water) yield return new[] { step, water };
        }
    }

    private static float Project(Polyline path, Point2 goal)
    {
        float best = float.PositiveInfinity, arc = 0;
        for (var i = 1; i < path.Points.Count; i++)
        {
            var a = path.Points[i - 1];
            var delta = path.Points[i] - a;
            var length2 = Point2.Dot(delta, delta);
            if (!(length2 > 0)) continue;
            var t = Math.Clamp(Point2.Dot(goal - a, delta) / length2, 0f, 1f);
            var error = (a + delta * t).DistanceTo(goal);
            if (error >= best) continue;
            best = error;
            arc = path.ArcAt(i - 1) + t * delta.Length;
        }
        return arc;
    }
}
