using CodeAlta.Agent;
using CodeAlta.Plugin.Git;

namespace CodeAlta.Automations;

/// <summary>The issues of GitHub and GitLab, and the work items of Azure DevOps, that the <c>issue@ready</c> triggers of this host take, and who takes them.</summary>
internal interface IAutomationWorkSource
{
    /// <summary>The id of this instance: it names its claims and the label <c>alta-&lt;id&gt;</c> of the issues it works on.</summary>
    string Holder { get; }

    /// <summary>
    /// The issues of the repository of the project of an automation, signed in with the account of the space its runs go
    /// to; null, with why, when there is none.
    /// </summary>
    ValueTask<(IIssueWork? Issues, GitRepositoryReference? Repository, string? Problem)> OpenAsync(AutomationEntry entry, CancellationToken cancellationToken);
}

/// <summary>
/// The issues of github.com and of GitLab (gitlab.com or self-managed), and the work items of Azure DevOps Services, the
/// ready triggers take, signed in with the account of the space of each automation for the host of its repository.
/// </summary>
/// <param name="holder">Gives the id of this instance.</param>
/// <param name="environment">Gives the environment of the commands of the runs of an automation, whose account signs the requests.</param>
internal sealed class RepositoryAutomationWork(Func<string> holder, Func<AutomationEntry, CancellationToken, Task<AgentProcessEnvironment>> environment) : IAutomationWorkSource, IDisposable
{
    internal const string NoRepository = "A ready trigger takes the issues of a repository on github.com, gitlab.com, a self-managed GitLab or Azure DevOps Services.";

    // A transferred issue must not redirect a write, and the shared client must not carry cookies between spaces.
    private readonly HttpClient _client = GitIssueLookup.CreateHttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    // The GitLab and Azure DevOps hosts that asked to wait, for every automation.
    private readonly IssueWorkPacer _pacer = new(TimeProvider.System);

    /// <inheritdoc />
    public string Holder => holder();

