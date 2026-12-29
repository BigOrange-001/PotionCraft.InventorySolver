using System;

namespace PotionCraftInventorySolver.Core.Planning;

// Values are captured once per click so a settings change cannot resize live queues.
public sealed class SearchBudget
{
    public const int DefaultSeconds = 20, MaxSeconds = 300, DefaultMemoryMiB = 512;
    public const double SegmentSeconds = 5;
    public SearchBudget(int seconds = DefaultSeconds, bool segmented = true, int memoryMiB = DefaultMemoryMiB,
        bool enableHybridAStar = false, bool adaptiveStop = true, int gapPercent = 0)
    {
        Seconds = Math.Clamp(seconds, 1, MaxSeconds);
        Segmented = segmented;
        EnableHybridAStar = enableHybridAStar;
        AdaptiveStop = adaptiveStop;
        GapPercent = Math.Clamp(gapPercent, 0, 5);
        MemoryMiB = (Math.Clamp(memoryMiB, 64, 4096) + 32) / 64 * 64;
    }
    public int Seconds { get; }
    public bool Segmented { get; }
    public bool EnableHybridAStar { get; }
    public bool AdaptiveStop { get; }
    public int GapPercent { get; }
    public int MemoryMiB { get; }

    internal static float DistanceToGoal(SearchRequest request) =>
        request.Target.Position.DistanceTo(request.Snapshot.Brew?.Position ?? request.World.BasePosition);

    // Check cheap, unrotated targets sooner. If two short passes don't settle
    // the problem, restore the normal slice so deeper work can still progress.
    private double SliceSeconds(int round, SearchRequest? request)
    {
        if (!Segmented) return Seconds;
        if (AdaptiveStop && round < 2 && request != null && request.ExactSkirts == 0 && request.Compound == null &&
            DistanceToGoal(request) <= 18 &&
            Math.Abs(Simulation.TierRules.DeltaAngle(request.Snapshot.Brew?.Angle ?? request.World.BaseAngle,
                request.Target.Rotation)) < 1) return 2;
        return SegmentSeconds;
    }

    public SearchOptions Options(int round, double elapsed, SearchRequest? request = null) => new SearchOptions(
        Math.Max(0, Math.Min(SliceSeconds(round, request), Seconds - elapsed -
            Math.Min(0.25, Math.Max(0.14,(Seconds - elapsed) * 0.12)))),
        round <= 0 ? 64 : round == 1 ? 192 : 384, !EnableHybridAStar ? SharedParetoPool.MaxCount : round <= 0 ? 15 : round == 1 ? 18 : 24,
        memoryMiB: MemoryMiB, checkpoint: Segmented && round > 0, enableHybridAStar: EnableHybridAStar);

    public bool ShouldAdvance(double elapsed, SolverStatus status, bool rejected, int deferredEdges = 0,
        bool geometryTimedOut = false, bool optimizeSalt = false) => Segmented &&
        // Let the last workers unwind. Reopening the queue for the
        // final fraction of a second spent the reserve a second time.
        Seconds - elapsed >= 0.32 && (rejected || status == SolverStatus.BudgetExhausted ||
        status == SolverStatus.BudgetExhaustedFallback ||
        (deferredEdges > 0 || optimizeSalt) && status is SolverStatus.Tier3PlanReady or SolverStatus.OrderPlanReady ||
        geometryTimedOut && !EnableHybridAStar && status==SolverStatus.Tier3PlanReady);
}

// Admission estimate for retained search structures, not a process RSS limit.
// Count admissions conservatively until the next checkpoint (including replaced nodes).
internal sealed class FrontierBudget
{
    public long Used { get; private set; }
    public bool Full { get; private set; }
    public long Limit { get; private set; }
    public void Reset(int memoryMiB)
    {
        Limit = memoryMiB * 1048576L;
        Used = 0;
        Full = false;
    }
    public bool Admit(long bytes)
    {
        if (Full || bytes > Limit - Used) { Full = true; return false; }
        Used += bytes;
        return true;
    }
}
