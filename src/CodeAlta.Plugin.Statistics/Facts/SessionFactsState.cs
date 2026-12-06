using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Plugin.Statistics.Facts;

/// <summary>
/// What a catch-up of a session must carry to the next one for the facts to come out as if the journal had been read at once:
/// the model in force, the runs that are going, the tool calls that have not ended, the last prompts that a later record may
/// still describe. It is small and it serializes to JSON, so the store can keep it beside the offset.
/// </summary>
internal sealed class SessionFactsState
{
    /// <summary>
    /// The version of the facts: a state of another version is not used, and the session is read again. Version 2 keeps no variable
    /// of a shell command as its program and no working directory, and counts every cost that has no duration. Version 3 reads a
    /// shell command as the shell does (the escapes of JSON undone, no program when the value of a variable has no end that can be
    /// told), keeps the title of a session short and without the paths it names, and leaves a time far from the others out of the
    /// duration of a run. Version 4 keeps no quoted text at the start of a shell command as its program unless it is called or
    /// written as a path, no number and no word longer than 32, no word with a digit as a command of alta, and a skill name only
    /// when it is written as one. Version 5 decodes JSON escapes before counting changed-file extensions. Version 6 names every use of a skill (an
    /// <c>alta skill activate</c>, the <c>Skill</c> tool of Claude Code, a skill attached to a prompt, a <c>SKILL.md</c> read), counts
    /// an activation when it ends without failing, and names the MCP tool of every MCP call, those made through <c>alta</c> included.
    /// Version 7 takes the sender of a prompt from the provenance the host recorded it with, and counts the prompts by that provenance.
    /// Version 8 counts an <c>alta mcp skill activate</c> as a use of a skill of its MCP server (<c>mcp:&lt;server&gt;</c>).
    /// Version 9 counts the runs of scripts of Code Mode from their records, the calls scripts make, the <c>exec</c> calls of a
    /// run, <c>exec</c> and <c>wait</c> as tools of their own kind, and the run of the script that started a session.
    /// Version 10 counts the start and the time of a run, until its first request reports its model, under the model that request
    /// reports (an alias, or what it stood for in an earlier turn, until then). Version 11 takes that model from a request of the
    /// conversation only, never from a compaction, and moves all the time a run counted before it, however many quarter hours.
    /// Version 12 counts skills automatically bound by an agent prompt in <c>system_prompt</c> records, once per distinct skill per session.
    /// </summary>
    public const int CurrentVersion = 12;

    /// <summary>The number of runs whose end is remembered, so that a late record of a run that ended does not open it again.</summary>
    public const int MaxClosedRuns = 32;

    /// <summary>The number of tool calls without an end that are remembered.</summary>
    public const int MaxOpenTools = 512;

    /// <summary>The number of recent prompts a provenance entry may still describe.</summary>
    public const int MaxRecentPrompts = 8;

    /// <summary>The number of provenance entries that wait for their prompt.</summary>
    public const int MaxUnmatchedProvenance = 64;

    /// <summary>The number of prompt identifiers that are remembered as seen.</summary>
    public const int MaxSeenPrompts = 2048;

    /// <summary>The number of runs closed for a session that went quiet that are remembered, so that a run that goes on is opened again.</summary>
    public const int MaxSettledRuns = 4;

    /// <summary>The number of runs of the source of a fork that are remembered, so that a late record of one is not taken for a run of the fork.</summary>
    public const int MaxInheritedRuns = 32;

    /// <summary>The number of runs of scripts without an end that are remembered.</summary>
    public const int MaxOpenScripts = 64;

    /// <summary>
    /// The number of times a journal is read again from its start because a move it did not know changed which records are the work
    /// of this machine. One reading takes every move it meets, so a second one is enough unless the journal grows while it is read.
    /// There is no limit on the moves themselves: the state holds one entry for each move record of the journal.
    /// </summary>
    public const int MaxRestartReadings = 64;

    /// <summary>Gets or sets the version of the facts this state belongs to.</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>Gets or sets a value indicating whether a header was read.</summary>
    public bool HasHeader { get; set; }

    /// <summary>Gets or sets the project the session was created for.</summary>
    public string? ProjectRef { get; set; }

