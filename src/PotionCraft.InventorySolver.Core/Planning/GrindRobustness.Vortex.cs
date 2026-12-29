using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class GrindRobustness
{
    // An empty-path vortex exit is a position reset. Its exact prefix can be separated from
    // a certified suffix, without treating the still-unconsumed tail of a partial entry as empty.
    private static SearchCandidate? CertifyAfterVortexReset(SearchCandidate candidate, SearchRequest request,
        IReadOnlyDictionary<string, IngredientPathProfile> profiles, Action? check)
    {
        var steps = candidate.Plan.Steps; var last = -1;
        for (var i = 0; i < steps.Count; i++) if (steps[i].Action == RecipeAction.Vortex) last = i;
        if (last < 0 || request.PendingSegments.Count > 0) return null;
        for (var i = 0; i < last; i++)
            if (steps[i].Action == RecipeAction.Stir || steps[i].Action == RecipeAction.Ingredient && !steps[i].StirToEnd) return null;
        var delta = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i <= last; i++) if (steps[i].Action == RecipeAction.Ingredient || steps[i].Action == RecipeAction.Salt)
        { delta.TryGetValue(steps[i].IngredientId, out var count); delta[steps[i].IngredientId] = count + steps[i].Amount; }
        var inventory = new List<InventoryEntry>();
        foreach (var entry in request.Snapshot.Inventory)
        {
            delta.TryGetValue(entry.Id, out var count);
            if (count > entry.Count) return null;
            inventory.Add(new InventoryEntry(entry.Id, entry.Name, entry.Category, entry.Count - count, entry.IsIngredient, entry.BasePrice, entry.RarityWeight, entry.PriceKnown));
        }
        var used = request.Snapshot.Brew!.UsedComponents.ToDictionary(e => e.Id, e => e, StringComparer.Ordinal);
        foreach (var entry in request.Snapshot.Inventory)
        {
            if (!delta.TryGetValue(entry.Id, out var count)) continue;
            used.TryGetValue(entry.Id, out var before);
            used[entry.Id] = new InventoryEntry(entry.Id, entry.Name, entry.Category, count + (before?.Count ?? 0), entry.IsIngredient, entry.BasePrice, entry.RarityWeight, entry.PriceKnown);
        }
        var exit = steps[last];
        var brew = new BrewSnapshot(exit.ExpectedPosition!.Value, exit.ExpectedAngle, candidate.Plan.MinimumHealth, 0, 0, "", 0, "", 0,
            used.Values, request.Snapshot.Brew.CollectedEffects);
        var snapshot = request.Snapshot;
        var state = new GameSnapshot(snapshot.Sequence, snapshot.Availability, snapshot.Message, snapshot.BaseId, snapshot.BaseName,
            snapshot.Order, brew, inventory, snapshot.Targets);
        var suffixRequest = new SearchRequest(request.World, state, request.Target, request.ContactRadius, Polyline.Empty,
            request.RotatePathOnPour, request.RespectOrder, request.Revision, request.AllowRotationSalts, request.AllowVortex, optimization: request.Optimization,
            maxTargetTier: request.MaxTargetTier, safeOnly: request.SafeOnly, rainbowCap: request.RainbowCap);
        var p = candidate.Plan;
        var suffix = new RecipePlan(p.SnapshotSequence, p.TargetId, steps.Skip(last + 1), p.Consumption, p.PredictedTier, p.MinimumHealth,
            p.MeetsOrder, p.SaltGrains, false, p.GoalTier, p.MandatoryTier, materialCost: p.MaterialCost, optimization: p.Optimization);
        var suffixCandidate = Certify(new SearchCandidate(suffix, candidate.Position, candidate.Angle, candidate.Power), suffixRequest, check, profiles);
        var combined = new List<RecipeStep>();
        var position = request.Snapshot.Brew.Position;
        for (var i = 0; i <= last; i++)
        {
            var s = steps[i];
            var interval = s.Action == RecipeAction.Ingredient ? new GrindInterval(s.GrindFraction, s.GrindFraction) : null;
            var tolerance = 0.02f;
            if (interval != null && profiles.TryGetValue(s.IngredientId, out var profile))
            {
                if (!profile.HasCacheDifference && profile.Definition.UngroundFraction >= 1) interval = new GrindInterval(0, 1);
                else if (i + 1 <= last && steps[i + 1].Action == RecipeAction.Vortex && !s.IsTeleportation && !profile.HasCacheDifference)
                {
                    var low = s.GrindFraction; var high = s.GrindFraction;
                    for (var side = 0; side < 2; side++)
                    {
                        var accepted = s.GrindFraction; var rejected = side == 0 ? 0f : 1f;
                        for (var iteration = 0; iteration < 12; iteration++)
                        {
                            check?.Invoke(); var value = (accepted + rejected) * 0.5f;
                            if (SafeEntryReset(request, profile, position, s.ExpectedAngle, steps[i + 1], Math.Min(value, s.GrindFraction), Math.Max(value, s.GrindFraction))) accepted = value;
                            else rejected = value;
                        }
                        if (side == 0) low = Math.Min(s.GrindFraction, (float)Math.Ceiling(accepted * 1000) / 1000);
                        else high = Math.Max(s.GrindFraction, (float)Math.Floor(accepted * 1000) / 1000);
                    }
                    if (SafeEntryReset(request, profile, position, s.ExpectedAngle, steps[i + 1], low, high))
                    {
                        interval = new GrindInterval(low, high);
                        tolerance = EndpointBounds(profile, low, high).Shift(position - s.ExpectedPosition!.Value).Radius + 0.002f;
                    }
                }
            }
            combined.Add(new RecipeStep(s.IngredientId, s.Name, s.GrindFraction, s.Instruction, s.ExpectedPosition, s.Action,
                s.ExpectedAngle, s.TravelDistance, s.StirToEnd, s.MinimumGrind, s.IsTeleportation, s.Amount, s.TargetHeat,
                s.ExpectedRemainingPathLength, interval, tolerance, s.AdaptiveStir, s.QueueOnly));
            position = s.ExpectedPosition ?? position;
        }
        combined.AddRange(suffixCandidate.Plan.Steps);
        var width = 1f; foreach (var step in combined) if (step.GrindInterval != null) width = Math.Min(width, step.GrindInterval.Width);
        var c = suffixCandidate.Plan.GrindCertificate!;
        return new SearchCandidate(new RecipePlan(p.SnapshotSequence, p.TargetId, combined, p.Consumption, p.PredictedTier, p.MinimumHealth,
            p.MeetsOrder, p.SaltGrains, p.UsesVortex, p.GoalTier, p.MandatoryTier,
            new GrindCertificate(c.DistanceMinimum, c.DistanceMaximum, c.AngleMinimum, c.AngleMaximum, width,
                Math.Min(p.MinimumHealth, c.ConservativeHealth), true), p.MaterialCost, p.Optimization, p.RankBySalt), candidate.Position, candidate.Angle, candidate.Power);
    }

    private static bool SafeEntryReset(SearchRequest request, IngredientPathProfile profile, Point2 start, float angle, RecipeStep vortexStep, float lo, float hi)
    {
        var map = request.World.Map; var physics = request.World.Physics;
        // Deliberately narrow proof domain: no dangerous/unsupported zone anywhere in this
        // reset certificate, one portal, a convergent small-radius native spiral, empty tail.
        if (map.Vortexes.Count != 1 || map.Zones.Any(z => z.Kind != ZoneKind.Heal)) return false;
        var vortex = map.Vortexes[0]; if (vortexStep.IngredientId != "vortex:" + vortex.Id) return false;
        var box = EndpointBounds(profile, lo, hi).Shift(start);
        var offset = physics.Offset.Rotate(angle);
        if (box.Shift(offset - vortex.ColliderCenter).Radius > vortex.ColliderRadius + physics.Radius + physics.Clearance - 0.00001f) return false;
        var radius = box.Shift(vortex.EntryCenter * -1).Radius;
        var step = physics.Vortex.HeatDependence.Evaluate(vortexStep.TargetHeat) * physics.Vortex.MovementSpeed * 0.02f;
        if (radius > 0.2f || physics.Vortex.SpiralThetaPower != 1 || physics.Vortex.SpiralStep < 0.5f || physics.Vortex.SpiralStep > 2 || step < 0.01f || step > 0.1f) return false;
        var extent = physics.Radius * 1.21f + physics.Offset.Length + physics.Clearance;
        var path = profile.AtGrind(hi).Bounds.Translate(start).Expand(extent);
        var spiral = new Bounds2(vortex.EntryCenter.X - radius, vortex.EntryCenter.Y - radius, vortex.EntryCenter.X + radius, vortex.EntryCenter.Y + radius).Expand(extent);
        var flight = vortex.ReconstructFlight().Bounds.Translate(vortex.EntryCenter).Expand(extent);
        bool Inside(Bounds2 b) => map.Bounds.Contains(new Point2(b.MinX, b.MinY)) && map.Bounds.Contains(new Point2(b.MaxX, b.MaxY));
        return Inside(path) && Inside(spiral) && Inside(flight);
    }
}
