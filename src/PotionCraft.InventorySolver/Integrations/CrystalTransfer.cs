using System;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;

namespace PotionCraftInventorySolver.Integrations;

// Only the game can consume an armed TeleportationFixedHint. Keep the selected
// crystal's endpoints and the length of the untouched queue across the animation.
internal sealed class CrystalTransfer
{
    private readonly int _count;
    private readonly Point2 _end;
    private readonly float _tail;
    private readonly float _tolerance;
    internal bool InFlight { get; private set; }
    internal enum Command { Wait, Nudge, Landed }

    internal CrystalTransfer(RecipeStep step, BrewMotion motion, Point2 position, Point2 start, Point2 end, float length)
    {
        _count = motion.PendingCrystals;
        _end = end;
        _tail = motion.CrystalTail - length;
        _tolerance = step.PositionTolerance;
        if (_count < 1 || motion.Teleporting || !(length > 0) ||
            !(Math.Abs(motion.RemainingPathLength - motion.CrystalTail) <= .0001f) ||
            !(position.DistanceTo(start) <= .025f))
            throw new InvalidOperationException("晶体不在当前路径起点，已停止搅拌");
        if (!(_tail >= -AutomaticStepProgress.PathTolerance) ||
            step.ExpectedRemainingPathLength is { } expectedTail &&
                !(Math.Abs(_tail - expectedTail) <= AutomaticStepProgress.PathTolerance) ||
            step.ExpectedPosition is { } expected && !(end.DistanceTo(expected) <= _tolerance))
            throw new InvalidOperationException("晶体出口或后续路径与计划不符，未触发传送");
    }

    internal Command Observe(bool armed, bool settled, BrewMotion motion, Point2 position)
    {
        if (armed)
        {
            if (InFlight || motion.Teleporting || motion.PendingCrystals != _count)
                throw new InvalidOperationException("晶体状态已改变，停止搅拌");
            // Wait for FixedUpdate to consume the input. An empty hint in front
            // may consume the first nudge without firing the crystal.
            return settled ? Command.Nudge : Command.Wait;
        }

        InFlight = true;
        if (motion.Teleporting || !settled) return Command.Wait;
        if (motion.PendingCrystals != _count - 1 ||
            !(position.DistanceTo(_end) <= _tolerance) ||
            !(Math.Abs(motion.RemainingPathLength - _tail) <= AutomaticStepProgress.PathTolerance))
            throw new InvalidOperationException("晶体落点或剩余路径异常，请按当前锅重新求解");
        return Command.Landed;
    }
}