    /// <summary>Gets or sets the space the session belongs to, as its header records it.</summary>
    public string? SpaceId { get; set; }

    /// <summary>
    /// Gets or sets the key of the folder the session works in (<see cref="SessionFolders.Key"/>); null in a state saved before it
    /// was kept, whose session row gets it from the header of its journal instead.
    /// </summary>
    public string? FolderKey { get; set; }

    /// <summary>Gets or sets the kind of session.</summary>
    public string? SessionKind { get; set; }

    /// <summary>Gets or sets the parent session.</summary>
    public string? ParentSessionId { get; set; }

    /// <summary>Gets or sets the kind of actor that created the session.</summary>
    public string? CreatedByKind { get; set; }

    /// <summary>Gets or sets the session of the agent that created the session.</summary>
    public string? CreatedBySessionId { get; set; }

    /// <summary>Gets or sets the automation that created the session.</summary>
    public string? AutomationId { get; set; }

    /// <summary>Gets or sets the run of the script that created the session.</summary>
    public string? ScriptRunId { get; set; }

    /// <summary>Gets or sets the title, in the form it is kept in (<see cref="SessionTitles.Clean"/>).</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the provider the session was created with.</summary>
    public string? InitialProvider { get; set; }

    /// <summary>Gets or sets a value indicating whether the origin of the session was counted.</summary>
    public bool OriginCounted { get; set; }

    /// <summary>Gets or sets the time of the earliest record.</summary>
    public DateTimeOffset? FirstRecord { get; set; }

    /// <summary>Gets or sets the time of the latest record.</summary>
    public DateTimeOffset? LastRecord { get; set; }

    /// <summary>Gets or sets the provider in force.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Gets or sets the model in force.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the models the providers reported for the models that were chosen: a session that chose <c>opus</c> and was
    /// told the request ran on <c>claude-opus-5-5</c> counts under the second name from then on.
    /// </summary>
    public Dictionary<string, string> ModelAliases { get; set; } = [];

    /// <summary>Gets or sets the reasoning effort in force.</summary>
    public string Effort { get; set; } = string.Empty;

    /// <summary>Gets or sets the agent prompt in force.</summary>
    public string AgentPrompt { get; set; } = string.Empty;

    /// <summary>Gets or sets the prompt-bound skills already counted for this session, so instruction updates do not double-count them.</summary>
    public List<string> BoundSkillsCounted { get; set; } = [];

    /// <summary>Gets or sets the permission mode in force.</summary>
    public string PermissionMode { get; set; } = string.Empty;

    /// <summary>Gets or sets the runs that have not ended.</summary>
    public List<OpenRunState> OpenRuns { get; set; } = [];

    /// <summary>Gets or sets the identifiers of the runs that ended last.</summary>
    public List<string> ClosedRuns { get; set; } = [];

    /// <summary>
    /// Gets or sets the runs that were closed as interrupted because their session had been quiet for long, as they were then: a
    /// later record of one of them opens it again, and what its closing counted is taken back. Emptied when another run starts.
    /// </summary>
    public List<SettledRunState> SettledRuns { get; set; } = [];

    /// <summary>Gets or sets the tool calls that started and have not ended.</summary>
    public List<OpenToolState> OpenTools { get; set; } = [];

    /// <summary>Gets or sets the last prompts.</summary>
    public List<RecentPromptState> RecentPrompts { get; set; } = [];

    /// <summary>Gets or sets the provenance entries that no prompt matched yet.</summary>
    public List<PendingProvenanceState> UnmatchedProvenance { get; set; } = [];

    /// <summary>Gets or sets the hashes of the prompt identifiers already taken from the state records, oldest first.</summary>
    public List<ulong> SeenPrompts { get; set; } = [];

    /// <summary>
    /// Gets or sets what tells the records a session that starts with the turns of another one (a fork, or the session that keeps
    /// what a rewind removed) inherited from the records that are its own. Null for a session that is not one: every record is its own.
    /// </summary>
    public InheritedRecordsState? Inherited { get; set; }

    /// <summary>
    /// Gets or sets the moves of the session to another machine its journal holds, which tell the records this machine wrote from
    /// those it brought. Null for a session that never moved: every record is its own.
    /// </summary>
    public MovedSessionState? Moved { get; set; }

