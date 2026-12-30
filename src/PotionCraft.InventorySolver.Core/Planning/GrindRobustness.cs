using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Conservative enclosure of the joint grinding box. Corner checks alone do not prove the
// interior safe: translated path tubes and exact polyline endpoint bounds do that here.
public static partial class GrindRobustness
{
    public static SearchCandidate NormalizeExecution(SearchCandidate candidate, SearchRequest request,
        IReadOnlyDictionary<string, IngredientPathProfile> profiles)
    {
        var normalized = GrindExecution.Normalize(candidate, request, profiles);
        var steps = normalized.Plan.Steps;
        var lo = steps.Select(s => s.GrindInterval?.Minimum ?? s.GrindFraction).ToArray();
        var hi = steps.Select(s => s.GrindInterval?.Maximum ?? s.GrindFraction).ToArray();
        var linear = request.PendingSegments.Count == 0 &&
            Math.Abs(TierRules.DeltaAngle(request.Snapshot.Brew!.Angle, request.World.BaseAngle)) < 0.00001f &&
            steps.All(s => !s.QueueOnly && (s.Action == RecipeAction.Ingredient || s.Action == RecipeAction.Pour || s.Action == RecipeAction.Collect));
        if (linear)
        {
            var map = CreateSafetyMap(request.World.Map);
            if (Probe(normalized, request, profiles, map, map.SpatialIndex, lo, hi, out var proof, out var tolerances))
            {
                var p = normalized.Plan;
                var adjusted = steps.Select((s, i) => new RecipeStep(s.IngredientId, s.Name, s.GrindFraction, s.Instruction,
                    s.ExpectedPosition, s.Action, s.ExpectedAngle, s.TravelDistance, s.StirToEnd, s.MinimumGrind,
                    s.IsTeleportation, s.Amount, s.TargetHeat, s.ExpectedRemainingPathLength, s.GrindInterval,
                    Math.Max(s.PositionTolerance, tolerances[i]), s.AdaptiveStir, s.QueueOnly));
                return new SearchCandidate(new RecipePlan(p.SnapshotSequence, p.TargetId, adjusted, p.Consumption, p.PredictedTier,
                    p.MinimumHealth, p.MeetsOrder, p.SaltGrains, p.UsesVortex, p.GoalTier, p.MandatoryTier, proof, p.MaterialCost, p.Optimization, p.RankBySalt),
                    normalized.Position, normalized.Angle, normalized.Power);
            }
        }
        // A changed anchor must never reuse an enclosure proved around another trajectory.
        // Nonlinear exact actions normally have identical representatives; unused terminal
        // prefixes keep their consumed arc and anchors, so their original proof remains valid.
        var same = true;
        for (var i = 0; i < steps.Count; i++)
            same &= steps[i].ExpectedPosition!.Value.DistanceTo(candidate.Plan.Steps[i].ExpectedPosition!.Value) < 0.000001f &&
                Math.Abs(TierRules.DeltaAngle(steps[i].ExpectedAngle, candidate.Plan.Steps[i].ExpectedAngle)) < 0.000001f;
        return same ? normalized : Exact(normalized, request);
    }

    public static SearchCandidate Exact(SearchCandidate candidate, SearchRequest request)
    {
        var plan = candidate.Plan; var steps = new List<RecipeStep>(); var hasIngredients = false;
        foreach (var s in plan.Steps)
        {
            var interval = s.Action == RecipeAction.Ingredient ? new GrindInterval(s.GrindFraction, s.GrindFraction) : null;
            hasIngredients |= interval != null;
            steps.Add(new RecipeStep(s.IngredientId, s.Name, s.GrindFraction, s.Instruction, s.ExpectedPosition, s.Action,
                s.ExpectedAngle, s.TravelDistance, s.StirToEnd, request.Compound == null && s.MinimumGrind, s.IsTeleportation, s.Amount, s.TargetHeat,
                s.ExpectedRemainingPathLength, interval, s.PositionTolerance, s.AdaptiveStir, s.QueueOnly)
                .WithArcLanding(s.ExpectedLanding));
        }
        var primary = request.Compound == null ? null : steps.FirstOrDefault(s =>
            s.Action == RecipeAction.Collect && s.IngredientId == "effect:" + request.Target.EffectId);
        var d = (primary?.ExpectedPosition ?? candidate.Position).DistanceTo(request.Target.Position);
        var a = Math.Abs(TierRules.DeltaAngle(primary?.ExpectedAngle ?? candidate.Angle, request.Target.Rotation));
        return new SearchCandidate(new RecipePlan(plan.SnapshotSequence, plan.TargetId, steps, plan.Consumption, plan.PredictedTier, plan.MinimumHealth,
            plan.MeetsOrder, plan.SaltGrains, plan.UsesVortex, plan.GoalTier, plan.MandatoryTier,
            new GrindCertificate(d, d, a, a, hasIngredients ? 0 : 1, plan.MinimumHealth, true), plan.MaterialCost, plan.Optimization, plan.RankBySalt), candidate.Position, candidate.Angle, candidate.Power);
    }

