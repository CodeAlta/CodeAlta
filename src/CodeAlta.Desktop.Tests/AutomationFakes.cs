using System.Collections.Concurrent;
using CodeAlta.Automations;
using CodeAlta.Plugin.Git;

namespace CodeAlta.Desktop.Tests;

// What the tests of the automations put in place of the network, the clock and the sessions.

internal sealed class FakeAutomationFeed : IAutomationFeed
{
    internal GitRepositoryReference Repository { get; } = GitRepositoryReference.GitHub("org", "repo");

    internal List<GitFeedItem> Issues { get; } = [];

    internal List<GitFeedItem> PullRequests { get; } = [];

    /// <summary>What every reading answers, instead of the lists.</summary>
    internal GitFeedPage? Answer { get; set; }

    internal string? EntityTag { get; set; }

    /// <summary>What is answered about an item that does not say who can write.</summary>
    internal bool? Trust { get; set; }

    internal List<(string Directory, GitFeedKind Kind, string? Tag)> Reads { get; } = [];

    internal List<(string Directory, GitFeedKind Kind, GitFeedSort Sort, string? Tag)> SortReads { get; } = [];

    /// <summary>What happens while a list is being read, such as the user pausing the automations.</summary>
    internal Action? OnRead { get; set; }

    public ValueTask<GitFeedPage> ReadAsync(string directory, GitFeedKind kind, string? entityTag, CancellationToken cancellationToken)
        => ReadAsync(directory, kind, GitFeedSort.Default, entityTag, cancellationToken);

    public ValueTask<GitFeedPage> ReadAsync(string directory, GitFeedKind kind, GitFeedSort sort, string? entityTag, CancellationToken cancellationToken)
    {
        Reads.Add((directory, kind, entityTag));
        SortReads.Add((directory, kind, sort, entityTag));
        OnRead?.Invoke();
        if (Answer is { } answer) return new(answer);
        if (EntityTag is not null && entityTag == EntityTag) return new(new GitFeedPage(GitFeedStatus.NotModified, Repository, [], entityTag));
        return new(new GitFeedPage(GitFeedStatus.Ok, Repository, [.. kind == GitFeedKind.Issues ? Issues : PullRequests], EntityTag));
    }

    public ValueTask<bool?> IsTrustedAsync(GitRepositoryReference repository, GitFeedItem item, CancellationToken cancellationToken)
        => new(item.Trusted ?? Trust);
}

internal sealed class AutomationClock : TimeProvider
{
    private long _ticks;

    public DateTimeOffset Now
    {
        get => new(Volatile.Read(ref _ticks), TimeSpan.Zero);
        set => Volatile.Write(ref _ticks, value.UtcTicks);
    }

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class FakeAutomationRunner : IAutomationRunner
{
    private readonly ConcurrentQueue<FakeAutomationStart> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);

    internal ConcurrentBag<FakeAutomationStart> Starts { get; } = [];

    internal string? Refuse { get; set; }

    /// <summary>Gets or sets whether a refusal is for a reason of the moment, as a cancelled start or no capacity.</summary>
    internal bool Transient { get; set; }

    /// <summary>Gets or sets what starting a run throws, after the start is recorded; null for nothing.</summary>
    internal Exception? Fault { get; set; }

    /// <summary>Gets or sets what happens while a run starts, before it is refused or started, such as the user pausing.</summary>
    internal Action? BeforeStart { get; set; }

    /// <summary>Gets or sets an asynchronous action awaited while a run starts, receiving its run id.</summary>
    internal Func<string, Task>? BeforeStartAsync { get; set; }

    /// <summary>Gets or sets who answers the approvals of a run with autonomy; null gives its runs no guard.</summary>
    internal Func<CodeAlta.Agent.AgentPermissionRequest, CancellationToken, Task<CodeAlta.Agent.AgentPermissionDecision>>? Ask { get; set; }

    /// <summary>Gets the guard of the last run started with one.</summary>
    internal AutomationRunGuard? Guard { get; private set; }

