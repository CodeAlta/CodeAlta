using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Core.IO;

namespace CodeAlta.Automations;

/// <summary>One time an automation was started, and the session it started.</summary>
/// <param name="Id">The identifier of the run.</param>
/// <param name="AutomationId">The automation.</param>
/// <param name="StartedAt">When the run started.</param>
/// <param name="Trigger">What started it: <c>manual</c>, or the kind of the trigger.</param>
internal sealed record AutomationRun(string Id, string AutomationId, DateTimeOffset StartedAt, string Trigger)
{
    /// <summary>The machine the run worked on, for a run another machine reported (an automation of a pool); null for one of this host.</summary>
    public string? MachineId { get; init; }

    /// <summary>The run is in progress.</summary>
    internal const string Running = "running";

    /// <summary>The session answered.</summary>
    internal const string Completed = "completed";

    /// <summary>The run could not start, or its session failed.</summary>
    internal const string Failed = "failed";

    /// <summary>The run was stopped.</summary>
    internal const string Cancelled = "cancelled";

    /// <summary>The application stopped while the run was in progress.</summary>
    internal const string Interrupted = "interrupted";

    /// <summary>A trigger was due while the previous run was still in progress.</summary>
    internal const string Skipped = "skipped";

    /// <summary>The run is in progress and waits for a person: an approval of a call it may not make by itself.</summary>
    internal const string Waiting = "waiting";

    /// <summary>
    /// The run waits for its owner to continue it anyway: a budget of the machine is reached and holds new runs. It goes
    /// on as <see cref="Running"/> once continued, or fails once stopped.
    /// </summary>
    internal const string Held = "held";

    /// <summary>
    /// The run waits for a seat of the machine: as many sessions work there as its owner lets work at once. It goes on as
    /// <see cref="Running"/> once its turn comes, or fails once taken out of the queue.
    /// </summary>
    internal const string Queued = "queued";

    /// <summary>The most calls a try records.</summary>
    internal const int MaximumCalls = 50;

    /// <summary>Whether the run is in progress: working, waiting for a person, or held by a budget.</summary>
    internal bool InProgress => Status is Running or Waiting or Held or Queued;

    /// <summary>The name of the automation when it ran: a run outlives a rename, and its automation.</summary>
    public string? Name { get; init; }

    /// <summary>The session the run started; null when it could not start one.</summary>
    public string? SessionId { get; init; }

    /// <summary>The project the session belongs to; null for a chat.</summary>
    public string? ProjectId { get; init; }

    /// <summary>What the trigger was about, such as the issue that was opened.</summary>
    public string? Detail { get; init; }

    /// <summary>One of the status constants of this type.</summary>
    public string Status { get; init; } = Running;

    /// <summary>Why the run failed or was skipped.</summary>
    public string? Message { get; init; }

    /// <summary>When the run ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>The input tokens of the session of the run, once it ended; null when unknown.</summary>
    public long? InputTokens { get; init; }

    /// <summary>The output tokens of the session of the run, once it ended; null when unknown.</summary>
    public long? OutputTokens { get; init; }

    /// <summary>The cost the provider reported for the session of the run, in <see cref="CostUnit"/>; null when none was.</summary>
    public double? Cost { get; init; }

    /// <summary>The unit of <see cref="Cost"/>: <c>usd</c>, or the one the provider named.</summary>
    public string? CostUnit { get; init; }

    /// <summary>What was done with the answer of a run started by another tool: written back to its source, failed, or kept by a try.</summary>
    public string? Reply { get; init; }

    /// <summary>The answer a try kept instead of writing it back; null otherwise.</summary>
    public string? Output { get; init; }

    /// <summary>The calls of allowed tools a try recorded instead of making them, as the tool and its arguments; null for none.</summary>
    public IReadOnlyList<string>? Calls { get; init; }

    /// <summary>
    /// Gets who its on-call tool said was on call when it started, and again each time it starts to wait, by email and name: what
    /// the server asks when the run waits, if they answer the approvals of its automation; null when the automation reads none.
    /// </summary>
    public IReadOnlyList<string>? OnCall { get; init; }

    /// <summary>
    /// Gets the id of the approval the run waits for now, a new one each time it starts to wait: its server tells a person of each
    /// approval once; null while it waits for none.
    /// </summary>
    public string? Approval { get; init; }

    /// <summary>For a run the Automation trigger started, the run of the other automation whose end started it; null otherwise.</summary>
    public string? Cause { get; init; }
}

