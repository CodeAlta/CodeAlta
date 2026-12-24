using System.Text.Json;
using System.Threading.Channels;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;

namespace CodeAlta.Agent.Claude;

/// <summary>
/// One CodeAlta session driven through the Claude Code CLI.
/// </summary>
/// <remarks>
/// <para>
/// The CLI runs its own loop: it calls the model, runs its tools and calls the model again. The agent session
/// of CodeAlta expects a provider that answers one model call at a time and lets the session run the tools.
/// This class presents the first as the second: each call to <see cref="ExecuteTurnAsync"/> returns the next
/// assistant message of the CLI, and the tool calls of that message are "run" by handlers that wait for the
/// result the CLI produces (<see cref="ResolveTool"/>). The session of CodeAlta then shows, records and replays
/// the run as it does for any provider.
/// </para>
/// <para>
/// The tools of CodeAlta are offered to the CLI through an MCP server served over the control protocol: such a
/// call is run by the session of CodeAlta itself, and its result is given back to the CLI.
/// </para>
/// </remarks>
internal sealed partial class ClaudeCodeSession : IAsyncDisposable
{
    private const string PreToolHookId = "codealta_pre_tool";
    private const string PlanModeHookId = "codealta_plan_mode";
    private const string PlanModeHookMatcher = "EnterPlanMode";
    private const string CommandHookId = "codealta_command";
    // Monitor runs a shell command too: Claude Code before 2.1.314 does not run the hooks of Bash for it.
    private const string CommandHookMatcher = "Bash|PowerShell|Monitor";
    private const string ToolHookId = "codealta_tool_hooks";
    private const string ReasoningDisplayOption = "--thinking-display";
    private const string NothingLeftOfOwnTurn = "Claude Code had nothing more to show for this turn.";
    // The startup_failure_reason of a resume refused because a background session of Claude Code runs the conversation.
    private const string BackgroundHoldReason = "session_held_by_background";
    private const int PreToolHookTimeoutSeconds = 600;
    private static readonly TimeSpan HookGateTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan UnresolvedHookGateTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OwnTurnRunTimeout = TimeSpan.FromSeconds(30);

    private readonly ClaudeCodeModelProviderRuntimeOptions _options;
    private readonly IClaudeCodeTransportFactory _transportFactory;
    // The CLI processes of the provider, which the registry of live sessions does not count as holders, and that
    // registry, which tells whether another process holds the conversation.
    private readonly ClaudeCodeOwnProcesses _ownProcesses;
    private readonly ClaudeCodeLiveSessions _liveSessions;
    private readonly string _sessionId;
    private readonly object _gate = new();
    // Held by the reader of the connection while it hands a message over: never taken while _gate is held.
    private readonly Lock _handOver = new();
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    // The process of the session and what it was started with.
    private ClaudeCodeConnection? _connection;
    private IDisposable? _ownProcess;
    private ChannelWriter<TurnEvent>? _eventWriter;
    private ChannelReader<TurnEvent>? _eventReader;
    private ClaudeCodeLaunchKey? _launchKey;
    private bool _launchIsTemporary;
    private ClaudeCodeLaunchKey? _restoreLaunchKey;
    private string? _restoreAppendSystemPrompt;
    // What the conversation of the CLI was told of the instructions of CodeAlta: the text when this process
    // gave it, and its hash, which the state of the session keeps.
    private string? _instructions;
    private string? _instructionsHash;
    // The conversation was imported from VS Code or a terminal and was never given the instructions of CodeAlta.
    private bool _instructionsNeverGiven;
    private string? _pendingInstructionsUpdate;
    private int _generation;
    private CancellationTokenSource? _idle;

    // The permission mode CodeAlta asks for (null: the one of the user's settings), the one the running process is
    // in, and the mode the user's settings give a process started without one, which a session that asks for none
    // returns to.
    private string? _permissionMode;

    // Where the file tools of a CLI without its shell write; null when it has its shell.
    private CodeAlta.Agent.Runtime.Tools.AgentWriteGuard? _writeGuard;
    // Checks each shell command before it runs, in every permission mode (a hook runs before the permissions of the CLI).
    private CodeAlta.Agent.Runtime.Tools.AgentCommandGuard? _commandGuard;
    // The session's policy also applies to tools that never appear in the tool table of CodeAlta.
    private IReadOnlySet<string>? _disabledTools;
    private IReadOnlyList<string>? _disabledToolPatterns;
    // The tool hooks of the session (those of plugins), asked before each tool the CLI runs itself.
    private CodeAlta.Agent.Runtime.Tools.AgentToolInterceptor? _toolInterceptor;
    // Where the next process of the session starts: the sandbox of the session, or null for a child of this process.
    private IAgentProcessHost? _processHost;
    private string? _cliPermissionMode;
    private string? _settingsPermissionMode;
    // A switch was given up before its answer: the CLI may be in the mode asked for, or still in the other one.
    private bool _cliPermissionModeUnknown;
    // Whether the running CLI is in fast mode, as it said when it started or as it was switched since; null when unknown.
    private bool? _cliFastMode;

    // What the CLI knows of the conversation of CodeAlta.
    private bool _conversationBound;
    private string? _claudeSessionId;
    private int _syncedUsers;
    private int _syncedAssistants;
    private string? _pendingPreamble;

    // The last entry of the transcript of the CLI: an assistant message or the result of a tool. The last assistant
    // message, which the CLI writes unless it leaves out the last answer of a turn (it may not write the result of a
    // tool under the identifier it streamed either).
    private string? _leaf;
    private string? _anchor;
    private string? _beforeAnswer;
    private string? _unwrittenAnswer;
    // The prompt or last assistant entry of the current CLI turn, and the checkpoint before its latest answer.
    private string? _turnAnchor;
    private string? _beforeTurnAnswer;

    // The entrypoint the CLI started by CodeAlta writes on its lines of the transcript.
    private const string OwnEntrypoint = "sdk-cli";

    // Where the last catch-up of the turns made outside CodeAlta stopped reading the transcript: kept for the next one,
    // which then reads only what was written after it. Null for another transcript. The reads of the executor keep
    // the latest one of each transcript, which the state of an answer records.
    private ClaudeCodeTranscriptPosition? _transcriptPosition;
    private readonly ClaudeCodeTranscriptPositions _positions;

    // The CLI of this session was sent a message (a prompt, /compact) whose lines in the transcript no answer recorded
    // yet; and the state that follows those lines, which the session is to record.
    private bool _ownWritesPending;
    private bool _stateUnrecorded;

    // A session that was just forked or rewound: the conversation the CLI is started on is resumed at an entry
    // (--resume-session-at), as another conversation for a fork (--fork-session). Until the CLI answered: a transcript
    // changes only when a prompt is written to it, so a process started again before that starts the same way.
    private bool _branchPending;
    private bool _branchFork;
    private string? _branchAt;
    // The conversation the branch starts from: a fork is reported under another identifier as soon as the CLI
    // starts, before its transcript exists.
    private string? _branchSource;

    private ModelProviderId _providerId;
    private AgentProviderRunContext? _run;
    private IReadOnlyDictionary<string, AgentToolDefinition> _exposedTools = new Dictionary<string, AgentToolDefinition>(StringComparer.Ordinal);
    // The UTF-8 array sent in tools/list doubles as its exact signature.
    private ReadOnlyMemory<byte> _exposedToolsSignature = "[]"u8.ToArray();
    private bool _mcpInitialized;
    private Task? _interrupt;
    private bool _showReasoning = true;
    private bool _withoutApiKey;
    private int _disposed;

    public ClaudeCodeSession(
        string sessionId,
        ClaudeCodeModelProviderRuntimeOptions options,
        ClaudeCodeOwnProcesses ownProcesses,
        ClaudeCodeLiveSessions liveSessions,
        ClaudeCodeTranscriptPositions positions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessionId = sessionId;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ownProcesses = ownProcesses ?? throw new ArgumentNullException(nameof(ownProcesses));
        _liveSessions = liveSessions ?? throw new ArgumentNullException(nameof(liveSessions));
        _positions = positions ?? throw new ArgumentNullException(nameof(positions));
        _transportFactory = options.TransportFactory ?? ClaudeCodeProcessTransportFactory.Instance;
    }

    /// <summary>Gets the registry of live sessions of the CLI, which tells whether another process holds the conversation.</summary>
    internal ClaudeCodeLiveSessions LiveSessions => _liveSessions;

