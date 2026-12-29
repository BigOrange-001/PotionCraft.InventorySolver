using System;
using System.Threading;
using System.Threading.Tasks;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed class CompletedSearch
{
    public CompletedSearch(SearchRequest request, SearchOutcome outcome) { Request = request; Outcome = outcome; }
    public SearchRequest Request { get; }
    public SearchOutcome Outcome { get; }
}

// Driven from one owning thread. Replacement jobs wait for cancellation of the previous worker.
public sealed class SearchSession : IDisposable
{
    private readonly SearchRevision _revision = new SearchRevision();
    private readonly SolverRoutes? _routes;
    public SearchSession() { }
    public SearchSession(bool useRouteLibrary)
    {
        if (useRouteLibrary) _routes = new SolverRoutes();
    }
    private Task<CompletedSearch>? _task;
    private CancellationTokenSource? _cancellation;
    private SearchRequest? _queued, _running;
    private SearchOptions? _options;
    private BonusAwareSearch? _engine;
    private SearchRequest? _retained;
    private bool _queuedContinue;
    private bool _retryWithoutLibrary;
    private bool _engineUsesHybrid;
    private CompletedSearch? _preview;
    private long _deadlineTicks;
    public void SetDeadline(double remainingSeconds) =>
        _deadlineTicks = System.Diagnostics.Stopwatch.GetTimestamp() +
            (long)(Math.Clamp(remainingSeconds, 0, SearchBudget.MaxSeconds) * System.Diagnostics.Stopwatch.Frequency);
    public bool DeadlineReached => _deadlineTicks > 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= _deadlineTicks;
    private long _workerVersion;
    private bool _disposed;
    public bool IsRunning => _task != null || _queued != null;
    public SearchRequest? ActiveRequest => _queued ?? (_workerVersion == _revision.Current ? _running : null);
    public SearchRequest? RetainedRequest => _retained;

    // Only immutable data crosses the worker boundary. Polling and all native
    // verification remain on the owning thread.
    public CompletedSearch? PollFirst()
    {
        var first = Interlocked.Exchange(ref _preview, null);
        return _task != null && _workerVersion == _revision.Current &&
            _cancellation?.IsCancellationRequested == false ? first : null;
    }

    // A library hit can set a bound in either the single-effect pool or the
    // compound frontier before the main thread sees the native curves. If all
    // candidates failed there, keep the request and deadline, never the bound.
    public bool RejectSkirtLibrary(CompletedSearch completed)
    {
        if (IsRunning || _engine?.Routes == null || completed.Request != _retained ||
            completed.Request.ExactSkirts == 0 || completed.Outcome.Candidates.Count == 0 ||
            completed.Outcome.Diagnostics is not { LibraryAccepted: > 0 }) return false;
        _engine = null;
        _retryWithoutLibrary = true;
        return true;
    }

    public bool TryContinue(SearchRequest request, SearchOptions options)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SearchSession));
        if (IsRunning || _retained?.Revision != request.Revision || _retained.SafeOnly != request.SafeOnly ||
            _retained.AllowVortex != request.AllowVortex || _retained.RainbowCap != request.RainbowCap ||
            _retained.ExactSkirts != request.ExactSkirts ||
            (!_retryWithoutLibrary && _engine?.RetainedRevision != request.Revision) ||
            _engineUsesHybrid != options.EnableHybridAStar) return false;
        _queued = _retained; _options = options; _queuedContinue = !_retryWithoutLibrary; StartQueued(); return true;
    }

    public void Start(SearchRequest request, SearchOptions options)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SearchSession));
        Cancel(); _queued = request; _options = options; StartQueued();
    }
    public void Cancel()
    { _revision.Advance(); _queued = null; _options = null; _queuedContinue = _retryWithoutLibrary = false; _retained = null; _engine = null; _cancellation?.Cancel(); }
    public void Stop()
    {
        if (_disposed) return;
        _queued = null; _options = null; _queuedContinue = false; _cancellation?.Cancel();
    }

    public CompletedSearch? Poll()
    {
        if (_task == null) { StartQueued(); return null; }
        if (!_task.IsCompleted) return null;
        CompletedSearch? completed = null;
        try { var value = _task.GetAwaiter().GetResult(); if (_workerVersion == _revision.Current) { completed = value; _retained = value.Request; } }
        catch (OperationCanceledException)
        {
            if (_workerVersion == _revision.Current && _running != null && _engine?.RetainedRevision == _running.Revision) _retained = _running;
        }
        finally { _task = null; _running = null; _cancellation?.Dispose(); _cancellation = null; }
        StartQueued(); return completed;
    }
    private void StartQueued()
    {
        if (_task != null || _queued == null || _disposed) return;
        var request = _queued; var options = _options!; var expected = _revision.Current;
        var continuing = _queuedContinue;
        var engine = continuing ? _engine! : new BonusAwareSearch { Routes = _retryWithoutLibrary ? null : _routes };
        _retryWithoutLibrary = false;
        _engine = engine; _engineUsesHybrid = options.EnableHybridAStar; _queuedContinue = false;
        _queued = null; _running = request; _cancellation = new CancellationTokenSource();
        if (_deadlineTicks > 0)
        {
            var ticks = _deadlineTicks - System.Diagnostics.Stopwatch.GetTimestamp();
            if (ticks <= 0) _cancellation.Cancel();
            else _cancellation.CancelAfter(TimeSpan.FromSeconds(ticks / (double)System.Diagnostics.Stopwatch.Frequency));
        }
        var cancellation = _cancellation.Token; _workerVersion = expected;
        _preview = null;
        engine.FirstSolution = (validation, candidate) =>
        {
            if (cancellation.IsCancellationRequested || expected != _revision.Current) return;
            var status = PlanSummary.Status(candidate.Plan);
            var result = new SearchOutcome(status, PlanSummary.Describe(candidate.Plan),
                new[] { candidate }, 0, candidate.Plan.IngredientCount, 0, validationRequest: validation);
            Interlocked.Exchange(ref _preview, new CompletedSearch(request, result));
        };
        _task = Task.Run(() => new CompletedSearch(request, continuing ? engine.Continue(options, cancellation, _revision, expected) :
            engine.Search(request, options, cancellation, _revision, expected)), cancellation);
    }
    public void Dispose()
    {
        if (_disposed) return;
        Cancel(); _disposed = true;
        if (_task == null) _cancellation?.Dispose();
        else
        {
            var cancellation = _cancellation;
            // Observe errors even if a scene is torn down before the next Poll.
            _ = _task.ContinueWith(t => { _ = t.Exception; cancellation?.Dispose(); }, TaskScheduler.Default);
        }
    }
}
