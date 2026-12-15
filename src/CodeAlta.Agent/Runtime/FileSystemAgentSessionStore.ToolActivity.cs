namespace CodeAlta.Agent.Runtime;

public sealed partial class FileSystemAgentSessionStore
{
    private const int MaximumToolActivityCacheEntries = 128;
    private readonly Lock _toolActivityCacheGate = new();
    private readonly Dictionary<string, CachedToolActivity> _toolActivityCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _toolActivityCacheOrder = new();

    /// <summary>
    /// Reads the MCP and deferred tool activity recorded in a session's persisted state and journal:
    /// explicitly kept tools (<see cref="AgentSessionState.LoadedTools"/>), tools loaded through tool search
    /// (<see cref="AgentToolResultItem.ToolReference"/>), and MCP tools invoked by the session.
    /// </summary>
    /// <param name="sessionId">An existing session identifier, never a path.</param>
    /// <param name="cancellationToken">Cancels lookup, gate admission or reading.</param>
    /// <returns>The observed tool activity, or <see cref="AgentSessionToolActivity.Empty"/> when the session has no journal yet.</returns>
    /// <exception cref="ArgumentException">The session identifier is blank.</exception>
    /// <exception cref="OperationCanceledException">The read is canceled.</exception>
    public async Task<AgentSessionToolActivity> ReadSessionToolActivityAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var path = await TryGetSessionFilePathAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (path is null)
        {
            return AgentSessionToolActivity.Empty;
        }

        return await AgentJournalHistoryReader.OpenContainedAsync(_layout.SessionsRootPath, path, async (contained, token) =>
        {
            var stamp = await _journalFile.WithPathLockAsync(contained, () => Task.FromResult(GetFileStamp(contained)), token).ConfigureAwait(false);
            if (stamp is not { } currentStamp)
            {
                return AgentSessionToolActivity.Empty;
            }

            if (TryGetCachedToolActivity(contained, currentStamp, out var cached))
            {
                return cached;
            }

            var state = await GetStateAsync(sessionId, token).ConfigureAwait(false);
            await using var stream = await OpenReadStreamAsync(contained, token).ConfigureAwait(false);
            var activity = await AgentJournalToolActivityReader.ReadAsync(stream, currentStamp.Length, state?.LoadedTools, token).ConfigureAwait(false);
            StoreCachedToolActivity(contained, currentStamp, activity);
            return activity;
        }, cancellationToken).ConfigureAwait(false);
    }

    private bool TryGetCachedToolActivity(string path, FileStamp stamp, out AgentSessionToolActivity activity)
    {
        lock (_toolActivityCacheGate)
        {
            if (_toolActivityCache.TryGetValue(path, out var entry) && entry.Stamp == stamp)
            {
                _toolActivityCacheOrder.Remove(entry.Node);
                _toolActivityCacheOrder.AddLast(entry.Node);
                activity = entry.Activity;
                return true;
            }
        }

        activity = AgentSessionToolActivity.Empty;
        return false;
    }

    private void StoreCachedToolActivity(string path, FileStamp stamp, AgentSessionToolActivity activity)
    {
        lock (_toolActivityCacheGate)
        {
            if (_toolActivityCache.TryGetValue(path, out var existing))
            {
                _toolActivityCacheOrder.Remove(existing.Node);
                _toolActivityCacheOrder.AddLast(existing.Node);
                _toolActivityCache[path] = new CachedToolActivity(stamp, activity, existing.Node);
                return;
            }

            while (_toolActivityCache.Count >= MaximumToolActivityCacheEntries && _toolActivityCacheOrder.First is { } oldest)
            {
                _toolActivityCache.Remove(oldest.Value);
                _toolActivityCacheOrder.RemoveFirst();
            }

            var node = _toolActivityCacheOrder.AddLast(path);
            _toolActivityCache[path] = new CachedToolActivity(stamp, activity, node);
        }
    }

    private sealed record CachedToolActivity(FileStamp Stamp, AgentSessionToolActivity Activity, LinkedListNode<string> Node);
}