    /// <summary>Gets or sets the runs of scripts that started and have not ended, oldest first.</summary>
    public List<OpenScriptState> OpenScripts { get; set; } = [];

    /// <summary>Makes an independent copy of the state, so that a catch-up that is not saved leaves the saved one as it was.</summary>
    /// <returns>The copy.</returns>
    public SessionFactsState Clone() => FromUtf8Json(ToUtf8Json());

    /// <summary>Serializes the state to UTF-8 JSON.</summary>
    /// <returns>The JSON.</returns>
    public byte[] ToUtf8Json() => JsonSerializer.SerializeToUtf8Bytes(this, StatisticsJsonContext.Default.SessionFactsState);

    /// <summary>Serializes the state to JSON text.</summary>
    /// <returns>The JSON.</returns>
    public string ToJson() => JsonSerializer.Serialize(this, StatisticsJsonContext.Default.SessionFactsState);

    /// <summary>Reads a state from JSON.</summary>
    /// <param name="json">The JSON.</param>
    /// <returns>The state; a fresh one when the JSON is not a state.</returns>
    public static SessionFactsState FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            return JsonSerializer.Deserialize(json, StatisticsJsonContext.Default.SessionFactsState) ?? new SessionFactsState { Version = 0 };
        }
        catch (JsonException)
        {
            return new SessionFactsState { Version = 0 };
        }
    }

    /// <summary>Reads a state from UTF-8 JSON.</summary>
    /// <param name="json">The JSON.</param>
    /// <returns>The state; a state of version 0, which is never used, when the JSON is not a state.</returns>
    public static SessionFactsState FromUtf8Json(ReadOnlySpan<byte> json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, StatisticsJsonContext.Default.SessionFactsState) ?? new SessionFactsState { Version = 0 };
        }
        catch (JsonException)
        {
            return new SessionFactsState { Version = 0 };
        }
    }
}

/// <summary>
/// The moves of a session between machines, in the order of its journal. A machine counts the records it wrote: the journal it holds
/// is the one of the machine its last move went to, the records before the first move were written by the machine that move came
/// from, and those after a move by the machine it went to. A machine is known by its device id, which a rename does not change;
/// a move written before the ids were recorded names the machines only, and those names are compared instead.
/// </summary>
internal sealed class MovedSessionState
{
    /// <summary>Gets or sets the moves the journal holds, as far as it was read, oldest first.</summary>
    public List<MoveState> Moves { get; set; } = [];

    /// <summary>Gets or sets the number of moves the reading met: the records it reads are those after the last of them.</summary>
    public int Met { get; set; }

    /// <summary>Gets a value indicating whether the records the reading is at are the work of the machine that holds the journal.</summary>
    [JsonIgnore]
    public bool IsOwn
    {
        get
        {
            if (Met >= Moves.Count)
            {
                return true;
            }

            var holder = Moves[^1];
            return Met == 0
                ? MoveState.SameMachine(Moves[0].FromDevice, Moves[0].From, holder.ToDevice, holder.To)
                : MoveState.SameMachine(Moves[Met - 1].ToDevice, Moves[Met - 1].To, holder.ToDevice, holder.To);
        }
    }

    /// <summary>Gets the moves without the reading: what a reading of the journal from its start is given.</summary>
    /// <returns>The copy.</returns>
    public MovedSessionState Known() => new() { Moves = [.. Moves] };
}

