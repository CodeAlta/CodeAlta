namespace CodeAlta.Catalog;

internal sealed class ProjectFileSearchSession : IProjectFileSearchSession
{
    private readonly object _gate = new();
    private readonly string _projectRoot;
    private readonly ProjectFileSearchSessionOptions _options;
    private readonly IProjectFileSnapshotCache _snapshotCache;
    private readonly IProjectFileUsageStore _usageStore;
    private readonly IProjectFileSearchTraversal _traversal;
    private readonly ProjectFileSearchScorer _scorer;
    private ProjectFileSearchState _current;
    // Query changes must use the latest traversal input, which Current may not reflect yet.
    private RankingRequest _latestRankingRequest;
    private CancellationTokenSource? _refreshCancellation;
    private bool _rankingPending;
    private bool _rankingWorkerScheduled;
    private bool _disposed;

    public ProjectFileSearchSession(
        string projectRoot,
        ProjectFileSearchSessionOptions options,
        IProjectFileSnapshotCache snapshotCache,
        IProjectFileUsageStore usageStore,
        IProjectFileSearchTraversal traversal,
        ProjectFileSearchScorer scorer,
        IReadOnlyList<ProjectFileUsageEntry> recentUsage,
        ProjectFileSnapshotCacheEntry? cacheEntry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(snapshotCache);
        ArgumentNullException.ThrowIfNull(usageStore);
        ArgumentNullException.ThrowIfNull(traversal);
        ArgumentNullException.ThrowIfNull(scorer);
        ArgumentNullException.ThrowIfNull(recentUsage);

        _projectRoot = projectRoot;
        _options = options;
        _snapshotCache = snapshotCache;
        _usageStore = usageStore;
        _traversal = traversal;
        _scorer = scorer;

        var recentSeedItems = recentUsage
            .Select(entry => ProjectFilePathUtilities.CreateSeedItem(projectRoot, entry))
            .ToArray();
        var cachedSnapshot = cacheEntry?.Snapshot;
        _latestRankingRequest = new RankingRequest(
            cachedSnapshot?.Items ?? recentSeedItems,
            options.Query ?? string.Empty,
            RefreshGeneration: 0,
            SnapshotGeneration: cachedSnapshot?.SnapshotGeneration ?? 0,
            HasSnapshot: cachedSnapshot is not null,
            IsRefreshing: false);
        _current = Rank(_latestRankingRequest);
    }

    public ProjectFileSearchState Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event EventHandler<ProjectFileSearchStateChangedEventArgs>? Updated;

    public ValueTask SetQueryAsync(string query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ThrowIfDisposed();
            QueueRankingLocked(_latestRankingRequest with { Query = query ?? string.Empty });
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask RefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        CancellationToken refreshToken;
        RankingRequest request;
        lock (_gate)
        {
            ThrowIfDisposed();
            _refreshCancellation?.Cancel();
            _refreshCancellation?.Dispose();
            _refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            refreshToken = _refreshCancellation.Token;
            request = _latestRankingRequest with
            {
                RefreshGeneration = _latestRankingRequest.RefreshGeneration + 1,
                IsRefreshing = true,
            };
            _latestRankingRequest = request;
            _rankingPending = false;
        }

        RankAndPublish(request);
        _ = RunRefreshAsync(request.RefreshGeneration, request.Candidates, refreshToken);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            _refreshCancellation?.Cancel();
            _refreshCancellation?.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task RunRefreshAsync(
        long refreshGeneration,
        IReadOnlyList<ProjectFileSearchItem> seedCandidates,
        CancellationToken cancellationToken)
    {
        try
        {
            await _snapshotCache.MarkDirtyAsync(_projectRoot, ProjectFileInvalidationReason.SessionRefresh, cancellationToken).ConfigureAwait(false);
            var usageByPath = await _usageStore.GetUsageByRelativePathAsync(_projectRoot, cancellationToken).ConfigureAwait(false);
            var working = new Dictionary<string, ProjectFileSearchItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in seedCandidates)
            {
                working[candidate.RelativePath] = candidate;
            }

            var traversalSnapshot = await Task.Run(
                () => _traversal.Traverse(
                    _projectRoot,
                    usageByPath,
                    Math.Max(1, _options.RefreshBatchSize),
                    batch =>
                    {
                        foreach (var item in batch)
                        {
                            working[item.RelativePath] = item;
                        }

                        UpdateCandidates(
                            working.Values.ToArray(),
                            refreshGeneration,
                            snapshotGeneration: 0,
                            hasSnapshot: false,
                            isRefreshing: true);
                    },
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var snapshot = new ProjectFileSnapshot
            {
                ProjectRoot = _projectRoot,
                IsGitAware = traversalSnapshot.IsGitAware,
                SnapshotGeneration = refreshGeneration,
                BuiltAt = DateTimeOffset.UtcNow,
                Items = traversalSnapshot.Items,
            };
            await _snapshotCache.SetAsync(snapshot, cancellationToken).ConfigureAwait(false);
            UpdateCandidates(
                traversalSnapshot.Items,
                refreshGeneration,
                snapshot.SnapshotGeneration,
                hasSnapshot: true,
                isRefreshing: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void UpdateCandidates(
        IReadOnlyList<ProjectFileSearchItem> candidates,
        long refreshGeneration,
        long snapshotGeneration,
        bool hasSnapshot,
        bool isRefreshing)
    {
        lock (_gate)
        {
            if (_disposed || refreshGeneration != _latestRankingRequest.RefreshGeneration)
            {
                return;
            }

            QueueRankingLocked(_latestRankingRequest with
            {
                Candidates = candidates,
                SnapshotGeneration = snapshotGeneration,
                HasSnapshot = hasSnapshot,
                IsRefreshing = isRefreshing,
            });
        }
    }

    private void QueueRankingLocked(RankingRequest request)
    {
        _latestRankingRequest = request;
        _rankingPending = true;
        if (_rankingWorkerScheduled)
        {
            return;
        }

        _rankingWorkerScheduled = true;
        _ = Task.Run(RunRankingLoop);
    }

    private void RunRankingLoop()
    {
        while (true)
        {
            RankingRequest request;
            lock (_gate)
            {
                if (_disposed || !_rankingPending)
                {
                    _rankingWorkerScheduled = false;
                    return;
                }

                request = _latestRankingRequest;
                _rankingPending = false;
            }

            RankAndPublish(request);
        }
    }

    private ProjectFileSearchState Rank(RankingRequest request) => new()
    {
        Query = request.Query,
        Results = _scorer.Rank(request.Query, request.Candidates, Math.Max(1, _options.MaximumResults)),
        IsRefreshing = request.IsRefreshing,
        HasSnapshot = request.HasSnapshot,
        RefreshGeneration = request.RefreshGeneration,
        SnapshotGeneration = request.SnapshotGeneration,
        CandidateCount = request.Candidates.Count,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private void RankAndPublish(RankingRequest request)
    {
        var state = Rank(request);
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(request, _latestRankingRequest))
            {
                return;
            }

            _current = state;
        }

        Updated?.Invoke(this, new ProjectFileSearchStateChangedEventArgs(state));
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ProjectFileSearchSession));
        }
    }

    private sealed record RankingRequest(
        IReadOnlyList<ProjectFileSearchItem> Candidates,
        string Query,
        long RefreshGeneration,
        long SnapshotGeneration,
        bool HasSnapshot,
        bool IsRefreshing);
}