    /// <summary>Gives the handlers of a run before its first turn, and forgets what the previous run left.</summary>
    public void AttachRun(AgentProviderRunContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        TaskCompletionSource? waiting;
        lock (_gate)
        {
            _run = context;
            _interrupt = null;
            _showsOwnTurn = context.ProviderInitiated;
            _ownTurnRunStarts = context.ProviderInitiated;
            if (_ownTurnsRead == _ownTurnsStarted)
            {
                // The tool calls of the previous run all have their result. Those of a turn the CLI started by
                // itself are kept for the run that reads it, which is this one.
                _toolCalls.Clear();
                _toolCallOrder.Clear();
                _approvedByHooks.Clear();
                _approvalRuns++;
            }

            waiting = _runForOwnTurn;
            _runForOwnTurn = null;
        }

        _ownWritesPending = false;

        // What the CLI asked in a turn it started by itself is answered with the handlers of this run.
        waiting?.TrySetResult();
        ResetRunState();
    }

    /// <summary>
    /// Returns the next assistant message of the CLI for the session: it starts or resumes the process when
    /// needed, sends the user messages the CLI has not seen yet, and reads until a message is complete.
    /// </summary>
    public async Task<AgentTurnResponse> ExecuteTurnAsync(
        AgentTurnRequest request,
        Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
        Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancelIdleTimer();
            lock (_gate)
            {
                if (_interrupt is { IsCompleted: true })
                {
                    _interrupt = null;
                }
            }

            _providerId = request.ProviderId;
            request = await ResolveConversationAsync(request, hasNewPrompt: true, cancellationToken).ConfigureAwait(false);
            var (earlierUsers, earlierAssistants) = EarlierCounts(request);
            _conversationCount = request.Conversation.Count + earlierUsers + earlierAssistants;
            var newUserMessages = BindConversation(request);
            // Before the process starts: the tools the CLI lists when it connects are the ones of this request.
            var notify = SetExposedTools(request.Tools, ClaudeCodeLauncher.CommandsThroughCodeAlta(request.ProcessHost));
            bool showsOwnTurn, starts, hasOwnTurn;
            lock (_gate)
            {
                showsOwnTurn = _showsOwnTurn;
                starts = _ownTurnRunStarts;
                _ownTurnRunStarts = false;
                hasOwnTurn = _ownTurnsRead < _ownTurnsStarted;
            }

            if (starts)
            {
                // The run shows a turn the CLI started by itself. Its message says what started the turn: the CLI
                // has that in its own words, and is not sent it.
                newUserMessages = [];
                if (!hasOwnTurn || _eventReader is null)
                {
                    // Another run read the turn, or its process is gone: there is nothing to read.
                    ArmIdleTimer();
                    return CompleteRun(NothingLeftOfOwnTurn);
                }
            }

            // A run that shows a turn of the CLI reads the process that wrote it: another one would not have it. A
            // segment that sends nothing continues the turn the CLI runs: that process is not started again for a
            // permission mode, which would end the turn; the next turn starts it in the mode if it must.
            if (!showsOwnTurn)
            {
                await EnsureConnectionAsync(request, cancellationToken, mayRestartForMode: newUserMessages.Count > 0, CreateHeldAsk(onSessionUpdate)).ConfigureAwait(false);
                // The speed the session chose applies from the turn its prompt starts, not within one the CLI runs.
                if (newUserMessages.Count > 0 && _connection is { IsClosed: false } connection)
                {
                    await SwitchFastModeAsync(connection, request.FastMode, onSessionUpdate, cancellationToken).ConfigureAwait(false);
                }
            }

            // A replacement process already listed the new tools at startup.
            if (notify is not null && notify == _connection)
            {
                await AnnounceToolsAsync(notify).ConfigureAwait(false);
            }

            if (newUserMessages.Count > 0)
            {
                _pendingInstructionsUpdate = TakeInstructionsUpdate(request);
            }

            // What the CLI wrote by itself since the last run, when no run was started for it, is read with this
            // one, before the answer: the result of the CLI names the messages a turn answers.
            await SendUserMessagesAsync(newUserMessages, cancellationToken).ConfigureAwait(false);
            var response = await ReadSegmentAsync(request, onUpdate, onSessionUpdate, cancellationToken).ConfigureAwait(false);
            if (!response.RequiresProviderFollowUp && response.AssistantMessage.Parts.All(static part => part is not AgentMessagePart.ToolCall))
            {
                // A turn that ran with a temporary per-run override (such as a skill's model or effort) closes its
                // process once idle work is done — or restores the regular Remote Control launch key — so no lingering
                // process carries that override into a subsequent turn.
                if (_launchIsTemporary || request.IsTemporaryModelOverride)
                {
                    await RestoreOrCloseTemporaryConnectionAsync(CreateAppendSystemPrompt(request), cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    ArmIdleTimer();
                }
            }

            return response;
        }
        catch
        {
            // The turn is given up, by the user or by a failure: the CLI does not go on with it alone, and what it
            // wrote for it is not read as the answer of a later turn, nor as a turn made outside CodeAlta.
            await InterruptAsync().ConfigureAwait(false);
            FollowOwnWrites(request.WorkingDirectory);
            if (_launchIsTemporary || request.IsTemporaryModelOverride)
            {
                await RestoreOrCloseTemporaryConnectionAsync(CreateAppendSystemPrompt(request), CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                ArmIdleTimer();
            }
            throw;
        }
        finally
        {
            _turnGate.Release();
        }
    }

    /// <summary>
    /// Asks the CLI to compact the context it keeps for the session (its <c>/compact</c> command).
    /// </summary>
    public async Task<AgentCompactionOutcome> CompactAsync(AgentTurnRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancelIdleTimer();
            lock (_gate)
            {
                _interrupt = null;
            }

            _providerId = request.ProviderId;
            request = await ResolveConversationAsync(request, hasNewPrompt: false, cancellationToken).ConfigureAwait(false);
            _ = BindConversation(request, hasNewPrompt: false);
            if (_claudeSessionId is null || _pendingPreamble is not null)
            {
                return new AgentCompactionOutcome(true, "Claude Code holds no context for this session yet: nothing to compact.");
            }

            ResetRunState();
            await EnsureConnectionAsync(request, cancellationToken).ConfigureAwait(false);
            // The command of the CLI takes the instructions of its summary after it.
            await SendUserTextAsync(string.IsNullOrWhiteSpace(request.CompactionInstructions) ? "/compact" : "/compact " + request.CompactionInstructions.Trim(),
                cancellationToken).ConfigureAwait(false);
            return await ReadCompactionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await InterruptAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            // The lines of the compaction are written by the CLI of the session: the conversation goes on after them.
            FollowOwnWrites(request.WorkingDirectory);
            ArmIdleTimer();
            _turnGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelIdleTimer();
        _lifetime.Cancel();
        await CloseConnectionAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }

    // A session read again without its conversation (AgentEarlierConversation) keeps it unread while the CLI continues
    // the conversation it holds: the binding counts the messages not read as the state it was read with counted them.
    // Any other binding tells the CLI what was said, and reads them: the request is then given its whole conversation.
    private async Task<AgentTurnRequest> ResolveConversationAsync(AgentTurnRequest request, bool hasNewPrompt, CancellationToken cancellationToken)
    {
        if (request.EarlierConversation is not { } earlier ||
            (earlier.Messages is null && ContinuesWithoutEarlierConversation(request, hasNewPrompt)))
        {
            return request;
        }

        var conversation = await AgentEarlierConversation.GetWholeConversationAsync(request, cancellationToken).ConfigureAwait(false);
        return request with { Conversation = conversation, EarlierConversation = null };
    }

    // Whether BindConversation keeps the conversation the CLI holds for a request whose earlier messages were not read.
    private bool ContinuesWithoutEarlierConversation(AgentTurnRequest request, bool hasNewPrompt)
    {
        if (ClaudeCodeProviderState.Read(request.EarlierConversation!.State) is null)
        {
            return false;
        }

        var (users, assistants, trailing) = CountConversation(request, hasNewPrompt);
        if (_conversationBound)
        {
            return users >= _syncedUsers && assistants >= _syncedAssistants;
        }

        var persisted = ClaudeCodeProviderState.Read(request.State);
        return persisted is not null && persisted.Assistants == assistants && persisted.Users <= users - trailing && IsResumable(request.State, persisted);
    }

    // The messages a request has not read of its conversation, as the state of the session counted them when it was read.
    private static (int Users, int Assistants) EarlierCounts(AgentTurnRequest request)
        => request.EarlierConversation is { Messages: null } earlier && ClaudeCodeProviderState.Read(earlier.State) is { } resumed
            ? (resumed.Users, resumed.Assistants)
            : (0, 0);

    // The user and assistant messages of the conversation of a request from its start, and the user messages at its end.
    private static (int Users, int Assistants, int Trailing) CountConversation(AgentTurnRequest request, bool hasNewPrompt)
    {
        var conversation = request.Conversation;
        var (users, assistants) = EarlierCounts(request);
        foreach (var message in conversation)
        {
            if (message.Role is AgentConversationRole.User)
            {
                users++;
            }
            else if (message.Role is AgentConversationRole.Assistant)
            {
                assistants++;
            }
        }

        // The user messages at the end of the conversation are the ones of the turn that starts.
        var trailing = 0;
        if (hasNewPrompt)
        {
            for (var index = conversation.Count - 1; index >= 0 && conversation[index].Role is AgentConversationRole.User; index--)
            {
                trailing++;
            }
        }

        return (users, assistants, trailing);
    }

    // A fork of a whole conversation needs no entry to resume at. Any other point does: a state recorded before
    // entries were followed has none, and the conversation is then told to a new one as text.
    private static bool IsResumable(AgentSessionState state, ClaudeCodeProviderState? persisted)
        => state.ProviderBranch is not { } branch || persisted?.Leaf is not null || branch is { Kind: AgentProviderBranchKind.Fork, AtEnd: true };

    // Decides what the CLI already knows of the conversation and returns the user messages it has to be sent.
    private IReadOnlyList<AgentConversationMessage> BindConversation(AgentTurnRequest request, bool hasNewPrompt = true)
    {
        var conversation = request.Conversation;
        var (users, assistants, trailing) = CountConversation(request, hasNewPrompt);
        var startsNew = false;
        if (!_conversationBound || users < _syncedUsers || assistants < _syncedAssistants)
        {
            var persisted = ClaudeCodeProviderState.Read(request.State);
            var priorUsers = users - trailing;
            var bound = _conversationBound;
            _conversationBound = true;
            var branch = request.State.ProviderBranch;
            var resumable = IsResumable(request.State, persisted);
            if (!bound && persisted is not null && persisted.Assistants == assistants && persisted.Users <= priorUsers && resumable)
            {
                // The transcript of the CLI holds the conversation: it is resumed.
                _claudeSessionId = persisted.SessionId;
                _pendingPreamble = null;
                _instructions = null;
                _instructionsHash = persisted.Instructions;
                _instructionsNeverGiven = persisted.Imported && persisted.Instructions is null;
                _leaf = persisted.Leaf;
                _anchor = branch is null ? persisted.Anchor : null;
                _beforeAnswer = branch is null ? persisted.BeforeAnswer : null;
                _unwrittenAnswer = branch is null ? persisted.UnwrittenAnswer : null;
                _transcriptPosition = branch is null ? persisted.Position : null;
                _branchPending = branch is not null;
                _branchFork = branch?.Kind == AgentProviderBranchKind.Fork;
                _branchAt = branch is null ? null : persisted.Leaf;
                _branchSource = branch is null ? null : persisted.SessionId;
                // The CLI counts the cost of a conversation from its start, also of what a fork or a rewind leaves
                // out: the next turn is counted from what the conversation cost when it was last written.
                _costTotal = branch is null ? persisted.Cost : ClaudeCodeProviderState.ReadCost(branch.CurrentProviderState) ?? persisted.Cost;
            }
            else
            {
                // A new session, or one whose history another provider wrote or rewrote: the CLI starts a new
                // conversation and is told what was said before.
                _claudeSessionId = null;
                _leaf = null;
                _anchor = null;
                _beforeAnswer = null;
                _unwrittenAnswer = null;
                _transcriptPosition = null;
                _branchPending = false;
                startsNew = true;
                _pendingPreamble = priorUsers > 0 || assistants > 0
                    ? ClaudeCodePrompts.CreateHistoryPreamble([.. conversation.Take(conversation.Count - trailing)])
                    : null;
                if (bound)
                {
                    _launchKey = null;
            _launchIsTemporary = false;
                }
            }

            _syncedUsers = priorUsers;
            _syncedAssistants = assistants;
        }

        var missing = users - _syncedUsers;
        _syncedUsers = users;
        _syncedAssistants = assistants;
        if (missing <= 0)
        {
            return [];
        }

        var newMessages = new List<AgentConversationMessage>(missing);
        for (var index = conversation.Count - 1; index >= 0 && newMessages.Count < missing; index--)
        {
            if (conversation[index].Role is AgentConversationRole.User)
            {
                newMessages.Add(conversation[index]);
            }
        }

        newMessages.Reverse();
        if (startsNew && newMessages.Count > 1)
        {
            // Prompts another provider left unanswered (a run that failed before it answered, then the prompt that
            // follows it) are one request: sent apart, the CLI would answer the first, then the next as if it came
            // after that answer.
            return [new AgentConversationMessage(AgentConversationRole.User, [.. newMessages.SelectMany(static message => message.Parts)])];
        }

        return newMessages;
    }

    // Without a run to ask (a compaction, Remote Control), a conversation another process holds is not resumed.
    private Task EnsureConnectionAsync(AgentTurnRequest request, CancellationToken cancellationToken)
        => EnsureConnectionAsync(request, cancellationToken, mayRestartForMode: true, HeldConversationAsk.Nobody);

    private ClaudeCodeLaunchKey CreateLaunchKey(AgentTurnRequest request)
        => new(
            string.IsNullOrWhiteSpace(request.WorkingDirectory) ? null : request.WorkingDirectory,
            ClaudeCodeLauncher.ToModelOption(request.ModelId),
            ClaudeCodeLauncher.ToEffort(request),
            request.Environment is { IsEmpty: false } environment ? environment : null,
            request.DisabledTools?.Contains(ShellCommandTool) == true,
            ClaudeCodeLaunchKey.WebToolsOf(request.DisabledTools),
            // A process started in another sandbox, or out of one, is another process: it resumes the conversation.
            request.ProcessHost?.Key,
            // Without a size the CLI runs the model as it does by default.
            request.ContextSize,
            _options.DisableClaudeMds,
            DisableAutoMemory: request.DisableNativeMemory);

    private async Task EnsureConnectionAsync(AgentTurnRequest request, CancellationToken cancellationToken, bool mayRestartForMode, HeldConversationAsk held)
    {
        var key = CreateLaunchKey(request);
        var permissionMode = ClaudeCodeLauncher.PermissionMode(NormalizePermissionMode(request.PermissionMode) ?? NormalizePermissionMode(_options.PermissionMode), key.WithoutShell);
        lock (_gate)
        {
            _permissionMode = permissionMode;
            _writeGuard = key.WithoutShell ? request.WriteGuard : null;
            _commandGuard = request.CommandGuard;
            _disabledTools = request.DisabledTools;
            _disabledToolPatterns = request.DisabledToolPatterns;
            _toolInterceptor = request.ToolInterceptor;
            _processHost = request.ProcessHost;
        }

        if (_connection is { IsClosed: false } connection && key == _launchKey &&
            (await SwitchPermissionModeAsync(connection, permissionMode, cancellationToken).ConfigureAwait(false) || !mayRestartForMode) &&
            // Only a turn that sends a prompt to a CLI that waits for one asks: not a segment of a turn the CLI runs.
            !(mayRestartForMode && !IsCliBusy && await ResolveHeldWhileRunningAsync(held, key.WorkingDirectory, cancellationToken).ConfigureAwait(false)))
        {
            return;
        }

        // Another process is started when what it starts with changed, or when the running one could not be
        // switched to the mode: one started in it resumes the conversation.
        if (request.IsTemporaryModelOverride && _launchKey is { } previousKey && !_launchIsTemporary)
        {
            _restoreLaunchKey = previousKey;
            _restoreAppendSystemPrompt = _instructions ?? CreateAppendSystemPrompt(request);
        }
        else if (!request.IsTemporaryModelOverride)
        {
            _restoreLaunchKey = null;
            _restoreAppendSystemPrompt = null;
        }

        await CloseConnectionAsync().ConfigureAwait(false);

        var resolution = _options.ResolveExecutable();
        if (resolution.Path is null)
        {
            // Its type tells the window to propose the download of the CLI where the error shows.
            throw new ClaudeCodeNotFoundException(resolution.Error ?? "Claude Code was not found.");
        }

        // Started here, the CLI would use an API key of the environment without asking: nothing starts until the
        // user said whether to use it.
        var apiKey = ClaudeCodeApiKey.Decide(_options);
        if (apiKey == ClaudeCodeApiKeyDecision.Undecided)
        {
            throw new InvalidOperationException(ClaudeCodeApiKey.UndecidedMessage);
        }

        _withoutApiKey = apiKey == ClaudeCodeApiKeyDecision.Ignore;

        // Claude Code keeps the system prompt a conversation started with: what is appended here is read by a
        // new conversation only. A conversation that is resumed is told what changed with its next prompt.
        var appendSystemPrompt = CreateAppendSystemPrompt(request);
        if ((_branchPending ? _branchSource : _claudeSessionId) is { } resumeSessionId)
        {
            // A transcript that is gone (another folder, another machine, a cleaned profile) is not resumed: the
            // conversation starts again in the CLI at once, with what CodeAlta recorded of it as context.
            if (LocateTranscript(key.WorkingDirectory, resumeSessionId) != ClaudeCodeTranscriptPresence.Missing)
            {
                // Another Claude process (VS Code, a terminal) may hold the conversation: the user says what to do. A
                // fork writes a new conversation, which no other process holds.
                var waiting = !(_branchPending && _branchFork)
                    && await ResolveHeldConversationAsync(resumeSessionId, held, cancellationToken).ConfigureAwait(false);
                if (waiting)
                {
                    RefuseTurnsMadeWhileWaiting(key.WorkingDirectory, resumeSessionId);
                }

                var refusals = new BackgroundRefusals();
                while (true)
                {
                    try
                    {
                        await StartConnectionAsync(resolution.Path, key, newSessionId: null, resumeSessionId, appendSystemPrompt, request.IsTemporaryModelOverride, cancellationToken).ConfigureAwait(false);
                        await ShowRefusalsEndedAsync(held, refusals, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException && !cancellationToken.IsCancellationRequested)
                    {
                        var failed = _connection;
                        var detail = failed?.DescribeExit() ?? ex.Message;
                        // Closed first: what the process wrote before it exited is read to the end.
                        await CloseConnectionAsync().ConfigureAwait(false);
                        if (failed is not null && IsHeldByBackground(failed))
                        {
                            // A background session of Claude Code runs the conversation: it is not a missing one. The
                            // user can wait for it to end or continue a copy; the start is then tried again. A copy that
                            // is refused all the same is not asked about again.
                            var ask = _branchPending && _branchFork ? HeldConversationAsk.Nobody : held;
                            waiting = await ResolveBackgroundRefusalAsync(resumeSessionId, ask, waiting, refusals, detail, ex, cancellationToken).ConfigureAwait(false);
                            if (waiting && !(_branchPending && _branchFork))
                            {
                                RefuseTurnsMadeWhileWaiting(key.WorkingDirectory, resumeSessionId);
                            }

                            continue;
                        }

                        if (ex is TimeoutException)
                        {
                            // A CLI that is slow to start has the transcript all the same: the conversation is kept for the
                            // next try, not started again in the CLI with only its text.
                            ForgetBinding();
                            throw new InvalidOperationException(
                                $"Claude Code did not start in time to resume the conversation {resumeSessionId}. The conversation is kept: send the message again to retry. {ex.Message}", ex);
                        }

                        // The CLI could not open the transcript that was found, or does not resume it at the entry it was
                        // given: the conversation starts again, as for a transcript that is gone. A background session
                        // that refused it before no longer does: the run no longer waits.
                        await ShowRefusalsEndedAsync(held, refusals, cancellationToken).ConfigureAwait(false);
                        break;
                    }
                }
            }

            _claudeSessionId = null;
            _leaf = null;
            _anchor = null;
            _beforeAnswer = null;
            _unwrittenAnswer = null;
            _transcriptPosition = null;
            _branchPending = false;
            var conversation = await AgentEarlierConversation.GetWholeConversationAsync(request, cancellationToken).ConfigureAwait(false);
            _pendingPreamble = ClaudeCodePrompts.CreateHistoryPreamble(WithoutTrailingUsers(conversation));
        }

        var newSessionId = Guid.NewGuid().ToString();
        try
        {
            await StartConnectionAsync(resolution.Path, key, newSessionId, resumeSessionId: null, appendSystemPrompt, request.IsTemporaryModelOverride, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            var detail = _connection?.DescribeExit() ?? ex.Message;
            await CloseConnectionAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Claude Code could not be started. {detail}", ex);
        }

        _claudeSessionId = newSessionId;
        _leaf = null;
        _anchor = null;
        _beforeAnswer = null;
        _unwrittenAnswer = null;
        _transcriptPosition = null;
        _instructions = appendSystemPrompt;
        _instructionsHash = ClaudeCodePrompts.HashInstructions(appendSystemPrompt);
        _instructionsNeverGiven = false;
        _costTotal = 0;
    }

    // Whether the CLI started in the working directory finds the transcript of the conversation: one started without a
    // working directory runs in the one of this process.
    private ClaudeCodeTranscriptPresence LocateTranscript(string? workingDirectory, string cliSessionId)
    {
        var directory = workingDirectory ?? Environment.CurrentDirectory;
        return _options.LocateTranscript is { } locate
            ? locate(directory, cliSessionId)
            : ClaudeCodeTranscriptRelocation.LocateTranscript(_options.ResolveConfigRoot(), directory, cliSessionId);
    }

    // The CLI refused to resume a conversation a background session of Claude Code runs: it names the reason in the
    // result it writes before it exits, and an older CLI only in its error output.
    private static bool IsHeldByBackground(ClaudeCodeConnection connection)
        => string.Equals(connection.StartupFailureReason, BackgroundHoldReason, StringComparison.Ordinal) ||
           connection.DescribeExit().Contains("is running in the background", StringComparison.Ordinal);

    // The next turn binds the conversation again from the state the session recorded, which still names the conversation
    // of the CLI: the messages of the turn that failed are sent again with it.
    private void ForgetBinding()
    {
        _conversationBound = false;
        _pendingPreamble = null;
    }

    // Why a script may not call a tool now. The mode is read at each call: a mode chosen since applies to a script that
    // runs. The shell of CodeAlta is offered to the CLI only where its commands run with it.
    internal string? RefuseInScript(string toolName)
    {
        lock (_gate)
        {
            return ClaudeCodePrompts.ScriptRefusal(_permissionMode, toolName, _exposedTools.ContainsKey(ShellCommandTool));
        }
    }

    // Puts the running CLI in a new permission mode now, during a turn or between turns (a turn it starts by itself
    // then follows it), without starting it again: that would end a turn. A CLI that refuses keeps its mode until the
    // next turn of the user, which starts it again in the new one if it must; meanwhile CodeAlta answers what it asks
    // by the new mode.
    internal async Task<bool> SetRunningPermissionModeAsync(string? permissionMode, CancellationToken cancellationToken)
    {
        string? mode;
        lock (_gate)
        {
            mode = ClaudeCodeLauncher.PermissionMode(NormalizePermissionMode(permissionMode) ?? NormalizePermissionMode(_options.PermissionMode), _launchKey?.WithoutShell == true);
            _permissionMode = mode;
        }

        return _connection is { IsClosed: false } connection
            && await SwitchPermissionModeAsync(connection, mode, cancellationToken).ConfigureAwait(false);
    }

    // Puts the running CLI in the permission mode of the turn, null being the one of the user's settings. Returns
    // false when it cannot be: the CLI is then started again in that mode.
    private async Task<bool> SwitchPermissionModeAsync(ClaudeCodeConnection connection, string? permissionMode, CancellationToken cancellationToken)
    {
        string? current;
        string? target;
        bool unknown;
        bool remote;
        lock (_gate)
        {
            current = _cliPermissionMode;
            target = permissionMode ?? _settingsPermissionMode;
            unknown = _cliPermissionModeUnknown;
            remote = _remoteControlWanted;
        }

        if (target is null)
        {
            // The mode of the user's settings is not known: only a process started without a mode and never
            // switched is in it.
            return current is null && !unknown;
        }

        // While Remote Control is on, the mode can be changed from claude.ai without this side being told: it is
        // asked for again before each turn.
        if (!unknown && !remote && string.Equals(current, target, StringComparison.Ordinal))
        {
            return true;
        }

        lock (_gate)
        {
            _cliPermissionModeUnknown = true;
        }

        try
        {
            var response = await connection.RequestAsync(
                    "set_permission_mode",
                    writer => writer.WriteString("mode", target),
                    _options.ControlTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            lock (_gate)
            {
                _cliPermissionMode = ClaudeCodeJson.GetString(response, "mode") ?? target;
                _cliPermissionModeUnknown = false;
            }

            return true;
        }
        catch (Exception ex) when (ex is ClaudeCodeControlException or TimeoutException or IOException)
        {
            // An older CLI does not know the request, and one that was not started in `bypassPermissions` refuses
            // to be put in it.
            return false;
        }
    }

    // Puts the running CLI in the fast mode the session chose, from its next turn, without starting it again: the flag
    // settings of a process are its own, never saved as the user's, and they are the opt-in a CLI driven by an SDK waits
    // for (sdk_opt_in_required). A session that chose none leaves the CLI as it started. A CLI that refuses runs at its
    // own speed, and the turn says so.
    private async Task SwitchFastModeAsync(ClaudeCodeConnection connection, bool? fastMode, Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate, CancellationToken cancellationToken)
    {
        bool? current;
        lock (_gate)
        {
            current = _cliFastMode;
        }

        if (fastMode is not { } wanted || current == wanted)
        {
            return;
        }

        try
        {
            await connection.RequestAsync(
                    "apply_flag_settings",
                    writer =>
                    {
                        writer.WriteStartObject("settings");
                        writer.WriteBoolean("fastMode", wanted);
                        writer.WriteEndObject();
                    },
                    _options.ControlTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            lock (_gate)
            {
                _cliFastMode = wanted;
            }
        }
        catch (Exception ex) when (ex is ClaudeCodeControlException or TimeoutException or IOException)
        {
            await onSessionUpdate(
                    new AgentTurnSessionUpdate
                    {
                        Kind = AgentSessionUpdateKind.Warning,
                        Message = $"Claude Code did not turn fast mode {(wanted ? "on" : "off")}: this turn runs at the speed of its settings. {ex.Message}",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // The built-in shell tool of CodeAlta, whose counterparts the CLI is started without when the session turns it off.
    private const string ShellCommandTool = "shell_command";
    private const string ExecTool = "exec";

    private static string? NormalizePermissionMode(string? permissionMode)
        => string.IsNullOrWhiteSpace(permissionMode) ? null : permissionMode.Trim();

    private string CreateAppendSystemPrompt(AgentTurnRequest request)
    {
        bool hasGateway;
        bool hasExec;
        lock (_gate)
        {
            hasGateway = _exposedTools.ContainsKey(ClaudeCodePrompts.GatewayTool);
            hasExec = _exposedTools.ContainsKey(ExecTool);
        }

        // The mode of this turn: a mode chosen since changes the instructions, and the conversation is told at its next prompt.
        var hasShell = request.DisabledTools?.Contains(ShellCommandTool) != true;
        var mode = ClaudeCodeLauncher.PermissionMode(NormalizePermissionMode(request.PermissionMode) ?? NormalizePermissionMode(_options.PermissionMode), !hasShell);
        return ClaudeCodePrompts.CreateAppendSystemPrompt(AgentInstructionText.DeveloperAndSession(request), hasGateway, hasShell,
            ClaudeCodeLauncher.CommandsThroughCodeAlta(request.ProcessHost), hasExec && ClaudeCodePrompts.CliDecidesInMode(mode), _options.NativeSubagents);
    }

    // Returns what the conversation has to be told of its instructions before the prompt that starts, if anything:
    // the parts that changed since it was given them, or all of them when what it was given is not known.
    private string? TakeInstructionsUpdate(AgentTurnRequest request)
    {
        var current = CreateAppendSystemPrompt(request);
        var hash = ClaudeCodePrompts.HashInstructions(current);
        if (string.Equals(hash, _instructionsHash, StringComparison.Ordinal))
        {
            _instructions = current;
            return null;
        }

        var update = _instructionsNeverGiven && _instructions is null
            ? ClaudeCodePrompts.CreateInstructionsForImportedConversation(current)
            : ClaudeCodePrompts.CreateInstructionsUpdate(_instructions, current);
        _instructions = current;
        _instructionsHash = hash;
        _instructionsNeverGiven = false;
        return update;
    }

    private async Task StartConnectionAsync(
        string executable,
        ClaudeCodeLaunchKey key,
        string? newSessionId,
        string? resumeSessionId,
        string appendSystemPrompt,
        bool isTemporaryOverride,
        CancellationToken cancellationToken)
    {
        // A CLI that predates an option refuses to start with it, and names the first one it does not know: the
        // session is started again without that one, until the CLI starts or refuses something else.
        while (true)
        {
            try
            {
                await StartConnectionCoreAsync(executable, key, newSessionId, resumeSessionId, appendSystemPrompt, isTemporaryOverride, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A process given up before it was ready is not kept: the next start would take it as one that is,
                // with a conversation it was never told it has.
                await CloseConnectionAsync().ConfigureAwait(false);
                throw;
            }
            catch (IOException) when (_showReasoning && Refused(ReasoningDisplayOption))
            {
                // The session runs without the summaries of the thinking.
                _showReasoning = false;
            }

            await CloseConnectionAsync().ConfigureAwait(false);
        }

        bool Refused(string option) => _connection?.DescribeExit().Contains(option, StringComparison.Ordinal) == true;
    }

    private async Task StartConnectionCoreAsync(
        string executable,
        ClaudeCodeLaunchKey key,
        string? newSessionId,
        string? resumeSessionId,
        string appendSystemPrompt,
        bool isTemporaryOverride,
        CancellationToken cancellationToken)
    {
        bool hasGateway;
        string? permissionMode;
        IAgentProcessHost? processHost;
        lock (_gate)
        {
            hasGateway = _exposedTools.ContainsKey(ClaudeCodePrompts.GatewayTool);
            permissionMode = _permissionMode;
            processHost = _processHost;
        }

        var branches = _branchPending && resumeSessionId is not null;
        var launch = ClaudeCodeLauncher.Create(executable, _options, key, newSessionId, resumeSessionId, withTools: true, _showReasoning, delegatesToSessions: hasGateway, withoutApiKey: _withoutApiKey, permissionMode: permissionMode,
            forkSession: branches && _branchFork, resumeAt: branches ? _branchAt : null);
        var channel = Channel.CreateUnbounded<TurnEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var generation = Interlocked.Increment(ref _generation);
        var transport = processHost is null
            ? _transportFactory.Start(launch)
            : await ClaudeCodeHostedTransport.StartAsync(processHost, ClaudeCodeLauncher.ForHost(launch, executable, _options, _withoutApiKey), cancellationToken).ConfigureAwait(false);
        var connection = new ClaudeCodeConnection(transport, new ConnectionHandler(this, generation, channel.Writer));
        // The entry this process writes in the registry of live sessions is CodeAlta's own, until it is closed.
        var ownProcess = _ownProcesses.Track(transport.ProcessId);
        lock (_gate)
        {
            _ownProcess = ownProcess;
            _connection = connection;
            _eventWriter = channel.Writer;
            _eventReader = channel.Reader;
            _launchKey = key;
            _launchIsTemporary = isTemporaryOverride;
            _mcpInitialized = false;
            _toolCalls.Clear();
            _toolCallOrder.Clear();
            _approvedByHooks.Clear();
            _approvalRuns++;
            _stateEventsSeen = false;
            _cliRunning = false;
            _turnActive = false;
            _pendingResultIdles = 0;
            _cliPermissionMode = permissionMode;
            _cliPermissionModeUnknown = false;
            _cliFastMode = null;
        }

        ForgetBackgroundTasks();
        ForgetOwnTurns();
        ResetRunState();
        connection.Start();
        var initialized = await connection.RequestAsync(
                "initialize",
                writer =>
                {
                    // The CLI tells this side before it runs a tool, any of them: the session shows each call from
                    // when it starts, also those the CLI runs at the same time. It waits for this side before it
                    // edits a file, so that the file is read before the edit and the session shows the change:
                    // that can be for as long as the model writes the message of the call.
                    writer.WriteStartObject("hooks");
                    writer.WriteStartArray("PreToolUse");
                    writer.WriteStartObject();
                    writer.WriteStartArray("hookCallbackIds");
                    writer.WriteStringValue(PreToolHookId);
                    writer.WriteEndArray();
                    writer.WriteNumber("timeout", PreToolHookTimeoutSeconds);
                    writer.WriteEndObject();
                    // The plan mode of Claude Code ends with an approval of the user that CodeAlta has no way to
                    // ask for. CodeAlta has a plan mode of its own, which the user sees: that one is used.
                    writer.WriteStartObject();
                    writer.WriteString("matcher", PlanModeHookMatcher);
                    writer.WriteStartArray("hookCallbackIds");
                    writer.WriteStringValue(PlanModeHookId);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    // A shell command the host refuses (a commit while the user reviews the changes first) is refused
                    // before the CLI asks for any permission, in every mode.
                    writer.WriteStartObject();
                    writer.WriteString("matcher", CommandHookMatcher);
                    writer.WriteStartArray("hookCallbackIds");
                    writer.WriteStringValue(CommandHookId);
                    writer.WriteEndArray();
                    writer.WriteNumber("timeout", PreToolHookTimeoutSeconds);
                    writer.WriteEndObject();
                    // Check each tool the CLI runs itself against the session's policy, then ask its tool hooks.
                    writer.WriteStartObject();
                    writer.WriteStartArray("hookCallbackIds");
                    writer.WriteStringValue(ToolHookId);
                    writer.WriteEndArray();
                    writer.WriteNumber("timeout", PreToolHookTimeoutSeconds);
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    writer.WriteStartArray("sdkMcpServers");
                    writer.WriteStringValue(ClaudeCodeLauncher.McpServerName);
                    writer.WriteEndArray();
                    writer.WriteString("appendSystemPrompt", appendSystemPrompt);
                },
                _options.StartupTimeout,
                cancellationToken)
            .ConfigureAwait(false);

        ReadRemoteControlAvailability(initialized);

        // The fast mode the process starts in, off until the session opts in; an older CLI does not say it.
        if (ClaudeCodeJson.GetString(initialized, "fast_mode_state") is not null)
        {
            lock (_gate)
            {
                _cliFastMode = ClaudeCodeModelCatalog.IsFastModeOn(initialized);
            }
        }

        // The CLI says which mode it is in: a process started without one is in the mode of the user's settings.
        if (ClaudeCodeJson.GetString(initialized, "current_permission_mode") is { Length: > 0 } reported)
        {
            lock (_gate)
            {
                _cliPermissionMode = reported;
                if (permissionMode is null)
                {
                    _settingsPermissionMode = reported;
                }
            }
        }

        try
        {
            var usage = await connection.RequestAsync("get_context_usage", null, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            if ((ClaudeCodeJson.GetInt64(usage, "rawMaxTokens") ?? ClaudeCodeJson.GetInt64(usage, "maxTokens")) is > 0 and var contextWindow)
            {
                _contextWindow = contextWindow;
            }
        }
        catch (Exception ex) when (ex is ClaudeCodeControlException or TimeoutException)
        {
            // An older CLI does not answer this request: the window is learnt from the first result.
        }

        // A process that starts while Remote Control is on is connected, with the link the session had — except for a
        // temporary per-run override (such as an activated skill), which never bridges Remote Control so no remote
        // prompt can arrive on the temporary model. The regular launch key reconnects Remote Control once restored.
        if (!isTemporaryOverride)
        {
            await ResumeRemoteControlAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CloseConnectionAsync()
    {
        ClaudeCodeConnection? connection;
        IDisposable? ownProcess;
        lock (_gate)
        {
            connection = _connection;
            ownProcess = _ownProcess;
            _connection = null;
            _ownProcess = null;
            _eventWriter = null;
            _eventReader = null;
            _launchKey = null;
            _launchIsTemporary = false;
            _cliPermissionMode = null;
            _cliPermissionModeUnknown = false;
            _cliFastMode = null;
        }

        // What a process that is being replaced still writes is not listened to.
        Interlocked.Increment(ref _generation);

        ForgetOwnTurns();
        ForgetBackgroundTasks();
        FailOutstandingToolCalls("Claude Code stopped before the tool call completed.");
        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            NoteRemoteControlProcessEnded();
        }

        // Once the process exited: an entry it left behind is not taken for another holder meanwhile.
        ownProcess?.Dispose();
    }

    private async Task RestoreOrCloseTemporaryConnectionAsync(string? appendSystemPrompt, CancellationToken cancellationToken)
    {
        if (HasActiveBackgroundWork)
        {
            ArmIdleTimer();
            return;
        }

        // Always close the temporary process first, then inspect Remote Control state under _gate so an enable request
        // arriving during teardown is never missed by a pre-close snapshot.
        await CloseConnectionAsync().ConfigureAwait(false);

        var keepRemoteControl = false;
        ClaudeCodeLaunchKey? restoreKey;
        string? restorePrompt;
        lock (_gate)
        {
            keepRemoteControl = _remoteControlWanted && _remoteControl.Status != AgentRemoteControlStatus.Failed;
            restoreKey = _restoreLaunchKey;
            restorePrompt = _restoreAppendSystemPrompt;
        }

        if (keepRemoteControl && restoreKey is not null && _claudeSessionId is { } resumeSessionId &&
            _options.ResolveExecutable().Path is { } executable)
        {
            try
            {
                var prompt = appendSystemPrompt ?? restorePrompt ?? string.Empty;
                await StartConnectionAsync(executable, restoreKey, newSessionId: null, resumeSessionId, prompt, isTemporaryOverride: false, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    _restoreLaunchKey = null;
                    _restoreAppendSystemPrompt = null;
                    _deferredRemoteControlRequest = null;
                }
                ArmIdleTimer();
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
            {
                await CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task SendUserMessagesAsync(IReadOnlyList<AgentConversationMessage> messages, CancellationToken cancellationToken)
    {
        foreach (var message in messages)
        {
            var preamble = (_pendingInstructionsUpdate, _pendingPreamble) switch
            {
                ({ } update, { } history) => update + "\n\n" + history,
                var (update, history) => update ?? history,
            };
            _pendingInstructionsUpdate = null;
            _pendingPreamble = null;
            await SendUserAsync(writer => ClaudeCodePrompts.WriteUserContent(writer, message, preamble), cancellationToken).ConfigureAwait(false);
        }
    }

    private Task SendUserTextAsync(string text, CancellationToken cancellationToken)
        => SendUserAsync(
            writer => ClaudeCodePrompts.WriteUserContent(writer, new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text(text)]), null),
            cancellationToken);

    private async Task SendUserAsync(Action<Utf8JsonWriter> writeContent, CancellationToken cancellationToken)
    {
        var connection = _connection ?? throw new InvalidOperationException("Claude Code is not running.");
        var uuid = Guid.NewGuid().ToString();
        lock (_gate)
        {
            _outstandingUserMessages.Add(uuid);
            _unansweredUserMessages.Add(uuid);
            _turnActive = true;
            _cliRunning = true;
            _turnAnchor = _outstandingUserMessages.Count == 1 ? uuid : null;
        }

        // From here the CLI may write the message in the transcript.
        _ownWritesPending = true;
        try
        {
            await connection.SendAsync(writer =>
            {
                writer.WriteString("type", "user");
                writer.WriteString("uuid", uuid);
                writer.WriteString("session_id", _claudeSessionId ?? string.Empty);
                writer.WriteNull("parent_tool_use_id");
                writer.WriteStartObject("message");
                writer.WriteString("role", "user");
                writeContent(writer);
                writer.WriteEndObject();
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(connection.DescribeExit(), ex);
        }
    }

    /// <summary>
    /// Returns the provider state that follows what the CLI of the session wrote outside an answer (a turn stopped or
    /// failed after its prompt was sent, a compaction), once: null when no such state is to be recorded.
    /// </summary>
    internal JsonElement? TakeUnrecordedState()
    {
        if (!_stateUnrecorded || _claudeSessionId is not { } cliSessionId)
        {
            return null;
        }

        _stateUnrecorded = false;
        return CurrentProviderState(cliSessionId).ToJson();
    }

    // The provider state of the conversation as the session holds it now.
    private ClaudeCodeProviderState CurrentProviderState(string cliSessionId)
    {
        _transcriptPosition = _positions.Choose(cliSessionId, _transcriptPosition, _leaf);
        return new ClaudeCodeProviderState(cliSessionId, _syncedUsers, _syncedAssistants, _instructionsHash, _costTotal, _leaf, _transcriptPosition, _anchor,
            _instructionsNeverGiven, _beforeAnswer, _unwrittenAnswer);
    }

    // After a turn that ended without an answer, or a compaction: what the CLI of the session wrote after the recorded
    // leaf is its own (the prompt of the turn and what it answered before it stopped, the lines of the compaction), and
    // no answer records it. The leaf moves past it, so that it is not read later as turns made outside CodeAlta. This
    // runs while the turn gate is held, right after the CLI wrote those lines: only the leading turns written by a CLI
    // like the one CodeAlta starts are taken, and nothing moves when the transcript cannot be followed.
    private void FollowOwnWrites(string? workingDirectory)
    {
        if (!_ownWritesPending)
        {
            return;
        }

        _ownWritesPending = false;
        if (_claudeSessionId is not { } cliSessionId || _branchPending || _leaf is null)
        {
            return;
        }

        AgentExternalTurns read;
        try
        {
            read = ClaudeCodeExternalTurns.Read(
                _options.ResolveConfigRoot(),
                CurrentProviderState(cliSessionId),
                string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
                _positions,
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return;
        }

        if (read is not { Status: AgentExternalTurnsStatus.Read, ProviderStateAfter: { } after })
        {
            return;
        }

        var own = 0;
        while (own < read.Turns.Count && read.Turns[own].Entrypoint is null or OwnEntrypoint)
        {
            own++;
        }

        // Nothing is written in the journal for these lines: the counts stay those of the session.
        if ((own == 0 && read.Turns.Count > 0) || ClaudeCodeProviderState.Read(after(own, 0, 0)) is not { } followed)
        {
            return;
        }

        _leaf = followed.Leaf;
        _anchor = followed.Anchor;
        _beforeAnswer = followed.BeforeAnswer;
        _unwrittenAnswer = followed.UnwrittenAnswer;
        _transcriptPosition = followed.Position;
        _costTotal = followed.Cost;
        _stateUnrecorded = true;
    }

    /// <summary>
    /// Stops the turn the CLI is running: it is asked to interrupt, and the process is stopped when it does not.
    /// The conversation stays resumable either way.
    /// </summary>
    public Task InterruptAsync()
    {
        lock (_gate)
        {
            return _interrupt ??= InterruptCoreAsync();
        }
    }

    private async Task InterruptCoreAsync()
    {
        // Let the caller observe its own cancellation first.
        await Task.Yield();
        ClaudeCodeConnection? connection;
        ChannelReader<TurnEvent>? reader;
        lock (_gate)
        {
            connection = _connection;
            reader = _eventReader;
        }

        ReleaseAllHookGates();
        FailOutstandingToolCalls("The tool call was interrupted.");
        CancelPermissionPrompts();
        if (connection is null || reader is null || connection.IsClosed)
        {
            ForgetOwnTurns();
            return;
        }

        var stopped = !IsCliBusy;
        if (!stopped)
        {
            try
            {
                using var timeout = new CancellationTokenSource(_options.InterruptTimeout);
                // The messages sent while the turn ran are withdrawn with it.
                await connection.RequestAsync(
                        "interrupt",
                        static writer => writer.WriteBoolean("cancel_queued", true),
                        _options.InterruptTimeout,
                        timeout.Token)
                    .ConfigureAwait(false);
                while (IsCliBusy && !connection.IsClosed)
                {
                    await Task.Delay(20, timeout.Token).ConfigureAwait(false);
                }

                stopped = !connection.IsClosed;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or ClaudeCodeControlException)
            {
            }
        }

        if (!stopped || connection.IsClosed)
        {
            // The conversation is resumed by the next turn from the transcript of the CLI.
            await CloseConnectionAsync().ConfigureAwait(false);
        }
        else
        {
            // What the CLI wrote for the interrupted turn is not part of a later answer. The result that ended the turn
            // is among it: the reader of the connection hands it over before this can look.
            lock (_handOver)
            {
                while (reader.TryRead(out _))
                {
                }
            }

            ForgetOwnTurns();
        }

        ResetRunState();
        ArmIdleTimer();
    }

    private void ArmIdleTimer()
    {
        if (_options.IdleTimeout <= TimeSpan.Zero || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var idle = new CancellationTokenSource();
        Cancel(Interlocked.Exchange(ref _idle, idle));
        _ = CloseWhenIdleAsync(idle);
    }

    private void CancelIdleTimer()
        => Cancel(Interlocked.Exchange(ref _idle, null));

    private static void Cancel(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The timer ended and released its source at the same moment.
        }
    }

    // The process of an idle session is closed: the next turn resumes the conversation from the CLI's transcript.
    // A process that still works by itself is kept: closing it would end its background commands, and the turn
    // their end starts.
    private async Task CloseWhenIdleAsync(CancellationTokenSource idle)
    {
        try
        {
            // When a temporary override process was kept alive only for background work, re-check promptly so
            // Remote Control or the next native turn returns to the regular model as soon as background work ends.
            var delay = _launchIsTemporary && _options.IdleTimeout > TimeSpan.FromSeconds(5)
                ? TimeSpan.FromSeconds(5)
                : _options.IdleTimeout;
            await Task.Delay(delay, idle.Token).ConfigureAwait(false);
            if (!await _turnGate.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }

            var waitsAgain = false;
            try
            {
                if (!idle.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    if (_launchIsTemporary)
                    {
                        if (HasActiveBackgroundWork)
                        {
                            waitsAgain = true;
                        }
                        else
                        {
                            await RestoreOrCloseTemporaryConnectionAsync(_restoreAppendSystemPrompt, idle.Token).ConfigureAwait(false);
                            waitsAgain = WorksByItself;
                        }
                    }
                    else
                    {
                        waitsAgain = WorksByItself;
                        if (!waitsAgain)
                        {
                            await CloseConnectionAsync().ConfigureAwait(false);
                        }
                    }
                }
            }
            finally
            {
                _turnGate.Release();
            }

            if (waitsAgain && !idle.IsCancellationRequested)
            {
                ArmIdleTimer();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            // The source is forgotten before it is released: a later turn does not cancel a released source.
            Interlocked.CompareExchange(ref _idle, null, idle);
            idle.Dispose();
        }
    }

    // Returns the connection that listed different tools and needs to be told to list them again.
    private ClaudeCodeConnection? SetExposedTools(IReadOnlyList<AgentToolDefinition> tools, bool commandsThroughCodeAlta = false)
    {
        var exposed = new Dictionary<string, AgentToolDefinition>(StringComparer.Ordinal);
        foreach (var (name, definition) in AgentToolBridge.CreateDefinitionMap(tools))
        {
            // Claude Code searches the deferred tools itself, with its native ToolSearch.
            if (definition.Spec.SearchesDeferredTools || definition.Spec.Exposure == AgentToolExposure.Scripts)
            {
                continue;
            }

            // The commands of a CLI whose own shell cannot run where it is run with the shell of CodeAlta.
            if (ClaudeCodePrompts.ReplacedTools.Contains(name) && !(commandsThroughCodeAlta && name == ShellCommandTool))
            {
                continue;
            }

            exposed[name] = definition;
        }

        var signature = SerializeExposedTools(exposed);
        lock (_gate)
        {
            var changed = _mcpInitialized && !_exposedToolsSignature.Span.SequenceEqual(signature.Span);
            _exposedTools = exposed;
            _exposedToolsSignature = signature;
            return changed ? _connection : null;
        }
    }

    // A tool was registered during the run (the UI tools, an MCP server of CodeAlta): the CLI lists again.
    private async Task AnnounceToolsAsync(ClaudeCodeConnection connection)
    {
        try
        {
            await connection.RequestAsync(
                    "mcp_message",
                    writer =>
                    {
                        writer.WriteString("server_name", ClaudeCodeLauncher.McpServerName);
                        writer.WriteStartObject("message");
                        writer.WriteString("jsonrpc", "2.0");
                        writer.WriteString("method", "notifications/tools/list_changed");
                        writer.WriteEndObject();
                    },
                    TimeSpan.FromSeconds(5),
                    _lifetime.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ClaudeCodeControlException or TimeoutException or IOException or OperationCanceledException)
        {
        }
    }

    private static IReadOnlyList<AgentConversationMessage> WithoutTrailingUsers(IReadOnlyList<AgentConversationMessage> conversation)
    {
        var count = conversation.Count;
        while (count > 0 && conversation[count - 1].Role is AgentConversationRole.User)
        {
            count--;
        }

        return [.. conversation.Take(count)];
    }
}

/// <summary>
/// What a session records in its journal to find the conversation of the CLI again: the identifier of its
/// transcript, and how much of the conversation of CodeAlta it holds.
/// </summary>
/// <param name="SessionId">The session of the CLI that holds the conversation.</param>
/// <param name="Users">The user messages of the conversation the CLI was sent.</param>
/// <param name="Assistants">The assistant messages of the conversation the CLI wrote.</param>
/// <param name="Instructions">The hash of the instructions of CodeAlta the conversation was told last.</param>
/// <param name="Cost">The cost of the conversation at its last result, from which the cost of the next turn is counted.</param>
/// <param name="Leaf">
/// The identifier of the last entry of the transcript when the state was recorded: where the CLI is told to resume
/// the conversation at, for a session that is forked at that point or rewound to it. Null in a state recorded before
/// entries were followed.
/// </param>
/// <param name="Position">
/// Where the last read of the transcript stopped (a catch-up of the turns made outside CodeAlta), so that the next one
/// reads only what was written after it; null before the first one, and for another transcript.
/// </param>
/// <param name="Anchor">
/// The identifier of the last assistant entry when the state was recorded: an entry the CLI usually writes, from which
/// turns made outside CodeAlta are followed when <paramref name="Leaf"/> is one it did not write.
/// </param>
/// <param name="Imported">
/// Whether the conversation was started outside CodeAlta (in VS Code or a terminal) and imported, and was never given
/// the instructions of CodeAlta: its system prompt has no part of CodeAlta, so the first prompt gives them all as new.
/// Kept only while <paramref name="Instructions"/> is null.
/// </param>
/// <param name="BeforeAnswer">
/// The entry seen immediately before the final assistant entry of a turn, or the prompt that started it, never a
/// point in an older turn. Used when that assistant entry is missing from the transcript.
/// </param>
/// <param name="UnwrittenAnswer">
/// The identifier of an answer the catch-up did not find but the journal holds, kept in case it is written later.
/// </param>
internal sealed record ClaudeCodeProviderState(
    string SessionId,
    int Users,
    int Assistants,
    string? Instructions = null,
    double? Cost = null,
    string? Leaf = null,
    ClaudeCodeTranscriptPosition? Position = null,
    string? Anchor = null,
    bool Imported = false,
    string? BeforeAnswer = null,
    string? UnwrittenAnswer = null)
{
    private const string Kind = "claude-code";

    public static ClaudeCodeProviderState? Read(AgentSessionState state) => Read(state.ProviderState);

    public static ClaudeCodeProviderState? Read(JsonElement? providerState)
    {
        if (providerState is not { ValueKind: JsonValueKind.Object } element ||
            !string.Equals(ClaudeCodeJson.GetString(element, "kind"), Kind, StringComparison.Ordinal) ||
            ClaudeCodeJson.GetString(element, "sessionId") is not { Length: > 0 } sessionId)
        {
            return null;
        }

        return new ClaudeCodeProviderState(
            sessionId,
            (int)(ClaudeCodeJson.GetInt64(element, "users") ?? 0),
            (int)(ClaudeCodeJson.GetInt64(element, "assistants") ?? 0),
            ClaudeCodeJson.GetString(element, "instructions"),
            ClaudeCodeJson.GetDouble(element, "cost"),
            ClaudeCodeJson.GetString(element, "leaf"),
            ClaudeCodeJson.TryGetObject(element, "transcript", out var transcript) ? ReadPosition(transcript) : null,
            ClaudeCodeJson.GetString(element, "anchor"),
            element.TryGetProperty("imported", out var imported) && imported.ValueKind == JsonValueKind.True,
            ClaudeCodeJson.GetString(element, "beforeAnswer"),
            ClaudeCodeJson.GetString(element, "unwrittenAnswer"));
    }

    // A position that does not have every field it needs is no position: the next read reads the whole file.
    private static ClaudeCodeTranscriptPosition? ReadPosition(JsonElement transcript)
    {
        if (ClaudeCodeJson.GetInt64(transcript, "offset") is not { } offset ||
            ClaudeCodeJson.GetInt64(transcript, "length") is not { } length ||
            ClaudeCodeJson.GetInt64(transcript, "lastWriteTicks") is not { } ticks || ticks < 0 || ticks > DateTime.MaxValue.Ticks ||
            ClaudeCodeJson.GetString(transcript, "firstLineHash") is not { Length: > 0 } hash)
        {
            return null;
        }

        List<ClaudeCodeTranscriptLastLine>? lastLines = null;
        if (transcript.TryGetProperty("lastLines", out var lines) && lines.ValueKind == JsonValueKind.Array)
        {
            lastLines = [];
            foreach (var line in lines.EnumerateArray())
            {
                if (line.ValueKind != JsonValueKind.Object || ClaudeCodeJson.GetString(line, "uuid") is not { Length: > 0 } uuid)
                {
                    return null;
                }

                lastLines.Add(new ClaudeCodeTranscriptLastLine(
                    ClaudeCodeJson.GetString(line, "entrypoint"),
                    uuid,
                    line.TryGetProperty("hasChild", out var hasChild) && hasChild.ValueKind == JsonValueKind.True));
            }
        }

        return new ClaudeCodeTranscriptPosition(
            offset,
            length,
            new DateTime(ticks, DateTimeKind.Utc),
            hash,
            ClaudeCodeJson.GetString(transcript, "leaf"),
            ClaudeCodeJson.GetString(transcript, "tail"),
            ClaudeCodeJson.GetString(transcript, "leafMessageId"),
            lastLines);
    }

    /// <summary>Reads the cost of a conversation from a state, whatever else it holds.</summary>
    /// <param name="state">A provider state, or null.</param>
    /// <returns>The cost, or null when the state is not one of this provider or has none.</returns>
    public static double? ReadCost(JsonElement? state)
        => state is { ValueKind: JsonValueKind.Object } element
            && string.Equals(ClaudeCodeJson.GetString(element, "kind"), Kind, StringComparison.Ordinal)
                ? ClaudeCodeJson.GetDouble(element, "cost")
                : null;

    public JsonElement ToJson()
        => ClaudeCodeJson.Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("kind", Kind);
            writer.WriteString("sessionId", SessionId);
            writer.WriteNumber("users", Users);
            writer.WriteNumber("assistants", Assistants);
            if (Instructions is not null)
            {
                writer.WriteString("instructions", Instructions);
            }

            if (Cost is { } cost)
            {
                writer.WriteNumber("cost", cost);
            }

            if (Leaf is not null)
            {
                writer.WriteString("leaf", Leaf);
            }

            if (Anchor is not null)
            {
                writer.WriteString("anchor", Anchor);
            }

            WriteOptional(writer, "beforeAnswer", BeforeAnswer);
            WriteOptional(writer, "unwrittenAnswer", UnwrittenAnswer);

            if (Position is { } position)
            {
                WritePosition(writer, position);
            }

            if (Imported && Instructions is null)
            {
                writer.WriteBoolean("imported", true);
            }

            writer.WriteEndObject();
        });

    private static void WritePosition(Utf8JsonWriter writer, ClaudeCodeTranscriptPosition position)
    {
        writer.WriteStartObject("transcript");
        writer.WriteNumber("offset", position.Offset);
        writer.WriteNumber("length", position.Length);
        writer.WriteNumber("lastWriteTicks", position.LastWriteTime.ToUniversalTime().Ticks);
        writer.WriteString("firstLineHash", position.FirstLineHash);
        WriteOptional(writer, "leaf", position.Leaf);
        WriteOptional(writer, "tail", position.Tail);
        WriteOptional(writer, "leafMessageId", position.LeafMessageId);
        if (position.LastLines is { } lastLines)
        {
            writer.WriteStartArray("lastLines");
            foreach (var line in lastLines)
            {
                writer.WriteStartObject();
                WriteOptional(writer, "entrypoint", line.Entrypoint);
                writer.WriteString("uuid", line.Uuid);
                if (line.HasChild)
                {
                    writer.WriteBoolean("hasChild", true);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }
}