/// <summary>A move of a session between machines.</summary>
internal sealed class MoveState
{
    /// <summary>Gets or sets the identifier of the move.</summary>
    public string MoveId { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the machine the session came from.</summary>
    public string? From { get; set; }

    /// <summary>Gets or sets the name of the machine the session went to.</summary>
    public string? To { get; set; }

    /// <summary>Gets or sets the device id of the machine the session came from; null for a move written before the ids were recorded.</summary>
    public string? FromDevice { get; set; }

    /// <summary>Gets or sets the device id of the machine the session went to; null for a move written before the ids were recorded.</summary>
    public string? ToDevice { get; set; }

    /// <summary>Gets a value indicating whether the move says which machine the session went to.</summary>
    [JsonIgnore]
    public bool KnowsTarget => !string.IsNullOrEmpty(ToDevice) || To is not null;

    /// <summary>
    /// Tells whether two ways of naming a machine are the same machine: by device id when both have one (a machine renamed between two
    /// moves keeps its id), otherwise by name (a move written before the ids were recorded). A machine that is not named at all is
    /// never the same as another.
    /// </summary>
    /// <param name="deviceA">The device id of the first, or null.</param>
    /// <param name="nameA">The name of the first, or null.</param>
    /// <param name="deviceB">The device id of the second, or null.</param>
    /// <param name="nameB">The name of the second, or null.</param>
    /// <returns><see langword="true"/> when they are the same machine.</returns>
    public static bool SameMachine(string? deviceA, string? nameA, string? deviceB, string? nameB)
        => !string.IsNullOrEmpty(deviceA) && !string.IsNullOrEmpty(deviceB)
            ? string.Equals(deviceA, deviceB, StringComparison.Ordinal)
            : nameA is not null && string.Equals(nameA, nameB, StringComparison.Ordinal);
}

/// <summary>
/// The records a session holds of the session it was forked from. They are counted in that session, not in this one.
/// </summary>
internal sealed class InheritedRecordsState
{
    /// <summary>
    /// Gets or sets the time the records of the session are its own from (<c>forked_from.counted_from</c> of its header): a record
    /// that is older is one of the source session.
    /// </summary>
    public DateTimeOffset CountedFrom { get; set; }

    /// <summary>
    /// Gets or sets the identifiers of the last runs of the source session, oldest first: a run is counted whole in the session its
    /// first record belongs to, so a record of one of these runs is inherited whatever its time.
    /// </summary>
    public List<string> Runs { get; set; } = [];
}

/// <summary>A run that has not ended.</summary>
internal sealed class OpenRunState
{
    /// <summary>Timing of the streamed requests seen so far, retained across journal batches.</summary>
    public TurnGeneration? Generation { get; set; }

    /// <summary>Gets or sets the identifier of the run.</summary>
    public string RunId { get; set; } = string.Empty;

    /// <summary>Gets or sets the time of the first record of the run, in the order of the file.</summary>
    public DateTimeOffset Start { get; set; }

    /// <summary>Gets or sets the time the active time was counted up to: the latest time of a record of the run.</summary>
    public DateTimeOffset AccountedTo { get; set; }

    /// <summary>Gets or sets the ticks of active time that have not made a whole millisecond yet.</summary>
    public long RemainderTicks { get; set; }

    /// <summary>
    /// Gets or sets the ticks between two records of the run that were left out of it: a time far from the others (a damaged line,
    /// a clock that was wrong) is neither time the run was active nor time it lasted.
    /// </summary>
    public long SkippedTicks { get; set; }

    /// <summary>Gets or sets the provider at the start of the run.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Gets or sets the model at the start of the run.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Gets or sets the reasoning effort at the start of the run.</summary>
    public string Effort { get; set; } = string.Empty;

