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
    private void Evaluate(Node node)
    {
        if (!_constraints.TerminalMaterialsSatisfied(node.Used)) return;
        AddCandidate(node);
        TryRotationSalts(node);
        EvaluateBaseAngle(node);
        if (!NearGoalGeometry(node.Position)) return;
        var fractionCount = TerminalPourFractions(node);
        for (var i = 0; i < fractionCount; i++)
        {
            CheckBudget();
            var poured = PourNode(node, _pourFractions[i]);
            if (poured != null) { AddCandidate(poured); TryRotationSalts(poured); EvaluateBaseAngle(poured); }
        }
    }

    private readonly float[] _pourFractions = new float[24];
    private readonly (float Distance, int Tier, float Power)[] _pourProbes = new (float, int, float)[33];
    private int TerminalPourFractions(Node node)
    {
        var displacement = _request.World.BasePosition - node.Position; var total = displacement.Length;
        if (total < 0.00001f) return 0;
        var direction = displacement / total;
        var targetDelta = _request.Target.Position - node.Position;
        var projection = Point2.Dot(targetDelta, direction);
        var radius = _request.ContactRadius + _request.World.Physics.Offset.Length;
        var lateral2 = Math.Max(0, Point2.Dot(targetDelta, targetDelta) - projection * projection);
        if (lateral2 > radius * radius) return 0;
        var half = (float)Math.Sqrt(radius * radius - lateral2);
        var start = Math.Max(0, projection - half); var end = Math.Min(total, projection + half);
        if (start > end) return 0;
        var count = 0;
        void Include(float distance)
        {
            var f = Math.Max(0, Math.Min(1, distance / total)); if (f <= 0.00001f) return;
            for (var j = 0; j < count; j++) if (Math.Abs(_pourFractions[j] - f) < 0.0000001f) return;
            _pourFractions[count++] = f;
        }
        Include(projection); Include(projection - 0.01f); Include(projection + 0.01f);
        var probes = 0;
        for (var i = 0; i <= 32; i++)
        {
            var distance = start + (end - start) * i / 32;
            var point = node.Position + direction * distance;
            var angle = node.Angle + BrewingSimulator.PourRotation(node.Position, point, _request.World.BasePosition,
                node.Angle, _request.World.BaseAngle, _request.World.PourDegreesPerUnit);
            if ((point + _request.World.Physics.Offset.Rotate(angle)).DistanceTo(_request.Target.Position) > _request.ContactRadius) continue;
            var angular = Math.Abs(TierRules.DeltaAngle(angle, _request.Target.Rotation));
            var d = point.DistanceTo(_request.Target.Position);
            _pourProbes[probes++] = (distance, _request.World.Tiers.Tier(d, angular, float.PositiveInfinity), _request.World.Tiers.RawPower(d, angular));
        }
        for (var tier = 0; tier <= 3; tier++)
        {
            var matches = 0; var first = -1; var last = -1; var best = -1;
            for (var i = 0; i < probes; i++) if (_pourProbes[i].Tier == tier)
            { matches++; if (first < 0) first = i; last = i; if (best < 0 || _pourProbes[i].Power > _pourProbes[best].Power) best = i; }
            if (matches == 0) continue;
            Include(_pourProbes[first].Distance); Include(_pourProbes[last].Distance); Include(_pourProbes[best].Distance);
            var middle = matches / 2;
            for (var i = 0; i < probes; i++) if (_pourProbes[i].Tier == tier && middle-- == 0) { Include(_pourProbes[i].Distance); break; }
        }
        Array.Sort(_pourFractions, 0, count); return count;
    }

    private void EvaluateBaseAngle(Node node)
    {
        if (node.Position.DistanceTo(_request.World.BasePosition) > 0.00001f || _request.World.PourDegreesPerUnit <= 0) return;
        var relative = TierRules.DeltaAngle(node.Angle, _request.Target.Rotation);
        if (Math.Abs(relative) < 0.001f || MinimumAngleOnPourArc(node.Angle, _request.World.BaseAngle, _request.Target.Rotation) > 0.001f) return;
        var poured = PourNode(node, 1, Math.Abs(relative) / _request.World.PourDegreesPerUnit);
        if (poured != null) { AddCandidate(poured); TryRotationSalts(poured); }
    }

    private bool CanUseRotationSalts() => _request.AllowRotationSalts && !_constraints.ForbidsSalts;

    private void TryRotationSalts(Node node)
    {
        if (!CanUseRotationSalts() || (_sunStock <= 0 && _moonStock <= 0)) return;
        var distance = node.Position.DistanceTo(_request.Target.Position);
        if (distance > _request.ContactRadius + _request.World.Physics.Offset.Length + 0.01f) return;
        var contactDist = (node.Position + _request.World.Physics.Offset.Rotate(node.Angle)).DistanceTo(_request.Target.Position);
        var curAngular = Math.Abs(TierRules.DeltaAngle(node.Angle, _request.Target.Rotation));
        var curTier = contactDist <= _request.ContactRadius ? _request.World.Tiers.Tier(distance, curAngular, float.PositiveInfinity) : 0;
        if (curTier == _maxAllowedTier && (curTier != 3 || _request.World.Tiers.RawPower(distance, curAngular) >= 1.002f)) return;
        var salts = _request.World.Salts;
        for (var tier = _maxAllowedTier; tier >= 1; tier--)
        {
            if (curTier == tier && tier != 3) continue;
            if (tier == 3 && _request.World.Tiers.RawPower(distance, 0) < 1 ||
                tier == 2 && _request.World.Tiers.RawPower(distance, 0) < _request.World.Tiers.Middle) continue;
            TrySaltDirection(node, distance, salts.SunId, salts.SunName, salts.SunDeltaDegrees, _sunStock - node.SunUsed, tier);
            TrySaltDirection(node, distance, salts.MoonId, salts.MoonName, salts.MoonDeltaDegrees, _moonStock - node.MoonUsed, tier);
        }
    }

    private void TrySaltDirection(Node node, float distance, string saltId, string saltName, float deltaPerGrain, int stock, int desiredTier)
    {
        if (desiredTier == _goalTier) stock = AffordableSaltGrains(node, saltId, stock);
        if (stock <= 0 || string.IsNullOrEmpty(saltId) || Math.Abs(deltaPerGrain) < 1e-5f) return;
        var signedTargetDelta = TierRules.DeltaAngle(node.Angle, _request.Target.Rotation);
        var directional = deltaPerGrain > 0
            ? (signedTargetDelta >= 0 ? signedTargetDelta : signedTargetDelta + 360f)
            : (signedTargetDelta <= 0 ? signedTargetDelta : signedTargetDelta - 360f);
        var idealK = Math.Max(0, directional / deltaPerGrain);

        var maxK = Math.Min(stock, 1200);
        var startK = 1;
        var endK = desiredTier == 3 ? Math.Min(maxK, (int)Math.Ceiling(idealK) + 5) : maxK;
        var chosenK = 0;
        for (var k = startK; k <= endK; k++)
        {
            if ((k & 63) == 0) CheckBudget();
            var angle = ((node.Angle + k * deltaPerGrain) % 360 + 360) % 360;
            var contactDist = (node.Position + _request.World.Physics.Offset.Rotate(angle)).DistanceTo(_request.Target.Position);
            if (contactDist > _request.ContactRadius) continue;
            var angular = Math.Abs(TierRules.DeltaAngle(angle, _request.Target.Rotation));
            var tier = _request.World.Tiers.Tier(distance, angular, float.PositiveInfinity);
            if (tier != desiredTier) continue;
            if (chosenK == 0) chosenK = k;
            if (tier != 3 || _request.World.Tiers.RawPower(distance, angular) >= 1.002f)
            { chosenK = k; break; }
        }
        if (chosenK <= 0) return;
        var rot = _simulator.RotateInPlace(node.Position, node.Angle, chosenK * deltaPerGrain, node.Health);
        _expanded++;
        if (!rot.Success) return;
        var salted = node.Copy();
        salted.Angle = ((node.Angle + chosenK * deltaPerGrain) % 360 + 360) % 360;
        salted.Health = rot.Health;
        salted.Minimum = Math.Min(node.Minimum, rot.Minimum);
        salted.SaltGrains += chosenK;
        if (saltId == _request.World.Salts.SunId) salted.SunUsed += chosenK; else salted.MoonUsed += chosenK;
        salted.RawCost += chosenK * _prices.Price(saltId);
        salted.SaltCost += chosenK * _prices.Price(saltId);
        salted.ProtectedCost += chosenK * _prices.ProtectedPrice(saltId);
        // This terminal-only node is never offered back to the frontier: the next
        // action is collection. Replay still rotates the real unused tail. Avoid
        // allocating that entire polyline for every trial salt count here.
        salted.Steps.Add(new RecipeStep(saltId, saltName + " ×" + chosenK + " 粒", 0,
            "加入 " + chosenK + " 粒" + saltName + "调整角度至 " + salted.Angle.ToString("F1", CultureInfo.InvariantCulture) + "°",
            salted.Position, RecipeAction.Salt, salted.Angle, 0, true, false, false, chosenK));
        AddCandidate(salted);
    }

    private void AddCandidate(Node node)
    {
        if (node.RawCost > _options.GoldLimit + .000001) return;
        var distance = node.Position.DistanceTo(_request.Target.Position);
        if (distance > _request.ContactRadius + _request.World.Physics.Offset.Length) return;
        // Final bellows heating reaches Heat = 1. Reject any terminal point inside a vortex trigger
        // to avoid unintended suction during collection.
        if (!_simulator.Move(node.Position, node.Position, node.Angle, node.Health).Success) return;
        if (_simulator.TouchingVortex(node.Position, node.Angle) != null) return;
        var angular = Math.Abs(TierRules.DeltaAngle(node.Angle, _request.Target.Rotation));
        var power = _request.World.Tiers.RawPower(distance, angular);
        var contactDistance = (node.Position + _request.World.Physics.Offset.Rotate(node.Angle)).DistanceTo(_request.Target.Position);
        var tier = contactDistance <= _request.ContactRadius - 0.0001f ? _request.World.Tiers.Tier(distance, angular, float.PositiveInfinity) : 0;
        if (tier == 0) return;
        if (_request.Snapshot.Brew!.CollectedEffects.Count + tier > 5 || tier > _maxAllowedTier) return;
        var meets = _constraints.TierSatisfiesMandatory(tier);
        if (_constraints.MandatoryTier.HasValue && tier > _constraints.RequiredTier) return;
        if (tier == _goalTier && ExceedsGoldBound(node.RawCost, node.Cost)) return;
        var count = 0; SearchCandidate? worst = null;
        foreach (var previous in _candidates)
        {
            if (previous.Plan.PredictedTier != tier) continue;
            count++; worst = previous;
            if (previous.Plan.IngredientCount == node.Cost && previous.Plan.SaltGrains == node.SaltGrains &&
                (previous.Plan.MaterialCost?.Added ?? double.PositiveInfinity) <= node.RawCost + 1e-8 &&
                previous.Plan.Steps.Count == node.Steps.Count + 1 && previous.Position.DistanceTo(node.Position) < 0.0001f &&
                Math.Abs(TierRules.DeltaAngle(previous.Angle, node.Angle)) < 0.01f && previous.Plan.MinimumHealth >= node.Minimum &&
                _certified.TryGetValue(previous, out var certifiedPrevious) && certifiedPrevious.Plan.GrindCertificate?.HasNarrowStep == false) return;
        }
        // Most swept points cannot improve the bounded candidate pool. Reject them before
        // copying action history, formatting summaries or constructing public immutable plans.
        var incomingDirect = DirectExecution(node.Steps);
        var directCount = _candidates.Count(c => c.Plan.PredictedTier == tier && DirectExecution(c.Plan));
        var allowWiderAlternative = incomingDirect && directCount < 2 ||
            worst != null && _certified.TryGetValue(worst, out var certifiedWorst) && certifiedWorst.Plan.GrindCertificate?.HasNarrowStep == true;
        if (!allowWiderAlternative && count >= 4 && worst != null && BoundCost(node) >
            (_optimization == OptimizationMode.CountFirst ? worst.Plan.IngredientCount : worst.Plan.MaterialCost?.Added ?? worst.Plan.IngredientCount)) return;
        if (_optimization == OptimizationMode.CostFirst && !allowWiderAlternative && count >= 4 && worst?.Plan.MaterialCost is { } prices &&
            node.RawCost == prices.Added && node.ProtectedCost >= prices.ProtectionAdded && node.Cost >= worst.Plan.IngredientCount &&
            node.SaltGrains >= worst.Plan.SaltGrains && node.Distance > worst.Plan.TravelDistance + 0.0001f && (tier != 3 || power <= worst.Power)) return;
        if (_optimization == OptimizationMode.CountFirst && !allowWiderAlternative && count >= 4 && worst != null && (node.Cost > worst.Plan.IngredientCount ||
            node.Cost == worst.Plan.IngredientCount && node.RawCost > (worst.Plan.MaterialCost?.Added ?? double.PositiveInfinity) + 1e-8 ||
            node.Cost == worst.Plan.IngredientCount && Math.Abs(node.RawCost - (worst.Plan.MaterialCost?.Added ?? node.RawCost)) <= 1e-8 && node.SaltGrains > worst.Plan.SaltGrains ||
            node.Cost == worst.Plan.IngredientCount && Math.Abs(node.RawCost - (worst.Plan.MaterialCost?.Added ?? node.RawCost)) <= 1e-8 && node.SaltGrains == worst.Plan.SaltGrains && node.Distance > worst.Plan.TravelDistance + 0.0001f &&
                (tier != 3 || power <= worst.Power))) return;
        var steps = new List<RecipeStep>(node.Steps);
        if (steps.Count > 0)
        {
            var last = steps[^1];
            var profile = _profiles.FirstOrDefault(p => p.Definition.Id == last.IngredientId);
            // A minimum is permitted only immediately before collection. Node/frontier steps
            // themselves always keep exact grinding, even when this candidate is copied.
            if (last.Action == RecipeAction.Ingredient && !last.QueueOnly && !last.IsTeleportation &&
                (!last.StirToEnd || last.GrindFraction > 0 && last.GrindFraction < 1) && profile?.HasCacheDifference == false)
                steps[^1] = new RecipeStep(last.IngredientId, last.Name, last.GrindFraction,
                    "至少研磨到所示比例后加入一份，冷锅搅拌至指定坐标后立即停手", last.ExpectedPosition, last.Action,
                    last.ExpectedAngle, last.TravelDistance, false, true, false, last.Amount, last.TargetHeat, last.ExpectedRemainingPathLength);
        }
        steps.Add(new RecipeStep("effect:" + _request.Target.EffectId, "拉风箱收集 " + tier + " 级", 0,
            "确认原版药瓶显示 " + tier + " 级；停止搅拌和倒基底后拉风箱。未对齐请重算", node.Position, RecipeAction.Collect, node.Angle));
        var consumption = PlanSummary.Consumption(steps);
        var usesVortex = steps.Any(s => s.Action == RecipeAction.Vortex || s.Action == RecipeAction.VortexPulse);
        var plan = new RecipePlan(_request.Snapshot.Sequence, _request.Target.Id, steps, consumption, tier, node.Minimum, meets, node.SaltGrains, usesVortex,
            _goalTier, _constraints.MandatoryTier, materialCost: _prices.Estimate(steps), optimization: _planOptimization);
        var candidate = new SearchCandidate(plan, node.Position, node.Angle, power);
        if (_candidates.Any(c => c.Plan.PredictedTier == tier && c.Plan.Steps.Count == plan.Steps.Count && c.Position.DistanceTo(node.Position) < 0.0001f &&
            c.Plan.Consumption == consumption && Math.Abs(TierRules.DeltaAngle(c.Angle, node.Angle)) < 0.01f && SameGrinding(c.Plan.Steps, steps))) return;
        if (!ReachabilitySearch.ToleratesDrift(_request, plan, () => _watch.Elapsed.TotalSeconds >= _sliceEnd,
            checkpoint: Check)) return;
        _candidates.Add(candidate);
        _options.SharedPool?.Publish(_request,candidate);
        if (!_diagnostics.FirstCandidateSeconds.HasValue) _diagnostics.FirstCandidateSeconds = _watch.Elapsed.TotalSeconds;
        if (meets && tier == _goalTier && !_diagnostics.FirstGoalSeconds.HasValue)
            _diagnostics.FirstGoalSeconds = _watch.Elapsed.TotalSeconds;
        _candidates.Sort((a, b) =>
        {
            var ca = _certified.TryGetValue(a, out var certifiedA) ? certifiedA : a;
            var cb = _certified.TryGetValue(b, out var certifiedB) ? certifiedB : b;
            if (ca.Plan.GrindCertificate == null && cb.Plan.GrindCertificate == null &&
                ca.Plan.PredictedTier == cb.Plan.PredictedTier && ca.Plan.MeetsOrder == cb.Plan.MeetsOrder &&
                (ca.Plan.MaterialCost?.Complete != true || cb.Plan.MaterialCost?.Complete != true ||
                 Math.Abs(ca.Plan.MaterialCost.Added-cb.Plan.MaterialCost.Added)<0.000001) &&
                Math.Abs(CandidateVerification.PrimaryCost(ca.Plan) - CandidateVerification.PrimaryCost(cb.Plan)) < 0.00001)
            {
                var hardStops = InteriorStops(ca.Plan).CompareTo(InteriorStops(cb.Plan));
                if (hardStops != 0) return hardStops;
            }
            return CandidateVerification.Compare(ca, cb);
        });
        // Reserve native-verification alternatives at every reachable tier. A near-threshold
        // III candidate rejected on the main thread must not evict the only safe II/I plan.
        for (var grade = 3; grade >= 1; grade--)
        {
            var sameGrade = _candidates.Where(c => c.Plan.PredictedTier == grade).ToArray();
            var directAvailable = sameGrade.Count(c => DirectExecution(c.Plan));
            var complexAvailable = sameGrade.Length - directAvailable;
            var directKept = 0; var complexKept = 0;
            for (var i = 0; i < _candidates.Count; i++)
            {
                if (_candidates[i].Plan.PredictedTier != grade) continue;
                var direct = DirectExecution(_candidates[i].Plan);
                var countKept = direct ? ++directKept : ++complexKept;
                var capacity = direct ? Math.Max(2, 4 - complexAvailable) : Math.Max(2, 4 - directAvailable);
                if (countKept > capacity) _candidates.RemoveAt(i--);
            }
        }
    }

    private static bool DirectExecution(RecipePlan plan) => DirectExecution(plan.Steps);
    private static int InteriorStops(RecipePlan plan) => plan.Steps.Count(s => s.Action == RecipeAction.Ingredient &&
        !s.MinimumGrind && s.GrindFraction > 0 && s.GrindFraction < 1);
    private static bool DirectExecution(IEnumerable<RecipeStep> steps)
    {
        var stopped = false;
        foreach (var step in steps)
        {
            if (step.QueueOnly || step.Action != RecipeAction.Ingredient && step.Action != RecipeAction.Pour && step.Action != RecipeAction.Collect) return false;
            if (step.Action != RecipeAction.Ingredient) continue;
            if (stopped) return false;
            stopped = !step.StirToEnd;
        }
        return true;
    }
    private static bool SameGrinding(IReadOnlyList<RecipeStep> a, IReadOnlyList<RecipeStep> b)
    {
        for (var i = 0; i < a.Count; i++)
            if (a[i].Action != b[i].Action || a[i].QueueOnly != b[i].QueueOnly ||
                a[i].StirToEnd != b[i].StirToEnd || a[i].MinimumGrind != b[i].MinimumGrind ||
                a[i].Amount != b[i].Amount || a[i].TargetHeat != b[i].TargetHeat ||
                Math.Abs(a[i].GrindFraction - b[i].GrindFraction) > 0.00001f) return false;
        return true;
    }

}