/// <summary>What an event trigger has already seen of a repository.</summary>
internal sealed record AutomationWatermark
{
    /// <summary>Items created before this moment do not start the automation.</summary>
    public DateTimeOffset Since { get; init; }

    /// <summary>
    /// Bounds forgotten item numbers. An item at or below this floor cannot start a run solely by
    /// appearing, but an observed label change can still start one.
    /// </summary>
    public long Floor { get; init; }

    /// <summary>The items that already started it, newest last: an item is handled once.</summary>
    public List<string> Seen { get; init; } = [];

    /// <summary>
    /// For the pushed events signed at a time (Standard Webhooks), the newest such time seen, in Unix seconds: when
    /// <see cref="Seen"/> forgets an event, <see cref="Floor"/> becomes it (<see cref="AutomationReplayMemory"/>).
    /// </summary>
    public long Newest { get; init; }

    /// <summary>The last commit or whether the watched label was present, by item number.</summary>
    public Dictionary<string, string> Heads { get; init; } = [];

    /// <summary>For the trigger of a polled source, where its next reading starts, as the source wrote it; null before its first.</summary>
    public string? Cursor { get; init; }
}

/// <summary>
/// The memory of the pushed events a trigger took, which refuses a replay: the ids it took, bounded, and for the events signed at
/// a time, a floor under which an event is refused because its id could have been forgotten. An event that waited for its machine
/// (a day at the server) is taken once, whenever it comes, and a captured one sent again is not taken again.
/// </summary>
internal static class AutomationReplayMemory
{
    /// <summary>Whether an event signed at a time is one the memory can no longer tell apart: signed until the newest it forgot.</summary>
    /// <param name="mark">The memory of the trigger; null for none.</param>
    /// <param name="signedAt">When the event was signed, in Unix seconds; null for an event that says none (it relies on its id).</param>
    internal static bool Forgotten(AutomationWatermark? mark, long? signedAt) => signedAt is { } at && mark is { Floor: > 0 } && at <= mark.Floor;

    /// <summary>Remembers an event a trigger took.</summary>
    /// <param name="mark">The memory of the trigger; null for none.</param>
    /// <param name="eventId">The event.</param>
    /// <param name="signedAt">When it was signed, in Unix seconds; null when it says none.</param>
    /// <param name="now">The clock.</param>
    /// <param name="capacity">The most ids remembered.</param>
    /// <returns>The memory with the event.</returns>
    internal static AutomationWatermark Remember(AutomationWatermark? mark, string eventId, long? signedAt, DateTimeOffset now, int capacity)
    {
        var seen = mark?.Seen.ToList() ?? [];
        seen.Add(eventId);
        var floor = mark?.Floor ?? 0;
        // What it forgets was signed no later than the newest it had seen before: that becomes the floor.
        if (seen.Count > capacity)
        {
            seen.RemoveRange(0, seen.Count - capacity);
            floor = Math.Max(floor, mark?.Newest ?? 0);
        }

        return new AutomationWatermark
        {
            Since = now, Seen = seen, Heads = new Dictionary<string, string>(mark?.Heads ?? [], StringComparer.Ordinal), Floor = floor,
            Newest = Math.Max(mark?.Newest ?? 0, signedAt ?? 0), Cursor = mark?.Cursor,
        };
    }
}

/// <summary>
/// What this instance of the application remembers of the automations: whether they are paused, when it last
/// looked at the schedules, the runs it started, what the event triggers have seen and which automations of a
/// project the user allowed. It is kept in one file of the instance, apart from the definitions, which are shared
/// with every instance and with the repository.
/// </summary>
internal sealed class AutomationStateStore
{
    /// <summary>The most runs kept for one automation.</summary>
    internal const int MaximumRunsPerAutomation = 100;

    /// <summary>The most runs kept in all.</summary>
    internal const int MaximumRuns = 2000;

    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumSeen = 256;
    private const int MaximumHeads = 512;
    private const int MaximumAllowed = 1024;
    // The most calls of an automation its circuit breaker keeps: more than any number of calls an hour it allows.
    private const int MaximumCalls = 10_000;
    private static readonly TimeSpan AliveSavedEvery = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly string _path;
    private StateFile _state;
    private DateTimeOffset? _aliveSavedAt;

