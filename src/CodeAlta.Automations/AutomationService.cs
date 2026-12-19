using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Core.IO;

namespace CodeAlta.Automations;

/// <summary>The automations as they are known at one moment.</summary>
/// <param name="Entries">The automations that were read, by name.</param>
/// <param name="Faults">What could not be read as an automation.</param>
/// <param name="Scanned">Whether the configuration files were read at least once.</param>
internal sealed record AutomationSnapshot(IReadOnlyList<AutomationEntry> Entries, IReadOnlyList<AutomationFault> Faults, bool Scanned)
{
    internal static readonly AutomationSnapshot Empty = new([], [], false);

    /// <summary>The automation with an identifier, or null.</summary>
    internal AutomationEntry? Find(string id) => Entries.FirstOrDefault(entry => entry.Id == id);
}

/// <summary>
/// The automations of the application. It reads them from the configuration of the user and of each project,
/// away from the thread that asks; it runs the ones whose schedule is due, whose event happened in the
/// repository of their project or whose command succeeded; and it keeps what each run started.
/// </summary>
/// <remarks>
/// A schedule is read on the clock of the machine. A time that passed while the application was not running, or
/// while the computer slept, is not run later, unless the automation asks to catch up: it then runs once.
/// <para>
/// The configuration of a project comes with its repository: other people write it. The triggers of an automation
/// kept there start it only once the user allowed that automation here, as it is and where it is: a change of its
/// prompt, model or triggers asks again, and so does the same automation in another folder. What is saved through
/// this application is allowed by that. Running by hand needs no allowance: the user sees what they run. For the
/// same reason a configuration file of a project that is a link is neither read nor written: it may name any file.
/// </para>
/// </remarks>
internal sealed partial class AutomationService : IAsyncDisposable
{
    /// <summary>How late a schedule may be and still run without having asked to catch up.</summary>
    internal static readonly TimeSpan Late = TimeSpan.FromMinutes(2);

