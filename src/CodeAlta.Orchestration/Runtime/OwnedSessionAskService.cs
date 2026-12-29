using CodeAlta.Agent;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Runtime.Prompts;
using XenoAtom.Logging;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>Bounded volatile ask ownership for explicitly opted-in commands. No renderer or durable authority.</summary>
public sealed class OwnedSessionAskService
{
    private readonly object _gate = new();
    private readonly AltaAskService _immediateQueue = new(); // Live mid-turn asks (scripts, ACP elicitation): always surface ahead of deferred asks.
    private readonly AltaAskService _queue = new(); // Private: no external QueueChanged observers or direct mutations.
    private readonly Func<OwnedTextSendRequest, OwnedAskSubmission, OwnedSessionCommandAdmission> _send;
    private readonly Func<OwnedTextSendRequest, Task<string?>>? _enqueue;
    private readonly Dictionary<string, Ask> _asks = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, ActionWork> _actions = [];
    // The settled actions, the oldest first: only the newest are kept, so that a long run of the host never
    // reaches the capacity with answers that are long delivered.
    private readonly Queue<Guid> _settled = new();
    // One per admitted command, bounded by the command owner's configured receipt capacity.
    // Exhausting ask records must reject the tool, not prevent a later ordinary send from binding.
    private readonly List<OwnedSessionAskExecution> _executions = [];
    private bool _closed;

    internal OwnedSessionAskService(bool enabled, Func<OwnedTextSendRequest, OwnedAskSubmission, OwnedSessionCommandAdmission> send,
        Func<OwnedTextSendRequest, Task<string?>>? enqueue = null)
    { Enabled = enabled; _send = send; _enqueue = enqueue; }

    /// <summary>Gets whether this host explicitly enabled restricted asks.</summary>
    public bool Enabled { get; }

    /// <summary>Validates scalar transport shape only, without granting response authority.</summary>
    public static bool IsValidHandle(OwnedAskHandle? handle) => OwnedSessionAskTool.Handle(handle);

    /// <summary>Validates a bounded exact session identity without performing lookup.</summary>
    public static bool IsValidSessionId(string? sessionId) => OwnedSessionAskTool.Identity(sessionId);

    // A send that answers an ask gives its submission: the start of its run is the delivery of that answer.
    internal OwnedSessionAskExecution CreateExecution(Guid operation, string session, CancellationToken token, OwnedAskSubmission? answer = null)
    {
        var execution = new OwnedSessionAskExecution(this, operation, session, token, answer);
        lock (_gate)
        {
            if (_closed || !Enabled) execution.Close();
            else
            {
                // A closed execution never asks again: only the open ones are kept, one per run of a session.
                _executions.RemoveAll(static open => open.IsClosed);
                _executions.Add(execution);
            }
        }
        return execution;
    }

    /// <summary>
    /// Queues an ask on behalf of a session's own <c>alta</c> tool, through the open send of that session.
    /// </summary>
    /// <param name="sessionId">The session that asks.</param>
    /// <param name="request">A validated ask; it is checked again against this owner's limits.</param>
    /// <param name="cancellationToken">Cancels before admission.</param>
    /// <returns>
    /// The queued ask, or null when asks are disabled, no send of the session is running, that send already
    /// asked, or capacity is exhausted.
    /// </returns>
    /// <exception cref="ArgumentException">The request exceeds the owner's limits, or its file to review is not a plain relative path.</exception>
    public AltaAskQueueResult? QueueFromSession(string sessionId, AltaAskRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!OwnedSessionAskTool.Identity(sessionId)) throw new ArgumentException("Invalid session.", nameof(sessionId));
        var restricted = OwnedSessionAskTool.Restrict(request);
        OwnedSessionAskExecution[] candidates;
        lock (_gate)
        {
            if (_closed || !Enabled) return null;
            candidates = [.. _executions.Where(execution => execution.SessionId == sessionId)];
        }

