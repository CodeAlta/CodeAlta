namespace CodeAlta.Orchestration.Runtime.Plugins;

/// <summary>
/// Gives the published events of each session their turn to reach the plugins: an event waits for the one published before it.
/// </summary>
/// <remarks>
/// Events are published in order on the actor of their session, but the work that follows each one continues on the thread
/// pool, where two events that finish together can overtake each other. A turn is taken where an event is published.
/// The wait is bounded: a plugin that does not return costs each later event at most the patience, and then those events
/// go on as they come, under the bounded admission of the plugin, so that it cannot hold the queue of a session.
/// </remarks>
internal sealed class PluginEventOrder
{
    private static readonly TimeSpan MaxPatience = TimeSpan.FromMilliseconds(int.MaxValue);
    private readonly object _gate = new();
    private readonly Dictionary<string, Turn> _lastTurns = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _patience;

    /// <summary>Initializes an order whose events wait at most five seconds for the one before them.</summary>
    internal PluginEventOrder()
        : this(TimeSpan.FromSeconds(5))
    {
    }

    /// <summary>Initializes an order.</summary>
    /// <param name="patience">How long an event waits for the one before it.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="patience"/> is negative or exceeds the maximum timer duration.</exception>
    internal PluginEventOrder(TimeSpan patience)
    {
        if (patience < TimeSpan.Zero || patience > MaxPatience)
            throw new ArgumentOutOfRangeException(nameof(patience), patience, "Patience must be non-negative and within the timer range.");
        _patience = patience;
    }

    /// <summary>Gets how many sessions have an event that has not finished.</summary>
    internal int ActiveSessions
    {
        get { lock (_gate) return _lastTurns.Count; }
    }

    /// <summary>Takes the next turn of a session. The caller must finish it after observing, or skip it when the event is not observed.</summary>
    /// <param name="sessionId">The session of the event.</param>
    /// <returns>The turn of the event.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sessionId"/> is <see langword="null"/>.</exception>
    internal Turn Take(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        lock (_gate)
        {
            _lastTurns.TryGetValue(sessionId, out var previous);
            var turn = new Turn(this, sessionId, previous?.Finished ?? Task.CompletedTask);
            _lastTurns[sessionId] = turn;
            return turn;
        }
    }

    private void Finish(Turn turn)
    {
        lock (_gate)
        {
            if (_lastTurns.TryGetValue(turn.SessionId, out var last) && ReferenceEquals(last, turn)) _lastTurns.Remove(turn.SessionId);
        }
    }

    /// <summary>The place of one event in the order of its session.</summary>
    internal sealed class Turn
    {
        private readonly PluginEventOrder _order;
        private readonly Task _previous;
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Turn(PluginEventOrder order, string sessionId, Task previous)
        {
            _order = order;
            SessionId = sessionId;
            _previous = previous;
        }

        internal string SessionId { get; }

        internal Task Finished => _finished.Task;

        /// <summary>Waits for the event before this one to finish, at most the patience of the order. It never throws.</summary>
        /// <returns>A task that completes when the event can be observed.</returns>
        internal async ValueTask WaitAsync()
        {
            if (_previous.IsCompleted) return;
            await _previous.WaitAsync(_order._patience).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        /// <summary>Lets the next event of the session go on.</summary>
        internal void Finish()
        {
            _order.Finish(this);
            _finished.TrySetResult();
        }

        /// <summary>Leaves the turn unused while keeping the event before it ahead of later events.</summary>
        internal void Skip()
        {
            if (_previous.IsCompleted)
            {
                Finish();
                return;
            }

            _ = _previous.ContinueWith(
                static (_, state) => ((Turn)state!).Finish(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