    /// <summary>How often the configuration files are looked at again for changes made outside the application.</summary>
    internal static readonly TimeSpan RescanEvery = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);
    private static readonly byte[] Utf8Mark = [0xEF, 0xBB, 0xBF];
    private const int MaximumFileBytes = 4 * 1024 * 1024;
    private const string NoSuchAutomation = "There is no such automation.";

    private readonly Lock _gate = new();
    private readonly string _globalConfigPath;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ProjectDescriptor>>> _projects;
    private readonly AutomationStateStore _state;
    private readonly IAutomationRunner _runner;
    private readonly Func<AutomationEntry, string?>? _scriptHash;
    private readonly IAutomationClaims? _claims;
    private readonly string? _assignedConfigPath;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;
    private readonly CancellationTokenSource _stop = new();
    // One change of a configuration file at a time: each reads the file, changes one table and writes it back.
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly Dictionary<string, FileRead> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Id, string Trigger), DateTimeOffset?> _due = [];
    private readonly Dictionary<string, int> _running = new(StringComparer.Ordinal);
    private readonly List<Task> _observers = [];
    // The fingerprint of a definition is asked at every look at the schedules: it is computed once for each one read.
    private readonly ConditionalWeakTable<AutomationDefinition, string> _fingerprints = new();
    private readonly DateTimeOffset? _aliveBefore;
    private AutomationSnapshot _snapshot = AutomationSnapshot.Empty;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _scan;
    private bool _scanning;
    private bool _scanAgain;
    private Task? _loop;
    private DateTimeOffset _scannedAt;
    private bool _closed;

    /// <summary>Creates the service. Nothing is read or run before <see cref="Start"/>.</summary>
    /// <param name="globalConfigPath">The configuration file of the user.</param>
    /// <param name="projects">Gives the projects of the application.</param>
    /// <param name="state">What this instance remembers of the automations.</param>
    /// <param name="runner">Starts the session of a run.</param>
    /// <param name="time">The clock.</param>
    /// <param name="zone">The time zone the schedules are read in.</param>
    /// <param name="feed">Reads the repositories for the event triggers, and is disposed with the service; null when they are not watched.</param>
    /// <param name="trackers">Gives the plugins that say what happened in a tracker, as they are active when asked; null when there are none.</param>
    /// <param name="commands">Runs the commands of the command triggers; null when they are not run.</param>
    /// <param name="scriptHash">
    /// Gives the hash of the script an automation runs, as the library holds it now, or null when there is none: what
    /// an automation that runs a script is allowed with. Null when no automation runs a script.
    /// </param>
    /// <param name="claims">
    /// Claims each due time of a schedule before its run starts, so that it runs once whoever fires it (a node); null
    /// when nothing else may fire it (the desktop).
    /// </param>
    /// <param name="assignedConfigPath">
    /// The file of the automations other devices of the user assigned to this machine, read beside the configuration
    /// of the user and written only through <see cref="SaveAssignedAsync"/>; null for none.
    /// </param>
    internal AutomationService(string globalConfigPath, Func<CancellationToken, Task<IReadOnlyList<ProjectDescriptor>>> projects,
        AutomationStateStore state, IAutomationRunner runner, TimeProvider time, TimeZoneInfo zone, IAutomationFeed? feed = null,
        Func<IReadOnlyList<CodeAlta.Plugins.Abstractions.IIssueEventSource>>? trackers = null, IAutomationCommands? commands = null,
        Func<AutomationEntry, string?>? scriptHash = null, IAutomationClaims? claims = null, string? assignedConfigPath = null)
    {
        _trackers = trackers;
        _commands = commands;
        _scriptHash = scriptHash;
        _claims = claims;
        _assignedConfigPath = string.IsNullOrWhiteSpace(assignedConfigPath) ? null : assignedConfigPath;
        ArgumentException.ThrowIfNullOrWhiteSpace(globalConfigPath);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(zone);
        (_globalConfigPath, _projects, _state, _runner, _time, _zone, _feed) = (globalConfigPath, projects, state, runner, time, zone, feed);
        _aliveBefore = state.AliveAt;
        _sources.Signaled += OnSourceSignaled;
        // The Automation trigger reads the runs of this service: it looks again whenever they change.
        var runs = new AutomationRunTriggerSource(this);
        _sources.AddBuiltIn(runs.Contribution);
        Changed += runs.Signal.Raise;
        // The sessions of the runs keep the guard of their automation as it is now, a try staying a try, after their run too.
        if (runner is AutomationRunner concrete)
        {
            // The calls of the hour of the allowed tools are kept with the state: a restart does not give them again.
            concrete.Breaker = new AutomationCallBreaker(state);
            concrete.Origin = (automationId, runId) => (Snapshot.Entries.FirstOrDefault(entry => entry.Id == automationId),
                _state.Run(runId) is { } run ? run.Trigger == TryTrigger : null);
        }
    }

    /// <summary>Raised, on any thread, when the automations, their runs or their state changed.</summary>
    internal event Action? Changed;

    /// <summary>
    /// Gets or sets where a run that ended tells the user, for an automation that asks for it (<see cref="AutomationDefinition.Notify"/>);
    /// null for a host that has nowhere to show it.
    /// </summary>
    internal CodeAlta.Orchestration.Runtime.IUserNotifications? Notifications { get; set; }

    /// <summary>
    /// Gets or sets what runs by hand an automation placed on another machine (<see cref="AutomationDefinition.RunsOn"/>);
    /// null when this host places none: such an automation then fails to run by hand here.
    /// </summary>
    internal IAutomationPlacement? Placement { get; set; }

    /// <summary>
    /// Gets or sets whether the triggers of an automation may start it on this host beyond what the service checks itself: a
    /// machine of a pool that lost one of its tags arms none of its triggers. Null arms them all.
    /// </summary>
    internal Func<AutomationEntry, bool>? ArmedHere { get; set; }

    /// <summary>Gets the automations as they were last read.</summary>
    internal AutomationSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    /// <summary>Gets or sets whether the triggers start nothing. Running an automation by hand still works.</summary>
    internal bool Paused
    {
        get => _state.Paused;
        set
        {
            if (_state.Paused == value) return;
            _state.Paused = value;
            lock (_gate)
            {
                // What happens in a repository while paused is not an event once resumed.
                _looked.Clear();
                _tags.Clear();
                _lookedAt = null;
                _sourceLooked.Clear();
            }

            Wake();
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Whether the triggers of an automation may start it: always for one kept with the user that sends a prompt, and
    /// for one kept with a project, or that runs a script, once the user allowed it as it is now, in that file, with
    /// that script: a script saved by an agent or brought by someone else asks again.
    /// </summary>
    internal bool IsAllowed(AutomationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return !NeedsAllowance(entry) || _state.IsAllowed(entry.Id, Allowance(entry));
    }

    /// <summary>Allows the triggers of an automation of a project, or that runs a script, to start it, as it is now.</summary>
    /// <returns>Whether there is such an automation.</returns>
    internal bool Allow(string id)
    {
        if (Snapshot.Find(id) is not { } entry) return false;
        if (NeedsAllowance(entry)) _state.Allow(entry.Id, Allowance(entry));
        lock (_gate)
        {
            // Its schedules count from now, its event triggers look at their repository soon, and its commands are started.
            foreach (var key in _due.Keys.Where(key => key.Id == id).ToArray()) _due.Remove(key);
            Reschedule(_time.GetUtcNow(), first: false);
            _lookSoon = true;
        }

        Wake();
        Changed?.Invoke();
        return true;
    }

    // Whether the triggers of an automation start it here: it is enabled, can run as defined, is allowed, is not placed
    // on another machine, which fires its triggers in place of this one, and no machine it left may still run its copy.
    private bool Armed(AutomationEntry entry)
        => entry is { Definition.Enabled: true, Definition.IsPlaced: false, Problem: null } && IsAllowed(entry) && Placement?.WaitsHere(entry.Id) is null
            && ArmedHere?.Invoke(entry) != false;

    // What is allowed is what the automation does and the file it is in: the same table in another folder is another one.
    private string Allowance(AutomationEntry entry)
    {
        var content = _fingerprints.GetValue(entry.Definition, static definition => definition.Fingerprint());
        // The script is read as it is now: a change of it is a change of what runs.
        if (entry.Definition.Script is not null) content += "\n" + (_scriptHash?.Invoke(entry) ?? "missing");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content + "\n" + PathKey(entry.Source.FilePath))));
    }

    private static bool NeedsAllowance(AutomationEntry entry) => !entry.Source.IsGlobal || entry.Definition.Script is not null;

    /// <summary>Starts reading the configuration files and watching the schedules, without waiting for either.</summary>
    internal void Start()
    {
        lock (_gate)
        {
            if (_closed || _loop is not null) return;
            _loop = Task.Run(() => LoopAsync(_stop.Token));
        }

        _ = RefreshAsync();
    }

    /// <summary>Reads the configuration files again. Calls made while a reading is in progress share the next one.</summary>
    /// <returns>A task that completes when what was on disk at the call has been read.</returns>
    internal Task RefreshAsync()
    {
        lock (_gate)
        {
            if (_closed) return Task.CompletedTask;
            if (_scanning)
            {
                _scanAgain = true;
                return _scan!;
            }

            _scanning = true;
            return _scan = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        await ScanAsync(_stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // Closing, or a reading that failed as a whole: what was read before stays, and the next one tries again.
                        lock (_gate) (_scanning, _scanAgain) = (false, false);
                        return;
                    }

                    // Decided under the gate: a caller that comes after this either joins a reading or starts one.
                    lock (_gate)
                    {
                        if (!_scanAgain)
                        {
                            _scanning = false;
                            return;
                        }

                        _scanAgain = false;
                    }
                }
            });
        }
    }

    /// <summary>The next time a schedule of an automation is due; null without one, when it is disabled or while paused.</summary>
    internal DateTimeOffset? NextDue(string id)
    {
        lock (_gate)
        {
            if (_state.Paused || _snapshot.Find(id) is not { } entry || !Armed(entry)) return null;
            DateTimeOffset? next = null;
            foreach (var (key, due) in _due)
            {
                if (key.Id == id && due is { } time && (next is null || time < next)) next = time;
            }

            return next;
        }
    }

    /// <summary>
    /// The times the schedules are due in the hours to come, soonest first: nothing while paused. The window is cut
    /// in slots and an automation is listed once in a slot, with its first time there: a schedule that is due every
    /// minute then shows as due all along, not as a thousand times.
    /// </summary>
    /// <param name="window">How far ahead to look.</param>
    /// <param name="slots">In how many slots the window is cut.</param>
    /// <param name="maximum">The most times returned.</param>
    internal IReadOnlyList<(string Id, DateTimeOffset At)> Upcoming(TimeSpan window, int slots, int maximum)
    {
        AutomationSnapshot snapshot;
        lock (_gate) snapshot = _snapshot;
        if (_state.Paused || slots < 1) return [];
        var now = _time.GetUtcNow();
        var until = now + window;
        var times = new List<(string Id, DateTimeOffset At)>();
        foreach (var entry in snapshot.Entries)
        {
            if (!Armed(entry)) continue;
            var own = new SortedDictionary<int, DateTimeOffset>();
            foreach (var trigger in entry.Definition.Triggers)
            {
                if (Schedule(trigger) is not { } schedule) continue;
                var zone = ZoneOf(entry);
                for (var (at, count) = (schedule.Next(now, zone), 0); at is { } time && time <= until && count < 2000; (at, count) = (schedule.Next(time, zone), count + 1))
                {
                    var slot = Math.Min(slots - 1, (int)((time - now).Ticks * slots / window.Ticks));
                    if (!own.TryGetValue(slot, out var first) || time < first) own[slot] = time;
                }
            }

            times.AddRange(own.Values.Select(time => (entry.Id, time)));
        }

        times.Sort(static (left, right) => left.At.CompareTo(right.At));
        return times.Count <= maximum ? times : times.GetRange(0, maximum);
    }

    /// <summary>Whether a run of an automation is in progress.</summary>
    internal bool IsRunning(string id)
    {
        lock (_gate) return _running.GetValueOrDefault(id) > 0;
    }

    /// <summary>The runs, newest first.</summary>
    internal IReadOnlyList<AutomationRun> Runs(string? id, int limit) => _state.Runs(id, limit);

    /// <summary>The run that started a session, or null.</summary>
    internal AutomationRun? RunOfSession(string sessionId) => _state.RunOfSession(sessionId);

    /// <summary>A run by its id, or null.</summary>
    internal AutomationRun? Run(string runId) => _state.Run(runId);

    /// <summary>The time on the clock of the service.</summary>
    internal DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>Records that a trigger of an automation started nothing, and why, as a run that was skipped.</summary>
    /// <param name="automationId">The automation.</param>
    /// <param name="trigger">The kind of the trigger.</param>
    /// <param name="detail">What the trigger was about.</param>
    /// <param name="message">Why nothing started.</param>
    internal void RecordSkipped(string automationId, string trigger, string? detail, string message)
    {
        if (Snapshot.Find(automationId) is not { } entry) return;
        var now = _time.GetUtcNow();
        _state.Add(new AutomationRun(NewRunId(), automationId, now, trigger)
        {
            Name = entry.Definition.Name, ProjectId = entry.ProjectId, Detail = detail, Status = AutomationRun.Skipped, Message = message, EndedAt = now,
        });
        Changed?.Invoke();
    }

    /// <summary>The next times a trigger is due, for the user who writes it.</summary>
    /// <returns>The times, or what is wrong with the trigger.</returns>
    internal (IReadOnlyList<DateTimeOffset> Times, string? Problem) Preview(AutomationTrigger trigger, int count)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        if (!AutomationSchedule.TryCreate(trigger, out var schedule, out var problem)) return ([], problem);
        var times = new List<DateTimeOffset>();
        var after = _time.GetUtcNow();
        while (times.Count < count && schedule!.Next(after, _zone) is { } next)
        {
            times.Add(next);
            after = next;
        }

        return (times, null);
    }

    /// <summary>
    /// Writes an automation in the configuration of the user, or of a project. Nothing is written unless the
    /// file, with the automation in it, reads back with that automation. What is written in the file of a
    /// project is allowed by that: the user, or a session of theirs, wrote it here.
    /// </summary>
    /// <param name="definition">The automation.</param>
    /// <param name="projectId">The project whose configuration holds it; null for the configuration of the user.</param>
    /// <param name="cancellationToken">Cancels before the file is written.</param>
    /// <returns>What refused the automation, or null once it is written and read back.</returns>
    internal Task<string?> SaveAsync(AutomationDefinition definition, string? projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return SaveAsync(definition with
        {
            // A project's own file runs its automations in that project.
            Project = projectId is null ? definition.Project : null,
            RunsOn = projectId is null ? definition.RunsOn : null,
            RunsOnTags = projectId is null ? definition.RunsOnTags : null,
        }, token => SourceAsync(projectId, token), cancellationToken);
    }

    /// <summary>
    /// Writes an automation another device of the user assigned to this machine, in the file of the assigned
    /// automations: it runs here as it is written, its project being a folder of this machine. It is allowed by that,
    /// as what the user saves is: the host checked the device that assigned it.
    /// </summary>
    /// <param name="definition">The automation.</param>
    /// <param name="cancellationToken">Cancels before the file is written.</param>
    /// <returns>What refused the automation, or null once it is written and read back.</returns>
    /// <exception cref="InvalidOperationException">The service has no file of assigned automations.</exception>
    internal Task<string?> SaveAssignedAsync(AutomationDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (_assignedConfigPath is null) throw new InvalidOperationException("This host takes no automation from other devices.");
        return SaveAsync(definition with { RunsOn = null, RunsOnTags = null }, _ => Task.FromResult<AutomationSource?>(AssignedSource), cancellationToken);
    }

    /// <summary>Whether an automation is one another device assigned to this machine.</summary>
    internal bool IsAssigned(string id) => Snapshot.Find(id) is { Source.IsAssigned: true };

    private AutomationSource? AssignedSource => _assignedConfigPath is null ? null : new(_assignedConfigPath, null, null) { IsAssigned = true };

    private async Task<string?> SaveAsync(AutomationDefinition definition, Func<CancellationToken, Task<AutomationSource?>> source, CancellationToken cancellationToken)
    {
        definition = definition with
        {
            Name = definition.Name.Trim(),
            Prompt = definition.Prompt.ReplaceLineEndings("\n").Trim(),
        };
        if (AutomationConfig.Validate(definition) is { } invalid) return invalid;
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = await source(cancellationToken).ConfigureAwait(false);
            if (target is null) return "Its project is no longer one of the projects of CodeAlta.";
            // What another device assigned stays apart from what the user of this machine writes: neither takes the other's place.
            if (Snapshot.Find(definition.Id) is { } existing && existing.Source.IsAssigned != target.IsAssigned)
                return existing.Source.IsAssigned ? "This automation was assigned to this machine by another device: it is changed there."
                    : "An automation of this machine has the identifier of this one.";
            // An automation has one definition: saved in another file, it leaves the one it was in.
            var previous = Snapshot.Find(definition.Id) is { } found && !SamePath(found.Source.FilePath, target.FilePath) ? found.Source : null;
            var refused = await Task.Run(() =>
            {
                var problem = Edit(target, before =>
                {
                    var after = AutomationConfig.Write(before, definition);
                    if (ReadBack(after, definition.Id, target) is { } unreadable) return (null, unreadable);
                    if (target is { IsGlobal: true, IsAssigned: false } && CodeAltaConfigStore.ValidateGlobalConfigContent(after, target.FilePath) is { IsValid: false } invalidFile)
                        return (null, "The configuration file would no longer be valid: " + invalidFile.Message);
                    return (after, null);
                }, cancellationToken);
                if (problem is null && previous is not null && File.Exists(previous.FilePath))
                    Edit(previous, other => (AutomationConfig.Remove(other, definition.Id), null), CancellationToken.None);
                return problem;
            }, cancellationToken).ConfigureAwait(false);
            if (refused is not null) return refused;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return FirstLine(exception.Message);
        }
        finally
        {
            _writes.Release();
        }

        await RefreshAsync().ConfigureAwait(false);
        // What was read back is what is allowed: the definition as the file now holds it.
        if (Snapshot.Find(definition.Id) is { } saved && NeedsAllowance(saved)) Allow(definition.Id);
        return null;
    }

    /// <summary>
    /// Turns the triggers of an automation on or off, in the file as it is now: what was changed there since it
    /// was last read stays. It does not allow an automation: what it does was not read for that.
    /// </summary>
    /// <returns>What refused, or null.</returns>
    internal async Task<string?> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken)
    {
        if (Snapshot.Find(id) is not { } entry) return NoSuchAutomation;
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var refused = await Task.Run(() => Edit(entry.Source, before =>
            {
                if (AutomationConfig.Read(before, entry.Source).Definitions.FirstOrDefault(definition => definition.Id == id) is not { } current) return (null, NoSuchAutomation);
                if (current.Enabled == enabled) return (before, null);
                var after = AutomationConfig.Write(before, current with { Enabled = enabled });
                return ReadBack(after, id, entry.Source) is { } unreadable ? (null, unreadable) : (after, null);
            }, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (refused is not null) return refused;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return FirstLine(exception.Message);
        }
        finally
        {
            _writes.Release();
        }

        await RefreshAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>Removes an automation from its configuration file. Its runs and their sessions stay.</summary>
    /// <returns>What refused, or null.</returns>
    internal async Task<string?> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        if (Snapshot.Find(id) is not { } entry) return NoSuchAutomation;
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => Edit(entry.Source, before => (AutomationConfig.Remove(before, id), null), cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return FirstLine(exception.Message);
        }
        finally
        {
            _writes.Release();
        }

        await RefreshAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>Gets the token of the work of the service: canceled once it is disposed.</summary>
    internal CancellationToken Stopping => _stop.Token;

    /// <summary>
    /// Says that a run in progress waits for a seat of the machine (<see cref="AutomationRun.Queued"/>): it goes on as running
    /// once its session starts.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="message">What it waits for, in words.</param>
    /// <returns>The run as it is now; null for a run that is not known.</returns>
    internal AutomationRun? MarkQueued(string runId, string message)
    {
        // A run its owner continued past a budget (held) may then wait for a seat.
        var queued = _state.Update(runId, current => current.Status is AutomationRun.Running or AutomationRun.Held && current.SessionId is null
            ? current with { Status = AutomationRun.Queued, Message = message } : current);
        Changed?.Invoke();
        return queued;
    }

    /// <summary>
    /// Says that a run in progress waits for its owner to continue it anyway (<see cref="AutomationRun.Held"/>): it goes on
    /// as running once its session starts.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="message">What it waits for, in words.</param>
    /// <returns>The run as it is now; null for a run that is not known.</returns>
    internal AutomationRun? MarkHeld(string runId, string message)
    {
        var held = _state.Update(runId, current => current.Status == AutomationRun.Running && current.SessionId is null
            ? current with { Status = AutomationRun.Held, Message = message } : current);
        Changed?.Invoke();
        return held;
    }

    /// <summary>Runs an automation now, whatever its triggers, and whether or not it is enabled.</summary>
    /// <returns>The run once its session exists or it failed to start; null when there is no such automation.</returns>
    internal Task<AutomationRun?> RunAsync(string id, CancellationToken cancellationToken) => RunAsync(id, null, cancellationToken);

    /// <summary>
    /// Runs an automation by hand with the id its run takes, given by who asked it: a run with that id that exists already
    /// is answered as it is, never started again.
    /// </summary>
    /// <param name="id">The automation.</param>
    /// <param name="runId">The id of the run; null for a new one.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The run; null for an automation that does not exist.</returns>
    internal Task<AutomationRun?> RunAsync(string id, string? runId, CancellationToken cancellationToken) => RunAsync(id, runId, false, cancellationToken);

    /// <summary>
    /// Runs an automation by hand, or tries it: a dry run of its own prompt, whose tools it calls by itself are fakes that
    /// record their calls on the run. A run with the id given that exists already is answered as it is.
    /// </summary>
    /// <param name="id">The automation.</param>
    /// <param name="runId">The id of the run; null for a new one.</param>
    /// <param name="dryRun">Whether it is a dry run.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The run; null for an automation that does not exist.</returns>
    internal async Task<AutomationRun?> RunAsync(string id, string? runId, bool dryRun, CancellationToken cancellationToken)
    {
        if (Snapshot.Find(id) is not { } entry) return null;
        if (runId is not null && Runs(id, AutomationStateStore.MaximumRuns).FirstOrDefault(run => run.Id == runId) is { } known) return known;
        if (entry.Definition.IsPlaced)
        {
            // It runs on the machine it is placed on, which records the run.
            if (Placement is { } placement) return await placement.RunAsync(entry, dryRun, cancellationToken).ConfigureAwait(false);
            entry = entry with { Problem = entry.Problem ?? "It runs on another machine, which this one cannot reach." };
        }

        if (entry.Problem is { } problem)
        {
            var refused = new AutomationRun(NewRunId(), id, _time.GetUtcNow(), dryRun ? TryTrigger : "manual")
                { Name = entry.Definition.Name, Status = AutomationRun.Failed, Message = problem, EndedAt = _time.GetUtcNow() };
            _state.Add(refused);
            Changed?.Invoke();
            return refused;
        }

        // The trigger of a try says it is one: its own prompt has no detail.
        return dryRun ? await BeginAsync(entry, TryTrigger, null, entry.Definition.Prompt, cancellationToken, runId).ConfigureAwait(false)
            : await BeginAsync(entry, "manual", null, entry.Definition.Prompt, cancellationToken, runId).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the schedules, ends the commands of the triggers and waits for what was being read or started.
    /// Sessions that are running keep going.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        List<IAutomationCommand> commands;
        List<CancellationTokenSource> sourceListeners;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            commands = EndCommands();
            StopListeners();
            sourceListeners = EndSourceListeners();
            pending = [.. new[] { _loop, _scan, _look }.OfType<Task>(), .. _observers];
        }

        foreach (var command in commands) command.Kill();
        foreach (var listener in sourceListeners) Cancel(listener);
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // What was being read or started ended badly, or late: closing the application does not wait for it.
        }

        // The next start tells from this what was missed while the application was closed.
        _state.Flush();
        (_feed as IDisposable)?.Dispose();
        // Observers have stopped. A late completion must not touch the disposed provider or end a run a second time.
        lock (_gate) _work.Clear();
        (Work as IDisposable)?.Dispose();
        if (Integrations is { DisposesHttp: true } integrations) integrations.Http.Dispose();
        _stop.Dispose();
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Task wake;
            lock (_gate) wake = _wake.Task;
            var wait = LongestWait;
            try
            {
                var now = _time.GetUtcNow();
                wait = Tick(now);
                if (UntilLook(now) is { } look)
                {
                    if (look <= TimeSpan.Zero) StartLook(now);
                    else if (look < wait) wait = look;
                }

                if (_time.GetUtcNow() - _scannedAt >= RescanEvery) _ = RefreshAsync();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                // One look at the schedules that failed is one look: the next one is not lost with it.
            }

            try
            {
                await Task.WhenAny(wake, Task.Delay(wait, _time, cancellationToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (wake.IsCompleted)
            {
                lock (_gate) if (ReferenceEquals(_wake.Task, wake)) _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    /// <summary>
    /// Starts what is due at a moment, starts and ends the commands of the triggers as the automations are now,
    /// and tells how long to wait until something else is due.
    /// </summary>
    internal TimeSpan Tick(DateTimeOffset now)
    {
        var starts = new List<(AutomationEntry Entry, AutomationTrigger Trigger, DateTimeOffset Due)>();
        DateTimeOffset? next = null;
        _claims?.Renew(now);
        lock (_gate)
        {
            _state.Alive(now);
            var paused = _state.Paused;
            foreach (var entry in _snapshot.Entries)
            {
                (AutomationTrigger Trigger, DateTimeOffset Due)? fire = null;
                foreach (var trigger in entry.Definition.Triggers)
                {
                    var key = (entry.Id, trigger.Key);
                    if (!_due.TryGetValue(key, out var due) || due is not { } time) continue;
                    if (time <= now)
                    {
                        // A time that passed long ago was missed: it runs only for an automation that catches up.
                        if (now - time <= Late || entry.Definition.CatchUp) fire ??= (trigger, time);
                        _due[key] = time = Schedule(trigger)?.Next(now, ZoneOf(entry)) ?? DateTimeOffset.MaxValue;
                    }

                    if (next is null || time < next) next = time;
                }

                if (fire is { } due2 && !paused && Armed(entry)) starts.Add((entry, due2.Trigger, due2.Due));
            }
        }

        foreach (var (entry, trigger, due) in starts)
            Trigger(entry, trigger.KindName, null, entry.Definition.Prompt, occurrence: Occurrence(trigger, due));
        if (LookAtCommands(now) is { } restart && (next is null || restart < next)) next = restart;
        ListenToSlack(now);
        if (LookAtSources(now) is { } source && (next is null || source < next)) next = source;
        var wait = next is { } soonest ? soonest - now : LongestWait;
        return wait < TimeSpan.FromMilliseconds(250) ? TimeSpan.FromMilliseconds(250) : wait > LongestWait ? LongestWait : wait;
    }

    /// <summary>What a schedule's due time is claimed as: the trigger and the time, in UTC to the second.</summary>
    internal static string Occurrence(AutomationTrigger trigger, DateTimeOffset due)
        => trigger.Key + "@" + due.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Starts a run for a trigger, unless the previous run of the automation is still in progress, the automations
    /// were paused meanwhile or the application is closing.
    /// </summary>
    /// <param name="entry">The automation.</param>
    /// <param name="trigger">The kind of the trigger.</param>
    /// <param name="detail">What the trigger was about.</param>
    /// <param name="prompt">What is sent to the session.</param>
    /// <param name="waits">
    /// Whether what triggers can wait for the run in progress to end, as an event does: nothing is then recorded.
    /// A time that is due does not wait: it is recorded as skipped.
    /// </param>
    /// <param name="occurrence">What is due, claimed before the run starts when the host claims (<see cref="Occurrence"/>); null for nothing to claim.</param>
    /// <param name="reply">Where the answer of the run is written back, the event's source; null for nowhere.</param>
    /// <param name="eventJson">The event as a JSON object, the <c>event</c> argument of its script; null for the text of the prompt.</param>
    /// <param name="cause">The run of another automation whose end starts this one (the Automation trigger); null otherwise.</param>
    /// <returns>Whether a run was started.</returns>
    internal bool Trigger(AutomationEntry entry, string trigger, string? detail, string prompt, bool waits = false, string? occurrence = null, AutomationReplyTarget? reply = null,
        string? eventJson = null, string? cause = null)
        => Trigger(entry, trigger, detail, prompt, waits, occurrence, reply, eventJson, cause, claimedRunId: null);

    // As above; claimedRunId is the run an event of a pool was claimed for already (ClaimEventAsync), which then claims nothing
    // more. reserved says that the caller took the place of the run already (Reserve, under the gate with IsBusy), and gives it
    // back itself when this returns false or throws; once BeginAsync is called, BeginAsync gives it back.
    private bool Trigger(AutomationEntry entry, string trigger, string? detail, string prompt, bool waits, string? occurrence, AutomationReplyTarget? reply,
        string? eventJson, string? cause, string? claimedRunId, bool reserved = false)
    {
        // A look at a repository that was in progress when the user paused starts nothing more.
        if (_state.Paused) return false;
        bool busy;
        lock (_gate)
        {
            if (_closed) return false;
            // The place is taken with the check: two triggers at once never both take the last one.
            busy = !reserved && IsBusy(entry);
            if (!busy && !reserved) Reserve(entry.Id);
        }

        if (busy && waits) return false;
        // A machine of a pool that runs as many as it may lets the others take the time: nothing is recorded here.
        if (busy && occurrence is not null && _claims?.IsPooled(entry.Id) == true) return false;
        if (busy)
        {
            var now = _time.GetUtcNow();
            _state.Add(new AutomationRun(NewRunId(), entry.Id, now, trigger)
            {
                Name = entry.Definition.Name, ProjectId = entry.ProjectId, Detail = detail, Status = AutomationRun.Skipped,
                Message = "The previous run was still in progress.", EndedAt = now,
            });
            Changed?.Invoke();
            return false;
        }

        var runId = claimedRunId ?? NewRunId();
        AutomationClaimOutcome? claim;
        try
        {
            claim = claimedRunId is null && occurrence is not null ? _claims?.TryClaim(entry.Id, occurrence, runId, _time.GetUtcNow()) : null;
        }
        catch
        {
            // The place taken here goes back once; a caller that took it gives it back itself.
            if (!reserved) lock (_gate) Unreserve(entry.Id);
            throw;
        }

        if (claim is not null and not AutomationClaimOutcome.Granted)
        {
            if (!reserved) lock (_gate) Unreserve(entry.Id);
            var now = _time.GetUtcNow();
            _state.Add(new AutomationRun(runId, entry.Id, now, trigger)
            {
                Name = entry.Definition.Name, ProjectId = entry.ProjectId, Detail = detail, Status = AutomationRun.Skipped,
                Message = claim == AutomationClaimOutcome.Taken ? "This time was already claimed by another run." : AutomationClaimAnswers.StorageUnavailable,
                EndedAt = now,
            });
            Changed?.Invoke();
            return false;
        }

        var start = BeginAsync(entry, trigger, detail, prompt, _stop.Token, runId, occurrence, reply, eventJson, cause, confirmed: claimedRunId is not null, reserved: true);
        lock (_gate)
        {
            _observers.RemoveAll(static task => task.IsCompleted);
            _observers.Add(start);
        }

        return true;
    }

    // Under the gate. Whether an automation runs already as many runs as it lets work at once (max_runs, one by default).
    private bool IsBusy(AutomationEntry entry) => _running.GetValueOrDefault(entry.Id) >= (entry.Definition.MaxRuns ?? 1);

    // Under the gate. Takes a place of an automation for a run, and gives it back.
    private void Reserve(string id) => _running[id] = _running.GetValueOrDefault(id) + 1;

    private void Unreserve(string id)
    {
        var count = _running.GetValueOrDefault(id) - 1;
        if (count > 0) _running[id] = count;
        else _running.Remove(id);
    }

    /// <summary>What starting the run of an event gave.</summary>
    internal enum EventStart
    {
        /// <summary>Its run started.</summary>
        Started,

        /// <summary>Another run took it (on another machine of the pool): it is seen, and starts nothing here.</summary>
        Taken,

        /// <summary>It waits: its automation runs as many as it may, the service is paused, or the claim is for later.</summary>
        Held,
    }

    /// <summary>
    /// Starts the run of an event that can wait, as <see cref="Trigger(AutomationEntry, string, string?, string, bool, string?, AutomationReplyTarget?, string?, string?)"/>
    /// with <c>waits</c> does; for a pooled automation (<see cref="IAutomationClaims.IsPooled"/>) the event is claimed at the
    /// server first, so that one another machine took is seen without running, and one that could not be claimed now waits.
    /// </summary>
    internal Task<EventStart> TriggerEventAsync(AutomationEntry entry, string trigger, string? detail, string prompt, string eventKey, AutomationTrigger source,
        AutomationReplyTarget? reply, CancellationToken cancellationToken)
        => TriggerEventAsync(entry, trigger, detail, prompt, eventKey, source, reply, null, cancellationToken);

    /// <summary>
    /// Starts the run of an event that can wait, with the structured event JSON for scripts declaring an <c>event</c> parameter.
    /// </summary>
    internal async Task<EventStart> TriggerEventAsync(AutomationEntry entry, string trigger, string? detail, string prompt, string eventKey, AutomationTrigger source,
        AutomationReplyTarget? reply, string? eventJson, CancellationToken cancellationToken)
    {
        if (_claims is not { } claims || !claims.IsPooled(entry.Id))
            return Trigger(entry, trigger, detail, prompt, waits: true, reply: reply, eventJson: eventJson) ? EventStart.Started : EventStart.Held;
        lock (_gate)
        {
            if (_closed || IsBusy(entry)) return EventStart.Held;
        }

        if (_state.Paused) return EventStart.Held;
        var occurrence = EventOccurrence(source, eventKey);
        // The run that claims is a new one, unless an earlier claim of this event waits for an answer the server did not give:
        // that run claims again, so that a grant whose answer was lost is never refused as taken by another run.
        AutomationEventClaim claimed;
        try { claimed = await claims.ClaimEventAsync(entry.Id, occurrence, NewRunId(), _time.GetUtcNow(), cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException && exception is not OperationCanceledException) { return EventStart.Held; }
        if (claimed.Outcome != AutomationPoolClaim.Granted) return claimed.Outcome == AutomationPoolClaim.Taken ? EventStart.Taken : EventStart.Held;
        if (Trigger(entry, trigger, detail, prompt, waits: true, occurrence, reply, eventJson, null, claimedRunId: claimed.RunId)) return EventStart.Started;
        // Busy or paused meanwhile: the claim is kept for this run, which claims the event again at the next look.
        claims.Hold(claimed.RunId);
        return EventStart.Held;
    }

    // Records the run, starts its session and returns once the session exists; what follows is observed apart. reserved says that
    // the place of the run was taken already (a trigger); a run by hand takes one whatever max_runs says.
    private async Task<AutomationRun?> BeginAsync(AutomationEntry entry, string trigger, string? detail, string prompt, CancellationToken cancellationToken, string? runId = null,
        string? occurrence = null, AutomationReplyTarget? reply = null, string? eventJson = null, string? cause = null, bool confirmed = false, bool reserved = false)
    {
        var run = new AutomationRun(runId ?? NewRunId(), entry.Id, _time.GetUtcNow(), trigger) { Name = entry.Definition.Name, ProjectId = entry.ProjectId, Detail = detail, Cause = cause };
        lock (_gate)
        {
            if (_closed)
            {
                if (runId is not null)
                {
                    _claims?.Release(runId, _time.GetUtcNow());
                    _work.Remove(runId);
                }
                if (reserved) Unreserve(entry.Id);
                return null;
            }

            if (!reserved) Reserve(entry.Id);
        }

        string? taken = null;
        AutomationStart? start = null;
        string? notStarted = null;
        var recorded = false;
        // Until End or the observer of the run takes the place over, this start holds it: a fault ends what it began, once.
        try
        {
            // A time of a pool is claimed at the server before its run is recorded: the machines that do not get it record nothing.
            if (!confirmed && occurrence is not null && _claims is { } pool && pool.IsPooled(entry.Id))
            {
                try { taken = await pool.ConfirmAsync(entry.Id, occurrence, run.Id, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { taken = "The application closed before the run started."; }
                // A machine of a pool runs nothing without the claim of its server.
                catch (Exception exception) when (exception is not OutOfMemoryException) { taken = "The server of its pool did not answer its claim: " + FirstLine(exception.Message); }
                if (taken == AutomationClaimAnswers.TakenInPool)
                {
                    // The claim of this machine ends, so that it is neither renewed nor kept unfinished; it still says the time was seen.
                    pool.Release(run.Id, _time.GetUtcNow());
                    lock (_gate) Unreserve(entry.Id);

                    return null;
                }

                confirmed = true;
            }

            _state.Add(run);
            recorded = true;
            Changed?.Invoke();
            // A time claimed here may be taken elsewhere already (the automation ran on another machine before it came here).
            if (!confirmed && occurrence is not null && _claims is not null)
            {
                try { taken = await _claims.ConfirmAsync(entry.Id, occurrence, run.Id, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { taken = "The application closed before the run started."; }
                // A confirmation that fails is no answer: the claim of this host holds.
                catch (Exception exception) when (exception is not OutOfMemoryException) { taken = null; }
            }

            if (taken is null)
            {
                await ReadOnCallAsync(entry, run.Id, cancellationToken).ConfigureAwait(false);
                try
                {
                    // The on-call lookup and notifications can take time. A ready run must still be allowed at handoff.
                    bool holdsIssue;
                    lock (_gate) holdsIssue = _work.ContainsKey(run.Id);
                    Func<bool>? canStartWork = holdsIssue ? () => !cancellationToken.IsCancellationRequested && CanStartWork(entry) : null;
                    start = canStartWork?.Invoke() == false
                        ? new(null, "The automation was paused or changed before the run started.", null) { Transient = true }
                        : await _runner.StartAsync(entry, run.Id, prompt, detail, trigger == TryTrigger, eventJson, cancellationToken,
                            preferTextForUntypedEvent: trigger is "issue" or "pull_request" or "jira", canStartWork: canStartWork).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    start = exception is OperationCanceledException ? new(null, "The run was cancelled before it started.", null) { Transient = true }
                        : new(null, FirstLine(exception.Message), null);
                }

                // A start refused for a reason of the moment puts its issue back; one refused for good, or that failed, fails it.
                if (start.Completion is null)
                    notStarted = await ReturnWorkAsync(run.Id, entry, start.Problem ?? "The run did not start.", start.Transient || cancellationToken.IsCancellationRequested).ConfigureAwait(false);
            }
        }
        catch (Exception fault)
        {
            await AbandonAsync(run.Id, entry, recorded, fault).ConfigureAwait(false);
            throw;
        }

        if (taken is not null) return End(run.Id, entry.Id, new(AutomationRun.Skipped, taken), null);
        if (start is not { Completion: { } completion } begun) return End(run.Id, entry.Id, new(AutomationRun.Failed, notStarted ?? "The run did not start."), start?.SessionId);
        AutomationRun started;
        try
        {
            // A run that waited for its owner, or for a seat, goes on as running.
            started = _state.Update(run.Id, current => current.Status is AutomationRun.Held or AutomationRun.Queued
                    ? current with { SessionId = begun.SessionId, Status = AutomationRun.Running, Message = null }
                    : current with { SessionId = begun.SessionId }) ?? run with { SessionId = begun.SessionId };
            if (begun.Guard is { } guard) Follow(entry, run.Id, guard);
            MarkWorkStarted(run.Id);
            Changed?.Invoke();
        }
        finally
        {
            MarkWorkStarted(run.Id);
            // The run started: its observer takes its place over, even when telling of the start failed.
            var observer = ObserveAsync(run.Id, entry, completion, reply);
            lock (_gate)
            {
                _observers.RemoveAll(static task => task.IsCompleted);
                _observers.Add(observer);
            }
        }

        return started;
    }

    // Ends what a start began before it failed, before its runner was asked or while it answered: the issue a worker took is
    // settled under its claim, the recorded run ends as failed, and the place and the local claim of the run go, once. A fault
    // of this cleanup is dropped: the caller rethrows the fault of the start.
    private async Task AbandonAsync(string runId, AutomationEntry entry, bool recorded, Exception fault)
    {
        var message = FirstLine(fault.Message);
        try
        {
            message = await ReturnWorkAsync(runId, entry, message, fault is OperationCanceledException).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The issue keeps what it has for a person; the run and its place still end.
        }

        if (!recorded)
        {
            lock (_gate) Unreserve(entry.Id);
            try { _claims?.Release(runId, _time.GetUtcNow()); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
            return;
        }

        // End gives the place back first, then the local claim: what fails after that is only telling of it.
        try { End(runId, entry.Id, new(AutomationRun.Failed, message), null); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    private async Task ObserveAsync(string runId, AutomationEntry entry, Task<AutomationOutcome> completion, AutomationReplyTarget? reply)
    {
        var automationId = entry.Id;
        AutomationOutcome outcome;
        try
        {
            outcome = await completion.WaitAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The application is closing: the run is marked as interrupted when its state is opened again.
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            outcome = new(AutomationRun.Failed, FirstLine(exception.Message));
        }

        if (HoldsWork(runId, outcome)) return;
        // The answer goes back where the event came from before the run is recorded as ended, with what was done.
        if (reply is not null)
        {
            var (replied, kept) = await ReplyAsync(entry, reply, outcome, runId).ConfigureAwait(false);
            outcome = outcome with { Reply = replied, Output = kept };
        }

        End(runId, automationId, outcome, null);
    }

    private AutomationRun? End(string runId, string automationId, AutomationOutcome outcome, string? sessionId)
    {
        bool waiting;
        lock (_gate)
        {
            Unreserve(automationId);
            // An event that waited for this run is looked for again soon.
            waiting = _waiting;
            _lookSoon |= waiting;
            // A command that succeeded meanwhile starts its run at the next look.
            waiting |= HoldsCommand(automationId);
        }

        string? stoppedWhy;
        lock (_gate)
        {
            _guards.Remove(runId);
            _stoppedWhy.Remove(runId, out stoppedWhy);
        }

        // A run its guard stopped says why, rather than that it was cancelled.
        if (stoppedWhy is not null && outcome.Status != AutomationRun.Completed) outcome = outcome with { Status = AutomationRun.Failed, Message = stoppedWhy };
        var ended = _state.Update(runId, run => run with
        {
            Status = outcome.Status, Message = outcome.Message, EndedAt = _time.GetUtcNow(), SessionId = sessionId ?? run.SessionId,
            InputTokens = outcome.Usage?.InputTokens, OutputTokens = outcome.Usage?.OutputTokens, Cost = outcome.Usage?.Cost, CostUnit = outcome.Usage?.CostUnit,
            Reply = outcome.Reply ?? run.Reply, Output = outcome.Output ?? run.Output,
        });
        _claims?.Release(runId, _time.GetUtcNow());
        if (waiting) Wake();
        Changed?.Invoke();
        // A try is watched by who started it: only a run tells the user, as its automation asks.
        if (ended is not null && ended.Trigger != TryTrigger && Notifications is { } notifications && Snapshot.Find(automationId)?.Definition.NotifiesOn(ended.Status) == true)
            _ = NotifyAsync(notifications, AutomationRunNotice.Of(ended, outcome.Answer));
        return ended;
    }

    // A notification that could not be shown changes nothing of the run: the host logs why it could not show it.
    private static async Task NotifyAsync(CodeAlta.Orchestration.Runtime.IUserNotifications notifications, CodeAlta.Plugins.Abstractions.PluginNotification notification)
    {
        try
        {
            await notifications.NotifyAsync(notification, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Nothing more to do here: the run ended as it is recorded.
        }
    }

    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var faults = new List<AutomationFault>();
        IReadOnlyList<ProjectDescriptor> projects;
        try
        {
            projects = await _projects(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            projects = [];
            faults.Add(new(new(_globalConfigPath, null, null), string.Empty, "The projects could not be read: " + FirstLine(exception.Message)));
        }

        var live = projects.Where(static project => !project.Archived && !string.IsNullOrWhiteSpace(project.ProjectPath)).ToArray();
        AutomationSource[] sources =
        [
            new(_globalConfigPath, null, null),
            .. AssignedSource is { } assigned ? [assigned] : Array.Empty<AutomationSource>(),
            .. live.Select(static project => new AutomationSource(ConfigPath(project.ProjectPath), project.Id, project.ProjectPath)),
        ];
        var reads = new FileRead[sources.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, sources.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            async (index, token) => reads[index] = await ReadAsync(sources[index], token).ConfigureAwait(false)).ConfigureAwait(false);

        var entries = new List<AutomationEntry>();
        var places = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < sources.Length; index++)
        {
            var source = sources[index];
            faults.AddRange(reads[index].Faults);
            foreach (var definition in reads[index].Definitions)
            {
                AutomationEntry entry;
                if (!source.IsGlobal) entry = new(definition, source, source.ProjectId, source.ProjectPath, null);
                else if (definition.Project is null) entry = new(definition, source, null, null, null);
                else if (live.FirstOrDefault(project => SamePath(project.ProjectPath, definition.Project)) is { } project) entry = new(definition, source, project.Id, project.ProjectPath, null);
                else entry = new(definition, source, null, null, $"'{definition.Project}' is not the folder of a project of CodeAlta.");

                if (!places.TryGetValue(definition.Id, out var place))
                {
                    places[definition.Id] = entries.Count;
                    entries.Add(entry);
                }
                else if (!IsAllowed(entries[place]) && IsAllowed(entry))
                {
                    // Two files hold the same identifier: the one the user allowed is the automation.
                    faults.Add(new(entries[place].Source, definition.Id, $"The automation '{entries[place].Definition.Name}' has the identifier of another one, which is the one that was allowed."));
                    entries[place] = entry;
                }
                else
                {
                    faults.Add(new(source, definition.Id, $"The automation '{definition.Name}' has the identifier of another one, read before it."));
                }
            }
        }

        entries.Sort(static (left, right) => string.Compare(left.Definition.Name, right.Definition.Name, StringComparison.CurrentCultureIgnoreCase) is var order and not 0
            ? order : string.CompareOrdinal(left.Id, right.Id));
        bool changed;
        lock (_gate)
        {
            foreach (var gone in _files.Keys.Where(path => !sources.Any(source => SamePath(source.FilePath, path))).ToArray()) _files.Remove(gone);
            var first = !_snapshot.Scanned;
            changed = first || !Same(_snapshot, entries, faults);
            _snapshot = new(entries, faults, true);
            _scannedAt = now;
            Reschedule(now, first);
            // A trigger that was just written watches from now, not from the next look.
            _lookSoon |= changed;
        }

        // A file that could not be read says nothing of its automations: what their triggers have seen is kept for
        // when it is read again.
        if (!faults.Any(static fault => fault.Key.Length == 0))
            _state.KeepWatermarks(entries.SelectMany(static entry => entry.Definition.Triggers.Select(trigger => entry.Id + "|" + trigger.Key)).ToHashSet(StringComparer.Ordinal));
        Wake();
        if (changed) Changed?.Invoke();
    }

    // The time zone the schedules of an automation are read in: the one it names (every machine of a pool reads the same
    // instants), else the one of this host.
    private TimeZoneInfo ZoneOf(AutomationEntry entry) => entry.Definition.FindTimeZone() ?? _zone;

    // Under the gate. A schedule already waited for keeps its time; a new one starts from now, or, at the start of
    // the application and for an automation that catches up, from when the schedules were last looked at.
    private void Reschedule(DateTimeOffset now, bool first)
    {
        var keys = new HashSet<(string, string)>();
        foreach (var entry in _snapshot.Entries)
        {
            foreach (var trigger in entry.Definition.Triggers)
            {
                if (Schedule(trigger) is not { } schedule) continue;
                var key = (entry.Id, trigger.Key);
                keys.Add(key);
                if (_due.ContainsKey(key)) continue;
                var from = first && entry.Definition.CatchUp && _aliveBefore is { } alive && alive < now ? alive : now;
                _due[key] = schedule.Next(from, ZoneOf(entry));
            }
        }

        foreach (var key in _due.Keys.Where(key => !keys.Contains(key)).ToArray()) _due.Remove(key);
    }

    private async ValueTask<FileRead> ReadAsync(AutomationSource source, CancellationToken cancellationToken)
    {
        try
        {
            var file = new FileInfo(source.FilePath);
            if (!file.Exists)
            {
                lock (_gate) _files.Remove(source.FilePath);
                return FileRead.None;
            }

            if (LinkProblem(source) is { } link) return new(default, source, [], [new(source, string.Empty, link)]);
            var stamp = (file.Length, file.LastWriteTimeUtc);
            lock (_gate)
            {
                if (_files.TryGetValue(source.FilePath, out var known) && known.Stamp == stamp && known.Source == source) return known;
            }

            FileRead read;
            if (file.Length > MaximumFileBytes)
            {
                read = new(stamp, source, [], [new(source, string.Empty, "The configuration file is too large to read its automations.")]);
            }
            else
            {
                using var reader = OpenConfigurationSnapshot(source.FilePath);
                var (definitions, faults) = AutomationConfig.Read(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false), source);
                read = new(stamp, source, definitions, faults);
            }

            lock (_gate) _files[source.FilePath] = read;
            return read;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // Whatever a file holds, reading it fails for that file only.
            return new(default, source, [], [new(source, string.Empty, "The configuration file could not be read: " + FirstLine(exception.Message))]);
        }
    }

    // Refresh can overlap a save after its writer gate is released. Keep the opened version readable
    // without preventing the next atomic replacement; in-place writes remain excluded.
    internal static StreamReader OpenConfigurationSnapshot(string path)
        => new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan));

    private async Task<AutomationSource?> SourceAsync(string? projectId, CancellationToken cancellationToken)
    {
        if (projectId is null) return new(_globalConfigPath, null, null);
        var projects = await _projects(cancellationToken).ConfigureAwait(false);
        return projects.FirstOrDefault(project => project.Id == projectId && !project.Archived) is { } found && Directory.Exists(found.ProjectPath)
            ? new(ConfigPath(found.ProjectPath), found.Id, found.ProjectPath) : null;
    }

    // What makes the file of a project one that is neither read nor written: it, or its folder, is a link. The
    // repository gives that link, and it may name any file of the user.
    private static string? LinkProblem(AutomationSource source)
    {
        if (source.IsGlobal) return null;
        var file = new FileInfo(source.FilePath);
        return file.LinkTarget is not null || file.Directory is { Exists: true, LinkTarget: not null }
            ? "The configuration file of the project is a link: its automations are not read, and it is not written."
            : null;
    }

    // Reads a file, changes it and writes it back under the lock every save of the configuration stores takes on it, in
    // this process and in the others: a save of theirs is neither written over nor lost. The lock belongs to the
    // thread, so the change is computed and written on it, without an await. The change gives the new text, or what
    // refuses it; the same text is not written.
    private static string? Edit(AutomationSource source, Func<string, (string? Text, string? Problem)> change, CancellationToken cancellationToken)
    {
        using var writing = CodeAltaConfigStore.LockConfigFile(source.FilePath);
        var (before, mark) = ReadText(source);
        var (after, problem) = change(before);
        if (problem is not null || after is null || string.Equals(after, before, StringComparison.Ordinal)) return problem;
        cancellationToken.ThrowIfCancellationRequested();
        WriteText(source, after, mark);
        return null;
    }

    // The text of a file and whether it starts with the mark of UTF-8, which is written back with it.
    private static (string Text, bool Mark) ReadText(AutomationSource source)
    {
        if (LinkProblem(source) is { } link) throw new InvalidDataException(link);
        if (!File.Exists(source.FilePath)) return (string.Empty, false);
        var bytes = File.ReadAllBytes(source.FilePath);
        var mark = bytes.AsSpan().StartsWith(Utf8Mark);
        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetString(bytes, mark ? Utf8Mark.Length : 0, bytes.Length - (mark ? Utf8Mark.Length : 0)), mark);
    }

    // Staged beside the file under a name nothing else has, then moved over it: a reader sees the old text or the
    // new one, and nothing that was put there under a name known in advance is written through.
    private static void WriteText(AutomationSource source, string content, bool mark)
    {
        if (LinkProblem(source) is { } link) throw new InvalidDataException(link);
        var path = source.FilePath;
        // The user's own file may be a link to where they keep their settings: the file it names is the one replaced.
        if (new FileInfo(path) is { Exists: true, LinkTarget: not null } linked && linked.ResolveLinkTarget(returnFinalTarget: true) is { } final) path = final.FullName;
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (mark) stream.Write(Utf8Mark);
                stream.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content));
            }

            // A refresh reads the file while it is replaced: the rename keeps its handle valid and never leaves it without
            // the file, where ReplaceFile moves the old file away before it moves the new one in.
            StagedFileReplacement.MoveOver(staged, path);
        }
        finally
        {
            try
            {
                if (File.Exists(staged)) File.Delete(staged);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // What keeps the text of a file from being written: with it, the automation would not be read back.
    private static string? ReadBack(string content, string id, AutomationSource source)
    {
        var (definitions, faults) = AutomationConfig.Read(content, source);
        if (definitions.Any(definition => definition.Id == id)) return null;
        var fault = faults.FirstOrDefault(fault => fault.Key == id) ?? faults.FirstOrDefault(static fault => fault.Key.Length == 0);
        return "The automation would not be read back from its file: " + (fault?.Message ?? "the file holds its automations in a form that cannot be added to.");
    }

    private void Wake()
    {
        lock (_gate) _wake.TrySetResult();
    }

    private static AutomationSchedule? Schedule(AutomationTrigger trigger)
        => AutomationSchedule.TryCreate(trigger, out var schedule, out _) ? schedule : null;

    private static bool Same(AutomationSnapshot snapshot, List<AutomationEntry> entries, List<AutomationFault> faults)
        => snapshot.Faults.SequenceEqual(faults) && snapshot.Entries.Count == entries.Count && snapshot.Entries.Zip(entries).All(static pair =>
            pair.First with { Definition = pair.Second.Definition } == pair.Second
            && pair.First.Definition with { Triggers = pair.Second.Definition.Triggers } == pair.Second.Definition
            && pair.First.Definition.Triggers.Select(static trigger => trigger.Key).SequenceEqual(pair.Second.Definition.Triggers.Select(static trigger => trigger.Key)));

    private static string ConfigPath(string projectPath) => Path.Combine(projectPath, ".alta", "config.toml");

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string NewRunId() => Guid.CreateVersion7().ToString("N");

    private static string FirstLine(string message)
    {
        var line = message.ReplaceLineEndings("\n").Split('\n')[0].Trim();
        return line.Length <= 300 ? line : line[..300];
    }

    private sealed record FileRead((long Length, DateTime Written) Stamp, AutomationSource? Source, IReadOnlyList<AutomationDefinition> Definitions, IReadOnlyList<AutomationFault> Faults)
    {
        internal static readonly FileRead None = new(default, null, [], []);
    }
}