    /// <inheritdoc />
    public async ValueTask<(IIssueWork? Issues, GitRepositoryReference? Repository, string? Problem)> OpenAsync(AutomationEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        AgentProcessEnvironment identity;
        try
        {
            identity = await environment(entry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return (null, null, "The account of its space could not be read.");
        }

        // The self-managed GitLab hosts the space names (GITLAB_HOST) are known as GitLab too.
        var repository = await GitIssueLookup.DetectRepositoryAsync(entry.ProjectPath, identity, cancellationToken).ConfigureAwait(false);
        return repository switch
        {
            { Provider: GitRemoteProvider.GitHub } when string.Equals(repository.Host, GitRemoteUrl.GitHubHost, StringComparison.OrdinalIgnoreCase)
                => (new GitHubIssueWork(_client, repository, identity), repository, null),
            { Provider: GitRemoteProvider.GitLab } => (new GitLabIssueWork(_client, repository, identity, _pacer), repository, null),
            { Provider: GitRemoteProvider.AzureDevOps } when string.Equals(repository.Host, GitRemoteUrl.AzureDevOpsHost, StringComparison.OrdinalIgnoreCase)
                => (new AzureDevOpsIssueWork(_client, repository, identity, _pacer), repository, null),
            _ => (null, repository, NoRepository),
        };
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();
}

// The ready triggers. Each free place of an automation (max_runs) takes the oldest issue that waits: it claims it on
// GitHub, GitLab or Azure DevOps, reads it again, checks the claim, marks it and starts a run with the id of the claim. The run keeps its place past the end of its
// turn, until its session or a person completes or fails it; only then the labels say how it ended and the claim goes.
internal sealed partial class AutomationService
{
    internal const string WorkingLabel = "agent-working";
    internal const string DoneLabel = "agent-done";
    internal const string FailedLabel = "agent-failed";
    private const int ReadyListLength = 30;

    // The runs that hold an issue, by run id, until they ended and their turn ended, in either order.
    private readonly Dictionary<string, WorkRun> _work = new(StringComparer.Ordinal);

    /// <summary>
    /// Why a label cannot be the one of the issues a ready trigger takes: a label the work sets would take an issue again
    /// and again, and GitHub and GitLab read a comma, <c>.</c> or <c>..</c> as something else than one label. Null when it can.
    /// </summary>
    internal static string? ReadyLabelProblem(string label)
        => label is "." or ".." || label.Contains(',') ? "The label of a ready trigger is the name of one label: not . or .., and without a comma."
            : label.Equals(WorkingLabel, StringComparison.OrdinalIgnoreCase) || label.Equals(DoneLabel, StringComparison.OrdinalIgnoreCase)
                || label.Equals(FailedLabel, StringComparison.OrdinalIgnoreCase) || label.StartsWith("alta-", StringComparison.OrdinalIgnoreCase)
                ? $"The label of a ready trigger is not one the work sets: {WorkingLabel}, {DoneLabel}, {FailedLabel} or alta-<instance id>." : null;

    /// <summary>How many runs this service keeps as holding an issue.</summary>
    internal int HeldWork
    {
        get { lock (_gate) return _work.Count; }
    }

    /// <summary>Gets or sets the issues the ready triggers take; null for a host that takes none.</summary>
    internal IAutomationWorkSource? Work { get; set; }

    /// <summary>
    /// Ends a run that holds an issue, once: the issue gets <c>agent-done</c> or <c>agent-failed</c>, loses the labels of the
    /// work, then its claim, and the place of the run is free. A change the provider does not confirm is not sent again: the
    /// issue then keeps its claim for a person, the run fails, and the message says so. When only the first read of the claim
    /// fails or is unclear, nothing was sent: the run goes on and keeps its place, and the message says to ask again.
    /// </summary>
    /// <returns><c>ok</c>; <c>failed</c> with what was left, or with why to ask again; <c>refused</c> for a run that holds no issue; <c>not_found</c>.</returns>
    internal async Task<(string Status, string? Message)> FinishWorkAsync(string runId, bool succeeded)
    {
        WorkRun? work;
        var starting = false;
        lock (_gate)
        {
            if (_closed) return ("refused", "CodeAlta is closing.");
            if (!_work.TryGetValue(runId, out work)) work = null;
            else if (!work.Started) (work, starting) = (null, true);
            else if (work.Finishing) work = null;
            else work.Finishing = true;
        }

        if (starting)
            return ("refused", "This run is still starting: wait until its session has started before ending it.");
        if (work is null)
            return _state.Run(runId) is null ? ("not_found", null) : ("refused", "This run holds no issue: it was completed or failed already, it is being ended, or CodeAlta stopped during it.");
        var (problem, unread) = await TrySettleAsync(work, succeeded ? DoneLabel : FailedLabel).ConfigureAwait(false);
        if (unread)
        {
            // Nothing was sent: the run holds its issue and its place, and a turn that ended meanwhile is kept for its end.
            lock (_gate) work.Finishing = false;
            return ("failed", $"{work.Provider} did not say whether #{work.Claim.Number} is still claimed by this run ({problem}), so nothing was changed and the run goes on. "
                + $"Run `alta automation work {(succeeded ? "complete" : "fail")} {runId}` again.");
        }

        AutomationOutcome? turn;
        lock (_gate) turn = work.Turn;
        try
        {
            End(runId, work.AutomationId, (turn ?? new AutomationOutcome(AutomationRun.Completed)) with
            {
                Status = succeeded && problem is null ? AutomationRun.Completed : AutomationRun.Failed,
                Message = problem ?? (succeeded ? null : "The run said its work failed."),
            }, null);
        }
        finally
        {
            // Even if telling of the end failed, its place was freed. Only the usage of a late turn remains.
            AutomationOutcome? late = null;
            lock (_gate)
            {
                work.Ended = true;
                if (work.TurnEnded && _work.Remove(runId) && !ReferenceEquals(work.Turn, turn)) late = work.Turn;
            }

            KeepUsage(runId, late);
        }

        return problem is null ? ("ok", null) : ("failed", problem);
    }

    // Takes the ready issues of a trigger while its automation has free places. True when it may have more to take.
    private async Task<bool> HandleReadyAsync(AutomationEntry entry, AutomationTrigger trigger, Dictionary<string, string> problems, Dictionary<string, string> repositories,
        CancellationToken cancellationToken)
    {
        if (Work is not { } source)
        {
            problems.TryAdd(entry.Id, "This host takes no ready issues.");
            return false;
        }

        lock (_gate)
        {
            if (_closed || IsBusy(entry)) return true;
        }

        string holder;
        try
        {
            holder = source.Holder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            problems.TryAdd(entry.Id, "The instance id could not be read: " + FirstLine(exception.Message));
            return false;
        }

        var (issues, repository, problem) = await source.OpenAsync(entry, cancellationToken).ConfigureAwait(false);
        if (repository is not null) repositories[entry.Id] = repository.FullName;
        if (issues is null || repository is null)
        {
            problems.TryAdd(entry.Id, problem ?? RepositoryAutomationWork.NoRepository);
            return false;
        }

        var listed = await issues.ListAsync(trigger.ReadyLabel, ReadyListLength, cancellationToken).ConfigureAwait(false);
        if (listed.Value is null)
        {
            problems.TryAdd(entry.Id, listed.Problem ?? "The ready issues could not be read.");
            return false;
        }

        foreach (var issue in listed.Value.Where(issue => Waits(trigger, issue)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CanStartWork(entry)) return true;
            // The place is taken before the issue is: no other start takes it while the provider answers.
            lock (_gate)
            {
                if (_closed || IsBusy(entry)) return true;
                Reserve(entry.Id);
            }

            var started = false;
            try
            {
                var (stop, run) = await TakeAsync(entry, trigger, issues, repository, holder, issue.Number, cancellationToken).ConfigureAwait(false);
                started = run;
                if (stop is not null)
                {
                    problems.TryAdd(entry.Id, stop);
                    return false;
                }
            }
            finally
            {
                if (!started) lock (_gate) Unreserve(entry.Id);
            }
        }

        return false;
    }

    private bool CanStartWork(AutomationEntry entry)
        => !_state.Paused && Snapshot.Find(entry.Id) is { } current && current.ProjectId == entry.ProjectId
            && current.ProjectPath == entry.ProjectPath && Armed(current) && Allowance(current) == Allowance(entry);

    // Claims an issue for the place reserved for it and starts its run. Stop is null to go on with the next issue, else why the
    // look stops; Started says the run took the place.
    private async Task<(string? Stop, bool Started)> TakeAsync(AutomationEntry entry, AutomationTrigger trigger, IIssueWork issues, GitRepositoryReference repository,
        string holder, int number, CancellationToken cancellationToken)
    {
        var provider = repository.Provider.GetDisplayName();
        // A new run id for each attempt: its claim is its own, and a run never takes the claim of an earlier attempt.
        var runId = NewRunId();
        var stopping = _stop.Token;
        var claimed = await issues.ClaimAsync(number, holder, runId, cancellationToken).ConfigureAwait(false);
        if (claimed.Outcome == IssueWorkOutcome.Taken) return (null, false);
        if (claimed.Value is not { } claim)
            return (claimed.Outcome == IssueWorkOutcome.Unclear
                ? $"{provider} did not confirm the claim of #{number}: a claim it may have made keeps the issue from every worker until a person removes it ({claimed.Problem})."
                : $"#{number} could not be claimed: {claimed.Problem}", false);

        // Once claimed, finish or undo the changes even if the poll is cancelled. Only shutdown can interrupt that.
        var work = new WorkRun(issues, claim, provider, entry.Id, trigger.ReadyLabel, stopping);
        if (cancellationToken.IsCancellationRequested || !CanStartWork(entry))
            return (With("The run did not start.", await ReleaseUnmarkedAsync(work).ConfigureAwait(false)), false);

        // The list may be older than the work of others: only the issue as it is now says that it still waits.
        var read = await issues.ReadAsync(number, stopping).ConfigureAwait(false);
        if (read.Value is not { } issue || !Waits(trigger, issue))
        {
            var released = await issues.ReleaseAsync(claim, stopping).ConfigureAwait(false);
            if (released.Outcome != IssueWorkOutcome.Done) return (Stuck(provider, number, released.Problem), false);
            return (read.Outcome is IssueWorkOutcome.Done or IssueWorkOutcome.Gone ? null : $"#{number} could not be read: {read.Problem}", false);
        }

        // The claim is read again right before the first change: one that is no longer this run's marks nothing.
        var owner = await issues.CheckOwnerAsync(claim, stopping).ConfigureAwait(false);
        if (owner.Outcome is IssueWorkOutcome.Taken or IssueWorkOutcome.Gone) return (null, false);
        if (owner.Outcome != IssueWorkOutcome.Done) return (Stuck(provider, number, owner.Problem), false);
        var markedAny = false;
        foreach (var step in new Func<ValueTask<IssueWorkResult>>[]
        {
            () => issues.AddLabelsAsync(number, [WorkingLabel, work.HolderLabel], stopping),
            () => issues.RemoveLabelAsync(number, work.ReadyLabel, stopping),
            () => HasLabel(issue, DoneLabel) ? issues.RemoveLabelAsync(number, DoneLabel, stopping) : new(IssueWorkResult.Done),
            () => HasLabel(issue, FailedLabel) ? issues.RemoveLabelAsync(number, FailedLabel, stopping) : new(IssueWorkResult.Done),
        })
        {
            var marked = await step().ConfigureAwait(false);
            // Refused, nothing changed: before any label was written, release the claim directly without touching labels;
            // after labels changed, put the issue back under its claim. Unclear: what changed is not known, and nothing is undone blindly.
            if (marked.Outcome == IssueWorkOutcome.Failed)
            {
                var left = markedAny
                    ? await SettleAsync(work, work.ReadyLabel).ConfigureAwait(false)
                    : await ReleaseUnmarkedAsync(work).ConfigureAwait(false);
                return (With($"#{number} could not be marked as taken: {marked.Problem}", left), false);
            }

            if (marked.Outcome != IssueWorkOutcome.Done) return (Stuck(provider, number, marked.Problem), false);
            markedAny = true;
        }

        // What starts is the automation as it is now: changed, disabled or no longer allowed meanwhile, the issue waits again.
        if (cancellationToken.IsCancellationRequested || !CanStartWork(entry))
            return (With("The run did not start.", await SettleAsync(work, work.ReadyLabel).ConfigureAwait(false)), false);
        lock (_gate) _work[runId] = work;
        var item = new GitFeedItem(issue.Number, issue.Title, issue.Url, issue.Author, issue.CreatedAt) { Labels = issue.Labels };
        var prompt = EventPrompt(entry.Definition.Prompt, trigger, repository, item);
        if (Trigger(entry, trigger.KindName, Detail(item), prompt, waits: true, null, null, RepositoryEventJson(trigger, repository, item), null, claimedRunId: runId, reserved: true))
            return (null, true);
        // Paused or closing meanwhile: nothing started, and the issue waits again.
        lock (_gate) _work.Remove(runId);
        return (With("The run did not start.", await SettleAsync(work, work.ReadyLabel).ConfigureAwait(false)), false);
    }

    // The message of a run that did not start; an issue it held is settled first, under its claim. A start that was refused or
    // failed fails the issue, which the next look then does not take again; one refused for a reason of the moment (transient:
    // cancelled, the application closing, no capacity), or whose service closed or paused, or whose automation changed or was
    // disabled meanwhile, puts it back as ready. Once CodeAlta closes, nothing more can be sent: the issue then keeps its claim.
    private async Task<string> ReturnWorkAsync(string runId, AutomationEntry entry, string problem, bool transient)
    {
        WorkRun? work = null;
        bool closed;
        lock (_gate)
        {
            if (_work.TryGetValue(runId, out var held) && !held.Finishing && !held.Ended)
            {
                _work.Remove(runId);
                work = held;
            }

            closed = _closed;
        }

        if (work is null) return problem;
        var interrupted = transient || closed || !CanStartWork(entry);
        return With(problem, await SettleAsync(work, interrupted ? work.ReadyLabel : FailedLabel).ConfigureAwait(false));
    }

    // Marks a work run as started once its session exists and its guard is attached, allowing FinishWorkAsync to end it.
    private void MarkWorkStarted(string runId)
    {
        lock (_gate) if (_work.TryGetValue(runId, out var work)) work.Started = true;
    }

    // Releases a claim when the first label write was refused and no label on the issue was changed.
    private static async Task<string?> ReleaseUnmarkedAsync(WorkRun work)
    {
        try
        {
            var released = await work.Issues.ReleaseAsync(work.Claim, work.Stopping).ConfigureAwait(false);
            return released.Outcome == IssueWorkOutcome.Done ? null : Stuck(work.Provider, work.Claim.Number, released.Problem);
        }
        catch (OperationCanceledException)
        {
            return Stuck(work.Provider, work.Claim.Number, "CodeAlta closed.");
        }
    }

    // Under the claim of a run, once it checked that it still holds the issue: puts a label on it (ready to put it back, done
    // or failed to end it), takes the labels of the work off, and removes the claim last. Null when the provider confirmed all of it;
    // else what was left for a person, as nothing is sent again.
    private static async Task<string?> SettleAsync(WorkRun work, string label)
    {
        var (left, unread) = await TrySettleAsync(work, label).ConfigureAwait(false);
        return unread ? Stuck(work.Provider, work.Claim.Number, left) : left;
    }

    // As SettleAsync; Unread says that the first read of the claim failed or was unclear, and Left is then what the provider
    // answered: nothing was sent, and it can be asked again.
    private static async Task<(string? Left, bool Unread)> TrySettleAsync(WorkRun work, string label)
    {
        var (issues, claim, token) = (work.Issues, work.Claim, work.Stopping);
        var writing = false;
        try
        {
            var owner = await issues.CheckOwnerAsync(claim, token).ConfigureAwait(false);
            if (owner.Outcome is IssueWorkOutcome.Taken or IssueWorkOutcome.Gone)
                return ($"The claim of #{claim.Number} is no longer this run's: its labels were left as they are.", false);
            if (owner.Outcome != IssueWorkOutcome.Done) return (owner.Problem, true);
            writing = true;
            foreach (var step in new Func<ValueTask<IssueWorkResult>>[]
            {
                () => issues.AddLabelsAsync(claim.Number, [label], token),
                () => issues.RemoveLabelAsync(claim.Number, WorkingLabel, token),
                () => issues.RemoveLabelAsync(claim.Number, work.HolderLabel, token),
                () => issues.ReleaseAsync(claim, token),
            })
            {
                var done = await step().ConfigureAwait(false);
                if (done.Outcome != IssueWorkOutcome.Done) return (Stuck(work.Provider, claim.Number, done.Problem), false);
            }

            return (null, false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // An unexpected provider fault must not strand the run in Finishing. Only a read can be retried.
            const string failed = "The provider request failed.";
            if (token.IsCancellationRequested) return (Stuck(work.Provider, claim.Number, "CodeAlta closed."), false);
            return writing ? (Stuck(work.Provider, claim.Number, failed), false) : (failed, true);
        }
    }

    // A run that holds an issue keeps its place past the end of its turn, until it is completed or failed: true for one.
    private bool HoldsWork(string runId, AutomationOutcome outcome)
    {
        WorkRun? work;
        bool ended;
        lock (_gate)
        {
            if (!_work.TryGetValue(runId, out work)) return false;
            (work.TurnEnded, work.Turn) = (true, outcome);
            // Still ending, its end takes this usage; ended already, it goes now and keeps the usage of its turn.
            if (work.Finishing && !work.Ended) return true;
            if (ended = work.Ended) _work.Remove(runId);
        }

        if (ended)
        {
            KeepUsage(runId, outcome);
            return true;
        }

        _state.Update(runId, run => run.EndedAt is null ? run with
        {
            Message = $"Its turn ended: it holds #{work.Claim.Number} until `alta automation work complete {runId}` or `alta automation work fail {runId}`.",
        } : run);
        Changed?.Invoke();
        return true;
    }

    // What the turn of a run that ended before it used, written to the run without ending it again.
    private void KeepUsage(string runId, AutomationOutcome? turn)
    {
        if (turn?.Usage is not { } usage) return;
        _state.Update(runId, run => run with { InputTokens = usage.InputTokens, OutputTokens = usage.OutputTokens, Cost = usage.Cost, CostUnit = usage.CostUnit });
        Changed?.Invoke();
    }

    // Whether an issue waits for a worker of the trigger: open, ready, not taken and nobody's.
    private static bool Waits(AutomationTrigger trigger, WorkIssue issue)
        => issue is { Open: true, Assignees.Count: 0 } && HasLabel(issue, trigger.ReadyLabel) && !HasLabel(issue, WorkingLabel)
            && (trigger.Authors == AutomationAuthors.Anyone || issue.AuthorTrusted);

    private static bool HasLabel(WorkIssue issue, string label) => issue.Labels.Contains(label, StringComparer.OrdinalIgnoreCase);

    private static string With(string why, string? left) => left is null ? why : why + " " + left;

    private static string Stuck(string provider, int number, string? problem)
        => $"#{number} keeps the claim of this run for a person to clean up: {provider} did not confirm a change, which is not sent again ({problem}).";

    private sealed class WorkRun(IIssueWork issues, IssueClaim claim, string provider, string automationId, string readyLabel, CancellationToken stopping)
    {
        public CancellationToken Stopping { get; } = stopping;
        public IIssueWork Issues { get; } = issues;
        public IssueClaim Claim { get; } = claim;
        // GitHub, GitLab or Azure DevOps, as the messages name it.
        public string Provider { get; } = provider;
        public string AutomationId { get; } = automationId;
        public string ReadyLabel { get; } = readyLabel;
        public string HolderLabel => "alta-" + Claim.Holder;
        // Under the gate: Started once its session exists; Finishing while being completed or failed; Ended once it is.
        public bool Started { get; set; }
        public bool Finishing { get; set; }
        public bool Ended { get; set; }
        public bool TurnEnded { get; set; }
        // Under the gate: how its turn ended, kept for the end of the run.
        public AutomationOutcome? Turn { get; set; }
    }
}
