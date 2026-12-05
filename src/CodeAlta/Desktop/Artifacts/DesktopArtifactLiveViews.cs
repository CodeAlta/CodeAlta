using System.Collections.Concurrent;
using System.Text;
using CodeAlta.Desktop.Rpc;
using CodeAlta.LiveTool;

namespace CodeAlta.Desktop.Artifacts;

internal sealed partial class DesktopArtifactTabs : IAltaArtifactLiveViews
{
    private sealed class TrackedView
    {
        public required string Token { get; init; }
        public required string Folder { get; init; }
        public required string CopyKey { get; init; }
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? TypeId { get; set; }
        public string? WindowLabel { get; set; }
        public string? SpaceId { get; set; }
        public bool FromOutside { get; set; }
        public bool Active { get; set; } = true;
        public bool Presenting { get; set; }
        public string? StateJson { get; set; }
        public IReadOnlyList<string> RegisteredActions { get; set; } = [];
        public bool HasReportedState { get; set; }
        public long Sequence { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private sealed class PendingRequest
    {
        public required string Token { get; set; }
        public required string Kind { get; init; }
        public TaskCompletionSource<ArtifactLiveViewActionResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock _viewsGate = new();
    private readonly Dictionary<string, TrackedView> _byToken = new(StringComparer.Ordinal);
    private readonly List<(string CopyKey, string? CallerSpace, TaskCompletionSource<ArtifactLiveViewState> Waiter)> _openWaiters = [];
    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private long _sequence;

    /// <summary>Gets or sets an optional resolver returning the active space id of a calling session (or null for default/unscoped).</summary>
    internal Func<string?, CancellationToken, ValueTask<string?>>? CallerSpaceOf { get; set; }

    /// <summary>Gets or sets an optional liveness probe against <see cref="DesktopArtifactViews"/> so closed/evicted views are pruned.</summary>
    internal Func<string, bool>? IsViewLive { get; set; }

    internal void RegisterView(DesktopArtifactView view, string? id, string? title, string? typeId, string? windowLabel)
    {
        ArgumentNullException.ThrowIfNull(view);
        var copyKey = DesktopArtifactViews.CopyOf(view.Folder);
        lock (_viewsGate)
        {
            _byToken[view.Token] = new TrackedView
            {
                Token = view.Token,
                Folder = view.Folder,
                CopyKey = copyKey,
                Id = id,
                Title = title,
                TypeId = typeId,
                WindowLabel = string.IsNullOrWhiteSpace(windowLabel) ? null : windowLabel,
                SpaceId = view.Space,
                FromOutside = view.FromOutside,
                Active = true,
                Sequence = ++_sequence,
            };
        }
    }

    /// <summary>
    /// Atomically swaps a reloaded tab's tracked entry from <paramref name="oldToken"/> to <paramref name="newView"/>
    /// without creating a <c>view.notOpen</c> gap or falsely completing in-flight actions as closed.
    /// </summary>
    internal void ReplaceView(string oldToken, DesktopArtifactView newView, string? id, string? title, string? typeId)
    {
        ArgumentNullException.ThrowIfNull(newView);
        var copyKey = DesktopArtifactViews.CopyOf(newView.Folder);
        lock (_viewsGate)
        {
            _byToken.Remove(oldToken, out var previous);
            _byToken[newView.Token] = new TrackedView
            {
                Token = newView.Token,
                Folder = newView.Folder,
                CopyKey = copyKey,
                Id = id ?? previous?.Id,
                Title = title ?? previous?.Title,
                TypeId = typeId ?? previous?.TypeId,
                WindowLabel = previous?.WindowLabel,
                SpaceId = newView.Space,
                FromOutside = newView.FromOutside,
                Active = previous?.Active ?? true,
                Presenting = previous?.Presenting ?? false,
                StateJson = previous?.StateJson,
                RegisteredActions = previous?.RegisteredActions ?? [],
                HasReportedState = previous?.HasReportedState ?? false,
                Sequence = ++_sequence,
            };
        }

        foreach (var pair in _pending)
        {
            if (string.Equals(pair.Value.Token, oldToken, StringComparison.Ordinal))
            {
                pair.Value.Token = newView.Token;
            }
        }
    }

    internal void ReportViewState(
        string token,
        string? windowLabel,
        bool? active,
        bool? presenting,
        string? stateJson,
        IReadOnlyList<string>? registeredActions)
    {
        if (string.IsNullOrEmpty(token)) return;
        List<TaskCompletionSource<ArtifactLiveViewState>>? satisfied = null;
        ArtifactLiveViewState? snapshot = null;
        lock (_viewsGate)
        {
            if (!_byToken.TryGetValue(token, out var entry)) return;
            if (!string.IsNullOrWhiteSpace(windowLabel)) entry.WindowLabel = windowLabel;
            if (active is { } a) entry.Active = a;
            if (presenting is { } p) entry.Presenting = p;
            if (stateJson is not null && Encoding.UTF8.GetByteCount(stateJson) <= IAltaArtifactLiveViews.MaximumPayloadBytes)
                entry.StateJson = stateJson;
            if (registeredActions is not null) entry.RegisteredActions = [.. registeredActions.Where(static n => !string.IsNullOrWhiteSpace(n)).Take(64)];
            entry.HasReportedState = true;
            entry.Sequence = ++_sequence;

            if (_openWaiters.Count > 0)
            {
                snapshot = ToState(entry);
                for (var i = _openWaiters.Count - 1; i >= 0; i--)
                {
                    if (DesktopArtifactViews.CopyNames.Equals(_openWaiters[i].CopyKey, entry.CopyKey)
                        && SpacesCompatible(_openWaiters[i].CallerSpace, entry.SpaceId))
                    {
                        satisfied ??= [];
                        satisfied.Add(_openWaiters[i].Waiter);
                        _openWaiters.RemoveAt(i);
                    }
                }
            }
        }

        if (satisfied is not null && snapshot is not null)
        {
            foreach (var waiter in satisfied) waiter.TrySetResult(snapshot);
        }
    }

    internal void UnregisterView(string token)
    {
        if (string.IsNullOrEmpty(token)) return;
        lock (_viewsGate)
        {
            _byToken.Remove(token);
        }

        foreach (var pair in _pending)
        {
            if (string.Equals(pair.Value.Token, token, StringComparison.Ordinal) && _pending.TryRemove(pair.Key, out var pending))
            {
                var outcome = string.Equals(pending.Kind, "close", StringComparison.Ordinal)
                    ? new ArtifactLiveViewActionResult("ok", OutputJson: """{"closed":true}""")
                    : new ArtifactLiveViewActionResult("error", "view.closed", "The artifact tab closed before the action completed.");
                pending.Completion.TrySetResult(outcome);
            }
        }
    }

    internal bool CompleteRequest(
        string requestId,
        string? token,
        string status,
        string? errorCode,
        string? errorMessage,
        string? outputJson,
        string? stateJson)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !_pending.TryGetValue(requestId, out var existing))
            return false;
        if (!string.IsNullOrEmpty(token) && !string.Equals(token, existing.Token, StringComparison.Ordinal))
            return false;
        if (!_pending.TryRemove(requestId, out var pending))
            return false;

        string? validState = null;
        if (stateJson is not null && Encoding.UTF8.GetByteCount(stateJson) <= IAltaArtifactLiveViews.MaximumPayloadBytes)
        {
            validState = stateJson;
            lock (_viewsGate)
            {
                if (_byToken.TryGetValue(pending.Token, out var entry))
                {
                    entry.StateJson = validState;
                    entry.HasReportedState = true;
                    entry.Sequence = ++_sequence;
                }
            }
        }

        if (outputJson is not null && Encoding.UTF8.GetByteCount(outputJson) > IAltaArtifactLiveViews.MaximumPayloadBytes)
        {
            pending.Completion.TrySetResult(new ArtifactLiveViewActionResult(
                "error",
                ErrorCode: "view.outputTooLarge",
                ErrorMessage: $"Live view action output exceeded the {IAltaArtifactLiveViews.MaximumPayloadBytes / 1024} KiB payload limit.",
                StateJson: validState));
            return true;
        }

        pending.Completion.TrySetResult(new ArtifactLiveViewActionResult(
            string.IsNullOrWhiteSpace(status) ? "error" : status,
            ErrorCode: errorCode,
            ErrorMessage: errorMessage,
            OutputJson: outputJson,
            StateJson: validState));
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactLiveViewInfo>> ListAsync(string? callerSessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var callerSpace = await ResolveCallerSpaceAsync(callerSessionId, cancellationToken).ConfigureAwait(false);
        lock (_viewsGate)
        {
            PruneDeadLocked();
            return _byToken.Values
                .Where(v => SpacesCompatible(callerSpace, v.SpaceId))
                .OrderByDescending(static v => v.Active)
                .ThenByDescending(static v => v.Sequence)
                .Select(static v => new ArtifactLiveViewInfo(
                    v.Folder,
                    v.Id,
                    v.Title,
                    v.TypeId,
                    v.WindowLabel,
                    v.Active,
                    v.Presenting,
                    v.FromOutside,
                    v.SpaceId))
                .ToList();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactLiveViewState?> GetStateAsync(string folder, string? callerSessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var (entry, otherSpace) = await FindBestViewAsync(folder, callerSessionId, cancellationToken).ConfigureAwait(false);
        if (entry is null || otherSpace) return null;

        // Query the live tab for fresh state when possible; fall back to cached state if busy or unresponsive.
        var live = await InvokeAsync(folder, "view.state", inputJson: null, TimeSpan.FromSeconds(3), callerSessionId, cancellationToken).ConfigureAwait(false);
        lock (_viewsGate)
        {
            if (_byToken.TryGetValue(entry.Token, out var refreshed))
            {
                var stateJson = live.Status == "ok" ? (live.StateJson ?? live.OutputJson ?? refreshed.StateJson) : refreshed.StateJson;
                return ToState(refreshed) with { StateJson = stateJson };
            }
        }
        return ToState(entry);
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactLiveViewState?> WaitUntilOpenAsync(string folder, TimeSpan timeout, string? callerSessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var copyKey = DesktopArtifactViews.CopyOf(folder);
        var callerSpace = await ResolveCallerSpaceAsync(callerSessionId, cancellationToken).ConfigureAwait(false);
        TaskCompletionSource<ArtifactLiveViewState>? waiter = null;

        lock (_viewsGate)
        {
            PruneDeadLocked();
            var existing = FindBestLocked(copyKey, callerSpace, out _);
            if (existing is not null && existing.HasReportedState)
                return ToState(existing);
            waiter = new TaskCompletionSource<ArtifactLiveViewState>(TaskCreationOptions.RunContinuationsAsynchronously);
            _openWaiters.Add((copyKey, callerSpace, waiter));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        using var reg = timeoutCts.Token.Register(() => waiter.TrySetCanceled(timeoutCts.Token));
        try
        {
            return await waiter.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            lock (_viewsGate)
            {
                PruneDeadLocked();
                // If the view opened even without reporting a state update yet, return its basic metadata.
                var fallback = FindBestLocked(copyKey, callerSpace, out _);
                return fallback is not null ? ToState(fallback) : null;
            }
        }
        finally
        {
            lock (_viewsGate)
            {
                _openWaiters.RemoveAll(w => ReferenceEquals(w.Waiter, waiter));
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactLiveViewActionResult> InvokeAsync(
        string folder,
        string action,
        string? inputJson,
        TimeSpan timeout,
        string? callerSessionId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(action);

        var (entry, otherSpace) = await FindBestViewAsync(folder, callerSessionId, cancellationToken).ConfigureAwait(false);
        if (otherSpace)
        {
            return new ArtifactLiveViewActionResult("error", "view.otherSpace", "This artifact tab is open in another space.");
        }
        if (entry is null)
        {
            return new ArtifactLiveViewActionResult("error", "view.notOpen", $"No open tab is currently showing '{folder}'. Open it first with `alta artifact open <ref> --wait`.");
        }
        if (entry.FromOutside && !action.StartsWith("view.", StringComparison.Ordinal))
        {
            return new ArtifactLiveViewActionResult("error", "view.unavailable", "Type actions are disabled for copies from outside a project; only built-in `view.*` actions are allowed.");
        }

        var acquired = await entry.Gate.WaitAsync(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            return new ArtifactLiveViewActionResult("error", "view.busy", "Another live action is currently running on this artifact tab; retry shortly.");
        }

        var requestId = Guid.NewGuid().ToString("N");
        var pending = new PendingRequest { Token = entry.Token, Kind = "action" };
        _pending[requestId] = pending;
        try
        {
            var evt = new ArtifactShowEvent(
                entry.Folder,
                entry.Title,
                ProjectId: null,
                Kind: "action",
                RequestId: requestId,
                Token: entry.Token,
                Action: action,
                InputJson: inputJson);

            var delivered = _watchers.Publish(evt, entry.WindowLabel ?? Router?.Invoke("artifact:" + entry.Folder, callerSessionId));
            if (!delivered)
            {
                return new ArtifactLiveViewActionResult("error", "view.unavailable", "No CodeAlta Desktop window is listening for artifact view actions.");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            using var reg = timeoutCts.Token.Register(() => pending.Completion.TrySetCanceled(timeoutCts.Token));
            try
            {
                return await pending.Completion.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ArtifactLiveViewActionResult("error", "view.timeout", $"Action '{action}' did not receive a reply within {timeout.TotalSeconds:0.#}s.");
            }
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
            entry.Gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactLiveViewActionResult> CloseAsync(string folder, TimeSpan timeout, string? callerSessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var (entry, otherSpace) = await FindBestViewAsync(folder, callerSessionId, cancellationToken).ConfigureAwait(false);
        if (otherSpace)
            return new ArtifactLiveViewActionResult("error", "view.otherSpace", "This artifact tab is open in another space.");
        if (entry is null)
            return new ArtifactLiveViewActionResult("error", "view.notOpen", $"No open tab is currently showing '{folder}'.");

        var requestId = Guid.NewGuid().ToString("N");
        var pending = new PendingRequest { Token = entry.Token, Kind = "close" };
        _pending[requestId] = pending;
        try
        {
            var evt = new ArtifactShowEvent(
                entry.Folder,
                entry.Title,
                ProjectId: null,
                Kind: "close",
                RequestId: requestId,
                Token: entry.Token);

            var delivered = _watchers.Publish(evt, entry.WindowLabel ?? Router?.Invoke("artifact:" + entry.Folder, callerSessionId));
            if (!delivered)
                return new ArtifactLiveViewActionResult("error", "view.unavailable", "No CodeAlta Desktop window is listening to close the tab.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            using var reg = timeoutCts.Token.Register(() => pending.Completion.TrySetCanceled(timeoutCts.Token));
            try
            {
                return await pending.Completion.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ArtifactLiveViewActionResult("error", "view.timeout", $"Closing tab for '{folder}' timed out after {timeout.TotalSeconds:0.#}s.");
            }
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private ValueTask<string?> ResolveCallerSpaceAsync(string? callerSessionId, CancellationToken cancellationToken)
        => CallerSpaceOf is { } resolver
            ? resolver(callerSessionId, cancellationToken)
            : ValueTask.FromResult<string?>(null);

    private async ValueTask<(TrackedView? Entry, bool OtherSpace)> FindBestViewAsync(string folder, string? callerSessionId, CancellationToken cancellationToken)
    {
        var copyKey = DesktopArtifactViews.CopyOf(folder);
        var callerSpace = await ResolveCallerSpaceAsync(callerSessionId, cancellationToken).ConfigureAwait(false);
        lock (_viewsGate)
        {
            PruneDeadLocked();
            var entry = FindBestLocked(copyKey, callerSpace, out var otherSpace);
            return (entry, otherSpace);
        }
    }

    private void PruneDeadLocked()
    {
        var probe = IsViewLive;
        if (probe is null || _byToken.Count == 0) return;
        List<string>? dead = null;
        foreach (var token in _byToken.Keys)
        {
            if (!probe(token))
            {
                dead ??= [];
                dead.Add(token);
            }
        }
        if (dead is null) return;
        foreach (var token in dead)
            _byToken.Remove(token);
    }

    private TrackedView? FindBestLocked(string copyKey, string? callerSpace, out bool otherSpace)
    {
        otherSpace = false;
        TrackedView? best = null;
        var sawOtherSpace = false;
        foreach (var candidate in _byToken.Values)
        {
            if (!DesktopArtifactViews.CopyNames.Equals(candidate.CopyKey, copyKey)) continue;
            if (!SpacesCompatible(callerSpace, candidate.SpaceId))
            {
                sawOtherSpace = true;
                continue;
            }
            if (best is null || (candidate.Active && !best.Active) || (candidate.Active == best.Active && candidate.Sequence > best.Sequence))
                best = candidate;
        }
        if (best is null && sawOtherSpace) otherSpace = true;
        return best;
    }

    private static bool SpacesCompatible(string? callerSpace, string? viewSpace)
        => string.IsNullOrWhiteSpace(callerSpace)
           || string.IsNullOrWhiteSpace(viewSpace)
           || string.Equals(callerSpace, viewSpace, StringComparison.Ordinal);

    private static ArtifactLiveViewState ToState(TrackedView entry) => new(
        entry.Folder,
        entry.TypeId,
        entry.WindowLabel,
        entry.Active,
        entry.Presenting,
        entry.FromOutside,
        entry.StateJson,
        entry.RegisteredActions);
}