    /// <summary>
    /// Opens the state kept in a file. A file that is missing starts an empty state. A file that is there and
    /// cannot be read starts an empty state too, with the automations paused: what it said is lost, and whether
    /// the user had paused them is part of it.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="pausedByDefault">Whether the automations are paused until the user starts them, when nothing was kept yet.</param>
    internal AutomationStateStore(string path, bool pausedByDefault)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _state = Load(path, out var unreadable) ?? new StateFile { Paused = pausedByDefault || unreadable };
        _aliveSavedAt = _state.AliveAt;
        // What was in progress when the application stopped did not finish.
        for (var index = 0; index < _state.Runs.Count; index++)
        {
            if (_state.Runs[index].InProgress)
                _state.Runs[index] = _state.Runs[index] with { Status = AutomationRun.Interrupted, EndedAt = _state.Runs[index].EndedAt ?? _state.AliveAt };
        }
    }

    /// <summary>Gets or sets whether the triggers start nothing.</summary>
    internal bool Paused
    {
        get { lock (_gate) return _state.Paused; }
        set { lock (_gate) { if (_state.Paused == value) return; _state.Paused = value; Save(); } }
    }

    /// <summary>Gets the last moment the schedules were looked at, by this run of the application or an earlier one.</summary>
    internal DateTimeOffset? AliveAt
    {
        get { lock (_gate) return _state.AliveAt; }
    }

    /// <summary>Records that the schedules were looked at. It is written to the file once a minute at most.</summary>
    internal void Alive(DateTimeOffset now)
    {
        lock (_gate)
        {
            _state.AliveAt = now;
            if (_aliveSavedAt is not { } saved || now - saved >= AliveSavedEvery || now < saved) Save();
        }
    }

    /// <summary>Writes what was not written yet: the last moment the schedules were looked at, when the application closes.</summary>
    internal void Flush()
    {
        lock (_gate)
        {
            if (_state.AliveAt != _aliveSavedAt) Save();
        }
    }

    /// <summary>
    /// Reads the runs kept in a file without opening it for an instance: a run in progress stays as the instance that runs
    /// it wrote it, and nothing is written.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="automationId">The automation whose runs are asked; null for all.</param>
    /// <param name="limit">The most runs returned.</param>
    /// <returns>The runs, newest first; none when the file is missing or cannot be read.</returns>
    internal static IReadOnlyList<AutomationRun> ReadRuns(string path, string? automationId, int limit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var runs = Load(path, out _)?.Runs ?? [];
        return [.. Enumerable.Reverse(runs).Where(run => automationId is null || run.AutomationId == automationId).Take(Math.Max(0, limit))];
    }

    /// <summary>The runs, newest first.</summary>
    /// <param name="automationId">The automation whose runs are asked; null for all.</param>
    /// <param name="limit">The most runs returned.</param>
    internal IReadOnlyList<AutomationRun> Runs(string? automationId, int limit)
    {
        lock (_gate)
        {
            var runs = new List<AutomationRun>();
            for (var index = _state.Runs.Count - 1; index >= 0 && runs.Count < limit; index--)
            {
                if (automationId is null || _state.Runs[index].AutomationId == automationId) runs.Add(_state.Runs[index]);
            }

            return runs;
        }
    }

    /// <summary>A run by its identifier, or null when it is not kept.</summary>
    internal AutomationRun? Run(string runId)
    {
        lock (_gate) return _state.Runs.LastOrDefault(run => run.Id == runId);
    }

    /// <summary>The run that started a session, or null.</summary>
    internal AutomationRun? RunOfSession(string sessionId)
    {
        lock (_gate) return _state.Runs.LastOrDefault(run => run.SessionId == sessionId);
    }

    /// <summary>Adds a run, forgetting the oldest ones of its automation beyond what is kept.</summary>
    internal void Add(AutomationRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (_gate)
        {
            _state.Runs.Add(run);
            var kept = _state.Runs.Count(candidate => candidate.AutomationId == run.AutomationId);
            for (var index = 0; index < _state.Runs.Count && kept > MaximumRunsPerAutomation; index++)
            {
                if (_state.Runs[index].AutomationId != run.AutomationId || _state.Runs[index].InProgress) continue;
                _state.Runs.RemoveAt(index--);
                kept--;
            }

            for (var index = 0; index < _state.Runs.Count && _state.Runs.Count > MaximumRuns; index++)
            {
                if (!_state.Runs[index].InProgress) _state.Runs.RemoveAt(index--);
            }

            Save();
        }
    }

    /// <summary>Replaces a run by its identifier.</summary>
    /// <returns>The updated run, or null when the run was no longer kept before the update.</returns>
    internal AutomationRun? Update(string runId, Func<AutomationRun, AutomationRun> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var index = _state.Runs.FindLastIndex(run => run.Id == runId);
            if (index < 0) return null;
            var updated = _state.Runs[index] = change(_state.Runs[index]);
            Save();
            return updated;
        }
    }

    /// <summary>Whether the user allowed an automation of a project as it is now.</summary>
    /// <param name="automationId">The automation.</param>
    /// <param name="fingerprint">The fingerprint of its definition: what was allowed is that definition, not a later one.</param>
    internal bool IsAllowed(string automationId, string fingerprint)
    {
        lock (_gate) return _state.Allowed.TryGetValue(automationId, out var allowed) && allowed == fingerprint;
    }

    /// <summary>Records that the user allowed an automation of a project as it is now.</summary>
    internal void Allow(string automationId, string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(automationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        lock (_gate)
        {
            if (_state.Allowed.TryGetValue(automationId, out var allowed) && allowed == fingerprint) return;
            // More than anyone allows: what is forgotten is asked again.
            if (_state.Allowed.Count >= MaximumAllowed) _state.Allowed.Clear();
            _state.Allowed[automationId] = fingerprint;
            Save();
        }
    }

    /// <summary>What an event trigger of an automation has seen; null before its first look.</summary>
    internal AutomationWatermark? Watermark(string automationId, string triggerKey)
    {
        lock (_gate) return _state.Watermarks.GetValueOrDefault(automationId + "|" + triggerKey);
    }

    /// <summary>
    /// Records what an event trigger has seen. Only the latest items are kept by their number: the older ones
    /// are remembered as everything up to the highest of them.
    /// </summary>
    internal void SetWatermark(string automationId, string triggerKey, AutomationWatermark watermark, bool rememberDroppedHeads = false, IReadOnlySet<string>? keepHeads = null)
        => SetWatermark(automationId, triggerKey, watermark, MaximumSeen, MaximumHeads, rememberDroppedHeads, keepHeads);

    /// <summary>Records what a trigger has seen, keeping at most so many items and heads: a trigger of another tool keeps more.</summary>
    internal void SetWatermark(string automationId, string triggerKey, AutomationWatermark watermark, int maximumSeen, int maximumHeads, bool rememberDroppedHeads = false,
        IReadOnlySet<string>? keepHeads = null)
    {
        ArgumentNullException.ThrowIfNull(watermark);
        lock (_gate)
        {
            if (watermark.Seen.Count > maximumSeen)
            {
                var dropped = watermark.Seen.Count - maximumSeen;
                var floor = watermark.Floor;
                foreach (var number in watermark.Seen.Take(dropped))
                {
                    if (long.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > floor) floor = value;
                }

                watermark = watermark with { Floor = floor, Seen = watermark.Seen.GetRange(dropped, maximumSeen) };
            }

            if (watermark.Heads.Count > maximumHeads)
            {
                var old = watermark.Heads.Keys
                    .OrderByDescending(key => keepHeads?.Contains(key) == true ? 1 : 0)
                    .ThenByDescending(static key => key.Length)
                    .ThenByDescending(static key => key, StringComparer.Ordinal)
                    .Skip(maximumHeads).ToArray();
                // Remember that an item whose label state expired may already have fired.
                if (rememberDroppedHeads)
                {
                    var highest = watermark.Floor;
                    foreach (var number in old)
                    {
                        if (long.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > highest)
                            highest = value;
                    }

                    watermark = watermark with { Floor = highest };
                }

                foreach (var number in old) watermark.Heads.Remove(number);
            }
            _state.Watermarks[automationId + "|" + triggerKey] = watermark;
            Save();
        }
    }

    /// <summary>The calls of the allowed tools of an automation its circuit breaker counts, oldest first; empty for none.</summary>
    internal IReadOnlyList<DateTimeOffset> Calls(string automationId)
    {
        lock (_gate) return _state.Calls.TryGetValue(automationId, out var calls) ? [.. calls] : [];
    }

    /// <summary>Keeps the calls of the allowed tools of an automation its circuit breaker counts: those of the last hour.</summary>
    /// <returns>Whether they were written: a restart counts them only then.</returns>
    internal bool SetCalls(string automationId, IReadOnlyList<DateTimeOffset> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        lock (_gate)
        {
            if (calls.Count == 0) _state.Calls.Remove(automationId);
            else _state.Calls[automationId] = [.. calls.TakeLast(MaximumCalls)];
            return Save();
        }
    }

    /// <summary>Forgets what the event triggers of automations that no longer exist have seen.</summary>
    internal void KeepWatermarks(IReadOnlySet<string> keys)
    {
        lock (_gate)
        {
            var gone = _state.Watermarks.Keys.Where(key => !keys.Contains(key)).ToArray();
            if (gone.Length == 0) return;
            foreach (var key in gone) _state.Watermarks.Remove(key);
            Save();
        }
    }

    private static StateFile? Load(string path, out bool unreadable)
    {
        unreadable = false;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            unreadable = true;
            if (file.Length > MaximumFileBytes) return null;
            using var stream = file.OpenRead();
            if (JsonSerializer.Deserialize(stream, AutomationStateJsonContext.Default.StateFile) is not { Version: 1 } state) return null;
            // A file written by hand, or cut short, may hold nothing where a list is expected.
            state.Runs = [.. (state.Runs ?? []).Where(static run => run is { Id.Length: > 0, AutomationId.Length: > 0, Trigger: not null, Status: not null })];
            state.Watermarks = (state.Watermarks ?? []).Where(static pair => pair.Value is { Seen: not null, Heads: not null }).ToDictionary(static pair => pair.Key, static pair => pair.Value);
            state.Allowed = (state.Allowed ?? []).Where(static pair => !string.IsNullOrEmpty(pair.Value)).ToDictionary(static pair => pair.Key, static pair => pair.Value);
            state.Calls = (state.Calls ?? []).Where(static pair => pair.Value is not null).ToDictionary(static pair => pair.Key, static pair => pair.Value);
            unreadable = false;
            return state;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    // Under the gate. A state that cannot be written is still the state of this run of the application.
    private bool Save()
    {
        var originalRuns = _state.Runs;
        var written = false;
        try
        {
            var json = AutomationStateJsonContext.Default.StateFile;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(_state, json);
            if (bytes.Length > MaximumFileBytes)
            {
                if (TrimRuns(originalRuns, bytes.Length) is not { } trimmed) return false;
                _state.Runs = trimmed;
                bytes = JsonSerializer.SerializeToUtf8Bytes(_state, json);
                if (bytes.Length > MaximumFileBytes) return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            SafeFile.WriteAllBytes(_path, bytes);
            _aliveSavedAt = _state.AliveAt;
            return written = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (!written) _state.Runs = originalRuns;
        }
    }

    private static List<AutomationRun>? TrimRuns(List<AutomationRun> originalRuns, int bytes)
    {
        var trimmed = new List<AutomationRun>(originalRuns.Count);
        var remaining = originalRuns.Count;
        var json = AutomationStateJsonContext.Default.AutomationRun;
        foreach (var run in originalRuns)
        {
            if (bytes <= MaximumFileBytes || run.InProgress)
            {
                trimmed.Add(run);
                continue;
            }

            // An entry has the same byte length inside the runs array as on its own. Measure only the entries we may lose.
            var runBytes = JsonSerializer.SerializeToUtf8Bytes(run, json).Length;
            if (run.Calls is not null)
            {
                var summary = run with { Calls = null };
                var withoutCalls = bytes - runBytes + JsonSerializer.SerializeToUtf8Bytes(summary, json).Length;
                if (withoutCalls <= MaximumFileBytes)
                {
                    bytes = withoutCalls;
                    trimmed.Add(summary);
                    continue;
                }
            }

            // Removing an entry also removes a comma, unless the array is now empty.
            bytes -= runBytes + (--remaining > 0 ? 1 : 0);
        }

        return bytes <= MaximumFileBytes ? trimmed : null;
    }

    internal sealed class StateFile
    {
        public int Version { get; set; } = 1;

        public bool Paused { get; set; }

        public DateTimeOffset? AliveAt { get; set; }

        public List<AutomationRun> Runs { get; set; } = [];

        public Dictionary<string, AutomationWatermark> Watermarks { get; set; } = [];

        /// <summary>The automations of project files the user allowed, each with the fingerprint of what was allowed.</summary>
        public Dictionary<string, string> Allowed { get; set; } = [];

        /// <summary>The calls of the allowed tools of each automation in the last hour, which its circuit breaker counts.</summary>
        public Dictionary<string, List<DateTimeOffset>> Calls { get; set; } = [];
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AutomationStateStore.StateFile))]
internal sealed partial class AutomationStateJsonContext : JsonSerializerContext;