    public Task<AutomationStart> StartAsync(AutomationEntry entry, string runId, string prompt, string? detail, CancellationToken cancellationToken)
        => StartAsync(entry, runId, prompt, detail, false, null, cancellationToken);

    public async Task<AutomationStart> StartAsync(AutomationEntry entry, string runId, string prompt, string? detail, bool dryRun, string? eventJson, CancellationToken cancellationToken,
        bool preferTextForUntypedEvent = false, Func<bool>? canStartWork = null)
    {
        var start = new FakeAutomationStart(entry, runId, prompt) { Detail = detail, EventJson = eventJson, HoldsIssue = canStartWork is not null };
        Starts.Add(start);
        _pending.Enqueue(start);
        _signal.Release();
        BeforeStart?.Invoke();
        if (BeforeStartAsync is { } beforeAsync) await beforeAsync(runId);
        if (Fault is { } fault) throw fault;
        if (Refuse is { } problem) return new AutomationStart(null, problem, null) { Transient = Transient };
        var guard = Ask is { } ask && entry.Definition.Autonomy is not null ? Guard = new AutomationRunGuard(entry, new AutomationCallBreaker(), ask, TimeProvider.System, false) : null;
        return new AutomationStart("session-" + Starts.Count, null, start.Completion) { Guard = guard };
    }

    internal async Task<FakeAutomationStart> NextAsync()
    {
        Assert.IsTrue(await _signal.WaitAsync(TestTime.Seconds(10)), "No run was started."); // not a Task
        Assert.IsTrue(_pending.TryDequeue(out var start));
        return start!;
    }
}

internal sealed class FakeAutomationStart(AutomationEntry entry, string runId, string prompt)
{
    private readonly TaskCompletionSource<AutomationOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal AutomationEntry Entry => entry;

    internal string RunId => runId;

    internal string Prompt => prompt;

    internal string? Detail { get; init; }

    /// <summary>The event that started the run as a JSON object for its script; null for none.</summary>
    internal string? EventJson { get; init; }

    internal bool HoldsIssue { get; init; }

    internal Task<AutomationOutcome> Completion => _completion.Task;

    internal void Complete(AutomationOutcome outcome) => _completion.TrySetResult(outcome);
}

// The commands of the command triggers: each one waits until a test says how it ended.
internal sealed class FakeAutomationCommands : IAutomationCommands
{
    private readonly Lock _gate = new();
    private readonly List<FakeAutomationCommand> _started = [];

    /// <summary>Why no command can be started; null when they can.</summary>
    internal string? Refuse { get; set; }

    /// <summary>How many commands were started.</summary>
    internal int Count
    {
        get { lock (_gate) return _started.Count; }
    }

    /// <summary>The one command that was started with a command line.</summary>
    internal FakeAutomationCommand Single(string command)
    {
        lock (_gate) return _started.Single(started => started.Command == command);
    }

    /// <summary>The command that was last started with a command line.</summary>
    internal FakeAutomationCommand Last(string command)
    {
        lock (_gate) return _started.Last(started => started.Command == command);
    }

    public IAutomationCommand Start(string command, string folder, string? projectId)
    {
        if (Refuse is { } problem) throw new InvalidOperationException(problem);
        var started = new FakeAutomationCommand(command, folder) { ProjectId = projectId };
        lock (_gate) _started.Add(started);
        return started;
    }
}

internal sealed class FakeAutomationCommand(string command, string folder) : IAutomationCommand
{
    private readonly TaskCompletionSource<AutomationCommandExit> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _killed;

    internal string Command => command;

    internal string Folder => folder;

    internal string? ProjectId { get; init; }

    internal bool Killed => Volatile.Read(ref _killed) != 0;

    public Task<AutomationCommandExit> Completion => _completion.Task;

    /// <summary>Ends the command by itself.</summary>
    internal void Exit(int code, string output) => _completion.TrySetResult(new(code, output));

    public void Kill()
    {
        Interlocked.Exchange(ref _killed, 1);
        _completion.TrySetResult(new(-1, string.Empty));
    }
}

internal sealed class AutomationTempRoot : IDisposable
{
    internal string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CodeAlta-automations-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
