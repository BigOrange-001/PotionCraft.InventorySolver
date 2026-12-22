using System;
using System.Threading;

namespace PotionCraftInventorySolver.Core.Planning;

// Selected optional requirements stay binding across every search and continuation.
public sealed class BonusAwareSearch
{
    private readonly RecipeRouteLibrary? _routes;
    internal Action<SearchRequest, SearchCandidate>? FirstSolution { get; set; }
    private CooperativeSearchEngine _engine;
    private SearchRequest? _request, _effective;
    private CompoundPlanner.Frontier _compound = new CompoundPlanner.Frontier();
    public BonusAwareSearch(RecipeRouteLibrary? routes = null)
    { _routes = routes; _engine = new CooperativeSearchEngine(routes); }
    public string? RetainedRevision => _request?.Revision;
    public SearchOutcome Search(SearchRequest request, SearchOptions options, CancellationToken cancellation = default,
        SearchRevision? revision = null, long expectedVersion = 0)
    {
        _request = request; _effective = CustomerBonuses.Apply(request);
        if (_effective.Compound != null)
            return CompoundPlanner.Run(_effective, options, cancellation, revision, expectedVersion, _routes,
                _compound = new CompoundPlanner.Frontier(), FirstSolution);
        _engine = new CooperativeSearchEngine(_routes) { FirstSolution = FirstSolution };
        return WithValidationRequest(_engine.Search(_effective, options, cancellation, revision, expectedVersion));
    }
    public SearchOutcome Continue(SearchOptions options, CancellationToken cancellation = default,
        SearchRevision? revision = null, long expectedVersion = 0)
    {
        if (_request == null) throw new InvalidOperationException("No retained bonus search.");
        _engine.FirstSolution = FirstSolution;
        if (_effective?.Compound != null)
            return CompoundPlanner.Run(_effective, options, cancellation, revision, expectedVersion, _routes, _compound, FirstSolution);
        return WithValidationRequest(_engine.Continue(options, cancellation, revision, expectedVersion));
    }

    private SearchOutcome WithValidationRequest(SearchOutcome result) =>
        new SearchOutcome(result.Status, result.Detail, result.Candidates, result.Expanded, result.Depth,
            result.Seconds, result.Diagnostics, _effective);
}
