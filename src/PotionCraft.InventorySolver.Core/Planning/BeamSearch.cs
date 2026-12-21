using System.Threading;
namespace PotionCraftInventorySolver.Core.Planning;

// Compatibility entry point. Use the same algorithm selection as the in-game panel.
public sealed class BeamSearch
{
    public SearchOutcome Search(SearchRequest request, SearchOptions? options = null, CancellationToken cancellation = default,
        SearchRevision? revision = null, long expectedRevision = 0) =>
        new CooperativeSearchEngine().Search(request, options, cancellation, revision, expectedRevision);
    public static float MinimumAngleOnPourArc(float angle, float baseAngle, float target) =>
        HybridAStarSearch.MinimumAngleOnPourArc(angle, baseAngle, target);
    public static bool IsSupportedBase(string baseId) => HybridAStarSearch.IsSupportedBase(baseId);
}