    /// <summary>Gets or sets the permission mode at the start of the run.</summary>
    public string PermissionMode { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the first prompt of the run was seen.</summary>
    public bool HasPrompt { get; set; }

    /// <summary>Gets or sets who sent the first prompt.</summary>
    public PromptSender Sender { get; set; }

    /// <summary>Gets or sets how the first prompt reached the session.</summary>
    public PromptKind PromptKind { get; set; }

    /// <summary>Gets or sets the characters of the first prompt.</summary>
    public long PromptChars { get; set; }

    /// <summary>Gets or sets the words of the first prompt.</summary>
    public long PromptWords { get; set; }

    /// <summary>Gets or sets the requests of the run.</summary>
    public long Requests { get; set; }

    /// <summary>Gets or sets the tool calls of the run.</summary>
    public long ToolCalls { get; set; }

    /// <summary>Gets or sets the failed tool calls of the run.</summary>
    public long ToolFailures { get; set; }

    /// <summary>Gets or sets the input tokens of the run.</summary>
    public long InputTokens { get; set; }

    /// <summary>Gets or sets the output tokens of the run.</summary>
    public long OutputTokens { get; set; }

    /// <summary>Gets or sets the compactions of the run.</summary>
    public long Compactions { get; set; }

    /// <summary>Gets or sets the characters the assistant wrote.</summary>
    public long AnswerChars { get; set; }

    /// <summary>Gets or sets the words the assistant wrote.</summary>
    public long AnswerWords { get; set; }

    /// <summary>Gets or sets the cost of the run in dollars.</summary>
    public double CostUsd { get; set; }

    /// <summary>Gets or sets the cost of the run in AI credits.</summary>
    public double CostCredits { get; set; }

    /// <summary>Gets or sets the cost of the last costed record, to tell a cost the provider repeats from a new one.</summary>
    public double? LastCost { get; set; }

    /// <summary>Gets or sets the duration of the last costed record.</summary>
    public double? LastCostDuration { get; set; }

    /// <summary>Gets or sets the <c>exec</c> calls of the run.</summary>
    public long ExecCalls { get; set; }

    /// <summary>Gets or sets a value indicating whether a request of the run reported the model it ran.</summary>
    public bool ModelReported { get; set; }

    /// <summary>
    /// Gets or sets the time of the run counted before a request of the run reported its model, under the model in force then: it
    /// goes on the model that request reports, with the start of the run.
    /// </summary>
    public List<UnreportedTimeState> Unreported { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the run counted time in more quarter hours before its model was reported than
    /// <see cref="Unreported"/> keeps: then nothing of the run moves, so that it stays on one model.
    /// </summary>
    public bool UnreportedOverflow { get; set; }
}

/// <summary>
/// Active time of a run counted before a request of the run reported its model, in a stretch of quarter hours under one model: its
/// first and its last quarter hour, and those between them, which are whole.
/// </summary>
internal sealed class UnreportedTimeState
{
    /// <summary>Gets or sets the first quarter hour.</summary>
    public int Quarter { get; set; }

    /// <summary>Gets or sets the last quarter hour; the first one for a stretch of one.</summary>
    public int LastQuarter { get; set; }

    /// <summary>Gets or sets the milliseconds of the last quarter hour, when it is not the first.</summary>
    public long LastMilliseconds { get; set; }

    /// <summary>Gets or sets the provider it was counted under.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Gets or sets the model it was counted under.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Gets or sets the effort it was counted under.</summary>
    public string Effort { get; set; } = string.Empty;

    /// <summary>Gets or sets the milliseconds of the first quarter hour.</summary>
    public long Milliseconds { get; set; }
}

/// <summary>A run of a script of Code Mode that started and has not ended, with what it did so far.</summary>
internal sealed class OpenScriptState
{
    /// <summary>Gets or sets the run of the script.</summary>
    public string RunId { get; set; } = string.Empty;

    /// <summary>Gets or sets when it started.</summary>
    public DateTimeOffset Start { get; set; }

    /// <summary>Gets or sets the provider in force when it started.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Gets or sets the model in force when it started.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Gets or sets who sent the turn that started it.</summary>
    public string Origin { get; set; } = string.Empty;

    /// <summary>Gets or sets the script it is counted under; its start was counted under it.</summary>
    public string Script { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether a library script it loaded gave it its name.</summary>
    public bool Named { get; set; }

    /// <summary>Gets or sets the title, in the form titles are kept in.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the run it resumes.</summary>
    public string? ResumesRunId { get; set; }

    /// <summary>Gets or sets the steps that ended.</summary>
    public long Steps { get; set; }

    /// <summary>Gets or sets the steps that failed.</summary>
    public long StepsFailed { get; set; }

    /// <summary>Gets or sets the steps that were replayed.</summary>
    public long StepsReplayed { get; set; }

    /// <summary>Gets or sets the sessions it started.</summary>
    public long Sessions { get; set; }

    /// <summary>Gets or sets the asks of those sessions that failed.</summary>
    public long AsksFailed { get; set; }

    /// <summary>Gets or sets its sleeps.</summary>
    public long Sleeps { get; set; }

    /// <summary>Gets or sets the milliseconds it waited for the user, the wait that goes on apart.</summary>
    public long WaitMs { get; set; }

    /// <summary>Gets or sets when the wait for the user that goes on started; null when it does not wait.</summary>
    public DateTimeOffset? WaitStart { get; set; }
}

/// <summary>A run that was closed as interrupted because its session had been quiet for long, with what its closing was counted under.</summary>
internal sealed class SettledRunState
{
    /// <summary>Gets or sets the run as it was when it was closed.</summary>
    public OpenRunState Run { get; set; } = new();

    /// <summary>Gets or sets the time the run was closed at: its last record.</summary>
    public DateTimeOffset End { get; set; }

    /// <summary>Gets or sets the provider the interruption was counted for.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Gets or sets the model the interruption was counted for.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Gets or sets the reasoning effort the interruption was counted for.</summary>
    public string Effort { get; set; } = string.Empty;
}

/// <summary>A tool call that started and has not ended.</summary>
internal sealed class OpenToolState
{
    /// <summary>Gets or sets the identifier of the call.</summary>
    public string ActivityId { get; set; } = string.Empty;

    /// <summary>Gets or sets the time the call started.</summary>
    public DateTimeOffset Start { get; set; }

    /// <summary>Gets or sets the skill the call activates, as its start named it; counted when the call ends without failing.</summary>
    public string? Skill { get; set; }
}

/// <summary>A prompt a later record of the state may still describe.</summary>
internal sealed class RecentPromptState
{
    /// <summary>Gets or sets the time of the prompt.</summary>
    public DateTimeOffset At { get; set; }

    /// <summary>Gets or sets the run of the prompt.</summary>
    public string? RunId { get; set; }

    /// <summary>Gets or sets who the prompt was counted for.</summary>
    public PromptSender Sender { get; set; }

    /// <summary>Gets or sets how the prompt was counted.</summary>
    public PromptKind Kind { get; set; }

    /// <summary>Gets or sets a value indicating whether the prompt answers a question.</summary>
    public bool IsAnswer { get; set; }

    /// <summary>Gets or sets the provenance the host recorded the prompt with (<c>reminder</c>, <c>user-review</c>...); null for none.</summary>
    public string? Provenance { get; set; }

    /// <summary>Gets or sets a value indicating whether the prompt came with the session of the agent that sent it.</summary>
    public bool HasSourceSession { get; set; }

    /// <summary>Gets or sets a value indicating whether the prompt was sent into a run that was going.</summary>
    public bool DetectedSteer { get; set; }

    /// <summary>Gets or sets a value indicating whether a provenance entry already described the prompt.</summary>
    public bool Bound { get; set; }

    /// <summary>Gets or sets a value indicating whether it is the first prompt of its run.</summary>
    public bool StartsRun { get; set; }

    /// <summary>Gets or sets the characters of the prompt.</summary>
    public long Chars { get; set; }

    /// <summary>Gets or sets the words of the prompt.</summary>
    public long Words { get; set; }

    /// <summary>Gets or sets the files attached.</summary>
    public int Files { get; set; }

    /// <summary>Gets or sets the folders attached.</summary>
    public int Directories { get; set; }

    /// <summary>Gets or sets the images attached.</summary>
    public int Images { get; set; }

    /// <summary>Gets or sets the skills attached.</summary>
    public int Skills { get; set; }
}

/// <summary>A prompt provenance entry that no prompt matched yet.</summary>
internal sealed class PendingProvenanceState
{
    /// <summary>Gets or sets the hash of the identifier of the prompt.</summary>
    public ulong IdHash { get; set; }

    /// <summary>Gets or sets the dispatch kind.</summary>
    public string? DispatchKind { get; set; }

    /// <summary>Gets or sets the run the prompt started or joined.</summary>
    public string? RunId { get; set; }

    /// <summary>Gets or sets a value indicating whether the prompt was queued.</summary>
    public bool Queued { get; set; }

    /// <summary>Gets or sets the kind of actor that submitted the prompt.</summary>
    public string? ActorKind { get; set; }

    /// <summary>Gets or sets the session of the agent that submitted the prompt.</summary>
    public string? ActorSessionId { get; set; }

    /// <summary>Gets or sets the creation time of the entry.</summary>
    public DateTimeOffset? CreatedAt { get; set; }
}

[JsonSourceGenerationOptions(
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(SessionFactsState))]
internal sealed partial class StatisticsJsonContext : JsonSerializerContext;