        // The newest send of the session is the one whose run is open; older ones refuse.
        for (var index = candidates.Length - 1; index >= 0; index--)
            if (candidates[index].Queue(restricted, cancellationToken) is { } queued) return queued;
        return null;
    }

    internal AltaAskQueueResult? Queue(OwnedAskHandle origin, AltaAskRequest request) => Queue(origin, request, script: null);

    private AltaAskQueueResult? Queue(OwnedAskHandle origin, AltaAskRequest request, TaskCompletionSource<IReadOnlyList<AltaAskAnswer>?>? script)
    {
        lock (_gate)
        {
            if (_closed || !Enabled || _asks.Count >= 256) return null;
            var targetQueue = script is not null ? _immediateQueue : _queue;
            // This exact implementation commits synchronously and returns Task.FromResult. The private
            // queue has no observers. No user callback or Commands call occurs under either owner gate.
            var original = targetQueue.QueueAsync(request, origin.SessionId, new() { Kind = "agent", SourceSessionId = origin.SessionId });
            var queued = original.GetAwaiter().GetResult();
            if (script is null && request.Review is { } review) Replace(origin.SessionId, queued.AskId, review);
            var snapshot = targetQueue.GetPending(origin.SessionId).Single(value => value.AskId == queued.AskId);
            _asks.Add(queued.AskId, new(origin with { AskId = queued.AskId }, snapshot.Request, original) { Script = script });
            return queued;
        }
    }

    // A session asks again for a review it still waits for: the user answers the latest request only, in the place of the
    // one before, so that what they were writing does not give way to another ask. One that is being answered stays.
    private void Replace(string sessionId, string newest, AltaReviewTarget review)
    {
        foreach (var pending in _queue.GetPending(sessionId))
        {
            if (pending.AskId != newest && pending.Request.Review is { } older
                && (older.Kind, older.Path, older.ProjectId, older.Checkout) == (review.Kind, review.Path, review.ProjectId, review.Checkout)
                && _queue.TryReplace(sessionId, pending.AskId, newest).Accepted)
                Forget(pending.AskId);
        }
    }

    // An ask that no longer waits. Its actions are kept a while for the page that observes them.
    private void Forget(string askId)
    {
        _asks.Remove(askId);
        foreach (var (id, action) in _actions)
        {
            if (action.Request.Handle.AskId == askId) _settled.Enqueue(id);
        }
    }

    /// <summary>
    /// Asks the user a question of a script of Code Mode that a session runs (<c>ask()</c>): it waits in the ask panel of the
    /// session as an <c>alta ask</c> does, and its answer goes back to the script instead of being sent to the session.
    /// </summary>
    /// <param name="origin">Where the ask is answered: the runtime, the attachment and the provider of the session, and the run of the script as <see cref="OwnedAskHandle.RunId"/>.</param>
    /// <param name="request">The questions.</param>
    /// <param name="cancellationToken">Withdraws the question that is not answered yet: the script was stopped.</param>
    /// <returns>The answers, one per question; null when the user dismissed the question.</returns>
    /// <exception cref="ArgumentException">The origin or the request is invalid.</exception>
    /// <exception cref="InvalidOperationException">This host asks nothing, or has too many questions waiting.</exception>
    /// <exception cref="OperationCanceledException">The question was withdrawn, or the host is closing.</exception>
    public Task<IReadOnlyList<AltaAskAnswer>?> AskForScriptAsync(OwnedAskHandle origin, AltaAskRequest request, CancellationToken cancellationToken)
        => AskImmediateAsync(origin, request, cancellationToken);

    /// <summary>
    /// Asks the user a live question while a session turn runs (from a Code Mode script or a provider elicitation):
    /// it waits in the ask panel immediately and returns the structured answers directly to the caller instead of
    /// sending a new prompt to the session.
    /// </summary>
    /// <param name="origin">Where the ask is answered: the runtime, attachment, provider, session and run.</param>
    /// <param name="request">The questions to present.</param>
    /// <param name="cancellationToken">Withdraws the question if it has not been answered yet.</param>
    /// <returns>The answers, one per question; <see langword="null"/> when the user dismissed the question.</returns>
    /// <exception cref="ArgumentException">The origin or the request is invalid.</exception>
    /// <exception cref="InvalidOperationException">This host asks nothing, or has too many questions waiting.</exception>
    /// <exception cref="OperationCanceledException">The question was withdrawn, or the host is closing.</exception>
    public async Task<IReadOnlyList<AltaAskAnswer>?> AskImmediateAsync(OwnedAskHandle origin, AltaAskRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(request);
        if (!OwnedSessionAskTool.Identity(origin.SessionId) || !OwnedSessionAskTool.Identity(origin.RunId) || !OwnedSessionAskTool.Identity(origin.ProviderId)
            || origin.RuntimeInstanceId == Guid.Empty || origin.AttachmentGeneration is <= 0 or > 9007199254740991)
            throw new ArgumentException("Invalid origin.", nameof(origin));
        var restricted = OwnedSessionAskTool.Restrict(request);
        cancellationToken.ThrowIfCancellationRequested();
        var answered = new TaskCompletionSource<IReadOnlyList<AltaAskAnswer>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = Queue(origin with { OperationId = Guid.NewGuid(), AskId = "", ResponseGeneration = 0 }, restricted, answered)
            ?? throw new InvalidOperationException(Enabled ? "Too many questions wait for the user." : "This CodeAlta asks the user nothing.");
        using (cancellationToken.Register(() => Withdraw(origin.SessionId, queued.AskId, answered)))
        {
            return await answered.Task.ConfigureAwait(false);
        }
    }

    // The script or provider stopped before the user answered: its question leaves the panel, unless the user is answering it.
    private void Withdraw(string sessionId, string askId, TaskCompletionSource<IReadOnlyList<AltaAskAnswer>?> answered)
    {
        lock (_gate)
        {
            if (_asks.TryGetValue(askId, out var ask) && ReferenceEquals(ask.Script, answered) && _immediateQueue.TryRemove(sessionId, askId).Accepted)
            {
                _asks.Remove(askId);
                answered.TrySetCanceled();
            }
        }
    }

    /// <summary>Cancels all unclaimed pending asks for a session when the session is stopped as part of a tree stop.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>How many pending asks were cancelled.</returns>
    internal int CancelPendingForSession(string sessionId)
    {
        if (!OwnedSessionAskTool.Identity(sessionId)) return 0;
        List<TaskCompletionSource<IReadOnlyList<AltaAskAnswer>?>>? scripts = null;
        var cancelled = 0;
        lock (_gate)
        {
            foreach (var queue in new[] { _immediateQueue, _queue })
            {
                foreach (var pending in queue.GetPending(sessionId).ToArray())
                {
                    if (!queue.TryRemove(sessionId, pending.AskId).Accepted) continue;
                    cancelled++;
                    if (_asks.Remove(pending.AskId, out var ask) && ask.Script is not null)
                        (scripts ??= []).Add(ask.Script);
                }
            }
        }
        if (scripts is not null)
        {
            foreach (var script in scripts) script.TrySetCanceled();
        }
        return cancelled;
    }

    /// <summary>Lists the sessions that wait for the user to answer a question, each once.</summary>
    /// <returns>The identifiers of those sessions; a reading that can be stale at once.</returns>
    public IReadOnlyList<string> ListWaitingSessions()
    {
        lock (_gate)
        {
            return [.. _asks.Values.Select(static ask => ask.Origin.SessionId).Distinct(StringComparer.Ordinal)
                .Where(sessionId => _immediateQueue.GetPending(sessionId).Count > 0 || _queue.GetPending(sessionId).Count > 0)];
        }
    }

    /// <summary>Lists the first ask of each session that waits for the user to answer a question.</summary>
    /// <returns>One head per session, as <see cref="List"/> gives it; a reading that can be stale at once.</returns>
    public IReadOnlyList<OwnedAskHead> ListWaiting()
    {
        lock (_gate)
        {
            return [.. _asks.Values.Select(static ask => ask.Origin.SessionId).Distinct(StringComparer.Ordinal)
                .Select(sessionId => _immediateQueue.Peek(sessionId) ?? _queue.Peek(sessionId)).OfType<AltaQueuedAsk>().Select(Head)];
        }
    }

    /// <summary>Returns the pending head and latest retained disposition, never an acknowledgment.</summary>
    /// <exception cref="ArgumentException">The session identity is invalid.</exception>
    public OwnedAskPage List(string sessionId)
    {
        if (!OwnedSessionAskTool.Identity(sessionId)) throw new ArgumentException("Invalid session.", nameof(sessionId));
        lock (_gate)
        {
            var immediate = _immediateQueue.GetPending(sessionId);
            var deferred = _queue.GetPending(sessionId);
            var head = immediate.FirstOrDefault() ?? deferred.FirstOrDefault();
            var actions = _actions.Values.Where(value => value.Request.Handle.SessionId == sessionId).ToArray();
            return new(head is null ? null : Head(head), actions.LastOrDefault()?.Disposition, immediate.Count + deferred.Count > 1 || actions.Length > 1);
        }
    }

    /// <summary>
    /// Answers whether an ask of a session still waits for the user. An ask lives as long as the host that queued
    /// it: after a restart, the review requests recorded for the asks of before wait for nothing.
    /// </summary>
    /// <param name="sessionId">The session that asked.</param>
    /// <param name="askId">The ask.</param>
    /// <returns>True while the ask is pending, its answer not delivered.</returns>
    public bool IsPending(string sessionId, string askId)
    {
        if (!OwnedSessionAskTool.Identity(sessionId) || string.IsNullOrEmpty(askId)) return false;
        lock (_gate)
        {
            return _asks.TryGetValue(askId, out var ask)
                && (ask.Script is not null ? _immediateQueue : _queue).GetPending(sessionId).Any(value => value.AskId == askId);
        }
    }

    /// <summary>Reads separate retained evidence for an exact original action; never dispatches or retries.</summary>
    public OwnedAskDisposition? Observe(Guid actionId, OwnedAskHandle handle)
    {
        lock (_gate) return _actions.TryGetValue(actionId, out var action) && action.Request.Handle == handle ? action.Disposition : null;
    }

    /// <summary>Claims and owns one answer independently of transport-wait cancellation.</summary>
    /// <exception cref="ArgumentException">The action or answer is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation precedes action admission.</exception>
    public Task<OwnedAskDisposition> AnswerAsync(OwnedAskAction request, CancellationToken cancellationToken)
        => Admit(request, cancel: false, cancellationToken);

    /// <summary>Cancels only the exact unclaimed pending generation, never a provider run.</summary>
    /// <exception cref="ArgumentException">The action is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation precedes action admission.</exception>
    public Task<OwnedAskDisposition> CancelAsync(OwnedAskAction request, CancellationToken cancellationToken)
        => Admit(request, cancel: true, cancellationToken);

    private Task<OwnedAskDisposition> Admit(OwnedAskAction request, bool cancel, CancellationToken token)
    {
        if (request is null || request.ActionId == Guid.Empty || !OwnedSessionAskTool.Handle(request.Handle) || request.Answers is null)
            throw new ArgumentException("Invalid action.");
        ActionWork work;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!_asks.TryGetValue(request.Handle.AskId, out var ask) || !SameOrigin(ask.Origin, request.Handle))
            {
                // An answer repeated after its ask was delivered and forgotten gets the outcome it had.
                return _actions.TryGetValue(request.ActionId, out var settled) && settled.Cancel == cancel && settled.Request.Handle == request.Handle
                    ? settled.Work
                    : Task.FromResult(new OwnedAskDisposition(request.ActionId, request.Handle, "rejected"));
            }

            var answers = cancel
                ? request.Answers.Count == 0 ? System.Array.Empty<AltaAskAnswer>() : throw new ArgumentException("Cancel has no answers.")
                : OwnedSessionAskTool.CaptureAnswers(ask.Request, request.Answers);
            if (cancel && request.Review is not null) throw new ArgumentException("Cancel has no review.");
            if (!cancel && (ask.Request.Review is null) != (request.Review is null))
                throw new ArgumentException(ask.Request.Review is null ? "This ask has no review." : "The answer of a review request carries its round.");
            var review = cancel ? null : request.Review;
            if (review is not null && !OwnedSessionAskTool.Text(review, MaximumReviewLength)) throw new ArgumentException("The review exceeds the limit.");
            var text = cancel ? "" : AltaAskAnswerMarkdownFormatter.Format(ask.Request, answers, review);
            if (!OwnedSessionAskTool.Text(text, review is null ? 32768 : MaximumReviewLength + 16384)) throw new ArgumentException("Formatted answer exceeds the limit.");
            if (_actions.TryGetValue(request.ActionId, out var previous))
                return previous.Cancel == cancel && previous.Request.Handle == request.Handle && previous.Text == text
                    ? previous.Work : Task.FromResult(new OwnedAskDisposition(request.ActionId, request.Handle, "conflict"));
            if (_closed || !Enabled || _actions.Count >= 256)
                return Task.FromResult(new OwnedAskDisposition(request.ActionId, request.Handle, _closed ? "closed" : !Enabled ? "disabled" : "capacity"));
            var queue = ask.Script is not null ? _immediateQueue : _queue;
            if (ask.Script is null && _immediateQueue.Peek(request.Handle.SessionId) is not null)
                return Task.FromResult(new OwnedAskDisposition(request.ActionId, request.Handle, "rejected"));
            var head = queue.Peek(request.Handle.SessionId);
            if (head?.ResponseHandle is null || head.AskId != request.Handle.AskId || head.ResponseHandle.Generation != request.Handle.ResponseGeneration)
                return Task.FromResult(new OwnedAskDisposition(request.ActionId, request.Handle, "rejected"));
            work = new(request with { Answers = answers, Review = review }, cancel, text, head.ResponseHandle, queue) { Script = ask.Script };
            _actions.Add(request.ActionId, work);
            work.Work = RunAsync(work); // First await is the unreleased launch gate.
        }
        work.Launch.TrySetResult();
        return work.Work;
    }

    private async Task<OwnedAskDisposition> RunAsync(ActionWork work)
    {
        await work.Launch.Task.ConfigureAwait(false);
        string status;
        string? runId = null;
        string? reason = null;
        try
        {
            if (work.Cancel) status = work.Queue.TryCancelResponse(work.Handle).Accepted ? "cancelled" : "rejected";
            else
            {
                // The answer of a question of a script goes back to the script: no prompt is sent.
                try { work.Response = work.Queue.RespondAsync(work.Handle, () => work.Script is null ? DispatchAsync(work) : AnswerScript(work)); }
                finally { work.DispatchLaunch.TrySetResult(); } // Retain the response before launching Commands.
                var result = await work.Response.ConfigureAwait(false);
                runId = result.DispatchResult?.RunId;
                status = !result.Claimed ? "rejected" : result.DispatchResult?.Admission switch
                {
                    SessionPromptResponseAdmission.Admitted => "admitted",
                    SessionPromptResponseAdmission.DefinitelyNotAdmittedByThisRoute => "not_admitted",
                    _ => "indeterminate",
                };
                if (status == "not_admitted") reason = result.DispatchResult?.Diagnostic;
            }
        }
        catch (Exception) { status = "indeterminate"; }
        lock (_gate)
        {
            work.Disposition = new(work.Request.ActionId, work.Request.Handle, status, runId, reason);
            // A delivered or cancelled ask is no longer pending: it is forgotten, and its action is kept a while
            // for the page that observes it.
            // The actions of an ask still pending are all kept: a repeat of one gets its outcome.
            if (status is "admitted" or "cancelled")
            {
                if (status == "cancelled") work.Script?.TrySetResult(null);
                Forget(work.Request.Handle.AskId);
            }

            while (_settled.Count > MaximumSettledActions && _settled.TryDequeue(out var oldest)) _actions.Remove(oldest);
            return work.Disposition;
        }
    }

    private static Task<SessionPromptResponseResult> AnswerScript(ActionWork work)
    {
        work.Script!.TrySetResult(work.Request.Answers);
        return Task.FromResult(SessionPromptResponseResult.Admitted(work.Request.Handle.RunId));
    }

    /// <summary>The longest review round an answer carries, in UTF-16 units.</summary>
    internal const int MaximumReviewLength = 40 * 1024;

    // The settled actions kept for the pages that observe them.
    private const int MaximumSettledActions = 64;

    private async Task<SessionPromptResponseResult> DispatchAsync(ActionWork work)
    {
        await work.DispatchLaunch.Task.ConfigureAwait(false);
        // This callback is entered outside both queue and ask owner gates. Never invert Commands -> Asks.
        var context = work.Submission;
        try
        {
            // The answer of a review request is the round of the user's review; any other is the user's answer.
            var sendRequest = new OwnedTextSendRequest(work.Request.ActionId.ToString("D"), work.Request.Handle.SessionId, work.Text)
            {
                Provenance = work.Request.Review is null ? AgentPromptProvenance.UserAnswer : AgentPromptProvenance.UserReview,
            };
            var admission = _send(sendRequest, context);
            if (admission.Kind != OwnedSessionCommandAdmissionKind.Accepted || admission.Receipt is null)
            {
                // A session busy with another turn (for example a coordinator prompted by child sessions or reminders)
                // queues the user's answer durably so it runs as soon as the current turn ends.
                if (admission.Kind == OwnedSessionCommandAdmissionKind.Busy && _enqueue is not null)
                {
                    var queuedId = await _enqueue(sendRequest).ConfigureAwait(false);
                    if (OwnedSessionAskTool.Identity(queuedId))
                        return SessionPromptResponseResult.Admitted(queuedId!);
                }

                var reason = AdmissionReason(admission.Kind);
                if (LogManager.IsInitialized)
                {
                    LogManager.GetLogger("CodeAlta.Asks").Warn(
                        $"Ask answer for session '{work.Request.Handle.SessionId}' (ask '{work.Request.Handle.AskId}', action '{work.Request.ActionId}') was not admitted: {reason}.");
                }

                return SessionPromptResponseResult.NotAdmitted(reason);
            }
            work.Receipt = admission.Receipt;
            // The session has the answer once the run that carries it starts, and that run can last minutes: the
            // answer is settled then. A send that ends without starting it settles at its end, as before.
            await Task.WhenAny(context.Delivered, work.Receipt.Completion).ConfigureAwait(false);
        }
        catch (Exception) { /* Retain positive return evidence even when later cleanup/publication fails. */ }
        return context.PositiveRunId is { } run ? SessionPromptResponseResult.Admitted(run) : SessionPromptResponseResult.Indeterminate();
    }

    private static string AdmissionReason(OwnedSessionCommandAdmissionKind kind) => kind switch
    {
        OwnedSessionCommandAdmissionKind.Busy => "busy",
        OwnedSessionCommandAdmissionKind.Capacity => "capacity",
        OwnedSessionCommandAdmissionKind.Closed => "closed",
        OwnedSessionCommandAdmissionKind.Conflict => "conflict",
        OwnedSessionCommandAdmissionKind.Expired => "expired",
        OwnedSessionCommandAdmissionKind.UnknownTarget => "unknown_target",
        _ => kind.ToString().ToLowerInvariant(),
    };

    /// <summary>Closes producers and actions before command cancellation; never waits for answer dispatch.</summary>
    public void CloseAdmission()
    {
        OwnedSessionAskExecution[] executions;
        TaskCompletionSource<IReadOnlyList<AltaAskAnswer>?>[] scripts;
        lock (_gate)
        {
            _closed = true;
            executions = [.. _executions];
            scripts = [.. _asks.Values.Select(static ask => ask.Script).OfType<TaskCompletionSource<IReadOnlyList<AltaAskAnswer>?>>()];
        }
        foreach (var execution in executions) execution.Close();
        // The scripts that wait for an answer stop waiting: nobody answers them now.
        foreach (var script in scripts) script.TrySetCanceled();
    }

    /// <summary>Joins original action dispatch after command sends/control have settled; does not cancel a wait.</summary>
    /// <exception cref="InvalidOperationException">Ask admission is still open.</exception>
    public Task DrainAsync()
    {
        lock (_gate)
        {
            if (!_closed) throw new InvalidOperationException("Close ask admission before joining.");
            return Task.WhenAll(_actions.Values.Select(value => value.Work));
        }
    }

    private OwnedAskHead Head(AltaQueuedAsk head) => new(_asks[head.AskId].Origin with { ResponseGeneration = head.ResponseHandle!.Generation },
        head.Request, head.ResponseState switch { AltaAskResponseState.Pending => "pending", AltaAskResponseState.Submitting => "submitting", _ => "indeterminate" })
    {
        Immediate = _asks[head.AskId].Script is not null,
    };
    private static bool SameOrigin(OwnedAskHandle original, OwnedAskHandle handle) => original == (handle with { ResponseGeneration = original.ResponseGeneration });
    private sealed record Ask(OwnedAskHandle Origin, AltaAskRequest Request, Task<AltaAskQueueResult> OriginalQueue)
    {
        // The script that waits for the answer of a question of Code Mode; null for an ask whose answer is sent to the session.
        internal TaskCompletionSource<IReadOnlyList<AltaAskAnswer>?>? Script { get; init; }
    }
    private sealed class ActionWork(OwnedAskAction request, bool cancel, string text, AltaAskResponseHandle handle, AltaAskService queue)
    {
        internal OwnedAskAction Request { get; } = request;
        internal bool Cancel { get; } = cancel;
        internal string Text { get; } = text;
        internal AltaAskResponseHandle Handle { get; } = handle;
        internal AltaAskService Queue { get; } = queue;
        internal OwnedAskSubmission Submission { get; } = new(request.ActionId, handle.AskId);
        internal TaskCompletionSource Launch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DispatchLaunch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<OwnedAskDisposition> Work { get; set; } = null!; // Assigned under owner gate before publication/launch.
        internal Task<AltaAskResponseResult>? Response { get; set; }
        internal OwnedSessionCommandReceipt? Receipt { get; set; }
        internal OwnedAskDisposition Disposition { get; set; } = new(request.ActionId, request.Handle, "submitting");
        internal TaskCompletionSource<IReadOnlyList<AltaAskAnswer>?>? Script { get; init; }
    }
}