    public static bool VerifyNativeEnvelope(SearchCandidate candidate, SearchRequest request, Func<float, float> distanceCurve,
        Func<float, float> angleCurve, float middle)
    {
        if (candidate.Plan.GrindCertificate is not { } c) return true;
        var dlo = float.PositiveInfinity; var dhi = float.NegativeInfinity; var alo = float.PositiveInfinity; var ahi = float.NegativeInfinity;
        foreach (var time in request.World.Tiers.Distance.CriticalTimes(c.DistanceMinimum, c.DistanceMaximum))
        { var value = distanceCurve(time); dlo = Math.Min(dlo, value); dhi = Math.Max(dhi, value); }
        foreach (var time in request.World.Tiers.Angle.CriticalTimes(c.AngleMinimum, c.AngleMaximum))
        { var value = angleCurve(time); alo = Math.Min(alo, value); ahi = Math.Max(ahi, value); }
        return candidate.Plan.PredictedTier == 3 ? dlo + alo >= 1 : candidate.Plan.PredictedTier == 2 ? dlo + alo >= middle && dhi + ahi < 1 : dhi + ahi < middle;
    }

    public static bool VerifyBoundaryProduct(SearchCandidate candidate, SearchRequest request, Action? check = null,
        IReadOnlyDictionary<string, IngredientPathProfile>? capturedProfiles = null, SpatialHash? physicalIndex = null)
    {
        var steps = candidate.Plan.Steps; var variable = new List<int>(); var grinds = new float[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        { grinds[i] = steps[i].GrindFraction; if (steps[i].GrindInterval?.Width > 0.00001f) variable.Add(i); }
        var profiles = capturedProfiles ?? request.World.Ingredients.ToDictionary(d => d.Id, d => new IngredientPathProfile(d, 0));
        var simulator = new BrewingSimulator(request.World.Map, request.World.Physics, allowVortex: request.AllowVortex, spatialIndex: physicalIndex);
        if (!RecipeReplay.Run(request, candidate.Plan, grinds, profiles, simulator).Success) return false;
        if (variable.Count == 0) return true;
        // Exhaustive corners for up to seven variable actions. Larger products use all-low,
        // all-high and individual faces; the continuous tube proof still covers their interior.
        var count = variable.Count <= 7 ? 1 << variable.Count : variable.Count * 2 + 2;
        for (var mask = 0; mask < count; mask++)
        {
            check?.Invoke();
            for (var i = 0; i < variable.Count; i++)
            {
                var interval = steps[variable[i]].GrindInterval!;
                var high = variable.Count <= 7 ? (mask & 1 << i) != 0 : mask == 1 || mask >= 2 && (mask - 2) / 2 == i && (mask & 1) != 0;
                grinds[variable[i]] = high ? interval.Maximum : interval.Minimum;
            }
            if (!RecipeReplay.Run(request, candidate.Plan, grinds, profiles, simulator).Success) return false;
        }
        return true;
    }

    private readonly struct Box
    {
        public Box(float lx, float ly, float hx, float hy) { LX = lx; LY = ly; HX = hx; HY = hy; }
        public readonly float LX, LY, HX, HY;
        public Box Add(Box b) => new Box(LX + b.LX, LY + b.LY, HX + b.HX, HY + b.HY);
        public Box Shift(Point2 p) => new Box(LX + p.X, LY + p.Y, HX + p.X, HY + p.Y);
        public Box Scale(float f) => new Box(LX * f, LY * f, HX * f, HY * f);
        public float Radius => new Point2(Math.Max(Math.Abs(LX), Math.Abs(HX)), Math.Max(Math.Abs(LY), Math.Abs(HY))).Length;
        public float MinimumRadius => new Point2(LX > 0 ? LX : HX < 0 ? HX : 0, LY > 0 ? LY : HY < 0 ? HY : 0).Length;
        public (float Lo, float Hi) Dot(Point2 v) => (Math.Min(LX * v.X, HX * v.X) + Math.Min(LY * v.Y, HY * v.Y),
            Math.Max(LX * v.X, HX * v.X) + Math.Max(LY * v.Y, HY * v.Y));
        public Box PerpendicularProjection(Point2 direction)
        {
            var normal = new Point2(-direction.Y, direction.X); var dot = Dot(normal);
            return new Box(Math.Min(normal.X * dot.Lo, normal.X * dot.Hi), Math.Min(normal.Y * dot.Lo, normal.Y * dot.Hi),
                Math.Max(normal.X * dot.Lo, normal.X * dot.Hi), Math.Max(normal.Y * dot.Lo, normal.Y * dot.Hi));
        }
    }

    public static SearchCandidate Certify(SearchCandidate candidate, SearchRequest request, Action? check = null, IReadOnlyDictionary<string, IngredientPathProfile>? capturedProfiles = null)
    {
        check?.Invoke();
        var steps = candidate.Plan.Steps; var profiles = capturedProfiles ?? request.World.Ingredients.ToDictionary(d => d.Id, d => new IngredientPathProfile(d, 0));
        // Queued paths may rotate together before any consumption. Do not apply a linear-prefix
        // enclosure to that nonlinear operation; the exact path is still fully replay-verified.
        if (steps.Any(s => s.QueueOnly)) return Exact(candidate, request);
        var resetProof = CertifyAfterVortexReset(candidate, request, profiles, check);
        if (resetProof != null) return resetProof;
        var safetyMap = CreateSafetyMap(request.World.Map); var safetyIndex = safetyMap.SpatialIndex;
        var lower = new float[steps.Count]; var upper = new float[steps.Count];
        var movable = new bool[steps.Count];
        var linear = request.PendingSegments.Count == 0 &&
            Math.Abs(TierRules.DeltaAngle(request.Snapshot.Brew!.Angle, request.World.BaseAngle)) < 0.00001f &&
            steps.All(s => s.Action == RecipeAction.Ingredient || s.Action == RecipeAction.Pour || s.Action == RecipeAction.Collect);
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i]; lower[i] = upper[i] = s.GrindFraction;
            if (s.Action != RecipeAction.Ingredient || !profiles.TryGetValue(s.IngredientId, out var p) || p.HasCacheDifference) continue;
            var terminal = IsTerminalTail(steps, i);
            if (p.Definition.UngroundFraction >= 1) { lower[i] = 0; upper[i] = 1; }
            else if (!s.IsTeleportation && !s.StirToEnd && terminal)
            {
                // The consumed arc is unchanged; any extra prefix remains unused. This proof
                // works even after mixed queues, swamps, salts or vortexes, with their grinds fixed.
                upper[i] = 1;
            }
            else if (linear && s.StirToEnd) movable[i] = true;
            if (linear && !s.StirToEnd && !terminal) linear = false;
        }

