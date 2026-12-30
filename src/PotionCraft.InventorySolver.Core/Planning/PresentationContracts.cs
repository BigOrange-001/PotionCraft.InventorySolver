using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public enum SolverStatus
{
    NotStarted, Calculating, Tier3PlanReady, OrderPlanReady, Tier3Reached, BudgetExhaustedFallback, BudgetExhausted,
    KnownImpossible, Unsupported, Cancelled, Unavailable, Stale
}

public enum RecipeAction { Ingredient, Stir, Pour, Collect, Teleport, Salt, Vortex, VortexPulse, VortexArc }

public sealed class RecipeStep
{
    public RecipeStep(string ingredientId, string name, float grindFraction, string instruction, Point2? expectedPosition,
        RecipeAction action = RecipeAction.Ingredient, float expectedAngle = 0, float travelDistance = 0, bool stirToEnd = true,
        bool minimumGrind = false, bool isTeleportation = false, int amount = 1, float targetHeat = 0,
        float? expectedRemainingPathLength = null, GrindInterval? grindInterval = null, float positionTolerance = 0.02f, bool adaptiveStir = false,
        bool queueOnly = false)
    {
        IngredientId = ingredientId; Name = name; GrindFraction = grindFraction;
        Instruction = instruction; ExpectedPosition = expectedPosition;
        Action = action; ExpectedAngle = expectedAngle; TravelDistance = travelDistance; StirToEnd = stirToEnd;
        MinimumGrind = minimumGrind; IsTeleportation = isTeleportation; Amount = amount; TargetHeat = targetHeat;
        ExpectedRemainingPathLength = expectedRemainingPathLength;
        GrindInterval = grindInterval; PositionTolerance = Math.Max(0.02f, positionTolerance);
        AdaptiveStir = adaptiveStir;
        QueueOnly = queueOnly;
    }
    public string IngredientId { get; }
    public string Name { get; }
    public float GrindFraction { get; }
    public string Instruction { get; }
    public Point2? ExpectedPosition { get; }
    // On a partial vortex turn ExpectedPosition is an input to the heat
    // controller. Its projection on the tangent can be correct even when
    // the spiral never crosses that exact point. Compare live drift with
    // the measured endpoint without changing the control or its tolerance.
    private Point2? _arcLanding;
    public Point2? ExpectedLanding => _arcLanding ?? ExpectedPosition;
    internal RecipeStep WithArcLanding(Point2? endpoint)
    {
        if (Action != RecipeAction.VortexArc || !endpoint.HasValue) return this;
        var copy = (RecipeStep)MemberwiseClone();
        copy._arcLanding = endpoint;
        return copy;
    }
    public RecipeAction Action { get; }
    public float ExpectedAngle { get; }
    public float TravelDistance { get; }
    public bool StirToEnd { get; }
    public bool MinimumGrind { get; }
    public bool IsTeleportation { get; }
    public int Amount { get; }
    public float TargetHeat { get; }
    public float? ExpectedRemainingPathLength { get; }
    public GrindInterval? GrindInterval { get; }
    public float PositionTolerance { get; }
    public bool AdaptiveStir { get; }
    public bool QueueOnly { get; }
}

public sealed class RecipePlan
{
    public RecipePlan(long snapshotSequence, string targetId, IEnumerable<RecipeStep> steps, string consumption, int predictedTier = 3,
        float minimumHealth = 1, bool meetsOrder = true, int saltGrains = 0, bool usesVortex = false,
        int goalTier = 3, int? mandatoryTier = null, GrindCertificate? grindCertificate = null,
        MaterialCost? materialCost = null, OptimizationMode optimization = OptimizationMode.CostFirst, bool rankBySalt = false)
    {
        SnapshotSequence = snapshotSequence; TargetId = targetId; Steps = Frozen.Copy(steps); Consumption = consumption;
        PredictedTier = predictedTier; MinimumHealth = minimumHealth; MeetsOrder = meetsOrder;
        SaltGrains = saltGrains; UsesVortex = usesVortex; RankBySalt = rankBySalt;
        GoalTier = goalTier; MandatoryTier = mandatoryTier;
        GrindCertificate = grindCertificate?.ForSteps(Steps); MaterialCost = materialCost; Optimization = optimization;
        foreach (var step in Steps) { if (step.Action == RecipeAction.Ingredient) IngredientCount++; TravelDistance += step.TravelDistance; }
    }
    public long SnapshotSequence { get; }
    public string TargetId { get; }
    public IReadOnlyList<RecipeStep> Steps { get; }
    public string Consumption { get; }
    public int PredictedTier { get; }
    public float MinimumHealth { get; }
    public bool MeetsOrder { get; }
    public int SaltGrains { get; }
    public bool RankBySalt { get; }
    public bool UsesVortex { get; }
    public int GoalTier { get; }
    public int? MandatoryTier { get; }
    public bool IsFallback => PredictedTier != GoalTier;
    public int IngredientCount { get; }
    // Most provisional plans never tie on both price and count. Only
    // enumerate distinct ingredients on demand, using the frozen steps.
    private int _ingredientKinds = -1;
    internal int IngredientKinds
    {
        get
        {
            if (IngredientCount < 2) return IngredientCount;
            if (_ingredientKinds >= 0) return _ingredientKinds;
            var kinds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var step in Steps)
                if (step.Action == RecipeAction.Ingredient) kinds.Add(step.IngredientId);
            return _ingredientKinds = kinds.Count;
        }
    }
    internal double RankedCost => RankBySalt ? SaltGrains : MaterialCost?.Complete == true ? MaterialCost.Added : double.PositiveInfinity;
    public float TravelDistance { get; }
    public GrindCertificate? GrindCertificate { get; }
    public MaterialCost? MaterialCost { get; }
    public OptimizationMode Optimization { get; }
}
