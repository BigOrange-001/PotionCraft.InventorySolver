using System;

namespace PotionCraftInventorySolver.Core.Model;

/// <summary>
/// Distinguishes active stirring/pouring/teleportation from a stationary residual dashed path.
/// Potion Craft stops path deletion once lengthToDeleteFromPath drops below 0.001f without clearing it,
/// so tiny positive residuals remain even after the bottle comes completely to rest.
/// </summary>
public static class BrewStabilityGuard
{
    public const float ActiveStirringThreshold = 0.0001f;
    public const float ActivePouringThreshold = 0.0001f;
    public const float ActivePathDeletionThreshold = 0.00105f;
    public const float ActiveRotationDeltaDegrees = 0.05f;
    public const float ActivePositionLagSquared = 0.0001f;

    public static bool IsStable(
        float stirringValue,
        float pouringValue,
        bool isMovingByLadleStarted,
        float lengthToDeleteFromPath,
        bool isTeleporting,
        float rotationDeltaDegrees,
        float positionLagSquared)
    {
        return MathF.Abs(stirringValue) <= ActiveStirringThreshold &&
               MathF.Abs(pouringValue) <= ActivePouringThreshold &&
               !isMovingByLadleStarted &&
               lengthToDeleteFromPath <= ActivePathDeletionThreshold &&
               !isTeleporting &&
               MathF.Abs(rotationDeltaDegrees) <= ActiveRotationDeltaDegrees &&
               positionLagSquared <= ActivePositionLagSquared;
    }
}