        float[]? tolerances = null; GrindCertificate? certificate = null;
        var requiredLower = new float[steps.Count]; for (var i = 0; i < requiredLower.Length; i++) requiredLower[i] = float.NaN;
        if (linear && Probe(candidate, request, profiles, safetyMap, safetyIndex, lower, upper, out certificate, out tolerances))
        {
            // First maximise a shared width. Greedily widening the first herb can consume
            // the whole error budget and leave every later step with a zero-width interval.
            var safeWidth = 0f; var unsafeWidth = 1f;
            var hasMovable = movable.Any(v => v);
            for (var iteration = 0; hasMovable && iteration < 12; iteration++)
            {
                check?.Invoke(); var width = (safeWidth + unsafeWidth) * 0.5f;
                for (var i = 0; i < steps.Count; i++) if (movable[i])
                {
                    lower[i] = Math.Max(0, Math.Min(1 - width, steps[i].GrindFraction - width * 0.5f));
                    upper[i] = lower[i] + width;
                }
                if (Probe(candidate, request, profiles, safetyMap, safetyIndex, lower, upper, out _, out _)) safeWidth = width;
                else unsafeWidth = width;
            }
            for (var i = 0; i < steps.Count; i++) if (movable[i])
            {
                var l = Math.Max(0, Math.Min(1 - safeWidth, steps[i].GrindFraction - safeWidth * 0.5f));
                lower[i] = Math.Min(steps[i].GrindFraction, (float)Math.Ceiling(l * 1000) / 1000);
                upper[i] = Math.Max(steps[i].GrindFraction, (float)Math.Floor((l + safeWidth) * 1000) / 1000);
            }
            // Search each side against the already accepted joint box. A later expansion never
            // invalidates an earlier interval. Inward 0.1% rounding is performed before proof.
            for (var i = 0; i < steps.Count; i++)
                {
                    check?.Invoke(); if (!movable[i]) continue;
                    for (var side = 0; side < 2; side++)
                    {
                        var accepted = side == 0 ? lower[i] : upper[i]; var rejected = side == 0 ? 0f : 1f;
                        if (Math.Abs(accepted - rejected) < 0.000001f) continue;
                        for (var iteration = 0; iteration < 12; iteration++)
                        {
                            var value = iteration == 0 ? rejected : (accepted + rejected) * 0.5f;
                            if (side == 0) lower[i] = value; else upper[i] = value;
                            if (Probe(candidate, request, profiles, safetyMap, safetyIndex, lower, upper, out _, out _)) accepted = value;
                            else rejected = value;
                        }
                        if (side == 0) lower[i] = Math.Min(steps[i].GrindFraction, (float)Math.Ceiling(accepted * 1000) / 1000);
                        else upper[i] = Math.Max(steps[i].GrindFraction, (float)Math.Floor(accepted * 1000) / 1000);
                    }
                }
            if (!Probe(candidate, request, profiles, safetyMap, safetyIndex, lower, upper, out certificate, out tolerances, requiredLower))
                throw new InvalidOperationException("Inward-rounded joint grind box lost its certificate.");
            for (var i = 0; i < lower.Length; i++) if (!float.IsNaN(requiredLower[i])) lower[i] = Math.Max(lower[i], requiredLower[i]);
            if (!Probe(candidate, request, profiles, safetyMap, safetyIndex, lower, upper, out certificate, out tolerances, requiredLower))
                throw new InvalidOperationException("Adaptive terminal refinement lost its joint certificate.");
        }
        else
        {
            // Nonlinear actions keep exact intermediate grinding. The only widening allowed
            // here is a provably unused terminal prefix or a grind-independent complete path.
            for (var i = 0; i < steps.Count; i++) if (movable[i]) lower[i] = upper[i] = steps[i].GrindFraction;
            var d = candidate.Position.DistanceTo(request.Target.Position);
            var a = Math.Abs(TierRules.DeltaAngle(candidate.Angle, request.Target.Rotation));
            certificate = new GrindCertificate(d, d, a, a, Bottleneck(steps, lower, upper), candidate.Plan.MinimumHealth, true);
        }
        var result = new RecipeStep[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i]; var interval = s.Action == RecipeAction.Ingredient ? new GrindInterval(lower[i], upper[i]) : null;
            var adaptive = !float.IsNaN(requiredLower[i]);
            var grind = interval == null ? s.GrindFraction : Math.Max(lower[i], Math.Min(upper[i], s.GrindFraction));
            result[i] = new RecipeStep(s.IngredientId, s.Name, grind, adaptive ? "按安全区间研磨；慢搅至原版目标等级/指定停点，立即停手；保留余路" : s.Instruction, s.ExpectedPosition, s.Action,
                s.ExpectedAngle, s.TravelDistance, s.StirToEnd, s.MinimumGrind,
                s.IsTeleportation, s.Amount, s.TargetHeat, s.ExpectedRemainingPathLength, interval, tolerances?[i] ?? 0.02f, adaptive, s.QueueOnly);
        }
        var plan = candidate.Plan;
        return new SearchCandidate(new RecipePlan(plan.SnapshotSequence, plan.TargetId, result, plan.Consumption, plan.PredictedTier,
            plan.MinimumHealth, plan.MeetsOrder, plan.SaltGrains, plan.UsesVortex, plan.GoalTier, plan.MandatoryTier, certificate, plan.MaterialCost, plan.Optimization, plan.RankBySalt),
            candidate.Position, candidate.Angle, candidate.Power);
    }

    private static bool IsTerminalTail(IReadOnlyList<RecipeStep> steps, int index)
    {
        for (var i = index + 1; i < steps.Count; i++)
            if (steps[i].Action != RecipeAction.Collect && steps[i].Action != RecipeAction.Pour && steps[i].Action != RecipeAction.Salt) return false;
        return true;
    }

    private static float Bottleneck(IReadOnlyList<RecipeStep> steps, float[] lo, float[] hi)
    {
        var width = 1f;
        for (var i = 0; i < steps.Count; i++) if (steps[i].Action == RecipeAction.Ingredient) width = Math.Min(width, hi[i] - lo[i]);
        return width;
    }

    private static Box EndpointBounds(IngredientPathProfile profile, float lo, float hi)
    {
        var path = profile.Full;
        var from = profile.PrefixAt(lo).Length; var to = profile.PrefixAt(hi).Length;
        var a = path.AtDistance(from); var b = path.AtDistance(to);
        var lx = Math.Min(a.X, b.X); var hx = Math.Max(a.X, b.X); var ly = Math.Min(a.Y, b.Y); var hy = Math.Max(a.Y, b.Y);
        for (var i = 1; i < path.Points.Count; i++)
        {
            if (path.ArcAt(i) < from || path.ArcAt(i) > to) continue;
            var p = path.Points[i]; lx = Math.Min(lx, p.X); hx = Math.Max(hx, p.X); ly = Math.Min(ly, p.Y); hy = Math.Max(hy, p.Y);
        }
        return new Box(lx, ly, hx, hy);
    }

    private static bool Probe(SearchCandidate candidate, SearchRequest request, IReadOnlyDictionary<string, IngredientPathProfile> profiles, MapGeometry safetyMap, SpatialHash safetyIndex,
        float[] lo, float[] hi, out GrindCertificate? certificate, out float[] tolerances, float[]? requiredLower = null)
    {
        certificate = null; var steps = candidate.Plan.Steps; tolerances = new float[steps.Count];
        var error = new Box(); var maximumError = 0f;
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            if (s.Action == RecipeAction.Ingredient && s.StirToEnd)
            {
                var p = profiles[s.IngredientId];
                error = error.Add(EndpointBounds(p, lo[i], hi[i]).Shift(p.EndAtGrind(s.GrindFraction) * -1));
                maximumError = Math.Max(maximumError, error.Radius);
            }
        }
        var physics = request.World.Physics;
        // Omitting all healing gives a lower health bound. Enlarged healing zones would be
        // optimistic, so they are removed. A tube touching swamp is rejected, not linearised.
        maximumError = Math.Max(maximumError, 0.05f);
        var safetyPhysics = new PhysicsSettings(physics.Radius + maximumError + 0.00001f, physics.Offset, physics.Strong, physics.Weak,
            0, false, 0, physics.Clearance, physics.PreferredSafeHealth, teleportation: physics.Teleportation);
        var simulator = new BrewingSimulator(safetyMap, safetyPhysics, allowVortex: false, spatialIndex: safetyIndex);
        var position = request.Snapshot.Brew!.Position; var health = request.Snapshot.Brew.Health; var minimum = health;
        error = new Box(); var dmin = 0f; var dmax = 0f; var adaptiveEnd = false;
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            if (s.Action == RecipeAction.Ingredient)
            {
                var p = profiles[s.IngredientId];
                if (p.HasCacheDifference) return false;
                var path = p.AtGrind(hi[i]);
                var adaptive = false;
                if (!s.StirToEnd)
                {
                    if (IsTerminalTail(steps, i) && !s.IsTeleportation && StraightDirection(p.Full, out var direction))
                    {
                        var along = error.Dot(direction);
                        var arc = Math.Max(0, s.TravelDistance - along.Lo);
                        if (arc > path.Length + 0.000001f || s.TravelDistance - along.Hi < 0) return false;
                        var required = Math.Max(lo[i], (float)Math.Ceiling(p.GrindAtArc(arc + 0.00001f) * 1000) / 1000);
                        if (required > hi[i]) return false;
                        if (requiredLower != null) requiredLower[i] = required;
                        path = path.Prefix(arc);
                        adaptive = true;
                    }
                    else if (p.AtGrind(lo[i]).Length + 0.00001f < s.TravelDistance) return false;
                    if (!adaptive) path = path.Prefix(s.TravelDistance);
                }
                if (s.IsTeleportation)
                {
                    // Fade-in can occur at every point of the end interval, not just its
                    // maximum-grind endpoint. Require that entire landing box contact-free.
                    var landing = EndpointBounds(p, lo[i], hi[i]);
                    if (!simulator.IsContactFree(position, new Bounds2(landing.LX, landing.LY, landing.HX, landing.HY), s.ExpectedAngle)) return false;
                    var flight = simulator.Teleport(position, path, s.ExpectedAngle, health);
                    if (!flight.Success) return false; health = flight.Health; minimum = Math.Min(minimum, flight.Minimum);
                }
                else if (!Sweep(simulator, position, path, s.ExpectedAngle, ref health, ref minimum)) return false;
                if (s.StirToEnd) error = error.Add(EndpointBounds(p, lo[i], hi[i]).Shift(p.EndAtGrind(s.GrindFraction) * -1));
                else if (adaptive) { StraightDirection(p.Full, out var direction); error = error.PerpendicularProjection(direction); }
                position = s.ExpectedPosition!.Value;
                tolerances[i] = Math.Max(0.02f, error.Radius + 0.002f);
            }
            else if (s.Action == RecipeAction.Pour)
            {
                var end = s.ExpectedPosition!.Value; var origin = request.World.BasePosition;
                var ray = position - origin; var target = request.Target.Position - origin;
                var total2 = Point2.Dot(ray, ray);
                var nominalFraction = total2 > 1e-10f ? Math.Max(0, Math.Min(1, Point2.Dot(request.Target.Position - position, origin - position) / total2)) : 0;
                var nominalNearest = position + (origin - position) * nominalFraction;
                var lastPour = IsLastPour(steps, i);
                if (lastPour && nominalNearest.DistanceTo(end) < 0.025f && total2 > 1e-10f)
                {
                    var box = error.Shift(ray); var dot = box.Dot(target);
                    float QuadraticMinimum(float l, float h, float t) { var x = Math.Max(l, Math.Min(h, t * 0.5f)); return x * x - t * x; }
                    if (dot.Lo < 0 || QuadraticMinimum(box.LX, box.HX, target.X) + QuadraticMinimum(box.LY, box.HY, target.Y) < 0) return false;
                    var cross = box.Dot(new Point2(-target.Y, target.X));
                    var lowCross = cross.Lo <= 0 && cross.Hi >= 0 ? 0 : Math.Min(Math.Abs(cross.Lo), Math.Abs(cross.Hi));
                    dmax = Math.Max(Math.Abs(cross.Lo), Math.Abs(cross.Hi)) / Math.Max(1e-8f, box.MinimumRadius) + 0.00001f;
                    dmin = Math.Max(0, lowCross / Math.Max(1e-8f, box.Radius) - 0.00001f);
                    // Include the printed nominal stop and its small radial offset as well.
                    dmax += end.DistanceTo(nominalNearest);
                    adaptiveEnd = true;
                    if (dmax + end.DistanceTo(request.Target.Position) > maximumError + 0.0001f) return false;
                    error = new Box(-dmax, -dmax, dmax, dmax).Shift(request.Target.Position - end);
                }
                else
                {
                    var fraction = ray.Length > 1e-8f ? position.DistanceTo(end) / ray.Length : 0;
                    error = error.Scale(Math.Max(0, 1 - fraction));
                }
                if (!Sweep(simulator, position, new Polyline(new[] { new Point2(0, 0), end - position }), s.ExpectedAngle, ref health, ref minimum)) return false;
                position = end; tolerances[i] = Math.Max(0.02f, error.Radius + 0.002f);
            }
            else if (s.Action == RecipeAction.Collect)
            {
                if (!adaptiveEnd)
                {
                    var final = error.Shift(position - request.Target.Position); dmin = final.MinimumRadius; dmax = final.Radius;
                }
            }
        }
        var angle = Math.Abs(TierRules.DeltaAngle(candidate.Angle, request.Target.Rotation));
        if (!TierRangeMatches(request, candidate.Plan.PredictedTier, dmin, dmax, angle, angle)) return false;
        certificate = new GrindCertificate(dmin, dmax, angle, angle, Bottleneck(steps, lo, hi), minimum, true);
        return true;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MapGeometry,MapGeometry> SafetyMaps=new();
    private static MapGeometry CreateSafetyMap(MapGeometry source)=>SafetyMaps.GetValue(source,BuildSafetyMap);
    private static MapGeometry BuildSafetyMap(MapGeometry source)
    {
        var zones = source.Zones.Where(z => z.Kind != ZoneKind.Heal).Select(z => z.Kind == ZoneKind.Swamp ?
            ZoneShape.Box(ZoneKind.Excluded, new Point2((z.Bounds.MinX + z.Bounds.MaxX) / 2, (z.Bounds.MinY + z.Bounds.MaxY) / 2),
                new Point2(1, 0), new Point2(0, 1), new Point2((z.Bounds.MaxX - z.Bounds.MinX) / 2, (z.Bounds.MaxY - z.Bounds.MinY) / 2)) : z);
        return new MapGeometry(source.Version, source.Bounds, zones, source.Forcefield, source.Vortexes);
    }

    private static bool StraightDirection(Polyline path, out Point2 direction)
    {
        var length = path.End.Length; direction = length > 1e-8f ? path.End / length : default;
        if (length < 1e-8f) return false;
        for (var i = 0; i < path.Points.Count; i++)
            if (Math.Abs(Point2.Cross(direction, path.Points[i])) > 0.000005f || Point2.Dot(direction, path.Points[i]) < 0) return false;
        return Math.Abs(path.Length - length) < 0.00001f;
    }

    private static bool IsLastPour(IReadOnlyList<RecipeStep> steps, int index)
    { for (var i = index + 1; i < steps.Count; i++) if (steps[i].Action != RecipeAction.Collect) return false; return true; }

    private static bool Sweep(BrewingSimulator simulator, Point2 position, Polyline path, float angle, ref float health, ref float minimum)
    {
        if (simulator.IsContactFree(position, path.Bounds, angle)) return true;
        for (var i = 1; i < path.Points.Count; i++)
        {
            var moved = simulator.Move(position + path.Points[i - 1], position + path.Points[i], angle, health);
            if (!moved.Success) return false; health = moved.Health; minimum = Math.Min(minimum, moved.Minimum);
        }
        return true;
    }

    public static bool TierRangeMatches(SearchRequest request, int tier, float dmin, float dmax, float amin, float amax)
    {
        if (dmax + request.World.Physics.Offset.Length > request.ContactRadius) return false;
        var d = request.World.Tiers.Distance.ValueRange(dmin, dmax); var a = request.World.Tiers.Angle.ValueRange(amin, amax);
        return tier == 3 ? d.Minimum + a.Minimum >= 1.002f : tier == 2 ? d.Minimum + a.Minimum >= request.World.Tiers.Middle && d.Maximum + a.Maximum < 1 :
            tier == 1 && d.Maximum + a.Maximum < request.World.Tiers.Middle;
    }
}
