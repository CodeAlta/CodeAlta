using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime.Compaction;
using CodeAlta.Agent.Runtime.Images;
using CodeAlta.Agent.ModelCatalog;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.Agent.Telemetry;
using XenoAtom.Logging;

namespace CodeAlta.Agent.Runtime;

/// <summary>
/// Shared session implementation for provider-backed local raw-API agents.
/// </summary>
public sealed class AgentSession : IAgentSession, IAgentCompactionOutcomeProvider, IAgentIdleCompactionProvider, IAgentTargetedAbortProvider, IAgentProviderInitiatedRuns,
    IAgentBackgroundTaskProvider, IAgentPermissionModeProvider, IAgentRemoteControlProvider, IAgentSessionTitleProvider
{
    private static readonly Logger Logger = LogManager.GetLogger("CodeAlta.Agent.Runtime");
    internal const string UserMessageEventType = "local.userMessage";
    internal const string AssistantMessageEventType = "local.assistantMessage";
    private const string ToolMessageEventType = "local.toolMessage";
    private const string SkillActivationEventType = "local.skillActivation";
    private const string ToolLoadEventType = "local.toolLoad";
    private const string ToolCallUpdateEventType = "local.toolCallUpdate";
    private const string ReadFileToolName = "read_file";
    private const string CompactionSnapshotEventType = "local.compactionSnapshot";
    internal const string CompactionCheckpointEventType = "local.compactionCheckpoint";
    private const int FallbackModelVisibleToolResultCharacterLimit = 120_000;
    private const int ToolResultTruncationFooterReserve = 512;
    private static readonly Regex SkillContentTagRegex = new(
        "<skill_content\\b(?<attributes>[^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex XmlAttributeRegex = new(
        "(?<name>[A-Za-z_:][-A-Za-z0-9_:.]*)=\"(?<value>[^\"]*)\"",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly string _protocolFamily;
    private readonly string _providerKey;
    // The provider as the spans of the runs name it (gen_ai.provider.name).
    private readonly string _telemetryProviderName;
    // The spans of the run in progress, while something records them; read by Publish from the threads of the provider.
    private volatile AgentRunTrace? _runTrace;
    private readonly IAgentSessionJournalStore _store;
    private readonly IModelProviderTurnExecutor _turnExecutor;
    // What sends the requests of the session: the turn executor, behind the request gate of the provider when it has
    // one, behind the boundary of a confidential session when the host gives one (ComposeRequestExecutor).
    private IModelProviderTurnExecutor _requestExecutor;
    private ProviderRequestGate? _requestGate;
    private IReadOnlyList<AgentModelInfo> _cachedModels;
    private readonly AgentCompactionSummarizer _compactionSummarizer;
    // What the summary requests of the compaction that runs used, and the run it belongs to.
    private readonly List<AgentOperationUsageSnapshot> _compactionSummaryOperations = [];
    private AgentRunId? _compactionRunId;
    private readonly AgentSessionCreateOptions _options;
    // The permission mode of the next runs: the one of the options until it is set.
    private string? _permissionMode;
    private readonly bool _allowProviderContinuation;
    private readonly ConcurrentDictionary<Guid, Action<AgentEvent>> _subscribers = new();
    // Held while an event is given to those who listen: the events of a run and what a provider says outside
    // the runs, from the thread that reads it, reach them one at a time.
    private readonly Lock _publication = new();
    // Under _publication: the readers of StreamEventsAsync, and whether the session no longer publishes.
    private readonly List<Channel<AgentEvent>> _streamReaders = [];
    private bool _publicationClosed;
    // Under _historyGate: _history is written by the run and copied by readers from any thread.
    private readonly Lock _historyGate = new();
    // The details last given to the deltas of an attempt, made once rather than for each delta.
    private StreamingDeltaDetails? _streamingDeltaDetails;
    // Under _historyGate: how many deltas _history holds, and how many of them each content has, so that a completed
    // content without deltas (a call of a script, a tool that streamed nothing) does not scan the history.
    private int _historyDeltaCount;
    private readonly Dictionary<string, int> _historyDeltasByContent = new(StringComparer.Ordinal);
    // The records of the calls of scripts not yet in the journal: shown at once, written together (WriteNestedRecordsAsync).
    private readonly Lock _nestedRecordsGate = new();
    private List<AgentEvent>? _nestedRecords;
    // One write of nested records at a time, so that they reach the journal in their order.
    private readonly SemaphoreSlim _nestedRecordsWrite = new(1, 1);
    private readonly IDisposable? _backgroundTasksRegistration;
    private readonly IDisposable? _remoteControlRegistration;
    private readonly SemaphoreSlim _stateGate = new(initialCount: 1, maxCount: 1);
    // Turns release the state gate while they run. Serialize their summary snapshots with live Rename separately.
    private readonly SemaphoreSlim _summaryGate = new(initialCount: 1, maxCount: 1);
    // How the session titles itself: read by the runs, set from any thread.
    private int _titleMode;
    // Whether the session suggests the next prompt of the user, as the model proposes it at the end of a turn.
    private readonly bool _promptSuggestions;
    // The title the first prompt of the session gives it; null until a prompt a person or an agent wrote had text.
    private string? _firstPromptTitle;
    // The assistant texts that stream now, by content: a title or next prompt tag is never shown, not even in part.
    private readonly Dictionary<(string? Attempt, string Content), AgentSessionTitleTag.Filter> _titleFilters = [];
    // The masking of the texts that stream now, by content, with the attempt whose deltas they are.
    private readonly Dictionary<(AgentRunId? Run, AgentContentKind Kind, string Content), (string? Attempt, AgentSecretTextStream Text)> _maskedStreams = [];
    private readonly List<AgentEvent> _history;
    private readonly List<AgentConversationMessage> _conversation;
    // For a session read again without all of its journal: the events before _history, read when needed; null when
    // _history is the whole history.
    private readonly AgentSessionEarlierHistory? _earlierHistory;
    // The conversation of those events, when the provider keeps it and _conversation lacks it; null when
    // _conversation is the whole conversation.
    private readonly AgentEarlierConversation? _earlierConversation;
    // Whether the first prompt is in events not read yet: _firstPromptTitle is then not known.
    private volatile bool _firstPromptTitleUnread;
    // What steers the run in progress, with the session of the agent that sent each (null for a person or the host), the
    // provenance of a prompt of the host (null for one the user typed) and what hands it back when the run does not take it.
    private readonly Queue<AgentSteerOptions> _pendingSteerInputs = new();

    // Called when a run that answered is about to end, after its last look at what steers it: a test steers it there.
    internal Func<AgentRunId, Task>? RunEnding { get; set; }

    private readonly AgentSessionToolImages _toolImages;
    // The reads of files the model has in its conversation, which answer a read of the same lines again.
    private readonly AgentReadFileGuard _readFileGuard;
    // Documents and recordings read for the requests of the run in progress.
    private readonly AgentPdfInputCache _pdfInputs = new();
    private readonly AgentAudioInputCache _audioInputs = new();
    private AgentModelInfo? _resolvedModelInfo;
    private bool _resolvedModelInfoLoaded;
    private bool _modelInfoProvisional;
    private long? _contextSize;
    private bool? _fastMode;
    private AgentSessionSummary _summary;
    private AgentSessionState _state;
    private AgentRunId? _activeRunId;
    private int? _activeRunConversationStartIndex;
    // Pruned media counts represented by the current _state.Usage snapshot; media pruning only invalidates
    // that baseline when the pruned counts change since the snapshot was recorded.
    private (int Images, int Audio) _lastUsagePrunedMediaCount;
    private ActiveRun? _activeRun;
    private readonly object _lifetimeGate = new();
    private int _operationUses;
    private int _activeOperationUses;
    private readonly List<OperationUse> _retainedOperations = [];
    private TaskCompletionSource? _operationsSettled;
    private Task? _disposeTask;
    private volatile bool _disposed;

    /// <summary>Gets the optional borrowed client for this session's built-in tools.</summary>
    /// <remarks>Null preserves factory fallback acquisition. The supplying owner must retain the client
    /// through all original tool invocations and session cleanup; this session never disposes it.</remarks>
    internal HttpClient? BuiltInToolHttpClient { get; init; }

    /// <summary>Gets what reads the variables of the environment that configure the spans of the runs (those of the process by default).</summary>
    internal Func<string, string?> TelemetryVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentSession"/> class.
    /// </summary>
    /// <param name="ProviderId">The model provider identifier.</param>
    /// <param name="provider">The configured provider descriptor.</param>
    /// <param name="summary">The persisted session summary.</param>
    /// <param name="state">The persisted session state.</param>
    /// <param name="history">The persisted session history.</param>
    /// <param name="store">The local session store.</param>
    /// <param name="turnExecutor">The provider turn executor.</param>
    /// <param name="options">The session options.</param>
    /// <param name="allowProviderContinuation">Whether provider-native live continuation may be reused for this session.</param>
    /// <param name="cachedModels">Cached provider model metadata available at session creation/resume time.</param>
    public AgentSession(
        ModelProviderId providerId,
        ModelProviderRuntimeDescriptor provider,
        AgentSessionSummary summary,
        AgentSessionState state,
        IReadOnlyList<AgentEvent> history,
        IAgentSessionJournalStore store,
        IModelProviderTurnExecutor turnExecutor,
        AgentSessionCreateOptions options,
        bool allowProviderContinuation = false,
        IReadOnlyList<AgentModelInfo>? cachedModels = null)
        : this(providerId, provider, summary, state, history, store, turnExecutor, options, allowProviderContinuation, cachedModels, earlierHistory: null)
    {
    }

    /// <summary>
    /// The model catalog of the provider when it is not its turn executor (a provider type of a plugin, such as an ACP
    /// agent): the session reads the limits of its model there when the runtime had no model of the provider yet.
    /// </summary>
    internal IModelProviderModelCatalog? ModelCatalog { get; init; }

    /// <summary>
    /// Masks the secrets of the machine in the results of the tools and the events of the session, before the model,
    /// the journal, the telemetry or the user see them; null masks nothing.
    /// </summary>
    internal AgentSecretMasker? SecretMasker { get; init; }

    /// <summary>
    /// The gate that bounds the requests at once of the provider, taken around each request of the session (a turn of an
    /// agent that runs its own loop); null for no limit.
    /// </summary>
    internal ProviderRequestGate? RequestGate
    {
        get => _requestGate;
        init
        {
            _requestGate = value;
            _requestExecutor = ComposeRequestExecutor();
        }
    }

    // earlierHistory: what the journal holds before history, for a session read again without all of it.
    internal AgentSession(
        ModelProviderId providerId,
        ModelProviderRuntimeDescriptor provider,
        AgentSessionSummary summary,
        AgentSessionState state,
        IReadOnlyList<AgentEvent> history,
        IAgentSessionJournalStore store,
        IModelProviderTurnExecutor turnExecutor,
        AgentSessionCreateOptions options,
        bool allowProviderContinuation,
        IReadOnlyList<AgentModelInfo>? cachedModels,
        AgentSessionEarlierHistory? earlierHistory)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(turnExecutor);
        ArgumentNullException.ThrowIfNull(options);

        ProviderId = providerId;
        _protocolFamily = provider.ProtocolFamily;
        _providerKey = provider.ProviderKey;
        _telemetryProviderName = AgentTelemetry.ProviderName(provider);
        _store = store;
        _toolImages = new AgentSessionToolImages(store as IAgentSessionAttachmentStore, summary.SessionId);
        _readFileGuard = new AgentReadFileGuard(AgentBuiltInToolOptions.DefaultReadFileLines, AgentBuiltInToolOptions.MaxReadFileLines);
        _turnExecutor = turnExecutor;
        _cachedModels = cachedModels ?? LoadConstructorModelCache(provider, turnExecutor);
        _compactionSummarizer = new AgentCompactionSummarizer(
            new AgentTurnExecutorCompactionSummaryExecutor(new SessionRequestExecutor(this)),
            RecordCompactionSummaryUsageAsync);
        _options = options;
        _requestExecutor = ComposeRequestExecutor();
        _permissionMode = NormalizeOptionalText(options.PermissionMode);
        _titleMode = (int)(options.TitleMode ?? AgentSessionTitles.DefaultMode);
        _promptSuggestions = options.PromptSuggestions;
        // The first prompt of a session read without its start is in the events before the ones read.
        _earlierHistory = earlierHistory;
        _firstPromptTitle = earlierHistory is null ? FirstPromptTitle(history) : null;
        _firstPromptTitleUnread = earlierHistory is not null;
        _allowProviderContinuation = allowProviderContinuation;
        _summary = summary;
        _state = RebuildLoadedToolsState(RebuildLoadedSkillsState(state, history), history);
        _history = [.. history];
        _historyDeltaCount = _history.Count(static @event => @event is AgentContentDeltaEvent);
        foreach (var delta in _history.OfType<AgentContentDeltaEvent>())
        {
            _historyDeltasByContent[delta.ContentId] = _historyDeltasByContent.GetValueOrDefault(delta.ContentId) + 1;
        }
        _conversation = ReplayConversation(history, _state, out _lastUsagePrunedMediaCount);
        if (earlierHistory is { ConversationIncluded: false })
        {
            // The provider holds the conversation of the events not read: it is replayed only when the provider asks.
            var resumedState = _state;
            _earlierConversation = new AgentEarlierConversation(resumedState,
                async token => ReplayConversation(await earlierHistory.LoadAsync(token).ConfigureAwait(false), resumedState));
            // The saved window covers the entire unread prefix. Index new estimates from the start of the
            // local conversation, leaving the original counts intact for the provider's resume state.
            _state = _state with { Usage = AgentUsageFactory.AttachMessageCount(_state.Usage, 0) };
        }
        Provider = provider;
        // A provider that goes on working outside the runs says so to those who listen to the session.
        _remoteControlRegistration = turnExecutor is IAgentProviderRemoteControl remote
            ? remote.OnRemoteControlChanged(summary.SessionId, PublishRemoteControl)
            : null;
        _backgroundTasksRegistration = turnExecutor is IAgentProviderBackgroundTasks background
            ? background.OnBackgroundTasksChanged(summary.SessionId, PublishBackgroundTasks)
            : null;
    }

    /// <summary>
    /// Gets the configured provider descriptor.
    /// </summary>
    public ModelProviderRuntimeDescriptor Provider { get; }

    /// <inheritdoc />
    public ModelProviderId ProviderId { get; }

    /// <inheritdoc />
    public string SessionId => _summary.SessionId;

    /// <inheritdoc />
    public string? WorkspacePath => _summary.WorkingDirectory;

    /// <inheritdoc />
    /// <remarks>
    /// A reader is given the events published from its first enumeration on, in order; nothing is kept for a reader
    /// that is not there. The enumeration ends when the session is disposed.
    /// </remarks>
    public async IAsyncEnumerable<AgentEvent> StreamEventsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var reader = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        lock (_publication)
        {
            if (_publicationClosed)
            {
                reader.Writer.TryComplete();
            }
            else
            {
                _streamReaders.Add(reader);
            }
        }

        try
        {
            await foreach (var item in reader.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            lock (_publication)
            {
                _streamReaders.Remove(reader);
            }
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(Action<AgentEvent> handler)
    {
        using var operation = EnterOperation();
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var key = Guid.CreateVersion7();
        _subscribers[key] = handler;
        return new SubscriberLease(() => _subscribers.TryRemove(key, out _));
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentBackgroundTask> BackgroundTasks
        => !_disposed && _turnExecutor is IAgentProviderBackgroundTasks provider ? provider.GetBackgroundTasks(SessionId) : [];

    /// <inheritdoc />
    public Task<bool> StopBackgroundTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return _turnExecutor is IAgentProviderBackgroundTasks provider
            ? provider.StopBackgroundTaskAsync(SessionId, taskId, cancellationToken)
            : Task.FromResult(false);
    }

    /// <inheritdoc />
    public string? PermissionMode => Volatile.Read(ref _permissionMode);

    /// <inheritdoc />
    public void SetPermissionMode(string? permissionMode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Volatile.Write(ref _permissionMode, NormalizeOptionalText(permissionMode));
    }

    /// <inheritdoc />
    public async Task RenameAsync(string title, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        using var operation = EnterOperation();
        await _summaryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A journal append can succeed before cache refresh fails. Keep the chosen title in memory too,
            // so a later snapshot cannot undo a partially persisted Rename.
            // The title is now one somebody chose: no turn replaces it, whatever the mode of the session.
            _summary = _summary with { Title = title.Trim(), TitleSource = AgentSessionTitleSource.User };
            await _store.UpsertSessionAsync(_summary, cancellationToken).ConfigureAwait(false);
        }
        finally { _summaryGate.Release(); }
    }

    /// <inheritdoc />
    public AgentSessionTitleMode TitleMode => (AgentSessionTitleMode)Volatile.Read(ref _titleMode);

    /// <inheritdoc />
    public void SetTitleMode(AgentSessionTitleMode mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Volatile.Write(ref _titleMode, (int)mode);
    }

    /// <inheritdoc />
    public async Task ReleaseTitleAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        if (TitleMode is AgentSessionTitleMode.FirstPrompt) await ReadFirstPromptTitleAsync(cancellationToken).ConfigureAwait(false);
        await _summaryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // What the mode would have made of the session so far. A model gives its title with its next answer.
            var title = TitleMode switch
            {
                AgentSessionTitleMode.FirstPrompt => Volatile.Read(ref _firstPromptTitle),
                AgentSessionTitleMode.LastMessage => AgentSessionTitles.FromMessage(_summary.Summary),
                _ => null,
            };
            _summary = _summary with { Title = title ?? _summary.Title, TitleSource = AgentSessionTitleSource.Auto };
            await _store.UpsertSessionAsync(_summary, cancellationToken).ConfigureAwait(false);
        }
        finally { _summaryGate.Release(); }
    }

    // The one place a summary is changed, and so the one place an automatic title is written: the update reads the
    // source of the title under the gate a Rename takes, so a title somebody chose is never replaced.
    private async Task UpdateSummaryAsync(Func<AgentSessionSummary, AgentSessionSummary> update, CancellationToken cancellationToken, bool persist = true)
    {
        await _summaryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = update(_summary);
            if (ReferenceEquals(updated, _summary)) return;
            // A title or a summary is made of what the user or the model wrote: it is listed here and on the machines that watch the session.
            if (SecretMasker is { } masker && (masker.Contains(updated.Title) || masker.Contains(updated.Summary)))
            {
                updated = updated with { Title = masker.MaskText(updated.Title), Summary = masker.MaskText(updated.Summary) };
            }

            _summary = updated;
            if (persist) await _store.UpsertSessionAsync(_summary, cancellationToken).ConfigureAwait(false);
        }
        finally { _summaryGate.Release(); }
    }

    // The instructions that ask the model for a title tag, while the session is titled that way: a session
    // somebody named is not asked for a title that would not be used.
    private string? TitleInstructions()
        => TitleMode is AgentSessionTitleMode.Model && _summary.TitleSource is AgentSessionTitleSource.Auto ? _options.TitleInstructions : null;

    // Whether the model is asked now to suggest the next prompt: a session somebody writes in, while the user wants it.
    private bool SuggestsNextPrompt()
        => _promptSuggestions && !string.IsNullOrWhiteSpace(_options.PromptSuggestionInstructions) && (_options.PromptSuggestionsEnabled?.Invoke() ?? true);

    // What the session adds to the instructions for the state it is in now: how it is titled, then whether it
    // suggests the next prompt. Each is a paragraph of its own, which a change of that state adds or removes.
    private string? SessionInstructions(bool suggestsNextPrompt)
    {
        var title = TitleInstructions();
        var suggestion = suggestsNextPrompt ? _options.PromptSuggestionInstructions : null;
        if (string.IsNullOrWhiteSpace(suggestion)) return title;
        return string.IsNullOrWhiteSpace(title) ? suggestion : title.Trim() + Environment.NewLine + Environment.NewLine + suggestion.Trim();
    }

    private static string? FirstPromptTitle(IReadOnlyList<AgentEvent> history)
    {
        foreach (var @event in history)
        {
            if (@event is not AgentContentCompletedEvent { Kind: AgentContentKind.User } prompt) continue;
            var text = prompt.Content;
            // The prompt as it was sent names its attachments apart from its text.
            if (prompt.Details is { ValueKind: JsonValueKind.Object } details)
            {
                try
                {
                    if (details.Deserialize(AgentJsonSerializerContext.Default.AgentInput) is { } input) text = PromptText(input);
                }
                catch (Exception exception) when (exception is JsonException or NotSupportedException)
                {
                }
            }

            var providerInitiated = prompt.ContentId.StartsWith(AgentSessionTurn.ProviderPromptPrefix, StringComparison.Ordinal);
            if (AgentSessionTitles.PromptNames(text, providerInitiated) && AgentSessionTitles.FromPrompt(text) is { } title) return title;
        }

        return null;
    }

    // The title of the first prompt of a session read again without its first events: they are read for it.
    private async Task ReadFirstPromptTitleAsync(CancellationToken cancellationToken)
    {
        if (!_firstPromptTitleUnread || _earlierHistory is not { } earlier) return;
        var events = await earlier.LoadAsync(cancellationToken).ConfigureAwait(false);
        AgentEvent[] read;
        lock (_historyGate) read = [.. _history];
        Interlocked.CompareExchange(ref _firstPromptTitle, FirstPromptTitle(events) ?? FirstPromptTitle(read), null);
        _firstPromptTitleUnread = false;
    }

    // How many durable events come before _history in the journal, when the session was read without them.
    private long EarlierDurableEventCount() => _earlierHistory?.DurableEventCount ?? 0;

    private static string PromptText(AgentInput input)
        => string.Join('\n', input.Items.OfType<AgentInputItem.Text>().Select(static item => item.Value));

    // Records prompt activity on the session summary: always advances UpdatedAt (so existing/older sessions sort to the
    // top as soon as a prompt starts, even while running or if the turn later fails/cancels, while #415 keeps
    // metadata-only attaches from bumping it), and names an auto-titled session from its first human or agent prompt.
    private async Task RecordPromptSummaryAsync(AgentInput input, bool providerInitiated, DateTimeOffset now)
    {
        string? firstPromptTitle = null;
        // A session read again without its first events had its first prompt there.
        if (Volatile.Read(ref _firstPromptTitle) is null && !_firstPromptTitleUnread)
        {
            var text = PromptText(input);
            if (AgentSessionTitles.PromptNames(text, providerInitiated) && AgentSessionTitles.FromPrompt(text) is { } title)
            {
                Volatile.Write(ref _firstPromptTitle, title);
                firstPromptTitle = title;
            }
        }

        await UpdateSummaryAsync(
                summary =>
                {
                    var nextTitle = firstPromptTitle is not null && summary.TitleSource is AgentSessionTitleSource.Auto ? firstPromptTitle : summary.Title;
                    var nextUpdatedAt = now > summary.UpdatedAt ? now : summary.UpdatedAt;
                    return nextTitle == summary.Title && nextUpdatedAt == summary.UpdatedAt
                        ? summary
                        : summary with { Title = nextTitle, UpdatedAt = nextUpdatedAt };
                },
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private AgentSessionTitleTag.Filter TitleFilter(AgentTurnDelta delta)
    {
        var key = (NormalizeOptionalText(delta.AttemptId), delta.ContentId);
        lock (_titleFilters)
        {
            if (!_titleFilters.TryGetValue(key, out var filter)) _titleFilters[key] = filter = new AgentSessionTitleTag.Filter();
            return filter;
        }
    }

    // attemptId: the attempt whose draft is discarded; null for every text, once its message is complete.
    private void ForgetTitleFilters(string? attemptId = null)
    {
        lock (_titleFilters)
        {
            if (attemptId is null)
            {
                _titleFilters.Clear();
                return;
            }

            foreach (var key in _titleFilters.Keys.Where(key => string.Equals(key.Attempt, attemptId, StringComparison.Ordinal)).ToArray())
            {
                _titleFilters.Remove(key);
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> ApplyPermissionModeNowAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var permissionMode = PermissionMode;
        ActiveRun? run;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The next turns of a run in progress request it.
            run = _activeRun;
            if (run is not null) run.PermissionMode = permissionMode;
        }
        finally
        {
            _stateGate.Release();
        }

        // A provider that keeps a process is told now, with or without a run: a turn it starts by itself follows it too.
        return _turnExecutor is IAgentProviderPermissionMode provider
            && await provider.SetRunningPermissionModeAsync(SessionId, permissionMode, cancellationToken).ConfigureAwait(false);
    }

    // The tasks are the state of a provider that runs now: they are told to those who listen and are neither
    // kept in the history of the session nor recorded, so that a session read again later shows none. The
    // event names no run: the tasks go on outside the runs.
    /// <inheritdoc />
    public bool SupportsRemoteControl => _turnExecutor is IAgentProviderRemoteControl;

    /// <inheritdoc />
    public AgentRemoteControl RemoteControl
        => !_disposed && _turnExecutor is IAgentProviderRemoteControl provider ? provider.GetRemoteControl(SessionId) : AgentRemoteControl.Off;

    /// <inheritdoc />
    public async Task<AgentRemoteControl> SetRemoteControlAsync(bool enabled, string? name, CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_turnExecutor is not IAgentProviderRemoteControl provider)
        {
            throw new NotSupportedException("The provider of this session has no remote control.");
        }

        // The request a turn would have, without its prompt nor its tools, as for a compaction: the provider
        // starts its process from it when none runs. A run that goes on keeps what it started with.
        AgentTurnRequest request;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var instructionBundle = AgentInstructionComposer.Compose(_options, _state.LoadedSkills, SessionInstructions(SuggestsNextPrompt()));
            // Remote control may be changed during a run: like its status, warnings are live feedback,
            // not concurrent writes to the run-owned history.
            foreach (var diagnostic in instructionBundle.Diagnostics)
            {
                Publish(new AgentSessionUpdateEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, null,
                    AgentSessionUpdateKind.Warning, diagnostic.Message));
            }
            var modelInfo = await ResolveModelInfoAsync(cancellationToken).ConfigureAwait(false);
            request = CreateTurnRequest(
                new AgentRunId($"provider-remote-control:{Guid.CreateVersion7()}"),
                instructionBundle.SystemMessage,
                CombineDeveloperInstructions(instructionBundle.DeveloperInstructions, instructionBundle.RuntimeContext),
                instructionBundle.SessionInstructions,
                modelInfo,
                tools: []);
        }
        finally
        {
            _stateGate.Release();
        }

        return await provider.SetRemoteControlAsync(request, enabled, NormalizeOptionalText(name), cancellationToken).ConfigureAwait(false);
    }

    // Like the background tasks, the remote control is the state of a provider that runs now: told, never recorded.
    private void PublishRemoteControl(AgentRemoteControl remoteControl)
    {
        if (!_disposed)
        {
            Publish(new AgentRemoteControlEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, remoteControl));
        }
    }

    // A suggestion answers the turn that just ended: told once the run said it is idle, never an event of the history.
    // The summary keeps it, as it was told, for a host that attaches the session again; the next run makes it say
    // nothing any more (ForgetPromptSuggestionAsync). The run is over: an abort that comes now does not stop the write.
    private async Task PublishPromptSuggestionAsync(string? suggestion, AgentRunId runId)
    {
        if (_disposed || AgentPromptSuggestionEvent.Normalize(suggestion) is not { } text) return;
        var told = Masked(new AgentPromptSuggestionEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, text) { AnsweredRunId = runId });
        Publish(told);
        try
        {
            var kept = (told as AgentPromptSuggestionEvent)?.Suggestion ?? text;
            await UpdateSummaryAsync(summary => summary with { PromptSuggestion = kept, PromptSuggestionRunId = runId }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AgentSessionCacheLockedException)
        {
            // The run ended: a suggestion that cannot be kept is still offered while the session stays attached.
        }
    }

    // A run that starts answers what was suggested: the summary no longer keeps it, whether the run ends well or not.
    // Not cancelable: an abort of the run that comes meanwhile must not leave the suggestion for a later attachment.
    // Writes only when the summary keeps one.
    private Task ForgetPromptSuggestionAsync()
        => UpdateSummaryAsync(
            static summary => summary.PromptSuggestion is null && summary.PromptSuggestionRunId is null
                ? summary
                : summary with { PromptSuggestion = null, PromptSuggestionRunId = null },
            CancellationToken.None);

    private void PublishBackgroundTasks(IReadOnlyList<AgentBackgroundTask> tasks, IReadOnlyList<AgentBackgroundTaskEnd> ended)
    {
        if (!_disposed)
        {
            // The description and the summary of a task are what the agent wrote of the command it runs.
            Publish(Masked(new AgentBackgroundTasksEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, tasks, ended)));
        }
    }

    // An event told and never recorded is masked as those the journal keeps: it is shown, and watched from other machines.
    private AgentEvent Masked(AgentEvent @event) => SecretMasker is { } masker ? masker.MaskEvents([@event])[0] : @event;

    // A request is read by the person who answers it, in this window or on another computer, as the call is shown in the
    // timeline: with the secrets masked. The decision goes back by its interaction id, and no decision reads its command.
    private AgentPermissionRequestHandler MaskedPermissions(AgentPermissionRequestHandler handler)
        => SecretMasker is null ? handler : (request, token) => handler(Masked(request) as AgentPermissionRequest ?? request, token);

    private void Publish(AgentEvent @event)
    {
        lock (_publication)
        {
            if (_publicationClosed)
            {
                return;
            }

            _runTrace?.Observe(@event);

            foreach (var reader in _streamReaders)
            {
                reader.Writer.TryWrite(@event);
            }

            foreach (var subscriber in _subscribers.Values)
            {
                try
                {
                    subscriber(@event);
                }
                catch
                {
                }
            }
        }
    }

    /// <inheritdoc />
    IDisposable IAgentProviderInitiatedRuns.OnProviderInitiatedRun(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _turnExecutor is IAgentProviderInitiatedTurns provider
            ? provider.OnProviderTurn(SessionId, handler)
            : new SubscriberLease(static () => { });
    }

    /// <inheritdoc />
    AgentSendOptions? IAgentProviderInitiatedRuns.TakeProviderInitiatedRun()
        => !_disposed &&
           _turnExecutor is IAgentProviderInitiatedTurns provider &&
           provider.GetPendingProviderTurn(SessionId) is { Length: > 0 } message
            ? new AgentSendOptions { Input = AgentInput.Text(message), IsProviderInitiated = true }
            : null;

    /// <inheritdoc />
    public async Task<AgentRunId> SendAsync(AgentSendOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var operation = EnterOperation();
        var run = new ActiveRun(new AgentRunId(Guid.CreateVersion7().ToString()));
        var admitted = false;
        CancellationTokenRegistration callerRegistration = default;
        Exception? failure = null;
        AgentRunTrace? trace = null;
        try
        {
            await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (_activeRun is not null)
                    throw new InvalidOperationException($"Local raw-API session '{SessionId}' already has an active run.");
                // A missing or static-fallback model (including a failed or partial catalog) is a negative cache for one run only.
                // Keep the same effective effort across tool calls, but let the next run rediscover the live model.
                if (_resolvedModelInfoLoaded && (_resolvedModelInfo is null || IsCatalogFallback(_resolvedModelInfo))
                    && _options.ReasoningEffort == AgentReasoningEffort.Persistent)
                {
                    _resolvedModelInfoLoaded = false;
                    _cachedModels = [];
                }
                _activeRunId = run.Id;
                _activeRun = run;
                run.PermissionMode = PermissionMode;
                _activeRunConversationStartIndex = _conversation.Count;
                _pendingSteerInputs.Clear();
                admitted = true;
            }
            finally { _stateGate.Release(); }
            trace = StartRunTrace(run.Id, options);
            // The forwarding callback only signals the one retained worker. It never synchronously
            // traverses provider callbacks, and its own disposal is joined before source release.
            callerRegistration = cancellationToken.UnsafeRegister(static state => ((ActiveRun)state!).SignalCancellation(), run);
            run.Body = ExecuteRunAsync(options, run.Id, run.Cancellation, run);
            return await run.Body.ConfigureAwait(false);
        }
        catch (Exception ex) { failure = ex; throw; }
        finally
        {
            EndRunTrace(trace, failure);
            ForgetMaskedStreams(run.Id);
            run.Finish = FinishRunAsync(run, admitted, options.RunLifecycle, callerRegistration, failure);
            try { await run.Finish.ConfigureAwait(false); }
            catch (Exception cleanup)
            {
                if (AgentDependencyRetentionException.Contains(cleanup)) operation.Retain(cleanup, run);
                throw;
            }
        }
    }

    private (string? ModelId, AgentReasoningEffort? ReasoningEffort, bool IsModelOverridden, bool IsTemporaryOverride) ResolveRunModelAndEffort(AgentSendOptions options)
    {
        var baseModelId = NormalizeOptionalText(_options.Model) ?? NormalizeOptionalText(_summary.ModelId);
        var overrideModelId = NormalizeOptionalText(options.ModelOverride);
        var effectiveModelId = overrideModelId ?? baseModelId;
        var isModelOverridden = overrideModelId is not null && !string.Equals(overrideModelId, baseModelId, StringComparison.OrdinalIgnoreCase);
        var hasEffortOverride = options.HasReasoningEffortOverride || options.ReasoningEffortOverride is not null;
        var effectiveEffort = hasEffortOverride
            ? options.ReasoningEffortOverride
            : _options.ReasoningEffort;
        var isEffortOverridden = hasEffortOverride && effectiveEffort != _options.ReasoningEffort;
        var isTemporaryOverride = isModelOverridden || isEffortOverridden || options.ContextSizeOverride is not null;
        return (effectiveModelId, effectiveEffort, isModelOverridden, isTemporaryOverride);
    }

    // Starts the spans of a run when something records them (an OpenTelemetry exporter the user asked for).
    private AgentRunTrace? StartRunTrace(AgentRunId runId, AgentSendOptions options)
    {
        if (!AgentTelemetry.Source.HasListeners())
        {
            return null;
        }

        var (effectiveModelId, effectiveEffort, _, _) = ResolveRunModelAndEffort(options);
        var trace = AgentRunTrace.Start(new AgentRunTraceInfo(
            SessionId,
            _telemetryProviderName,
            _providerKey,
            effectiveModelId,
            effectiveEffort?.ToString().ToLowerInvariant(),
            NormalizeOptionalText(_options.AgentPromptId),
            OpenTelemetryEnvironment.CapturesMessageContent(TelemetryVariable)), runId);
        _runTrace = trace;
        return trace;
    }

    private void EndRunTrace(AgentRunTrace? trace, Exception? failure)
    {
        if (trace is null)
        {
            return;
        }

        Interlocked.CompareExchange(ref _runTrace, null, trace);
        trace.End(failure);
    }

    private async Task<AgentRunId> ExecuteRunAsync(AgentSendOptions options, AgentRunId runId, CancellationTokenSource linkedCts, ActiveRun run)
    {
        try
        {
            // First, before anything of the run can fail or be aborted: an admitted run answers the suggestion, however it ends.
            await ForgetPromptSuggestionAsync().ConfigureAwait(false);
            if (options.RunLifecycle is { } lifecycle)
            {
                await run.Start.RunAsync(lifecycle, runId, linkedCts.Token).ConfigureAwait(false);
            }
            linkedCts.Token.ThrowIfCancellationRequested();
            // A provider that starts a process in a folder that is gone reports it as a failure of its executable.
            if (!string.IsNullOrWhiteSpace(_summary.WorktreeDirectory) && !Directory.Exists(_summary.WorktreeDirectory))
                throw new InvalidOperationException($"The git worktree this session works in, '{_summary.WorktreeDirectory}', no longer exists.");
            var fileChangeTracker = new AgentTurnFileChangeTracker(_summary.ExecutionDirectory);
            // Read once: the run is asked for a suggestion, and tells it, or neither.
            var suggestsNextPrompt = SuggestsNextPrompt();
            string? nextPrompt = null;
            var (runModelId, runEffort, isModelOverridden, isTemporaryOverride) = ResolveRunModelAndEffort(options);
            _activeRunModelId = runModelId;
            _activeRunContextSize = options.ContextSizeOverride ?? _contextSize;
            _activeRunIsTemporaryOverride = isTemporaryOverride;
            var instructionBundle = AgentInstructionComposer.Compose(_options, GetPromptIntegratedLoadedSkills(), SessionInstructions(suggestsNextPrompt));
            await AppendInstructionWarningsAsync(instructionBundle, runId, linkedCts.Token).ConfigureAwait(false);
            var requestDeveloperInstructions = CombineDeveloperInstructions(
                instructionBundle.DeveloperInstructions,
                instructionBundle.RuntimeContext);
            var effectiveRunEffort = await AppendModelSelectionEventAsync(runId, runModelId, runEffort, isModelOverridden, isTemporaryOverride, options.ContextSizeOverride, linkedCts.Token).ConfigureAwait(false);
            // The journal records the whole prompt: the instructions of the session too, which the provider is sent last.
            await AppendSystemPromptEventIfChangedAsync(
                    runId,
                    instructionBundle.SystemMessage,
                    CombineDeveloperInstructions(requestDeveloperInstructions, instructionBundle.SessionInstructions ?? string.Empty),
                    instructionBundle.InstructionHash,
                    linkedCts.Token)
                .ConfigureAwait(false);
            await AppendUserMessageAsync(options.Input, runId, options.AskId, linkedCts.Token, options.SourceSessionId, options.Provenance,
                options.IsProviderInitiated, options.IsNonHumanCaller).ConfigureAwait(false);

            _state = _state with
            {
                InstructionHash = instructionBundle.InstructionHash,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await _store.UpsertStateAsync(_state, linkedCts.Token).ConfigureAwait(false);

            var permissionRequestHandler = MaskedPermissions(options.OnPermissionRequest ?? _options.OnPermissionRequest);
            var userInputRequestHandler = options.OnUserInputRequest ?? _options.OnUserInputRequest;
            // A provider that runs tools itself answers its own permission prompts and questions through the run.
            var providerToolHost = _turnExecutor as IAgentProviderToolHost;
            // A session whose tools must run elsewhere (in a sandbox) does not start a run whose tools would run here.
            if (_options.BuiltInToolRouter is { } router
                && await router.RefuseRunAsync(providerToolHost is not null, linkedCts.Token).ConfigureAwait(false) is { } refusal)
                throw new InvalidOperationException(refusal);
            var allTools = Intercepted(WithoutDisabledTools(AppendSendTools(BuildAvailableTools(permissionRequestHandler,
                userInputRequestHandler, options.EnableUserInputTool), options.AdditionalTools)));
            var modelInfo = await ResolveModelInfoAsync(isModelOverridden ? runModelId : null, options.ContextSizeOverride, linkedCts.Token).ConfigureAwait(false);
            var toolMap = AgentToolBridge.CreateDefinitionMap(allTools);
            var wrap = _options.CreatePluginToolWrapperAsync is { } createWrapper
                ? await createWrapper(SessionId, linkedCts.Token).ConfigureAwait(false) : null;
            var runTools = new AgentRunTools(toolMap, wrap, IsDisabled)
            {
                Interactive = !options.IsNonHumanCaller && !options.IsRelayed && !options.IsProviderInitiated
                    && options.SourceSessionId is null && options.Provenance is null && options.AskId is null,
            };
            run.Tools = runTools;
            if (run.Relayed) runTools.Interactive = false;
            var toolRun = new ToolCallRun(runId, fileChangeTracker, instructionBundle, modelInfo, runTools, linkedCts.Token) { Tools = toolMap, Intercept = InterceptedTool };
            using var endToolRun = new ToolRunEnd(toolRun);
            providerToolHost?.AttachRun(new AgentProviderRunContext(SessionId, runId, permissionRequestHandler,
                options.EnableUserInputTool ? userInputRequestHandler : null, options.IsProviderInitiated,
                options.OnConversationHeld ?? _options.OnConversationHeld)
            {
                OnInteractiveAsk = options.OnInteractiveAsk ?? _options.OnInteractiveAsk,
                Tools = allTools,
                RunUnmatchedToolAsync = (definition, arguments, token) => RunUnmatchedProviderToolAsync(toolRun, definition, arguments, token),
            });

            while (true)
            {
                // A tool call of the previous step may have registered tools (an MCP server it activated):
                // this request offers them, so the model goes on in the same turn.
                if (runTools.Take() is { Count: > 0 } addedTools)
                {
                    // A tool registered again under a name of the run (a plugin that was built again) takes its place.
                    var updates = Intercepted(WithoutDisabledTools(addedTools)).ToDictionary(static tool => AgentToolBridge.GetRegisteredToolName(tool.Spec.Name), StringComparer.Ordinal);
                    // Replace in place: moving a tool past another with the same truncated name changes both aliases.
                    var next = new List<AgentToolDefinition>(allTools.Count + updates.Count);
                    foreach (var (name, tool) in toolMap)
                        next.Add(updates.Remove(name, out var replacement) ? replacement : tool);
                    next.AddRange(updates.Values);
                    allTools = next;
                    toolMap = AgentToolBridge.CreateDefinitionMap(allTools);
                    toolRun.Tools = toolMap;
                }

                _ = await AppendPendingSteerInputsAsync(runId, linkedCts.Token).ConfigureAwait(false);
                await RefreshEstimatedUsageAsync(
                        runId,
                        instructionBundle.SystemMessage,
                        instructionBundle.DeveloperInstructions,
                        modelInfo,
                        linkedCts.Token)
                    .ConfigureAwait(false);

                await MaybeCompactForThresholdAsync(
                        runId,
                        instructionBundle.SystemMessage,
                        instructionBundle.DeveloperInstructions,
                        modelInfo,
                        AgentCompactionTrigger.Threshold,
                        linkedCts.Token,
                        modelIdOverride: isModelOverridden ? runModelId : null)
                    .ConfigureAwait(false);

                var turnRequest = CreateTurnRequest(
                    runId,
                    instructionBundle.SystemMessage,
                    requestDeveloperInstructions,
                    instructionBundle.SessionInstructions,
                    modelInfo,
                    allTools,
                    modelIdOverride: isModelOverridden ? runModelId : null,
                    reasoningEffortOverride: effectiveRunEffort,
                    hasReasoningEffortOverride: true,
                    contextSizeOverride: options.ContextSizeOverride,
                    isTemporaryModelOverride: isTemporaryOverride);
                var response = await ExecuteTurnWithOverflowRecoveryAsync(
                        turnRequest,
                        runId,
                        instructionBundle.SystemMessage,
                        instructionBundle.DeveloperInstructions,
                        modelInfo,
                        linkedCts.Token,
                        modelIdOverride: isModelOverridden ? runModelId : null)
                    .ConfigureAwait(false);

                // The suggestion is the one of the last answer: an answer without one suggests nothing.
                nextPrompt = await AppendAssistantMessageAsync(
                        response,
                        runId,
                        instructionBundle.SystemMessage,
                        instructionBundle.DeveloperInstructions,
                        modelInfo,
                        linkedCts.Token)
                    .ConfigureAwait(false);

                var toolCalls = response.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().ToArray();
                if (toolCalls.Length == 0)
                {
                    if (response.RequiresProviderFollowUp)
                    {
                        continue;
                    }

                    if (await AppendPendingSteerInputsAsync(runId, linkedCts.Token).ConfigureAwait(false))
                    {
                        continue;
                    }

                    await AppendTurnDiffUpdatedAsync(fileChangeTracker, runId, linkedCts.Token).ConfigureAwait(false);
                    if (RunEnding is { } ending) await ending(runId).ConfigureAwait(false);
                    // What steered the run since its last look (the answer of a child) was told it was taken: the run goes on
                    // with it rather than dropping it as it ends.
                    if (!await CompleteActiveTurnAsync(runId, CancellationToken.None, whenNothingSteers: true).ConfigureAwait(false))
                    {
                        continue;
                    }

                    await RefreshEstimatedUsageAsync(
                            runId,
                            instructionBundle.SystemMessage,
                            instructionBundle.DeveloperInstructions,
                            modelInfo,
                            linkedCts.Token)
                        .ConfigureAwait(false);
                    await MaybeCompactForThresholdAsync(
                            runId,
                            instructionBundle.SystemMessage,
                            instructionBundle.DeveloperInstructions,
                            modelInfo,
                            AgentCompactionTrigger.Threshold,
                            linkedCts.Token,
                            modelIdOverride: isModelOverridden ? runModelId : null)
                        .ConfigureAwait(false);

                    var idleEvent = new AgentSessionUpdateEvent(
                        ProviderId,
                        SessionId,
                        DateTimeOffset.UtcNow,
                        runId,
                        AgentSessionUpdateKind.Idle,
                        null,
                        Usage: _state.Usage);
                    await AppendEventsAsync([idleEvent], linkedCts.Token).ConfigureAwait(false);
                    // After the idle event: those who listen take a suggestion only between the runs.
                    if (suggestsNextPrompt) await PublishPromptSuggestionAsync(nextPrompt, runId).ConfigureAwait(false);
                    return runId;
                }

                await RunToolCallsAsync(toolRun, toolCalls, toolMap, providerToolHost, response.UnrunnableToolCalls, linkedCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            var originalBodyFailure = run.Start.PublicationFailure ?? ex;
            run.OriginalBodyFailure = originalBodyFailure;
            run.ErrorPublication = AppendRunErrorAsync(runId, originalBodyFailure);
            try { await run.ErrorPublication.ConfigureAwait(false); }
            catch (Exception publicationFailure) { throw new AggregateException(ex, publicationFailure); }
            throw;
        }
    }

    /// <summary>What the tool calls of a run share.</summary>
    private sealed record ToolCallRun(
        AgentRunId RunId,
        AgentTurnFileChangeTracker FileChanges,
        AgentInstructionBundle Instructions,
        AgentModelInfo? ModelInfo,
        AgentRunTools RunTools,
        CancellationToken CancellationToken)
    {
        private volatile IReadOnlyDictionary<string, AgentToolDefinition> _tools = new Dictionary<string, AgentToolDefinition>(StringComparer.Ordinal);
        private volatile bool _ended;

        /// <summary>Gets or sets the tools of the run, by the name the model is given.</summary>
        public IReadOnlyDictionary<string, AgentToolDefinition> Tools { get => _tools; set => _tools = value; }

        /// <summary>Gets or sets whether the run ended: a script that goes on in the background no longer adds to its diff.</summary>
        public bool Ended { get => _ended; set => _ended = value; }

        /// <summary>Gets the gate of <see cref="FileChanges"/>, which the calls of the run and the calls of their scripts share.</summary>
        public SemaphoreSlim FileChangesGate { get; } = new(1, 1);

        /// <summary>Gets what gives a tool registered during the run the tool hooks of the session.</summary>
        public Func<AgentToolDefinition, AgentToolDefinition> Intercept { get; init; } = static tool => tool;

        /// <summary>Finds a tool of the run by its name, also one a call registered since the last model request.</summary>
        public AgentToolDefinition? Resolve(string toolName)
            => RunTools.FindPending(toolName) is { } pending ? Intercept(pending)
                : Tools.GetValueOrDefault(AgentToolBridge.GetRegisteredToolName(toolName));
    }

    private static readonly JsonElement UnknownToolInputSchema = JsonDocument.Parse("{\"type\":\"object\"}").RootElement.Clone();

    private static AgentToolDefinition CreateUnknownToolDefinition(string name, IEnumerable<string> tools)
    {
        var message = $"There is no tool named '{name}'. The tools are: {string.Join(", ", tools.Order(StringComparer.Ordinal))}.";
        return new AgentToolDefinition(
            new AgentToolSpec(HarnessToolCallBridge.SanitizeName(name), message, UnknownToolInputSchema),
            (_, _) => Task.FromResult(new AgentToolResult(false, [new AgentToolResultItem.Text(message)], message)));
    }

    // Runs the tool calls of an assistant message. The session runs its tools one after the other, in their order.
    // A provider that runs tools itself may run several of them at the same time: such a call is shown from when
    // the provider says it starts, and at the latest when the calls before it ended.
    private async Task RunToolCallsAsync(
        ToolCallRun run,
        IReadOnlyList<AgentMessagePart.ToolCall> toolCalls,
        IReadOnlyDictionary<string, AgentToolDefinition> toolMap,
        IAgentProviderToolHost? providerToolHost,
        IReadOnlyDictionary<string, string>? unrunnableToolCalls,
        CancellationToken cancellationToken)
    {
        // What the calls record (events, conversation, file changes) is written by one of them at a time.
        using var gate = new SemaphoreSlim(1, 1);
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = new List<Task>();
        // The last call that changes each file: a later call that changes the same file waits for it.
        var changing = new Dictionary<string, Task>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try
        {
            foreach (var toolCall in toolCalls)
            {
                toolMap.TryGetValue(toolCall.Name, out var toolDefinition);
                if (providerToolHost is not null)
                {
                    toolDefinition = providerToolHost.ResolveTool(SessionId, toolCall, toolDefinition) ?? toolDefinition;
                }

                // A tool the model was not given (a name it made up) does not end the run: the result of the call tells it
                // so, with the tools it has, as for a call whose arguments could not be read.
                toolDefinition ??= CreateUnknownToolDefinition(toolCall.Name,
                    toolMap.Where(static pair => pair.Value.Spec.Exposure != AgentToolExposure.Scripts).Select(static pair => pair.Key));

                // Resolve harness-native calls first. Script-only handlers stay in the map for nested invocations only.
                var refusal = toolDefinition.Spec.Exposure == AgentToolExposure.Scripts
                    ? $"'{toolCall.Name}' is a script-only tool. Call it through exec, not directly."
                    : unrunnableToolCalls?.GetValueOrDefault(toolCall.CallId);
                if (refusal is not null)
                {
                    toolDefinition = toolDefinition with
                    {
                        Handler = (_, _) => Task.FromResult(new AgentToolResult(false, [new AgentToolResultItem.Text(refusal)], refusal)),
                    };
                }

                var before = running.Count == 0 ? Task.CompletedTask : Task.WhenAll(running);
                if (providerToolHost?.WhenToolStarts(SessionId, toolCall) is { } started)
                {
                    var files = GetTrackedFileMutationPaths(providerToolHost.GetCurrentToolCall(SessionId, toolCall) ?? toolCall, _summary.ExecutionDirectory);
                    var sameFiles = files.Select(file => changing.GetValueOrDefault(file)).OfType<Task>().Distinct().ToArray();
                    var call = RunStartedToolCallAsync(run, toolCall, toolDefinition, providerToolHost, started, before,
                        sameFiles.Length == 0 ? Task.CompletedTask : Task.WhenAll(sameFiles), gate, batch);
                    running.Add(call);
                    foreach (var file in files)
                    {
                        changing[file] = call;
                    }

                    continue;
                }

                await before.ConfigureAwait(false);
                await RunToolCallAsync(run, toolCall, toolDefinition, providerToolHost, gate, batch.Token).ConfigureAwait(false);
            }

            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch
        {
            // A call failed, or the run is cancelled: the others are not left running, and end before this returns.
            await batch.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
            catch
            {
                // The first failure is the one reported.
            }

            throw;
        }
    }

    private async Task RunStartedToolCallAsync(
        ToolCallRun run,
        AgentMessagePart.ToolCall toolCall,
        AgentToolDefinition toolDefinition,
        IAgentProviderToolHost? providerToolHost,
        Task started,
        Task before,
        Task sameFiles,
        SemaphoreSlim gate,
        CancellationTokenSource batch)
    {
        try
        {
            // A call that changes a file starts once the call that changes the same file before it has recorded
            // what it did: the provider can start the second while the first is being recorded, and each call
            // must show its own change of the file, not the one of the next call with it.
            await sameFiles.WaitAsync(batch.Token).ConfigureAwait(false);
            await Task.WhenAny(started, before).WaitAsync(batch.Token).ConfigureAwait(false);
            batch.Token.ThrowIfCancellationRequested();
            await RunToolCallAsync(run, toolCall, toolDefinition, providerToolHost, gate, batch.Token).ConfigureAwait(false);
        }
        catch
        {
            await batch.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Whether a tool result is still, as it was recorded, in the conversation the model is sent.
    private bool IsInConversation(AgentMessagePart.ToolResult result)
    {
        for (var index = _conversation.Count - 1; index >= 0; index--)
        {
            if (_conversation[index].Role == AgentConversationRole.Tool && _conversation[index].Parts.Any(part => ReferenceEquals(part, result)))
            {
                return true;
            }
        }

        return false;
    }

    private async Task RunToolCallAsync(
        ToolCallRun run,
        AgentMessagePart.ToolCall toolCall,
        AgentToolDefinition toolDefinition,
        IAgentProviderToolHost? providerToolHost,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        var initialToolCall = toolCall;
        // Keep the activity kind consistent with the Requested event already emitted for this ActivityId so live
        // projections never orphan an in-flight ToolCall row if late arguments reclassify it as a skill activation.
        var activityKind = IsSkillActivationTool(initialToolCall)
            ? AgentActivityKind.Skill
            : AgentActivityKind.ToolCall;
        var toolOutputContentId = $"{initialToolCall.CallId}:output";
        var trackedModifiedFiles = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        AgentTurnFileChangeTracker? toolFileChangeTracker = null;
        var lastPersistedToolCall = initialToolCall;

        // Subscribe atomically before emitting Started so no provider update can slip into a race gap.
        var updateGate = new Lock();
        var currentToolCall = initialToolCall;
        var startedEmitted = false;
        var queuedBeforeStart = false;
        var updatesClosed = false;
        var updateTail = Task.CompletedTask;

        async Task CaptureNewMutationPathsLockedAsync(AgentMessagePart.ToolCall candidate, CancellationToken token)
        {
            var newPaths = GetTrackedFileMutationPaths(candidate, _summary.ExecutionDirectory)
                .Where(path => trackedModifiedFiles.Add(path))
                .ToArray();
            if (newPaths.Length == 0)
            {
                return;
            }

            toolFileChangeTracker ??= new AgentTurnFileChangeTracker(_summary.ExecutionDirectory);
            await toolFileChangeTracker.CaptureBeforeAsync(newPaths, token).ConfigureAwait(false);
            await run.FileChangesGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await run.FileChanges.CaptureBeforeAsync(newPaths, token).ConfigureAwait(false);
            }
            finally
            {
                run.FileChangesGate.Release();
            }
        }

        AgentRawEvent? TryRecordToolCallUpdateLocked(AgentMessagePart.ToolCall candidate)
        {
            if (string.Equals(candidate.Name, lastPersistedToolCall.Name, StringComparison.Ordinal) &&
                JsonElement.DeepEquals(candidate.Arguments, lastPersistedToolCall.Arguments))
            {
                return null;
            }

            var maskedRecord = MaskToolCallUpdate(new AgentToolCallUpdateRecord(candidate.CallId, candidate.Name, candidate.Arguments));
            ApplyToolCallUpdate(_conversation, maskedRecord);
            lastPersistedToolCall = candidate;
            return new AgentRawEvent(
                ProviderId,
                SessionId,
                DateTimeOffset.UtcNow,
                ToolCallUpdateEventType,
                JsonSerializer.SerializeToElement(maskedRecord, AgentJsonSerializerContext.Default.AgentToolCallUpdateRecord),
                run.RunId);
        }

        AgentMessagePart.ToolCall? snapshotAtSubscribe = null;
        IDisposable? updateSubscription = providerToolHost?.SubscribeToolCallUpdates(SessionId, initialToolCall, updated =>
        {
            lock (updateGate)
            {
                if (updatesClosed)
                {
                    return;
                }

                currentToolCall = updated;
                if (!startedEmitted)
                {
                    queuedBeforeStart = true;
                    return;
                }

                var previous = updateTail;
                updateTail = EmitToolCallUpdatedAsync(
                    previous,
                    run,
                    updated,
                    activityKind,
                    TryRecordToolCallUpdateLocked,
                    CaptureNewMutationPathsLockedAsync,
                    gate,
                    cancellationToken);
            }
        }, out snapshotAtSubscribe);
        if (snapshotAtSubscribe is not null)
        {
            lock (updateGate)
            {
                if (!queuedBeforeStart)
                {
                    currentToolCall = snapshotAtSubscribe;
                }
            }
        }

        // A read of lines the model has in its conversation, of a file unchanged since, is answered with a note.
        var isRead = string.Equals(toolDefinition.Spec.Name, ReadFileToolName, StringComparison.Ordinal);
        string? knownRead = null;
        AgentReadFileGuard.FileStamp? readStamp = null;

        AgentToolResult result;
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (updateGate)
                {
                    toolCall = currentToolCall;
                    startedEmitted = true;
                }

                if (isRead)
                {
                    knownRead = _readFileGuard.TryAnswer(toolCall.Arguments, _summary.ExecutionDirectory, IsInConversation, out readStamp);
                }

                var started = new AgentActivityEvent(
                    ProviderId,
                    SessionId,
                    DateTimeOffset.UtcNow,
                    run.RunId,
                    activityKind,
                    AgentActivityPhase.Started,
                    toolCall.CallId,
                    null,
                    toolCall.Name,
                    null,
                    CreateToolCallDetails(toolCall, _summary.ExecutionDirectory));
                var startUpdateEvent = TryRecordToolCallUpdateLocked(toolCall);
                if (startUpdateEvent is not null)
                {
                    await AppendEventsAsync([startUpdateEvent, started], cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await AppendEventsAsync([started], cancellationToken).ConfigureAwait(false);
                }

                await CaptureNewMutationPathsLockedAsync(toolCall, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }

            result = knownRead is not null ? new AgentToolResult(true, [new AgentToolResultItem.Text(knownRead)]) : await toolDefinition.Handler(
                    new AgentToolInvocation(
                        ProviderId,
                        SessionId,
                        toolCall.CallId,
                        toolDefinition.Spec.Name,
                        toolCall.Arguments,
                        async (update, progressToken) =>
                        {
                            if (string.IsNullOrEmpty(update.Delta))
                            {
                                return;
                            }

                            await gate.WaitAsync(progressToken).ConfigureAwait(false);
                            try
                            {
                                var deltaEvent = new AgentContentDeltaEvent(
                                    ProviderId,
                                    SessionId,
                                    DateTimeOffset.UtcNow,
                                    run.RunId,
                                    AgentContentKind.ToolOutput,
                                    toolOutputContentId,
                                    toolCall.CallId,
                                    update.Delta,
                                    update.Details);
                                await AppendEventsAsync([deltaEvent], AgentEventPersistenceMode.TransientOnly, progressToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                gate.Release();
                            }
                        }) { RunTools = run.RunTools, Tools = new NestedToolInvoker(this, run, () => Volatile.Read(ref currentToolCall)) },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            result = CreateToolExecutionFailureResult(toolCall.Name, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = CreateToolExecutionFailureResult(toolCall.Name, ex);
        }
        finally
        {
            Task pendingUpdates;
            lock (updateGate)
            {
                updatesClosed = true;
                pendingUpdates = updateTail;
            }

            updateSubscription?.Dispose();
            try
            {
                await pendingUpdates.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        toolCall = Volatile.Read(ref currentToolCall);
        if (providerToolHost?.GetCurrentToolCall(SessionId, toolCall) is { } currentAtEnd)
        {
            toolCall = currentAtEnd;
        }

        // A secret of the machine a tool wrote is masked before the model, the journal or the user see it.
        result = SecretMasker?.MaskResult(result) ?? result;

        // The calls its script made are in the journal before the call itself ends there.
        await WriteNestedRecordsAsync().ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rawToolCallUpdateEvent = TryRecordToolCallUpdateLocked(toolCall);

            if (trackedModifiedFiles.Count > 0)
            {
                var trackedPaths = trackedModifiedFiles.ToArray();
                if (toolFileChangeTracker is not null)
                {
                    await toolFileChangeTracker.CaptureAfterAsync(trackedPaths, cancellationToken).ConfigureAwait(false);
                }

                await run.FileChangesGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await run.FileChanges.CaptureAfterAsync(trackedPaths, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    run.FileChangesGate.Release();
                }
            }

            var toolDiff = toolFileChangeTracker?.CreateUnifiedDiff();

            // An image the tool returned is checked, resized when needed and saved beside the journal. The value meant for
            // scripts is neither sent to the model nor journaled: a direct call of the model has no use for it. The text
            // meant for the user (the whole output of a command the model has the head and tail of) is its output alone.
            var display = result.Display;
            var readValue = result.Structured;
            result = await _toolImages.PrepareAsync(result with { Structured = null, Display = null }, run.ModelInfo, cancellationToken).ConfigureAwait(false);
            var modelVisibleResult = CreateModelVisibleToolResult(
                toolCall,
                result,
                run.Instructions.SystemMessage,
                run.Instructions.DeveloperInstructions,
                run.ModelInfo);
            // The view of an MCP App is recorded once, with the end of the call: the conversation and the output do not carry it.
            // Nor do the details of the tool hooks, which are for the host.
            var withoutApp = result.App is null ? result : result with { App = null };
            var toolResultPart = new AgentMessagePart.ToolResult(
                toolCall.CallId,
                modelVisibleResult.App is null && modelVisibleResult.Details is null ? modelVisibleResult : modelVisibleResult with { App = null, Details = null });
            var toolMessage = new AgentConversationMessage(AgentConversationRole.Tool, [toolResultPart]);
            _conversation.Add(toolMessage);
            // A read is known once the model has all of it: not a read the session cut to fit the context.
            if (readStamp is { } stamp && result.Success && readValue is { } value && ReferenceEquals(modelVisibleResult, result)
                && result.Items is [AgentToolResultItem.Text readText])
            {
                _readFileGuard.Record(stamp, toolCall.CallId, value, readText.Value, toolResultPart);
            }

            var completed = new AgentActivityEvent(
                ProviderId,
                SessionId,
                DateTimeOffset.UtcNow,
                run.RunId,
                activityKind,
                result.Success ? AgentActivityPhase.Completed : AgentActivityPhase.Failed,
                toolCall.CallId,
                null,
                toolCall.Name,
                result.Error,
                CreateToolResultDetails(toolCall, result, _summary.ExecutionDirectory, toolDiff));
            var rawToolEvent = new AgentRawEvent(
                ProviderId,
                SessionId,
                DateTimeOffset.UtcNow,
                ToolMessageEventType,
                SerializeLocalMessage(toolMessage),
                run.RunId);
            AgentRawEvent? rawSkillActivationEvent = null;
            if (result.Success && IsSkillActivationTool(toolCall))
            {
                var activatedSkill = TryCreateLoadedSkillState(toolCall, result);
                if (activatedSkill is not null)
                {
                    _state = _state with
                    {
                        LoadedSkills = MergeLoadedSkill(_state.LoadedSkills, activatedSkill),
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                    rawSkillActivationEvent = new AgentRawEvent(
                        ProviderId,
                        SessionId,
                        DateTimeOffset.UtcNow,
                        SkillActivationEventType,
                        JsonSerializer.SerializeToElement(activatedSkill, AgentJsonSerializerContext.Default.AgentLoadedSkillState),
                        run.RunId);
                }
            }

            var toolOutputText = new AgentContentCompletedEvent(
                ProviderId,
                SessionId,
                DateTimeOffset.UtcNow,
                run.RunId,
                AgentContentKind.ToolOutput,
                toolOutputContentId,
                toolCall.CallId,
                display ?? RenderToolResult(result),
                CreateToolResultDetails(toolCall, withoutApp, _summary.ExecutionDirectory, toolDiff));
            // The tools the call loaded into the session are journaled with it, in a form no provider owns, so that a
            // resumed session, whatever its provider, loads them again.
            AgentRawEvent? rawToolLoadEvent = null;
            if (run.RunTools.TakeLoaded() is { Count: > 0 } loaded && loaded.Except(_state.LoadedTools, StringComparer.Ordinal).ToArray() is { Length: > 0 } newlyLoaded)
            {
                _state = _state with
                {
                    LoadedTools = [.. _state.LoadedTools, .. newlyLoaded],
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                rawToolLoadEvent = new AgentRawEvent(
                    ProviderId,
                    SessionId,
                    DateTimeOffset.UtcNow,
                    ToolLoadEventType,
                    JsonSerializer.SerializeToElement(new AgentToolLoadRecord(newlyLoaded), AgentJsonSerializerContext.Default.AgentToolLoadRecord),
                    run.RunId);
            }

            var events = new List<AgentEvent>(6);
            if (rawToolCallUpdateEvent is not null) events.Add(rawToolCallUpdateEvent);
            events.Add(rawToolEvent);
            if (rawSkillActivationEvent is not null) events.Add(rawSkillActivationEvent);
            if (rawToolLoadEvent is not null) events.Add(rawToolLoadEvent);
            events.Add(completed);
            events.Add(toolOutputText);
            await AppendEventsAsync(events, cancellationToken).ConfigureAwait(false);
            if (rawSkillActivationEvent is not null || rawToolLoadEvent is not null)
            {
                await _store.UpsertStateAsync(_state, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task EmitToolCallUpdatedAsync(
        Task previous,
        ToolCallRun run,
        AgentMessagePart.ToolCall updated,
        AgentActivityKind activityKind,
        Func<AgentMessagePart.ToolCall, AgentRawEvent?> tryRecordUpdateLocked,
        Func<AgentMessagePart.ToolCall, CancellationToken, Task> captureNewMutationPathsLockedAsync,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // An earlier progress write failure does not prevent a newer update from being emitted.
        }

        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var rawUpdate = tryRecordUpdateLocked(updated);
                if (rawUpdate is null)
                {
                    return;
                }

                await captureNewMutationPathsLockedAsync(updated, cancellationToken).ConfigureAwait(false);
                var progressed = new AgentActivityEvent(
                    ProviderId,
                    SessionId,
                    DateTimeOffset.UtcNow,
                    run.RunId,
                    activityKind,
                    AgentActivityPhase.Progressed,
                    updated.CallId,
                    null,
                    updated.Name,
                    null,
                    CreateToolCallDetails(updated, _summary.ExecutionDirectory));
                await AppendEventsAsync([rawUpdate, progressed], cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // Runs an already-exposed MCP tool call that did not match any announced tool call while this run is active,
    // preserving the active run's tools, hooks, cancellation and parent activity ownership; returns an interrupted
    // failure if the run was aborted, or null once the run ended normally so out-of-turn calls stay detached.
    private async Task<AgentToolResult?> RunUnmatchedProviderToolAsync(
        ToolCallRun run,
        AgentToolDefinition definition,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (run.CancellationToken.IsCancellationRequested)
        {
            return new AgentToolResult(false, [new AgentToolResultItem.Text("The tool call was interrupted.")], "The tool call was interrupted.");
        }

        if (run.Ended)
        {
            return null;
        }

        var callId = $"harness-mcp-{Guid.NewGuid():N}";
        var syntheticCall = new AgentMessagePart.ToolCall(callId, definition.Spec.Name, arguments);
        var activityKind = IsSkillActivationTool(syntheticCall) ? AgentActivityKind.Skill : AgentActivityKind.ToolCall;
        var outputContentId = $"{callId}:output";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.CancellationToken);

        var started = new AgentActivityEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            run.RunId,
            activityKind,
            AgentActivityPhase.Started,
            callId,
            null,
            definition.Spec.Name,
            null,
            CreateToolCallDetails(syntheticCall, _summary.ExecutionDirectory));
        await AppendEventsAsync([started], linked.Token).ConfigureAwait(false);

        AgentToolResult result;
        try
        {
            result = await definition.Handler(
                    new AgentToolInvocation(ProviderId, SessionId, callId, definition.Spec.Name, arguments)
                    {
                        RunTools = run.RunTools,
                        Tools = new NestedToolInvoker(this, run, () => syntheticCall),
                    },
                    linked.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var cancelled = new AgentToolResult(false, [new AgentToolResultItem.Text("The tool call was interrupted.")], "The tool call was interrupted.");
            await AppendUnmatchedEndAsync(run, syntheticCall, activityKind, outputContentId, cancelled, AgentActivityPhase.Canceled).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
        {
            var interrupted = new AgentToolResult(false, [new AgentToolResultItem.Text("The tool call was interrupted.")], "The tool call was interrupted.");
            await AppendUnmatchedEndAsync(run, syntheticCall, activityKind, outputContentId, interrupted, AgentActivityPhase.Canceled).ConfigureAwait(false);
            return interrupted;
        }
        catch (OperationCanceledException ex)
        {
            // Internal timeout or cancellation from the tool itself while neither caller token was cancelled.
            result = CreateToolExecutionFailureResult(definition.Spec.Name, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = CreateToolExecutionFailureResult(definition.Spec.Name, ex);
        }

        result = SecretMasker?.MaskResult(result) ?? result;
        await WriteNestedRecordsAsync().ConfigureAwait(false);
        await AppendUnmatchedEndAsync(
                run,
                syntheticCall,
                activityKind,
                outputContentId,
                result,
                result.Success ? AgentActivityPhase.Completed : AgentActivityPhase.Failed)
            .ConfigureAwait(false);
        return result;
    }

    private async Task AppendUnmatchedEndAsync(
        ToolCallRun run,
        AgentMessagePart.ToolCall syntheticCall,
        AgentActivityKind activityKind,
        string outputContentId,
        AgentToolResult result,
        AgentActivityPhase phase)
    {
        var withoutApp = result.App is null ? result : result with { App = null };
        var completed = new AgentActivityEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            run.RunId,
            activityKind,
            phase,
            syntheticCall.CallId,
            null,
            syntheticCall.Name,
            result.Error,
            CreateToolResultDetails(syntheticCall, result, _summary.ExecutionDirectory));
        var output = new AgentContentCompletedEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            run.RunId,
            AgentContentKind.ToolOutput,
            outputContentId,
            syntheticCall.CallId,
            result.Display ?? RenderToolResult(result),
            CreateToolResultDetails(syntheticCall, withoutApp, _summary.ExecutionDirectory));
        await AppendEventsAsync([completed, output], CancellationToken.None).ConfigureAwait(false);
    }

    private AgentToolCallUpdateRecord MaskToolCallUpdate(AgentToolCallUpdateRecord record)
    {
        if (SecretMasker is not { IsEmpty: false } masker)
        {
            return record;
        }

        var raw = record.Arguments.GetRawText();
        var maskedJson = masker.MaskJson(raw);
        if (ReferenceEquals(maskedJson, raw))
        {
            return record;
        }

        using var document = JsonDocument.Parse(maskedJson);
        return record with { Arguments = document.RootElement.Clone() };
    }

    private static void ApplyToolCallUpdate(List<AgentConversationMessage> conversation, AgentToolCallUpdateRecord update)
    {
        for (var messageIndex = conversation.Count - 1; messageIndex >= 0; messageIndex--)
        {
            var message = conversation[messageIndex];
            if (message.Role != AgentConversationRole.Assistant)
            {
                continue;
            }

            for (var partIndex = 0; partIndex < message.Parts.Count; partIndex++)
            {
                if (message.Parts[partIndex] is AgentMessagePart.ToolCall existing &&
                    string.Equals(existing.CallId, update.CallId, StringComparison.Ordinal))
                {
                    var parts = message.Parts.ToArray();
                    parts[partIndex] = existing with { Name = update.Name, Arguments = update.Arguments.Clone() };
                    conversation[messageIndex] = message with { Parts = parts };
                    return;
                }
            }
        }
    }

    // The most of a nested call's arguments and output that its record keeps: a script can make thousands of calls,
    // and their full text is in the result the script received, not in the conversation.
    private const int NestedRecordCharacters = 16 * 1024;

    // A call that a script makes from a tool call of the run. It runs the run's own handler of the tool, so the
    // permissions, the sandbox routing and the tools the session does without stay as for a call of the model, and it
    // is recorded as an activity of the calling tool call, never as a message of the conversation: resume, forks and
    // compaction see only the call of the model. A call made after the run ended (the script went on in the
    // background) belongs to no run and adds nothing to the run's diff.
    private async Task<AgentToolResult> RunNestedToolCallAsync(
        ToolCallRun run,
        AgentMessagePart.ToolCall parent,
        string callId,
        AgentNestedToolCall call,
        CancellationToken cancellationToken)
    {
        var definition = run.Resolve(call.ToolName);
        if (definition is null || definition.Spec.Exposure == AgentToolExposure.Model || string.Equals(definition.Spec.Name, parent.Name, StringComparison.Ordinal))
        {
            var reason = definition is null
                ? $"'{call.ToolName}' is not a tool of this session."
                : $"'{call.ToolName}' cannot be called from a script.";
            return new AgentToolResult(false, [new AgentToolResultItem.Text(reason)], reason);
        }

        if (_turnExecutor is IAgentProviderScriptTools provider && provider.RefuseInScript(SessionId, definition.Spec.Name) is { } refusal)
        {
            return new AgentToolResult(false, [new AgentToolResultItem.Text(refusal)], refusal);
        }

        var ended = run.Ended;
        AgentRunId? runId = ended ? null : run.RunId;
        var toolCall = new AgentMessagePart.ToolCall(callId, definition.Spec.Name, call.Arguments);
        var name = call.DisplayName ?? definition.Spec.Name;
        AppendNestedRecords([new AgentActivityEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentActivityKind.ToolCall,
            AgentActivityPhase.Started, callId, parent.CallId, name, null, NestedDetails(CreateToolCallDetails(toolCall, _summary.ExecutionDirectory), call))]);

        var tracked = ended ? [] : GetTrackedFileMutationPaths(toolCall, _summary.ExecutionDirectory);
        AgentTurnFileChangeTracker? callChanges = null;
        if (tracked.Count > 0)
        {
            callChanges = new AgentTurnFileChangeTracker(_summary.ExecutionDirectory);
            await callChanges.CaptureBeforeAsync(tracked, cancellationToken).ConfigureAwait(false);
            await run.FileChangesGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await run.FileChanges.CaptureBeforeAsync(tracked, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                run.FileChangesGate.Release();
            }
        }

        var outputContentId = $"{callId}:output";
        AgentToolResult result;
        try
        {
            result = await definition.Handler(
                    new AgentToolInvocation(ProviderId, SessionId, callId, definition.Spec.Name, call.Arguments,
                        async (update, progressToken) =>
                        {
                            if (string.IsNullOrEmpty(update.Delta))
                            {
                                return;
                            }

                            var delta = new AgentContentDeltaEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentContentKind.ToolOutput,
                                outputContentId, callId, update.Delta, update.Details);
                            await AppendEventsAsync([delta], AgentEventPersistenceMode.TransientOnly, progressToken).ConfigureAwait(false);
                        }) { RunTools = run.RunTools, ParentToolCallId = parent.CallId, ScriptRunId = call.ScriptRunId, ScriptStepId = call.StepId },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The script stopped waiting: the record of the call still ends, so it is never shown running.
            var cancelled = new AgentToolResult(false, [new AgentToolResultItem.Text("The call was cancelled.")], "The call was cancelled.");
            AppendNestedEnd(runId, parent, toolCall, name, call, cancelled, null, outputContentId);
            throw;
        }
        catch (Exception ex)
        {
            result = CreateToolExecutionFailureResult(name, ex);
        }

        result = SecretMasker?.MaskResult(result) ?? result;
        string? diff = null;
        if (callChanges is not null)
        {
            await callChanges.CaptureAfterAsync(tracked, CancellationToken.None).ConfigureAwait(false);
            await run.FileChangesGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await run.FileChanges.CaptureAfterAsync(tracked, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                run.FileChangesGate.Release();
            }

            diff = callChanges.CreateUnifiedDiff();
        }

        AppendNestedEnd(runId, parent, toolCall, name, call, result, diff, outputContentId);
        return result;
    }

    private void AppendNestedEnd(
        AgentRunId? runId,
        AgentMessagePart.ToolCall parent,
        AgentMessagePart.ToolCall toolCall,
        string name,
        AgentNestedToolCall call,
        AgentToolResult result,
        string? diff,
        string outputContentId)
    {
        var recorded = BoundNestedResult(result with { Structured = null, App = null, Display = null });
        var details = NestedDetails(CreateToolResultDetails(toolCall, recorded, _summary.ExecutionDirectory, diff), call);
        var completed = new AgentActivityEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentActivityKind.ToolCall,
            result.Success ? AgentActivityPhase.Completed : AgentActivityPhase.Failed, toolCall.CallId, parent.CallId, name, result.Error, details);
        var output = new AgentContentCompletedEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentContentKind.ToolOutput,
            outputContentId, toolCall.CallId, RenderToolResult(recorded), details);
        AppendNestedRecords([completed, output]);
    }

    // The delay after which the records of the calls of scripts are written: a script can make many calls a second, and
    // each write of the journal also updates the session's row of the cache.
    private static readonly TimeSpan NestedRecordsDelay = TimeSpan.FromMilliseconds(200);

    // Shows records of calls of scripts at once and writes them to the journal a little later, together with those that
    // follow: one write for many calls instead of one for each start and each end.
    private void AppendNestedRecords(IReadOnlyList<AgentEvent> events)
    {
        // The arguments of the call and the diff of the files it changed hold what the call read and wrote, as its output does.
        if (SecretMasker is { } masker)
        {
            events = masker.MaskEvents(events);
        }

        AddToHistory(events);
        bool first;
        lock (_nestedRecordsGate)
        {
            first = _nestedRecords is null;
            (_nestedRecords ??= []).AddRange(events);
        }

        if (first)
        {
            _ = WriteNestedRecordsLaterAsync();
        }

        foreach (var @event in events)
        {
            Publish(@event);
        }
    }

    private async Task WriteNestedRecordsLaterAsync()
    {
        await Task.Delay(NestedRecordsDelay).ConfigureAwait(false);
        await WriteNestedRecordsAsync().ConfigureAwait(false);
    }

    // Writes the records of calls of scripts that wait. A journal that cannot be written loses them, as a session closing
    // under a script that goes on would: the call of the model that ran the script keeps its own record.
    private async Task WriteNestedRecordsAsync()
    {
        await _nestedRecordsWrite.WaitAsync().ConfigureAwait(false);
        try
        {
            List<AgentEvent>? records;
            lock (_nestedRecordsGate)
            {
                records = _nestedRecords;
                _nestedRecords = null;
            }

            if (records is null)
            {
                return;
            }

            await _store.AppendEventsAsync(_protocolFamily, _providerKey, SessionId, records, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException)
        {
            if (LogManager.IsInitialized)
            {
                Logger.Warn($"The records of the calls of a script were not written session={SessionId}: {exception.Message}");
            }
        }
        finally
        {
            _nestedRecordsWrite.Release();
        }
    }

    // The record of a nested call keeps at most NestedRecordCharacters of its text, and says what it left out.
    private static AgentToolResult BoundNestedResult(AgentToolResult result)
    {
        var left = NestedRecordCharacters;
        var cut = false;
        var items = new List<AgentToolResultItem>(result.Items.Count);
        foreach (var item in result.Items)
        {
            if (item is not AgentToolResultItem.Text text)
            {
                items.Add(item);
                continue;
            }

            if (text.Value.Length <= left)
            {
                items.Add(text);
                left -= text.Value.Length;
            }
            else
            {
                items.Add(new AgentToolResultItem.Text(text.Value[..Math.Max(0, left)]));
                left = 0;
                cut = true;
            }
        }

        if (cut)
        {
            items.Add(new AgentToolResultItem.Text($"\n… cut: the record of a call of a script keeps {NestedRecordCharacters:N0} characters."));
        }

        return cut ? result with { Items = items } : result;
    }

    // The details of a nested call: those of a call of the model, with long arguments cut, and the step of the script.
    private static JsonElement NestedDetails(JsonElement details, AgentNestedToolCall call)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in details.EnumerateObject())
            {
                if (property.NameEquals("arguments") && property.Value.GetRawText() is { Length: > NestedRecordCharacters } arguments)
                {
                    writer.WriteString("arguments", arguments[..NestedRecordCharacters] + "…");
                    continue;
                }

                property.WriteTo(writer);
            }

            writer.WritePropertyName("script");
            writer.WriteStartObject();
            if (call.StepId is not null)
            {
                writer.WriteString("stepId", call.StepId);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    /// <summary>The tools of a run, as the script of one of its tool calls calls them.</summary>
    private sealed class NestedToolInvoker(AgentSession session, ToolCallRun run, Func<AgentMessagePart.ToolCall> getParent) : IAgentRunToolInvoker
    {
        private int _count;

        public IReadOnlyList<AgentToolSpec> ListTools() => run.RunTools.ScriptTools(getParent().Name);

        public Task<AgentToolResult> InvokeAsync(AgentNestedToolCall call, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(call);
            var parent = getParent();
            var callId = parent.CallId + "/" + Interlocked.Increment(ref _count).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return session.RunNestedToolCallAsync(run, parent, callId, call, cancellationToken);
        }
    }

    /// <summary>Marks a run ended when its loop leaves: the scripts of its calls that go on stop adding to it.</summary>
    private sealed class ToolRunEnd(ToolCallRun run) : IDisposable
    {
        public void Dispose()
        {
            run.RunTools.Interactive = false;
            run.Ended = true;
        }
    }

    /// <inheritdoc />
    public async Task<AgentRunId> SteerAsync(AgentSteerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var operation = EnterOperation();
        ObjectDisposedException.ThrowIf(_disposed, this);

        cancellationToken.ThrowIfCancellationRequested();

        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeRunId is not { } activeRunId)
            {
                throw new InvalidOperationException("Local raw-API steering requires an active run.");
            }

            if (options.ExpectedRunId is { } expectedRunId && expectedRunId != activeRunId)
            {
                throw new InvalidOperationException(
                    $"Local raw-API steering expected run '{expectedRunId.Value}', but active run is '{activeRunId.Value}'.");
            }

            // A steer can change who directs a turn, including while a host confirmation is open.
            if (_activeRun is { } run && (options.IsNonHumanCaller || options.IsRelayed || options.SourceSessionId is not null || options.Provenance is not null))
            {
                run.Relayed = true;
                if (run.Tools is { } tools) tools.Interactive = false;
            }
            _pendingSteerInputs.Enqueue(options);
            return activeRunId;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryWithdrawSteerAsync(string withdrawalId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(withdrawalId);
        using var operation = EnterOperation();
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Under the gate the run takes the inputs with: an input is taken back here or given to the model there, never both.
        var withdrawn = false;
        Action? cleanup = null;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var remaining = _pendingSteerInputs.Count; remaining > 0; remaining--)
            {
                var steer = _pendingSteerInputs.Dequeue();
                if (string.Equals(steer.WithdrawalId, withdrawalId, StringComparison.Ordinal))
                {
                    withdrawn = true;
                    cleanup += steer.Withdrawn;
                }
                else _pendingSteerInputs.Enqueue(steer);
            }
        }
        finally
        {
            _stateGate.Release();
        }
        cleanup?.Invoke();
        return withdrawn;
    }

    /// <inheritdoc />
    public async Task AbortAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation(allowRetained: true);
        ActiveRun? run;
        await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            run = _activeRun;
            if (run is { CancellationSealed: false }) run.CancellationReserved = true;
        }
        finally { _stateGate.Release(); }
        // Preserve untargeted trusted policy (including its historically ignored caller token).
        if (run is null) return;
        if (run.CancellationReserved) run.SignalCancellation();
        await run.CancellationWork.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AgentTargetedAbortOutcome> AbortRunAsync(AgentRunId expectedRunId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRunId.Value);
        using var operation = EnterOperation(allowRetained: true);
        ActiveRun run;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            // Exact cancellation remains available during postprocessing, but closes before Closing.
            // The source lifetime remains owned after that point for trusted/disposal cancellation.
            if (_activeRun is not { Closing: false } current || current.Id != expectedRunId)
                return AgentTargetedAbortOutcome.TargetNotActive;
            run = current;
            // Work already exists behind an unreleased signal. Teardown sees this reservation and
            // must join that original task even if the controlling caller has not launched it yet.
            run.CancellationReserved = true;
        }
        finally { _stateGate.Release(); }
        run.SignalCancellation();
        await run.CancellationWork.ConfigureAwait(false);
        return AgentTargetedAbortOutcome.CancellationSignalled;
    }

    /// <inheritdoc />
    public Task CompactAsync(CancellationToken cancellationToken = default)
        => CompactWithOutcomeAsync(cancellationToken);

    /// <inheritdoc />
    public Task<AgentCompactionOutcome?> CompactWithOutcomeAsync(CancellationToken cancellationToken = default)
        => CompactWithOutcomeAsync(AgentCompactionOptions.Default, cancellationToken);

    /// <inheritdoc />
    public async Task<AgentCompactionOutcome?> CompactWithOutcomeAsync(AgentCompactionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var operation = EnterOperation();
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CompactGateHeldAsync(options.Instructions, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <inheritdoc />
    public Task<AgentCompactionOutcome?> TryCompactWhenIdleAsync(CancellationToken cancellationToken = default)
        => TryCompactWhenIdleAsync(AgentCompactionOptions.Default, cancellationToken);

    /// <inheritdoc />
    public async Task<AgentCompactionOutcome?> TryCompactWhenIdleAsync(AgentCompactionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var operation = EnterOperation();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!await _stateGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activeRun is not null) return null;
            return await CompactGateHeldAsync(options.Instructions, cancellationToken).ConfigureAwait(false);
        }
        finally { _stateGate.Release(); }
    }

    private async Task<AgentCompactionOutcome> CompactGateHeldAsync(string? instructions, CancellationToken cancellationToken)
    {
        instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions.Trim();
        var instructionBundle = AgentInstructionComposer.Compose(_options, _state.LoadedSkills, SessionInstructions(SuggestsNextPrompt()));
        await AppendInstructionWarningsAsync(instructionBundle, null, cancellationToken).ConfigureAwait(false);
        var modelInfo = await ResolveModelInfoAsync(cancellationToken).ConfigureAwait(false);
        if (_turnExecutor is IAgentProviderCompaction providerCompaction)
        {
            return await CompactProviderContextAsync(providerCompaction, instructionBundle, modelInfo, instructions, cancellationToken).ConfigureAwait(false);
        }

        AgentCompactionOutcome? outcome;
        try
        {
            outcome = await CompactCoreAsync(
                    trigger: AgentCompactionTrigger.Manual,
                    runId: null,
                    systemMessage: instructionBundle.SystemMessage,
                    developerInstructions: instructionBundle.DeveloperInstructions,
                    modelInfo: modelInfo,
                    instructions: instructions,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The timeline says why, as it does for a compaction of the provider: the caller only gets a code.
            await RecordManualCompactionFailureAsync(ex).ConfigureAwait(false);
            throw;
        }

        if (outcome is null)
        {
            return new AgentCompactionOutcome(true, "Nothing to compact.");
        }

        return new AgentCompactionOutcome(
            Success: true,
            Message: outcome.Message,
            MessagesRemoved: outcome.MessagesRemoved,
            TokensRemoved: outcome.TokensRemoved,
            PreCompactionTokens: outcome.PreCompactionTokens,
            PostCompactionTokens: outcome.PostCompactionTokens) { Summary = outcome.Summary };
    }

    private async Task RecordManualCompactionFailureAsync(Exception failure)
    {
        try
        {
            await AppendEventsAsync(
                [new AgentSessionUpdateEvent(ProviderId, SessionId, DateTimeOffset.UtcNow, null, AgentSessionUpdateKind.Warning,
                    $"Manual local compaction failed: {failure.Message}")],
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception recordFailure) when (recordFailure is not OperationCanceledException)
        {
            // The failure of the compaction is the one its caller gets; a journal that cannot record it does not replace it.
        }
    }

    private Task AppendInstructionWarningsAsync(AgentInstructionBundle instructions, AgentRunId? runId, CancellationToken cancellationToken)
        => instructions.Diagnostics.Count == 0 ? Task.CompletedTask : AppendEventsAsync(
            instructions.Diagnostics.Select(diagnostic => (AgentEvent)new AgentSessionUpdateEvent(
                ProviderId, SessionId, DateTimeOffset.UtcNow, runId, AgentSessionUpdateKind.Warning, diagnostic.Message)).ToArray(),
            cancellationToken);

    // The provider keeps the context of the session: it compacts it, and the journal keeps every message.
    private async Task<AgentCompactionOutcome> CompactProviderContextAsync(
        IAgentProviderCompaction providerCompaction,
        AgentInstructionBundle instructionBundle,
        AgentModelInfo? modelInfo,
        string? instructions,
        CancellationToken cancellationToken)
    {
        var started = new AgentSessionUpdateEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            null,
            AgentSessionUpdateKind.CompactionStarted,
            "Manual provider compaction started.");
        await AppendEventsAsync([started], cancellationToken).ConfigureAwait(false);

        AgentCompactionOutcome outcome;
        try
        {
            // A cold provider compaction can create a native session before its first send. Resolve the sandbox
            // for this operation, rather than using a missing (or stale) process host from a previous run.
            if (_turnExecutor is IAgentProviderToolHost && _options.BuiltInToolRouter is { } router
                && await router.RefuseRunAsync(true, cancellationToken).ConfigureAwait(false) is { } refusal)
                throw new InvalidOperationException(refusal);
            var request = CreateTurnRequest(
                new AgentRunId($"provider-compaction:{Guid.CreateVersion7()}"),
                instructionBundle.SystemMessage,
                CombineDeveloperInstructions(instructionBundle.DeveloperInstructions, instructionBundle.RuntimeContext),
                instructionBundle.SessionInstructions,
                modelInfo,
                tools: []) with { CompactionInstructions = instructions };
            outcome = await providerCompaction.CompactAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = new AgentCompactionOutcome(false, ex.Message);
        }
        finally
        {
            // What the provider wrote of the compaction is where its conversation goes on from.
            await RecordProviderStateUpdateAsync().ConfigureAwait(false);
        }

        var usage = _state.Usage;
        if (outcome.Success && (outcome.PostCompactionTokens is not null || usage?.CurrentTokens is not null))
        {
            usage = ProviderCompactionUsage(usage, modelInfo, outcome.PostCompactionTokens,
                instructionBundle.SystemMessage, instructionBundle.DeveloperInstructions, outcome.Summary);
            _state = _state with { Usage = usage, UpdatedAt = DateTimeOffset.UtcNow };
            await _store.UpsertStateAsync(_state, cancellationToken).ConfigureAwait(false);
            await UpdateSummaryAsync(summary => summary with { Usage = usage, UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken).ConfigureAwait(false);
        }

        var completed = new AgentSessionUpdateEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            null,
            outcome.Success ? AgentSessionUpdateKind.CompactionCompleted : AgentSessionUpdateKind.Warning,
            outcome.Message ?? (outcome.Success ? "Manual provider compaction completed." : "Manual provider compaction failed."),
            Usage: outcome.Success ? usage : null);
        await AppendEventsAsync([completed], cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    // After a confirmed compaction the old window is no longer a baseline. Without a measurement,
    // start an estimate with the instructions and any summary we saw, not the pre-compaction transcript.
    private AgentSessionUsage? ProviderCompactionUsage(AgentSessionUsage? usage, AgentModelInfo? modelInfo,
        long? measured, string? systemMessage, string? developerInstructions, string? summary)
    {
        var tokens = measured ?? (AgentTokenEstimator.EstimatePromptTokens(systemMessage, developerInstructions, [], null).Tokens
            + AgentTokenEstimator.EstimateTextTokens(summary));
        return AgentUsageFactory.AttachWindowEstimate(usage, modelInfo, tokens, _conversation.Count, DateTimeOffset.UtcNow,
            measured is null ? "Estimated active context" : "Active context window");
    }

    /// <inheritdoc />
    /// <remarks>A session read again without all of its journal reads the rest of it the first time.</remarks>
    public async Task<IReadOnlyList<AgentEvent>> GetHistoryAsync(CancellationToken cancellationToken = default)
    {
        using var operation = EnterOperation(allowRetained: true);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var earlier = _earlierHistory is { } unread ? await unread.LoadAsync(cancellationToken).ConfigureAwait(false) : null;
        lock (_historyGate)
        {
            return earlier is null ? [.. _history] : [.. earlier, .. _history];
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource launch;
        Task disposal;
        lock (_lifetimeGate)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _disposed = true;
            launch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = _disposeTask = DisposeCoreAsync(launch.Task, _operationsSettled?.Task ?? Task.CompletedTask);
        }
        launch.TrySetResult();
        return new(disposal);
    }

    private async Task DisposeCoreAsync(Task launch, Task operationsSettled)
    {
        await launch.ConfigureAwait(false);
        ActiveRun? run;
        await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            run = _activeRun;
            if (run is { CancellationSealed: false }) run.CancellationReserved = true;
        }
        finally { _stateGate.Release(); }
        run?.SignalCancellation();
        _backgroundTasksRegistration?.Dispose();
        _remoteControlRegistration?.Dispose();
        List<Exception> failures = [];
        // Start cancellation before joining operation scopes, which include actual hooks and all
        // registration/traversal disposal. No new operation can enter after _disposed was published.
        try { await Task.WhenAll(operationsSettled, run?.CancellationWork ?? Task.CompletedTask).ConfigureAwait(false); }
        catch (Exception ex) { failures.Add(ex); }
        lock (_lifetimeGate)
        {
            if (_retainedOperations.Count != 0)
            {
                failures.AddRange(_retainedOperations.Select(static operation => operation.Failure!));
                throw new AgentDependencyRetentionException(SessionId, "session disposal", failures, this);
            }
        }
        try
        {
            if (_turnExecutor is IAgentProviderSessionCleanup providerSessionCleanup)
            {
                await providerSessionCleanup.DisposeProviderSessionAsync(SessionId).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            failures.Add(ex);
            throw new AgentDependencyRetentionException(SessionId, "provider session cleanup", failures, this);
        }
        _pendingSteerInputs.Clear();
        await WriteNestedRecordsAsync().ConfigureAwait(false);
        _stateGate.Dispose();
        _summaryGate.Dispose();
        lock (_publication)
        {
            _publicationClosed = true;
            foreach (var reader in _streamReaders)
            {
                reader.Writer.TryComplete();
            }

            _streamReaders.Clear();
        }
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException(failures);
    }

    // These are session-local scopes, not detached wait wrappers. Release occurs only after the
    // original operation has joined its work; disposal cannot free the gate/provider underneath it.
    private OperationUse EnterOperation(bool allowRetained = false)
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!allowRetained && _retainedOperations.Count != 0)
                throw new AgentDependencyRetentionException(SessionId, "run admission",
                    _retainedOperations.Select(static operation => operation.Failure!), this);
            _operationUses++;
            if (_activeOperationUses++ == 0) _operationsSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new OperationUse(this);
        }
    }

    private sealed class OperationUse(AgentSession owner) : IDisposable
    {
        private bool _settled;
        internal Exception? Failure { get; private set; }
        internal object? Dependencies { get; private set; }
        internal void Retain(Exception failure, object dependencies)
        {
            lock (owner._lifetimeGate)
            {
                if (_settled) return;
                Failure = failure;
                Dependencies = dependencies;
                _settled = true;
                owner._retainedOperations.Add(this);
                // Settlement is not release: the unreleased-use count remains unchanged.
                if (--owner._activeOperationUses == 0) owner._operationsSettled!.TrySetResult();
            }
        }
        public void Dispose()
        {
            lock (owner._lifetimeGate)
            {
                if (_settled) return;
                _settled = true;
                owner._operationUses--;
                if (--owner._activeOperationUses == 0) owner._operationsSettled!.TrySetResult();
            }
        }
    }

    private sealed class ActiveRun
    {
        private readonly TaskCompletionSource<bool> _cancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile AgentRunTools? Tools;
        internal volatile bool Relayed;
        internal ActiveRun(AgentRunId id) { Id = id; CancellationWork = CancelAsync(); }
        internal AgentRunId Id { get; }
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task CancellationWork { get; }
        internal Task? Traversal { get; private set; }
        internal Task<AgentRunId>? Body { get; set; }
        internal RunStartInvocation Start { get; } = new();
        internal Task? Started => Start.Original;
        internal Task? ErrorPublication { get; set; }
        internal Exception? OriginalBodyFailure { get; set; }
        internal Task? Finish { get; set; }
        internal RunReleaseDecision? Release { get; set; }
        // State gate owns admission flags. Only the one worker can ever cancel this source.
        internal bool CancellationReserved { get; set; }
        internal bool CancellationSealed { get; set; }
        internal bool Closing { get; set; }
        internal string? PermissionMode { get; set; }
        internal void SignalCancellation() => _cancel.TrySetResult(true);
        internal void CompleteWithoutCancellation() => _cancel.TrySetResult(false);
        private async Task CancelAsync()
        {
            if (!await _cancel.Task.ConfigureAwait(false)) return;
            Traversal = Cancellation.CancelAsync();
            await Traversal.ConfigureAwait(false);
        }
    }

    private async Task FinishRunAsync(ActiveRun run, bool admitted, AgentRunLifecycle? lifecycle,
        CancellationTokenRegistration callerRegistration, Exception? bodyFailure)
    {
        if (admitted)
        {
            await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { run.Closing = true; }
            finally { _stateGate.Release(); }
        }
        run.Release = new RunReleaseDecision(run);
        await run.Release.FinishAsync(
            () => admitted && lifecycle is not null ? lifecycle.ClosingAsync(run.Id) : Task.CompletedTask,
            callerRegistration.DisposeAsync,
            async retain =>
            {
                await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    run.CancellationSealed = true;
                    if (retain) run.CancellationReserved = true;
                    if (run.CancellationReserved) run.SignalCancellation();
                    else run.CompleteWithoutCancellation();
                }
                finally { _stateGate.Release(); }
                try { await run.CancellationWork.ConfigureAwait(false); }
                catch (Exception failure) when (run.CancellationReserved && run.Traversal is null)
                {
                    throw new AgentDependencyRetentionException(run.Id.Value, "cancellation launch", [failure], run);
                }
            },
            run.Cancellation.Dispose,
            async () =>
            {
            if (admitted)
            {
                var notTaken = new List<Action>();
                await CompleteActiveTurnAsync(run.Id, CancellationToken.None, notTaken: notTaken).ConfigureAwait(false);
                await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    // Logical turn completion may already have cleared _activeRunId. Release only
                    // this exact source lifetime, after all original work and source disposal.
                    if (ReferenceEquals(_activeRun, run)) _activeRun = null;
                }
                finally { _stateGate.Release(); }
                // The run failed or was aborted with steers it had accepted (the answer of a child) and not taken: they
                // go back to their senders, which send them again, once the session can start a run.
                foreach (var handBack in notTaken)
                {
                    try { handBack(); }
                    catch
                    {
                        // What a sender does with its input is its own: the run has ended either way.
                    }
                }
            }
            }, bodyFailure).ConfigureAwait(false);
    }

    // Shared by the actual Agent finish path and inert fixtures, not by provider/store emulation.
    internal sealed class RunReleaseDecision(object dependencies)
    {
        internal RunReleaseStage? Closing { get; private set; }
        internal RunReleaseStage? Registration { get; private set; }
        internal RunReleaseStage? Cancellation { get; private set; }
        internal RunReleaseStage? Slot { get; private set; }
        internal bool Retained { get; private set; }
        internal bool SourceReleased { get; private set; }
        internal bool SlotReleased { get; private set; }
        internal Exception? SourceFailure { get; private set; }
        internal async Task FinishAsync(Func<Task> close, Func<ValueTask> unregister,
            Func<bool, Task> cancel, Action releaseSource, Func<Task> releaseSlot, Exception? bodyFailure)
        {
            Closing = new RunReleaseStage(close);
            Registration = new RunReleaseStage(() => unregister().AsTask());
            // Both records and observers exist before either callback can execute.
            Closing.Launch();
            Registration.Launch();
            var closingFailure = await Closing.Outcome.ConfigureAwait(false);
            var registrationFailure = await Registration.Outcome.ConfigureAwait(false);
            var failures = new List<Exception>();
            if (bodyFailure is not null) failures.Add(bodyFailure);
            if (closingFailure is not null) failures.Add(Closing.Failure!);
            if (registrationFailure is not null) failures.Add(Registration.Failure!);
            Retained = Closing.Original is null || registrationFailure is not null || failures.Any(AgentDependencyRetentionException.Contains)
                || Closing.OriginalFaults is { } closingFaults && AgentDependencyRetentionException.Contains(closingFaults);
            Cancellation = new RunReleaseStage(() => cancel(Retained));
            Cancellation.Launch();
            if (await Cancellation.Outcome.ConfigureAwait(false) is { } cancellationFailure)
            {
                failures.Add(Cancellation.Failure!);
                Retained |= Cancellation.Original is null || AgentDependencyRetentionException.Contains(Cancellation.Failure!);
            }
            if (!Retained)
            {
                try { releaseSource(); SourceReleased = true; }
                catch (Exception failure) { SourceFailure = failure; failures.Add(failure); Retained = true; }
                if (!Retained)
                {
                    Slot = new RunReleaseStage(releaseSlot);
                    Slot.Launch();
                    if (await Slot.Outcome.ConfigureAwait(false) is { } slotFailure)
                    {
                        failures.Add(Slot.Failure!);
                        Retained = true;
                    }
                    else SlotReleased = true;
                }
            }
            if (Retained) throw new AgentDependencyRetentionException("agent run", "required release", failures, new { Owner = dependencies, Decision = this });
            // SendAsync already propagates its body failure; this method must not double-report it.
            if (bodyFailure is not null && failures.Count == 1) return;
            if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1) throw new AggregateException(failures);
        }
    }

    internal sealed class RunReleaseStage
    {
        private readonly Func<Task> _invoke;
        private readonly TaskCompletionSource<Task> _launched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal RunReleaseStage(Func<Task> invoke)
        {
            _invoke = invoke;
            Outcome = ObserveAsync();
        }
        internal Task? Original { get; private set; }
        internal AggregateException? OriginalFaults { get; private set; }
        internal Exception? Failure { get; private set; }
        internal Task<Exception?> Outcome { get; }

        internal void Launch()
        {
            try { Original = _invoke(); _launched.TrySetResult(Original); }
            catch (Exception failure) { _launched.TrySetException(failure); }
        }
        private async Task<Exception?> ObserveAsync()
        {
            try
            {
                var original = await _launched.Task.ConfigureAwait(false);
                await original.ConfigureAwait(false);
                return null;
            }
            catch (Exception failure)
            {
                OriginalFaults = Original?.Exception;
                Failure = OriginalFaults is { InnerExceptions.Count: > 1 } ? OriginalFaults : failure;
                return failure;
            }
        }
    }

    // Implemented only by lifecycle composition owners. Error publication uses the originally
    // selected start error, while cleanup and the caller receive the complete escaping evidence.
    internal interface IRunStartEvidence
    {
        RunStartInvocation? FailedStart { get; }
    }

    internal sealed class RunStartInvocation
    {
        private readonly Func<Exception, bool> _containsRetention;
        private int _started;

        internal RunStartInvocation() : this(AgentDependencyRetentionException.Contains) { }
        internal RunStartInvocation(Func<Exception, bool> containsRetention)
        {
            ArgumentNullException.ThrowIfNull(containsRetention);
            _containsRetention = containsRetention;
        }

        internal AgentRunLifecycle? Invocation { get; private set; }
        internal Task? Original { get; private set; }
        internal Task? Completion { get; private set; }
        internal Exception? AwaitedFailure { get; private set; }
        internal AggregateException? OriginalFaults { get; private set; }
        internal Exception? PublicationFailure { get; private set; }
        internal Exception? Failure { get; private set; }

        internal Task RunAsync(AgentRunLifecycle lifecycle, AgentRunId runId, CancellationToken executionToken)
        {
            ArgumentNullException.ThrowIfNull(lifecycle);
            if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Lifecycle start already invoked.");
            Invocation = lifecycle;
            Completion = InvokeAsync(lifecycle, runId, executionToken);
            return Completion;
        }

        private async Task InvokeAsync(AgentRunLifecycle lifecycle, AgentRunId runId, CancellationToken executionToken)
        {
            try
            {
                Original = lifecycle.StartedAsync(runId, executionToken) ?? throw new InvalidOperationException("Lifecycle start returned no original.");
                await Original.ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                AwaitedFailure = failure;
                OriginalFaults = Original?.Exception;
                PublicationFailure = (lifecycle as IRunStartEvidence)?.FailedStart?.PublicationFailure ?? failure;
                var evidence = OriginalFaults is { InnerExceptions.Count: > 1 } ? OriginalFaults : failure;
                // Orchestration can recognize additional explicit marker families without making
                // Agent depend on Plugins. Translate only that retention contract, not ordinary errors.
                Failure = !AgentDependencyRetentionException.Contains(evidence) && _containsRetention(evidence)
                    ? new AgentDependencyRetentionException("agent lifecycle", "start", [evidence], this) : evidence;
                ExceptionDispatchInfo.Throw(Failure);
                throw;
            }
        }
    }

    private IReadOnlyList<AgentToolDefinition> BuildAvailableTools(AgentPermissionRequestHandler permissionRequestHandler,
        AgentUserInputRequestHandler? userInputRequestHandler, bool enableUserInputTool)
    {
        var toolOptions = new AgentBuiltInToolOptions
        {
            ProviderId = ProviderId,
            SessionId = SessionId,
            WorkingDirectory = _summary.ExecutionDirectory,
            Environment = _options.Environment,
            OnPermissionRequest = permissionRequestHandler,
            OnUserInputRequest = userInputRequestHandler,
            EnableUserInputTool = enableUserInputTool,
            Provider = Provider,
            HttpClient = BuiltInToolHttpClient,
            DisabledTools = _options.DisabledBuiltInTools,
            WriteGuard = _options.WriteGuard,
            CommandGuard = _options.CommandGuard,
            // The whole of a long output goes beside the journal, and goes with the session: it is saved masked.
            SecretMasker = SecretMasker,
            ResolveToolOutputDirectoryAsync = _store is IAgentSessionAttachmentStore attachments
                ? async cancellationToken => await attachments.GetAttachmentDirectoryAsync(SessionId, cancellationToken).ConfigureAwait(false) is { } folder
                    ? Path.Combine(folder, AgentBuiltInToolOptions.ToolOutputFolderName)
                    : null
                : null,
        };
        var builtIns = AgentBuiltInToolFactory.CreateDefaultTools(toolOptions);
        if (_options.BuiltInToolRouter is { } router) builtIns = router.Route(toolOptions, builtIns);
        return _options.Tools is { Count: > 0 }
            ? [.. builtIns, .. _options.Tools]
            : builtIns;
    }

    // Every tool the session runs goes through the tool hooks and secret masker of the session, before its handler
    // returns to either the session or a harness MCP endpoint: the guards, permissions, sandbox and masking apply to
    // every direct, matched, promoted and unmatched call.
    private IReadOnlyList<AgentToolDefinition> Intercepted(IReadOnlyList<AgentToolDefinition> tools)
        => _options.ToolInterceptor is null && SecretMasker is null ? tools : [.. tools.Select(InterceptedTool)];

    private AgentToolDefinition InterceptedTool(AgentToolDefinition tool)
    {
        var intercepted = _options.ToolInterceptor is { } interceptor ? interceptor.Intercept(tool, _summary.ExecutionDirectory) : tool;
        return SecretMasker is { } masker ? MaskToolHandler(intercepted, masker) : intercepted;
    }

    private static AgentToolDefinition MaskToolHandler(AgentToolDefinition tool, AgentSecretMasker masker)
        => tool with
        {
            Handler = async (invocation, cancellationToken) =>
            {
                try
                {
                    var result = await tool.Handler(invocation, cancellationToken).ConfigureAwait(false);
                    return masker.MaskResult(result);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    throw masker.MaskException(ex);
                }
            },
        };

    private bool IsDisabled(string name)
        => _options.DisabledBuiltInTools?.Contains(name) == true || AgentToolPatterns.IsDisabled(name, _options.DisabledToolPatterns);

    // Disabled tools are never offered, nor run when a model names them anyway.
    private IReadOnlyList<AgentToolDefinition> WithoutDisabledTools(IReadOnlyList<AgentToolDefinition> tools)
        => tools.Any(tool => IsDisabled(tool.Spec.Name)) ? [.. tools.Where(tool => !IsDisabled(tool.Spec.Name))] : tools;

    // Registration uses normalized/truncated names and suffixes duplicate session tools. Preserve that
    // legacy behavior, but never let an additional per-send tool silently acquire another alias.
    internal static IReadOnlyList<AgentToolDefinition> AppendSendTools(
        IReadOnlyList<AgentToolDefinition> original, IReadOnlyList<AgentToolDefinition>? additional)
    {
        if (additional is not { Count: > 0 }) return original;
        var used = new HashSet<string>(AgentToolBridge.CreateDefinitionMap(original).Keys, StringComparer.Ordinal);
        var combined = new List<AgentToolDefinition>(original.Count + additional.Count);
        combined.AddRange(original);
        foreach (var tool in additional)
        {
            ArgumentNullException.ThrowIfNull(tool);
            var alias = AgentToolBridge.GetRegisteredToolName(tool.Spec.Name);
            if (!used.Add(alias)) throw new ArgumentException("Additional send tool collides with a registered tool alias.", nameof(additional));
            combined.Add(tool);
        }
        return combined.AsReadOnly();
    }

    private static string CombineDeveloperInstructions(string? developerInstructions, string runtimeContext)
    {
        if (string.IsNullOrWhiteSpace(developerInstructions))
        {
            return runtimeContext;
        }

        if (string.IsNullOrWhiteSpace(runtimeContext))
        {
            return developerInstructions.Trim();
        }

        return $"""
               {developerInstructions.Trim()}

               {runtimeContext}
               """;
    }

    private IReadOnlyList<AgentLoadedSkillState> GetPromptIntegratedLoadedSkills()
    {
        if (_state.LoadedSkills.Count == 0 || _state.LastCompactedAt is not { } lastCompactedAt)
        {
            return [];
        }

        return _state.LoadedSkills
            .Where(skill => skill.ActivatedAt <= lastCompactedAt)
            .ToArray();
    }

    private AgentTurnRequest CreateTurnRequest(
        AgentRunId runId,
        string? systemMessage,
        string? developerInstructions,
        string? sessionInstructions,
        AgentModelInfo? modelInfo,
        IReadOnlyList<AgentToolDefinition> tools,
        IReadOnlyList<AgentConversationMessage>? conversation = null,
        string? modelIdOverride = null,
        AgentReasoningEffort? reasoningEffortOverride = null,
        bool hasReasoningEffortOverride = false,
        long? contextSizeOverride = null,
        bool isTemporaryModelOverride = false)
    {
        ArgumentNullException.ThrowIfNull(tools);

        var isModelOverridden = !string.IsNullOrWhiteSpace(modelIdOverride);
        var effectiveModelId = isModelOverridden ? modelIdOverride : (_summary.ModelId ?? _options.Model);
        var effectiveEffort = hasReasoningEffortOverride ? reasoningEffortOverride : _options.ReasoningEffort;
        var effectiveContextSize = contextSizeOverride is { } requestedContext
            ? modelInfo?.ChooseContextSize(requestedContext, _options.DefaultContextSize) ?? requestedContext
            : isModelOverridden ? modelInfo?.ChooseContextSize(_options.ContextSize, _options.DefaultContextSize) : _contextSize;
        var effectiveFastMode = isModelOverridden ? (modelInfo?.FastMode is not null ? _options.FastMode : null) : _fastMode;

        var request = new AgentTurnRequest
        {
            Provider = Provider,
            ProviderId = ProviderId,
            SessionId = SessionId,
            RunId = runId,
            PromptCacheKey = _summary.ForkedFrom?.RootSessionId,
            ModelId = effectiveModelId,
            ModelInfo = modelInfo,
            WorkingDirectory = _summary.ExecutionDirectory,
            Environment = _options.Environment,
            SystemMessage = systemMessage,
            DeveloperInstructions = developerInstructions,
            SessionInstructions = sessionInstructions,
            IsChildSession = _options.IsDelegatedChild ?? (_options.ParentSessionId is not null),
            ReasoningEffort = EffectiveEffort(modelInfo, effectiveEffort),
            ContextSize = effectiveContextSize,
            FastMode = effectiveFastMode,
            IsTemporaryModelOverride = isTemporaryModelOverride,
            OmitReasoningSummaries = _options.OmitReasoningSummaries,
            DisableNativeMemory = _options.DisableNativeMemory,
            // A run has the mode it started with, or the one it was given since (ApplyPermissionModeNowAsync); what
            // runs outside one takes the current mode.
            PermissionMode = _activeRun is { } active && active.Id == runId ? active.PermissionMode : PermissionMode,
            DisabledTools = _options.DisabledBuiltInTools,
            DisabledToolPatterns = _options.DisabledToolPatterns,
            WriteGuard = _options.WriteGuard,
            CommandGuard = _options.CommandGuard,
            ToolInterceptor = _options.ToolInterceptor,
            // A provider that runs its own tools starts its process where the router of the session says: its sandbox.
            ProcessHost = _options.BuiltInToolRouter?.ProcessHost,
            Conversation = ResolveAttachments(conversation ?? CreateProviderConversation().Messages, modelInfo),
            EarlierConversation = _earlierConversation,
            // The tools of scripts only are never offered to the model: a script calls them through its tool call.
            Tools = ModelTools(tools, takesOver: _turnExecutor is not IAgentProviderToolHost),
            CanUseProviderContinuation = _allowProviderContinuation,
            State = _state,
        };
        // Deferred tools stay callable; what the provider is sent of them depends on whether it defers tools.
        return AgentToolDeferral.Apply(request, _turnExecutor is IModelProviderToolDeferral deferral && deferral.DefersTools(request));
    }

    // The tools offered to the model: not those of scripts only, and, while a tool takes over the others (Code Mode's
    // `only`), the tools of the model and those that stay direct alone. A provider that runs its own tools (Claude Code,
    // the ACP agents) keeps its file and shell tools whatever CodeAlta offers, so it runs in `on`: taking `alta` from it
    // only left it its own shell and sub-agents to delegate with.
    private static AgentToolDefinition[] ModelTools(IReadOnlyList<AgentToolDefinition> tools, bool takesOver)
    {
        var takeOver = takesOver && tools.Any(static tool => tool.Spec.ScriptsTakeOver);
        return [.. tools.Where(tool => tool.Spec.Exposure != AgentToolExposure.Scripts
            && (!takeOver || tool.Spec.Exposure == AgentToolExposure.Model || tool.Spec.StaysDirect))];
    }

    private AgentInlineMediaPruneResult CreateProviderConversation()
    {
        var pruned = AgentMediaCompaction.PruneInlineImages(_conversation, ShouldPreserveInlineMediaForActiveRun);
        var recoverMissingToolResultsBeforeIndex = _activeRunConversationStartIndex ?? pruned.Messages.Count;
        var normalized = AgentConversationToolCallRecovery.NormalizeForReplay(
            pruned.Messages,
            recoverMissingToolResultsBeforeIndex);
        return ReferenceEquals(normalized, pruned.Messages)
            ? pruned
            : pruned with { Messages = normalized };
    }

    // Removing media invalidates the last request's token count unless the provider keeps its own context
    // or the current usage snapshot already reflects the same pruned media counts.
    // When more media was just pruned, never let the unanchored local heuristic jump above the usage-anchored
    // estimate: removing media cannot increase the prompt's token count.
    private AgentTokenEstimate EstimateProviderPromptTokens(
        string? systemMessage,
        string? developerInstructions,
        AgentInlineMediaPruneResult providerConversation)
    {
        if (_turnExecutor is IAgentProviderCompaction ||
            providerConversation.PrunedMediaCount == _lastUsagePrunedMediaCount)
        {
            return AgentTokenEstimator.EstimatePromptTokens(
                systemMessage,
                developerInstructions,
                providerConversation.Messages,
                _state.Usage);
        }

        var unanchored = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage,
            developerInstructions,
            providerConversation.Messages,
            usage: null);
        if (_state.Usage is not null &&
            providerConversation.PrunedImageCount >= _lastUsagePrunedMediaCount.Images &&
            providerConversation.PrunedAudioCount >= _lastUsagePrunedMediaCount.Audio)
        {
            var anchored = AgentTokenEstimator.EstimatePromptTokens(
                systemMessage,
                developerInstructions,
                providerConversation.Messages,
                _state.Usage);
            if (anchored.Tokens < unanchored.Tokens)
            {
                return anchored with { IsEstimated = true };
            }
        }

        return unanchored;
    }

    private AgentSessionUsage? CreateConversationUsageSnapshot(
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo,
        IReadOnlyList<AgentConversationMessage> conversation,
        AgentSessionUsage? previousUsage,
        AgentSessionUsage? usage,
        bool usageIsIncremental)
    {
        var providerKeepsContext = _turnExecutor is IAgentProviderCompaction;
        if (usage is null)
        {
            // A provider that has reported usage before only skipped this answer: what it said stands. One that never
            // has (an agent that does not report it) still gets the limit of the model, against an estimate.
            return IsEstimateOnly(previousUsage) && conversation.Count > 0
                ? CreateEstimateOnlyUsage(AgentTokenEstimator.EstimatePromptTokens(systemMessage, developerInstructions, conversation,
                    providerKeepsContext ? previousUsage : null).Tokens, modelInfo, conversation.Count)
                : null;
        }

        // CreateOperationUsage has no message count: prefer the cache-inclusive input and output
        // of this request to a provider total. A window reported alone still covers this response.
        // Providers keeping their own context can count messages from the unread prefix too.
        var operationTokens = !providerKeepsContext && usage.MessageCount is null
            ? AgentTokenEstimator.GetOperationWindowTokens(usage.LastOperation)
            : null;
        if ((usage.CurrentTokens is > 0 && usage.MessageCount is null && operationTokens is null) ||
            (_earlierConversation is not null && usage.MessageCount > conversation.Count))
        {
            usage = AgentUsageFactory.AttachMessageCount(usage, conversation.Count)!;
        }

        // A provider that keeps the context counts all of it with each request, and trims it by itself (it clears
        // old tool results, it compacts): a count smaller than the one before is what it holds now. A request that
        // carried the whole conversation is counted whole too, even below the local estimate made before it (which
        // over-counts on some models). Only a request that continued a response the provider kept may count no more
        // than its tail: the larger count of the conversation stands then.
        var reportedTokens = operationTokens ?? usage.CurrentTokens;
        var usePreviousWindow = reportedTokens is not > 0 ||
            (!providerKeepsContext && usageIsIncremental &&
             previousUsage?.Window is { MessageCount: >= 0 } previousWindow &&
             previousWindow.MessageCount <= conversation.Count && reportedTokens < previousWindow.CurrentTokens);
        if (usePreviousWindow)
        {
            // Rate limits and totals across multiple model calls say nothing about the window.
            // Keep the new operation for statistics, but never report the previous operation again.
            usage = usage with { Window = previousUsage?.Window ?? usage.Window };
        }

        var estimate = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage,
            developerInstructions,
            conversation,
            usePreviousWindow ? (providerKeepsContext && previousUsage?.CurrentTokens is not > 0 ? null : previousUsage) : usage,
            allowLastOperationAcrossCheckpoint: !usePreviousWindow);
        var label = estimate.IsEstimated
            ? "Estimated active context"
            : "Active context window";
        var usageWithWindow = AgentUsageFactory.AttachWindowEstimate(
            usage,
            modelInfo,
            estimate.Tokens,
            conversation.Count,
            DateTimeOffset.UtcNow,
            label);
        var snapshot = AgentUsageFactory.AttachMessageCount(usageWithWindow, conversation.Count);
        return snapshot is null
            ? null
            : snapshot with { PromptCacheExpiresAt = AgentUsageFactory.ResolvePromptCacheExpiry(previousUsage, usage) };
    }

    // Whether the usage of the session is no more than an estimate: the provider has reported none yet.
    private static bool IsEstimateOnly(AgentSessionUsage? usage) => usage is null or { Source: AgentUsageSource.LocalEstimate };

    private static AgentSessionUsage? CreateEstimateOnlyUsage(long tokens, AgentModelInfo? modelInfo, int messageCount)
        => AgentUsageFactory.AttachWindowEstimate(null, modelInfo, tokens, messageCount, DateTimeOffset.UtcNow, "Estimated active context") is { } usage
            ? usage with { Source = AgentUsageSource.LocalEstimate, LastOperation = null }
            : null;

    private async Task AppendUserMessageAsync(AgentInput input, AgentRunId runId, string? askId, CancellationToken cancellationToken, string? sourceSessionId = null,
        string? provenance = null, bool providerInitiated = false, bool isNonHumanCaller = false)
    {
        // What the host says the prompt is; else what its identity says: a turn the provider started by itself, or the
        // answer to a question. A prompt with neither is one the user typed.
        var interactive = _options.HasInteractiveUser && !providerInitiated && !isNonHumanCaller && sourceSessionId is null
            && provenance is null or AgentPromptProvenance.UserAnswer or AgentPromptProvenance.UserReview;
        provenance = AgentPromptProvenance.Normalize(provenance)
            ?? (providerInitiated ? AgentPromptProvenance.Provider : !string.IsNullOrWhiteSpace(askId) ? AgentPromptProvenance.UserAnswer : null);
        var message = new AgentConversationMessage(
            AgentConversationRole.User,
            MapInputItems(input.Items)) { IsInteractiveUserInput = interactive };
        var now = DateTimeOffset.UtcNow;
        var rawEvent = new AgentRawEvent(
            ProviderId,
            SessionId,
            now,
            UserMessageEventType,
            SerializeAgentInput(input),
            runId);
        var userContent = new AgentContentCompletedEvent(
            ProviderId,
            SessionId,
            now,
            runId,
            AgentContentKind.User,
            // The message of a turn the provider started by itself is not one anyone wrote: its identifier says so, for
            // what lists the prompts of a session as points to continue from.
            $"{(providerInitiated ? AgentSessionTurn.ProviderPromptPrefix : "user:")}{Guid.CreateVersion7()}",
            null,
            RenderUserInput(input.Items),
            SerializeAgentInput(input),
            askId,
            string.IsNullOrWhiteSpace(sourceSessionId) ? null : sourceSessionId.Trim(),
            provenance,
            isNonHumanCaller);
        var events = new List<AgentEvent> { rawEvent, userContent };
        var activatedSkills = CreateUserActivatedSkillStates(input);
        foreach (var activatedSkill in activatedSkills)
        {
            events.Add(new AgentRawEvent(
                ProviderId,
                SessionId,
                now,
                SkillActivationEventType,
                JsonSerializer.SerializeToElement(activatedSkill, AgentJsonSerializerContext.Default.AgentLoadedSkillState),
                runId));
            events.Add(new AgentActivityEvent(
                ProviderId,
                SessionId,
                now,
                runId,
                AgentActivityKind.Skill,
                AgentActivityPhase.Completed,
                activatedSkill.ActivationId,
                null,
                "alta skill activate",
                $"Activated skill '{activatedSkill.Name}' from the UI.",
                JsonSerializer.SerializeToElement(activatedSkill, AgentJsonSerializerContext.Default.AgentLoadedSkillState)));
        }

        // A rejected append must not name the session, bump its activity or put the prompt in the next turn.
        // Once durable, finish the summary even on abort, before User invalidates the catalog. Subscribers
        // still need the saved prompt if the separate summary write fails.
        var recorded = MaskSessionEvents(events);
        await _store.AppendEventsAsync(_protocolFamily, _providerKey, SessionId, recorded, cancellationToken).ConfigureAwait(false);
        _conversation.Add(message);
        foreach (var skill in activatedSkills)
        {
            _state = _state with { LoadedSkills = MergeLoadedSkill(_state.LoadedSkills, skill), UpdatedAt = now };
        }
        AddToHistory(recorded);
        try
        {
            await RecordPromptSummaryAsync(input, providerInitiated, now).ConfigureAwait(false);
        }
        finally
        {
            PublishEvents(recorded);
        }

        if (activatedSkills.Count > 0)
        {
            await _store.UpsertStateAsync(_state, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> AppendPendingSteerInputsAsync(AgentRunId runId, CancellationToken cancellationToken)
    {
        List<AgentSteerOptions>? pendingInputs = null;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeRunId != runId || _pendingSteerInputs.Count == 0)
            {
                return false;
            }

            pendingInputs = [.. _pendingSteerInputs];
            _pendingSteerInputs.Clear();
        }
        finally
        {
            _stateGate.Release();
        }

        foreach (var steer in pendingInputs)
        {
            await AppendUserMessageAsync(steer.Input, runId, askId: null, cancellationToken, steer.SourceSessionId, steer.Provenance, isNonHumanCaller: steer.IsNonHumanCaller).ConfigureAwait(false);
        }

        return true;
    }

    // Clear steering/replay/media bookkeeping before post-turn usage refresh and compaction, but
    // retain source lifetime authority until FinishRunAsync has joined and disposed the original work.
    // whenNothingSteers: a run that answered ends only when no steer waits, under the gate SteerAsync takes, so that a steer
    // is either taken into the run or refused (no active run), never accepted and dropped. Returns false when one waits.
    // notTaken: a run that failed or was aborted ends with the steers it accepted and did not take, whose senders are
    // given them back there.
    private async Task<bool> CompleteActiveTurnAsync(AgentRunId runId, CancellationToken cancellationToken, bool whenNothingSteers = false,
        List<Action>? notTaken = null)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeRunId != runId)
            {
                return true;
            }

            if (whenNothingSteers && _pendingSteerInputs.Count > 0)
            {
                return false;
            }

            _activeRunId = null;
            _activeRunConversationStartIndex = null;
            if (notTaken is not null)
            {
                foreach (var steer in _pendingSteerInputs)
                {
                    if (steer.NotTaken is { } handBack) notTaken.Add(handBack);
                }
            }

            _pendingSteerInputs.Clear();
            _toolImages.ReleaseRun();
            _pdfInputs.Clear();
            _audioInputs.Clear();
            return true;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async Task RefreshEstimatedUsageAsync(
        AgentRunId runId,
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo,
        CancellationToken cancellationToken)
    {
        var providerConversation = CreateProviderConversation();
        var estimate = EstimateProviderPromptTokens(
            systemMessage,
            developerInstructions,
            providerConversation);
        var label = estimate.IsEstimated
            ? "Estimated active context"
            : "Active context window";
        var refreshedUsage = IsEstimateOnly(_state.Usage)
            ? CreateEstimateOnlyUsage(estimate.Tokens, modelInfo, providerConversation.Messages.Count)
            : AgentUsageFactory.AttachWindowEstimate(
                _state.Usage,
                modelInfo,
                estimate.Tokens,
                providerConversation.Messages.Count,
                DateTimeOffset.UtcNow,
                label);
        if (refreshedUsage is null)
        {
            return;
        }

        _lastUsagePrunedMediaCount = providerConversation.PrunedMediaCount;
        if (Equals(refreshedUsage, _state.Usage))
        {
            return;
        }

        var shouldEmitPredictiveUpdate = providerConversation.Messages.Any(static message => message.Role is AgentConversationRole.Tool);

        _state = _state with
        {
            Usage = refreshedUsage,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        if (shouldEmitPredictiveUpdate)
        {
            var usageEvent = new AgentSessionUpdateEvent(
                ProviderId,
                SessionId,
                DateTimeOffset.UtcNow,
                runId,
                AgentSessionUpdateKind.UsageUpdated,
                "Usage updated.",
                Usage: refreshedUsage with { LastOperation = null });
            await AppendEventsAsync([usageEvent], AgentEventPersistenceMode.TransientOnly, cancellationToken).ConfigureAwait(false);
        }

        await _store.UpsertStateAsync(_state, cancellationToken).ConfigureAwait(false);
        await UpdateSummaryAsync(summary => summary with { Usage = refreshedUsage, UpdatedAt = DateTimeOffset.UtcNow }, cancellationToken).ConfigureAwait(false);
    }

    private async Task AppendTurnDiffUpdatedAsync(
        AgentTurnFileChangeTracker fileChangeTracker,
        AgentRunId runId,
        CancellationToken cancellationToken)
    {
        var diff = fileChangeTracker.CreateUnifiedDiff();
        if (string.IsNullOrWhiteSpace(diff))
        {
            return;
        }

        var diffUpdated = new AgentSessionUpdateEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            runId,
            AgentSessionUpdateKind.DiffUpdated,
            "Turn diff updated.",
            CreateDiffDetails(diff));
        await AppendEventsAsync([diffUpdated], cancellationToken).ConfigureAwait(false);
    }

    // Returns the next prompt the last text of the message suggests (its next prompt tag), or null.
    private async Task<string?> AppendAssistantMessageAsync(
        AgentTurnResponse response,
        AgentRunId runId,
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo,
        CancellationToken cancellationToken)
    {
        var hasDurableAssistantOutput = response.AssistantMessage.Parts.Count > 0 || !response.RequiresProviderFollowUp;
        if (hasDurableAssistantOutput)
        {
            _conversation.Add(response.AssistantMessage);
        }
        // The message is complete: what its streamed texts still held back is in the texts that follow.
        ForgetTitleFilters();
        // The conversation and the raw message keep what the model wrote, which it is sent again. Everything that is
        // shown (the content events, the preview) is without its title and next prompt tags, whatever the mode of the session.
        string? modelTitle = null;
        string? nextPrompt = null;
        var providerConversation = CreateProviderConversation();
        var effectiveUsage = CreateConversationUsageSnapshot(
            systemMessage,
            developerInstructions,
            modelInfo,
            providerConversation.Messages,
            _state.Usage,
            response.Usage,
            usageIsIncremental: response.UsageIsIncremental);

        if (effectiveUsage?.LastOperation is not null)
        {
            effectiveUsage = StampOperationUsage(effectiveUsage, updateLastUsageTracking: true);
        }

        if (effectiveUsage is not null)
        {
            _lastUsagePrunedMediaCount = providerConversation.PrunedMediaCount;
        }

        _state = _state with
        {
            ProviderSessionId = response.ProviderSessionId ?? _state.ProviderSessionId,
            ProviderState = response.ProviderState ?? _state.ProviderState,
            // The provider answered from the point the session was forked at or rewound to: it has taken it up.
            ProviderBranch = null,
            Usage = effectiveUsage ?? _state.Usage,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var events = new List<AgentEvent>();
        if (hasDurableAssistantOutput)
        {
            events.Add(new AgentRawEvent(
                ProviderId,
                SessionId,
                DateTimeOffset.UtcNow,
                AssistantMessageEventType,
                SerializeLocalMessage(response.AssistantMessage),
                runId));
        }

        var assistantPartContentIds = response.AssistantPartContentIds;
        for (var partIndex = 0; partIndex < response.AssistantMessage.Parts.Count; partIndex++)
        {
            AddProviderActivities(events, response.ProviderActivities, runId, partIndex, last: false);
            var part = response.AssistantMessage.Parts[partIndex];
            var partContentId = assistantPartContentIds is not null &&
                                partIndex < assistantPartContentIds.Count &&
                                !string.IsNullOrWhiteSpace(assistantPartContentIds[partIndex])
                ? assistantPartContentIds[partIndex]
                : null;
            switch (part)
            {
                case AgentMessagePart.Text text:
                    var shown = AgentSessionTitleTag.Strip(text.Value, out var tagged, out var suggested) ?? string.Empty;
                    modelTitle = tagged ?? modelTitle;
                    // The suggestion ends the answer: a text that follows without one takes it back.
                    nextPrompt = suggested;
                    // A text that was only its tags shows nothing.
                    if (!ReferenceEquals(shown, text.Value) && string.IsNullOrWhiteSpace(shown)) break;
                    events.Add(new AgentContentCompletedEvent(
                        ProviderId,
                        SessionId,
                        DateTimeOffset.UtcNow,
                        runId,
                        AgentContentKind.Assistant,
                        partContentId ?? $"assistant:{Guid.CreateVersion7()}",
                        null,
                        shown));
                    break;
                case AgentMessagePart.Reasoning reasoning:
                    events.Add(new AgentContentCompletedEvent(
                        ProviderId,
                        SessionId,
                        DateTimeOffset.UtcNow,
                        runId,
                        AgentContentKind.Reasoning,
                        partContentId ?? $"reasoning:{Guid.CreateVersion7()}",
                        null,
                        reasoning.Value ?? string.Empty,
                        CreateReasoningDetails(
                            reasoning,
                            redactProtectedData: string.Equals(
                                _summary.ProtocolFamily,
                                "codex",
                                StringComparison.OrdinalIgnoreCase))));
                    break;
                case AgentMessagePart.ToolCall toolCall:
                    events.Add(new AgentActivityEvent(
                        ProviderId,
                        SessionId,
                        DateTimeOffset.UtcNow,
                        runId,
                        IsSkillActivationTool(toolCall) ? AgentActivityKind.Skill : AgentActivityKind.ToolCall,
                        AgentActivityPhase.Requested,
                        toolCall.CallId,
                        null,
                        toolCall.Name,
                        null,
                        CreateToolCallDetails(toolCall, _summary.ExecutionDirectory)));
                    break;
            }
        }

        AddProviderActivities(events, response.ProviderActivities, runId, response.AssistantMessage.Parts.Count, last: true);
        if (effectiveUsage is not null || response.Generation is not null)
        {
            events.Add(new AgentSessionUpdateEvent(
                ProviderId,
                SessionId,
                DateTimeOffset.UtcNow,
                runId,
                AgentSessionUpdateKind.UsageUpdated,
                "Usage updated.",
                Usage: effectiveUsage) { Generation = response.Generation });
        }

        await AppendEventsAsync(events, cancellationToken).ConfigureAwait(false);
        await _store.UpsertStateAsync(_state, cancellationToken).ConfigureAwait(false);
        var preview = NormalizeOptionalText(AgentSessionTitleTag.Strip(response.Summary)) ?? ExtractAssistantSummary(response.AssistantMessage);
        await UpdateSummaryAsync(summary => summary with
        {
            ModelId = summary.ModelId ?? _options.Model,
            ReasoningEffort = _options.ReasoningEffort ?? summary.ReasoningEffort,
            AgentPromptId = NormalizeOptionalText(_options.AgentPromptId) ?? summary.AgentPromptId,
            // Only a title CodeAlta chose follows the conversation, and only as the mode of the session says.
            Title = (summary.TitleSource is AgentSessionTitleSource.Auto
                ? TitleMode switch
                {
                    AgentSessionTitleMode.Model => AgentSessionTitles.FromMessage(modelTitle),
                    AgentSessionTitleMode.LastMessage => AgentSessionTitles.FromMessage(preview),
                    _ => null,
                }
                : null) ?? summary.Title,
            Summary = preview ?? summary.Summary,
            Usage = effectiveUsage ?? summary.Usage,
            UpdatedAt = DateTimeOffset.UtcNow,
        }, cancellationToken).ConfigureAwait(false);
        return nextPrompt;
    }

    // An activity the provider ran itself (a hosted web search) goes before the part it came before, as it happened.
    private void AddProviderActivities(
        List<AgentEvent> events,
        IReadOnlyList<AgentTurnProviderActivity>? activities,
        AgentRunId runId,
        int partIndex,
        bool last)
    {
        if (activities is null)
        {
            return;
        }

        foreach (var activity in activities)
        {
            if (activity.PartIndex == partIndex || (last && activity.PartIndex > partIndex))
            {
                events.Add(new AgentActivityEvent(
                    ProviderId,
                    SessionId,
                    DateTimeOffset.UtcNow,
                    runId,
                    activity.Kind,
                    activity.Phase,
                    activity.ActivityId,
                    null,
                    activity.Name,
                    activity.Message,
                    activity.Details));
            }
        }
    }

    private async ValueTask OnStreamingDeltaAsync(
        AgentRunId runId,
        AgentTurnDelta delta,
        AgentGenerationClock clock,
        CancellationToken cancellationToken)
    {
        var text = delta.Text;
        if (delta.Kind is AgentContentKind.Assistant && text.Length > 0)
        {
            // A title or next prompt tag is never shown, not even in part: what could be one is held back until it is known.
            text = TitleFilter(delta).Append(text);
            if (text.Length == 0) return;
        }

        var at = DateTimeOffset.UtcNow;
        clock.Observe(delta.Kind, delta.ContentId, text.Length, at);
        var details = GetStreamingDeltaDetails(delta);
        var @event = new AgentContentDeltaEvent(
            ProviderId,
            SessionId,
            at,
            runId,
            delta.Kind,
            delta.ContentId,
            null,
            text,
            details) { EstimatedTokensPerSecond = clock.Sample?.Rate(null) };
        await AppendEventsAsync([@event], AgentEventPersistenceMode.TransientOnly, cancellationToken).ConfigureAwait(false);
    }

    private AgentSessionUsage StampOperationUsage(AgentSessionUsage usage, bool updateLastUsageTracking)
    {
        if (usage.LastOperation is not { } recordedOperation)
        {
            return usage;
        }

        var effectiveModelForUsage = !string.IsNullOrWhiteSpace(recordedOperation.Model)
            ? recordedOperation.Model
            : _activeRunModelId ?? (_summary.ModelId ?? _options.Model);
        var effectiveContextForUsage = _activeRunContextSize ?? _contextSize ?? recordedOperation.ContextSize;
        var stampedOperation = recordedOperation with
        {
            Model = effectiveModelForUsage,
            IsTemporaryOverride = _activeRunIsTemporaryOverride ? true : recordedOperation.IsTemporaryOverride,
            ContextSize = effectiveContextForUsage,
        };
        if (updateLastUsageTracking)
        {
            _lastUsageModelId = effectiveModelForUsage;
            _lastUsageContextSize = effectiveContextForUsage;
            _lastUsageWasTemporaryOverride = _activeRunIsTemporaryOverride;
        }

        return usage with { LastOperation = stampedOperation };
    }

    private async ValueTask OnSessionUpdateAsync(
        AgentRunId runId,
        AgentTurnSessionUpdate update,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (TryGetDiscardDraftAttemptId(update.Details, out var discardedAttemptId))
        {
            RemoveTransientDraftDeltas(discardedAttemptId);
        }

        var durable = update.Durable || update.Kind is AgentSessionUpdateKind.Reconnecting;
        var usage = durable && update.Kind == AgentSessionUpdateKind.UsageUpdated && update.Usage?.LastOperation is not null
            ? StampOperationUsage(update.Usage, updateLastUsageTracking: false)
            : update.Usage;
        var @event = new AgentSessionUpdateEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            runId,
            update.Kind,
            update.Message,
            update.Details,
            Usage: usage);
        // A retry or a fallback of the provider says what went wrong before the run ended (or recovered): the journal
        // keeps it for whoever reads the session later, and the log has it too. Other warnings stay transient.
        if (durable && update.Kind is not AgentSessionUpdateKind.UsageUpdated && LogManager.IsInitialized)
        {
            Logger.Warn($"Provider {update.Kind} session={SessionId} run={runId.Value} provider={_providerKey}: {AgentErrorData.RedactText(update.Message ?? string.Empty)} {FormatLogDetails(update.Details)}");
        }

        await AppendEventsAsync(
                [@event],
                durable ? AgentEventPersistenceMode.DurableCanonical : AgentEventPersistenceMode.TransientOnly,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static string FormatLogDetails(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } value)
        {
            return string.Empty;
        }

        var text = value.GetRawText();
        return AgentErrorData.RedactText(text.Length <= AgentErrorData.MaxValueLength ? text : string.Concat(text.AsSpan(0, AgentErrorData.MaxValueLength), "…"));
    }

    private static string FormatLogData(IReadOnlyDictionary<string, string> data)
    {
        if (data.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var (key, value) in data)
        {
            builder.Append(' ').Append(key).Append('=');
            // The payload is the last thing of the line, on one line.
            builder.Append(value.ReplaceLineEndings(" "));
        }

        return builder.ToString();
    }

    // The details of the deltas of one attempt are the same for each of them: they are made once for it.
    private JsonElement? GetStreamingDeltaDetails(AgentTurnDelta delta)
    {
        if (delta.Details is not null)
        {
            return CreateStreamingDeltaDetails(delta);
        }

        if (Volatile.Read(ref _streamingDeltaDetails) is { } cached &&
            string.Equals(cached.AttemptId, delta.AttemptId, StringComparison.Ordinal) &&
            cached.IsDraft == delta.IsDraft)
        {
            return cached.Details;
        }

        var details = CreateStreamingDeltaDetails(delta);
        Volatile.Write(ref _streamingDeltaDetails, new StreamingDeltaDetails(delta.AttemptId, delta.IsDraft, details));
        return details;
    }

    private static JsonElement? CreateStreamingDeltaDetails(AgentTurnDelta delta)
    {
        if (delta.Details is not null &&
            string.IsNullOrWhiteSpace(delta.AttemptId) &&
            delta.IsDraft)
        {
            return delta.Details;
        }

        if (delta.Details is null &&
            string.IsNullOrWhiteSpace(delta.AttemptId) &&
            delta.IsDraft)
        {
            return null;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (delta.Details is { ValueKind: JsonValueKind.Object } details)
            {
                foreach (var property in details.EnumerateObject())
                {
                    property.WriteTo(writer);
                }
            }

            if (!string.IsNullOrWhiteSpace(delta.AttemptId))
            {
                writer.WriteString("attemptId", delta.AttemptId);
            }

            writer.WriteBoolean("draft", delta.IsDraft);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private void RemoveTransientDraftDeltas(string attemptId)
    {
        ForgetTitleFilters(attemptId);
        ForgetMaskedStreams(attemptId: attemptId);
        lock (_historyGate)
        {
            _historyDeltaCount -= _history.RemoveAll(@event => @event is AgentContentDeltaEvent delta &&
                TryGetDraftAttemptId(delta.Details, out var deltaAttemptId) &&
                string.Equals(deltaAttemptId, attemptId, StringComparison.Ordinal));
        }
    }

    private static bool TryGetDiscardDraftAttemptId(JsonElement? details, out string attemptId)
    {
        attemptId = string.Empty;
        if (details is not { ValueKind: JsonValueKind.Object } root ||
            !TryGetBooleanProperty(root, "discardDraft", out var discardDraft) ||
            !discardDraft)
        {
            return false;
        }

        return TryGetStringProperty(root, "draftAttemptId", out attemptId) &&
               !string.IsNullOrWhiteSpace(attemptId);
    }

    private static bool TryGetDraftAttemptId(JsonElement? details, out string attemptId)
    {
        attemptId = string.Empty;
        if (details is not { ValueKind: JsonValueKind.Object } root ||
            TryGetBooleanProperty(root, "draft", out var isDraft) && !isDraft)
        {
            return false;
        }

        return TryGetStringProperty(root, "attemptId", out attemptId) &&
               !string.IsNullOrWhiteSpace(attemptId);
    }

    private static bool TryGetStringProperty(JsonElement element, string propertyName, out string value)
    {
        if (element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(property.GetString()))
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetBooleanProperty(JsonElement element, string propertyName, out bool value)
    {
        if (element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = property.GetBoolean();
            return true;
        }

        value = false;
        return false;
    }

    private async Task<AgentReasoningEffort?> AppendModelSelectionEventAsync(
        AgentRunId runId,
        string? modelId,
        AgentReasoningEffort? effort,
        bool isModelOverridden,
        bool isTemporaryOverride,
        long? contextSizeOverride,
        CancellationToken cancellationToken)
    {
        var effectiveRunEffort = effort;
        // A provider whose list of efforts is complete sends no effort it does not list: the event says what the turn
        // runs with, not what the session asked for (Haiku of Claude Code has no reasoning effort).
        if (effort is { } asked)
        {
            var model = await ResolveModelInfoAsync(isModelOverridden ? modelId : null, contextSizeOverride, cancellationToken).ConfigureAwait(false);
            effort = EffectiveEffort(model, asked);
            if (asked == AgentReasoningEffort.Persistent)
            {
                effectiveRunEffort = effort;
            }

            if (effort is { } resolved && AgentReasoningEffortCapability.IsListComplete(model) && model?.SupportedReasoningEfforts?.Contains(resolved) != true)
            {
                effort = null;
            }
        }

        var update = new AgentSessionUpdateEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            runId,
            AgentSessionUpdateKind.ModelChanged,
            null,
            CreateModelSelectionDetails(modelId, effort, NormalizeOptionalText(_options.AgentPromptId), isTemporaryOverride));
        await AppendEventsAsync([update], cancellationToken).ConfigureAwait(false);
        return effectiveRunEffort;
    }

    private static AgentReasoningEffort? EffectiveEffort(AgentModelInfo? model, AgentReasoningEffort? effort)
        => effort == AgentReasoningEffort.Persistent ? AgentModelDefaults.ResolveReasoningEffort(model, effort) : effort;

    private static bool IsCatalogFallback(AgentModelInfo? model)
        => model?.Capabilities?.TryGetValue(AgentModelInfo.CatalogFallbackKey, out var fallback) == true && fallback is true;

    private JsonElement CreateModelSelectionDetails(string? modelId, AgentReasoningEffort? reasoningEffort, string? agentPromptId, bool isTemporary = false)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("providerKey", _providerKey);
            writer.WriteString("agentPromptId", string.IsNullOrWhiteSpace(agentPromptId) ? "default" : agentPromptId);
            writer.WriteString("promptId", string.IsNullOrWhiteSpace(agentPromptId) ? "default" : agentPromptId);
            if (string.IsNullOrWhiteSpace(modelId))
            {
                writer.WriteNull("modelId");
            }
            else
            {
                writer.WriteString("modelId", modelId);
            }

            if (reasoningEffort is { } effort)
            {
                writer.WriteString("reasoningEffort", effort.ToString());
            }

            if (isTemporary)
            {
                writer.WriteBoolean("temporary", true);
            }

            // History consumers restore the preference, while the timeline still reports what actually ran.
            if (!isTemporary && _options.ReasoningEffort == AgentReasoningEffort.Persistent
                && (_resolvedModelInfo is null || IsCatalogFallback(_resolvedModelInfo)))
            {
                writer.WriteString("requestedReasoningEffort", nameof(AgentReasoningEffort.Persistent));
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static string? NormalizeOptionalText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task AppendSystemPromptEventIfChangedAsync(
        AgentRunId runId,
        string? systemMessage,
        string? developerInstructions,
        string effectivePromptHash,
        CancellationToken cancellationToken)
    {
        var previousHash = string.IsNullOrWhiteSpace(_state.InstructionHash) ? null : _state.InstructionHash;
        if (string.Equals(previousHash, effectivePromptHash, StringComparison.Ordinal))
        {
            return;
        }

        var statistics = CreateSystemPromptStatistics(systemMessage, developerInstructions);
        var agentPromptUsage = ResolveAgentPromptUsage(NormalizeOptionalText(_options.AgentPromptId));
        // A provider that runs its own harness may give the instructions another way (appended to its own system
        // prompt, or with the first prompt): the record says how.
        var channel = (_turnExecutor as IAgentProviderInstructionsChannel)?.GetInstructionsChannel(SessionId) ?? DefaultInstructionsChannel;
        var promptEvent = new AgentSystemPromptEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            runId,
            previousHash is null ? "session_start" : "changed",
            effectivePromptHash,
            NormalizeOptionalText(_options.AgentPromptId),
            systemMessage,
            developerInstructions,
            new AgentSystemPromptProviderPayloadSummary(channel, AppliedToProvider: true, Lossy: false),
            CreateSystemPromptManifest(effectivePromptHash, agentPromptUsage, statistics, _options.InstructionTransformations, _options.InstructionReceipts, channel),
            statistics,
            new AgentSystemPromptChangeSummary(
                previousHash is null ? "initial" : "changed",
                previousHash is null ? ["system", "developer"] : [],
                [],
                previousHash is null ? [] : ["effective_prompt"]),
            agentPromptUsage);
        await AppendEventsAsync([promptEvent], cancellationToken).ConfigureAwait(false);
    }

    private AgentPromptUsageInfo? ResolveAgentPromptUsage(string? agentPromptId)
    {
        if (_options.AgentPromptUsage is { } usage)
        {
            return usage;
        }

        return string.IsNullOrWhiteSpace(agentPromptId)
            ? null
            : new AgentPromptUsageInfo(agentPromptId, null, null);
    }

    private static AgentSystemPromptStatistics CreateSystemPromptStatistics(string? systemMessage, string? developerInstructions)
    {
        var systemChars = systemMessage?.Length ?? 0;
        var developerChars = developerInstructions?.Length ?? 0;
        var systemTokens = EstimatePromptTokens(systemMessage);
        var developerTokens = EstimatePromptTokens(developerInstructions);
        return new AgentSystemPromptStatistics(systemTokens, developerTokens, systemTokens + developerTokens, systemChars, developerChars);
    }

    private static int EstimatePromptTokens(string? text)
        => checked((int)TokenEstimator.Estimate(text));

    private const string DefaultInstructionsChannel = "native-system-and-developer";

    private static string SanitizeReceiptField(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var trimmed = value.Trim();
        if (CodeAlta.Core.Security.SecretTextScanner.ScanText(trimmed, []).Count > 0)
        {
            return "[redacted]";
        }

        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars];
    }

    private static JsonElement CreateSystemPromptManifest(
        string effectivePromptHash,
        AgentPromptUsageInfo? agentPromptUsage,
        AgentSystemPromptStatistics statistics,
        IReadOnlyList<AgentInstructionTransformationInfo> transformations,
        IReadOnlyList<InstructionSourceReceipt> instructionReceipts,
        string instructionsChannel)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString("effectivePromptHash", effectivePromptHash);
            if (agentPromptUsage is null || string.IsNullOrWhiteSpace(agentPromptUsage.PromptName))
            {
                writer.WriteNull("agentPromptId");
            }
            else
            {
                writer.WriteString("agentPromptId", agentPromptUsage.PromptName);
                writer.WriteStartObject("agentPrompt");
                writer.WriteString("promptName", agentPromptUsage.PromptName);
                if (!string.IsNullOrWhiteSpace(agentPromptUsage.DisplayName))
                {
                    writer.WriteString("displayName", agentPromptUsage.DisplayName);
                }

                if (!string.IsNullOrWhiteSpace(agentPromptUsage.SourcePath))
                {
                    writer.WriteString("sourcePath", agentPromptUsage.SourcePath);
                }

                if (agentPromptUsage.BoundSkills is { Count: > 0 } boundSkills)
                {
                    writer.WriteStartArray("boundSkills");
                    foreach (var skill in boundSkills)
                    {
                        if (!string.IsNullOrWhiteSpace(skill))
                        {
                            writer.WriteStringValue(skill);
                        }
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteStartObject("provider");
            writer.WriteString("channelMapping", instructionsChannel);
            writer.WriteBoolean("appliedToProvider", true);
            writer.WriteBoolean("lossy", false);
            writer.WriteEndObject();
            writer.WriteStartObject("statistics");
            writer.WriteNumber("systemApproxTokens", statistics.SystemApproxTokens);
            writer.WriteNumber("developerApproxTokens", statistics.DeveloperApproxTokens);
            writer.WriteNumber("totalApproxTokens", statistics.TotalApproxTokens);
            writer.WriteNumber("systemChars", statistics.SystemChars);
            writer.WriteNumber("developerChars", statistics.DeveloperChars);
            writer.WriteEndObject();
            if (instructionReceipts is { Count: > 0 })
            {
                const int maxPersistedReceipts = 64;
                writer.WriteStartArray("parts");
                writer.WriteStartObject();
                writer.WriteString("name", "project.context");
                writer.WriteStartArray("receipts");
                var count = 0;
                foreach (var receipt in instructionReceipts)
                {
                    if (count++ >= maxPersistedReceipts) break;
                    writer.WriteStartObject();
                    writer.WriteString("displayPath", SanitizeReceiptField(receipt.DisplayPath, 200));
                    writer.WriteString("kind", SanitizeReceiptField(receipt.Kind, 40));
                    writer.WriteString("status", SanitizeReceiptField(receipt.Status, 40));
                    if (!string.IsNullOrWhiteSpace(receipt.Reason))
                    {
                        writer.WriteString("reason", SanitizeReceiptField(receipt.Reason, 160));
                    }

                    writer.WriteNumber("bytes", Math.Max(0, receipt.Bytes));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndArray();
            }

            if (transformations.Count > 0)
            {
                writer.WriteStartArray("instructionTransformations");
                foreach (var transformation in transformations)
                {
                    writer.WriteStartObject();
                    writer.WriteString("pluginRuntimeKey", transformation.PluginRuntimeKey);
                    writer.WriteString("runtimeContributionKey", transformation.RuntimeContributionKey);
                    if (!string.IsNullOrWhiteSpace(transformation.NaturalName))
                    {
                        writer.WriteString("naturalName", transformation.NaturalName);
                    }

                    writer.WriteNumber("order", transformation.Order);
                    writer.WriteString("stage", transformation.Stage);
                    writer.WriteString("disposition", transformation.Disposition);
                    writer.WriteStartArray("changedChannels");
                    foreach (var channel in transformation.ChangedChannels)
                    {
                        writer.WriteStringValue(channel);
                    }

                    writer.WriteEndArray();
                    if (!string.IsNullOrWhiteSpace(transformation.ChangeSummary))
                    {
                        writer.WriteString("changeSummary", transformation.ChangeSummary);
                    }

                    if (!string.IsNullOrWhiteSpace(transformation.ResultInstructionHash))
                    {
                        writer.WriteString("resultInstructionHash", transformation.ResultInstructionHash);
                    }

                    if (transformation.Metadata.Count > 0)
                    {
                        writer.WriteStartObject("metadata");
                        foreach (var pair in transformation.Metadata)
                        {
                            writer.WriteString(pair.Key, pair.Value);
                        }

                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private async Task AppendEventsAsync(
        IReadOnlyList<AgentEvent> events,
        CancellationToken cancellationToken)
        => await AppendEventsAsync(events, AgentEventPersistenceMode.DurableCanonical, cancellationToken).ConfigureAwait(false);

    private async Task AppendRunErrorAsync(AgentRunId runId, Exception exception)
    {
        var message = exception is OperationCanceledException
            ? "Run cancelled before the assistant response completed."
            : exception.Message;
        var errorEvent = new AgentErrorEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            message,
            exception,
            runId)
        {
            Failure = AgentFailureClassifier.Classify(exception),
        };

        // Logging must never keep the error out of the journal: a host without logging (a test) logs nothing.
        if (LogManager.IsInitialized && exception is not OperationCanceledException && errorEvent.ExceptionInfo is { } info)
        {
            Logger.Warn($"Run failed session={SessionId} run={runId.Value} provider={_providerKey} failure={errorEvent.Failure?.Kind.ToString() ?? "unknown"} exception={info.Type}: {AgentErrorData.RedactText(message)}{FormatLogData(info.CollectData())}");
        }

        try
        {
            await AppendEventsAsync([errorEvent], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception appendException) when (appendException is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task AppendEventsAsync(
        IReadOnlyList<AgentEvent> events,
        AgentEventPersistenceMode persistenceMode,
        CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return;
        }

        events = MaskSessionEvents(events);

        // Whatever compacts the conversation (the session or its provider), the model no longer has the files it read.
        if (events.Any(static @event => @event is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.CompactionStarted or AgentSessionUpdateKind.CompactionCompleted }))
        {
            _readFileGuard.Clear();
        }

        AddToHistory(events);
        if (persistenceMode is AgentEventPersistenceMode.DurableCanonical)
        {
            await _store.AppendEventsAsync(_protocolFamily, _providerKey, SessionId, events, cancellationToken).ConfigureAwait(false);
        }

        PublishEvents(events);
    }

    // No secret is kept, journaled or shown, not even one split between two deltas.
    private IReadOnlyList<AgentEvent> MaskSessionEvents(IReadOnlyList<AgentEvent> events)
        => SecretMasker is { } masker ? masker.MaskEvents(MaskStreams(masker, events)) : events;

    private void PublishEvents(IReadOnlyList<AgentEvent> events)
    {
        foreach (var @event in events)
        {
            Publish(@event);
        }
    }

    // The deltas of a content are masked as one text: a delta gives what can be shown, and holds back its end that could
    // begin a secret until the next delta of that content, or its completed content, tells. A delta that gives nothing is
    // not shown; what was held back is shown, masked, in a delta just before the completed content.
    private IReadOnlyList<AgentEvent> MaskStreams(AgentSecretMasker masker, IReadOnlyList<AgentEvent> events)
    {
        List<AgentEvent>? masked = null;
        lock (_maskedStreams)
        {
            if (_maskedStreams.Count == 0 && masker.IsEmpty) return events;
            for (var index = 0; index < events.Count; index++)
            {
                var @event = events[index];
                AgentEvent? before = null;
                AgentEvent? replacement = @event;
                if (@event is AgentContentDeltaEvent delta)
                {
                    var key = (delta.RunId, delta.Kind, delta.ContentId);
                    var attempt = TryGetDraftAttemptId(delta.Details, out var attemptId) ? attemptId : null;
                    // A delta of another attempt starts the text again: what the discarded draft held back is not part of it.
                    if (!_maskedStreams.TryGetValue(key, out var stream) || !string.Equals(stream.Attempt, attempt, StringComparison.Ordinal))
                    {
                        stream = (attempt, masker.CreateStream());
                        _maskedStreams[key] = stream;
                    }

                    var shown = stream.Text.Write(delta.Delta);
                    replacement = shown.Length == 0 ? null : ReferenceEquals(shown, delta.Delta) ? delta : delta with { Delta = shown };
                }
                else if (@event is AgentContentCompletedEvent completed && _maskedStreams.Remove((completed.RunId, completed.Kind, completed.ContentId), out var ended)
                    && ended.Text.Flush() is { Length: > 0 } rest)
                {
                    before = new AgentContentDeltaEvent(ProviderId, SessionId, completed.Timestamp, completed.RunId, completed.Kind, completed.ContentId,
                        completed.ParentActivityId, rest);
                }

                if (masked is null && before is null && ReferenceEquals(replacement, @event)) continue;
                masked ??= [.. events.Take(index)];
                if (before is not null) masked.Add(before);
                if (replacement is not null) masked.Add(replacement);
            }
        }

        return masked ?? events;
    }

    // Forgets the masking of the texts of a run that ended, or of an attempt whose draft is discarded: their contents are complete or gone.
    private void ForgetMaskedStreams(AgentRunId? runId = null, string? attemptId = null)
    {
        lock (_maskedStreams)
        {
            foreach (var (key, stream) in _maskedStreams.ToArray())
            {
                if ((runId is not null && key.Run == runId) || (attemptId is not null && string.Equals(stream.Attempt, attemptId, StringComparison.Ordinal)))
                {
                    _maskedStreams.Remove(key);
                }
            }
        }
    }

    // Adds events to the history the session keeps. The deltas of a content are dropped once its completed content is
    // added: it holds their text, and a history read back from the journal, which never records deltas, has it alone.
    private void AddToHistory(IReadOnlyList<AgentEvent> events)
    {
        lock (_historyGate)
        {
            foreach (var @event in events)
            {
                if (@event is AgentContentCompletedEvent completed && _historyDeltasByContent.TryGetValue(completed.ContentId, out var pending))
                {
                    var removed = _history.RemoveAll(item => item is AgentContentDeltaEvent delta &&
                        delta.Kind == completed.Kind &&
                        string.Equals(delta.ContentId, completed.ContentId, StringComparison.Ordinal) &&
                        delta.RunId == completed.RunId);
                    _historyDeltaCount -= removed;
                    // Deltas of another run or kind under the same content, or already removed with a discarded draft,
                    // keep the entry: it only costs a scan.
                    if (pending - removed > 0) _historyDeltasByContent[completed.ContentId] = pending - removed;
                    else _historyDeltasByContent.Remove(completed.ContentId);
                }
                else if (@event is AgentContentDeltaEvent added)
                {
                    _historyDeltaCount++;
                    _historyDeltasByContent[added.ContentId] = _historyDeltasByContent.GetValueOrDefault(added.ContentId) + 1;
                }

                _history.Add(@event);
            }
        }
    }

    private async Task<AgentTurnResponse> ExecuteTurnWithOverflowRecoveryAsync(
        AgentTurnRequest request,
        AgentRunId runId,
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo,
        CancellationToken cancellationToken,
        string? modelIdOverride = null)
    {
        try
        {
            return await ExecuteTurnWithOverflowRecoveryCoreAsync(request, runId, systemMessage, developerInstructions, modelInfo, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (_turnExecutor is IAgentProviderStateUpdates)
        {
            // A turn stopped or failed after its prompt was sent: the provider may have moved its conversation all the same.
            await RecordProviderStateUpdateAsync().ConfigureAwait(false);
            throw;
        }
    }

    // A provider that moved its conversation outside an answer (a turn stopped after its prompt was sent, a compaction)
    // gives the state that follows, which is recorded as the state of an answer is. A state that cannot be written is
    // left to the next answer: what failed is reported, not this.
    private async Task RecordProviderStateUpdateAsync()
    {
        if (_turnExecutor is not IAgentProviderStateUpdates updates || updates.TakeProviderState(SessionId) is not { } providerState)
        {
            return;
        }

        _state = _state with { ProviderState = providerState, UpdatedAt = DateTimeOffset.UtcNow };
        try
        {
            await _store.UpsertStateAsync(_state, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    private async Task<AgentTurnResponse> ExecuteTurnWithOverflowRecoveryCoreAsync(
        AgentTurnRequest request,
        AgentRunId runId,
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo,
        CancellationToken cancellationToken)
    {
        async Task<AgentTurnResponse> ExecuteRequestAsync(AgentTurnRequest input)
        {
            var clock = new AgentGenerationClock(DateTimeOffset.UtcNow);
            string? compaction = null;
            _runTrace?.RequestStarting();
            var response = await _requestExecutor.ExecuteTurnAsync(input,
                (delta, ct) => OnStreamingDeltaAsync(runId, delta, clock, ct),
                (update, ct) =>
                {
                    if (TryGetDiscardDraftAttemptId(update.Details, out _)) clock = new(DateTimeOffset.UtcNow);
                    else clock.Interrupt();
                    if (update.Kind == AgentSessionUpdateKind.CompactionCompleted) compaction = update.Message;
                    return OnSessionUpdateAsync(runId, update, ct);
                }, cancellationToken).ConfigureAwait(false);
            if (compaction is not null && _turnExecutor is IAgentProviderCompaction && response.Usage?.CurrentTokens is null)
            {
                var usage = ProviderCompactionUsage(_state.Usage, modelInfo, null, systemMessage, developerInstructions, compaction);
                _state = _state with { Usage = usage };
            }

            return response with { Generation = clock.Sample };
        }

        try
        {
            return await ExecuteRequestAsync(request).ConfigureAwait(false);
        }
        catch (AgentTurnExecutionException ex) when (ex.Failure.IsContextOverflow)
        {
            AgentCompactionOutcome? compacted;
            try
            {
                compacted = await CompactCoreAsync(
                        AgentCompactionTrigger.Overflow,
                        runId,
                        systemMessage,
                        developerInstructions,
                        modelInfo,
                        instructions: null,
                        cancellationToken,
                        modelIdOverride: request.IsTemporaryModelOverride ? request.ModelId : null)
                    .ConfigureAwait(false);
            }
            catch (Exception compactionEx) when (compactionEx is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"The provider reported a context-overflow error, but automatic compaction recovery could not complete: {compactionEx.Message}",
                    compactionEx);
            }

            if (compacted is null)
            {
                throw;
            }

            try
            {
                return await ExecuteRequestAsync(request with
                {
                    Conversation = ResolveAttachments(CreateProviderConversation().Messages, request.ModelInfo),
                    State = _state,
                }).ConfigureAwait(false);
            }
            catch (AgentTurnExecutionException retryEx) when (retryEx.Failure.IsContextOverflow)
            {
                throw;
            }
        }
    }

    private async Task MaybeCompactForThresholdAsync(
        AgentRunId? runId,
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo,
        AgentCompactionTrigger trigger,
        CancellationToken cancellationToken,
        string? modelIdOverride = null)
    {
        var settings = Provider.Compaction ?? AgentCompactionSettings.Default;
        if (!settings.Enabled)
        {
            return;
        }

        var lastInputTokens = string.IsNullOrWhiteSpace(modelIdOverride)
            ? GetLastReportedInputTokens((_summary.ModelId ?? _options.Model), _activeRunContextSize ?? _contextSize)
            : null;
        var budget = AgentTokenBudgetResolver.ResolveForCompaction(modelInfo, settings, trigger, lastInputTokens);
        if (budget.InputContextLimit is not > 0)
        {
            throw new InvalidOperationException("The resolved input-context limit is not usable.");
        }

        var providerConversation = CreateProviderConversation();
        var estimate = EstimateProviderPromptTokens(
            systemMessage,
            developerInstructions,
            providerConversation);
        var thresholdTokens = AgentTokenBudgetResolver.ResolveCompactionThreshold(budget.InputContextLimit.Value, modelInfo, settings);
        if (estimate.Tokens < thresholdTokens)
        {
            return;
        }

        _ = await CompactCoreAsync(
                trigger,
                runId,
                systemMessage,
                developerInstructions,
                modelInfo,
                instructions: null,
                cancellationToken,
                modelIdOverride: modelIdOverride)
            .ConfigureAwait(false);
    }

    private async Task<AgentCompactionOutcome?> CompactCoreAsync(
        AgentCompactionTrigger trigger,
        AgentRunId? runId,
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo,
        string? instructions,
        CancellationToken cancellationToken,
        string? modelIdOverride = null)
    {
        var settings = Provider.Compaction ?? AgentCompactionSettings.Default;
        if (trigger is not AgentCompactionTrigger.Manual && !settings.Enabled)
        {
            return null;
        }

        // A provider that keeps the conversation compacts it itself (and refuses a summary request): a local compaction
        // of the part this session read would summarize half a conversation, and reading the rest would read the journal.
        if (_earlierConversation is not null)
        {
            return null;
        }

        var lastInputTokens = string.IsNullOrWhiteSpace(modelIdOverride)
            ? GetLastReportedInputTokens((_summary.ModelId ?? _options.Model), _activeRunContextSize ?? _contextSize)
            : null;
        var budget = AgentTokenBudgetResolver.ResolveForCompaction(modelInfo, settings, trigger, lastInputTokens);
        if (budget.InputContextLimit is not > 0)
        {
            throw new InvalidOperationException("The resolved input-context limit is not usable.");
        }

        var started = new AgentSessionUpdateEvent(
            ProviderId,
            SessionId,
            DateTimeOffset.UtcNow,
            runId,
            AgentSessionUpdateKind.CompactionStarted,
            $"{trigger} local compaction started.");
        await AppendEventsAsync([started], cancellationToken).ConfigureAwait(false);
        await Task.Yield();
        _compactionSummaryOperations.Clear();
        _compactionRunId = runId;

        var now = DateTimeOffset.UtcNow;
        var latestUserRequest = GetLatestUserRequest(_conversation);
        var providerConversation = CreateProviderConversation();
        var currentPromptEstimate = EstimateProviderPromptTokens(
            systemMessage,
            developerInstructions,
            providerConversation);
        var currentPromptTokens = currentPromptEstimate.Tokens;
        var planningUsage = AgentUsageFactory.AttachWindowEstimate(
            _state.Usage,
            modelInfo,
            currentPromptTokens,
            _conversation.Count,
            now,
            currentPromptEstimate.IsEstimated ? "Estimated active context" : "Active context window");
        var checkpointContentId = $"compaction:{Guid.CreateVersion7()}";
        var postCompactionTargetRatio = ResolvePostCompactionTargetRatio(settings);
        var postCompactionTargetTokens = ResolvePostCompactionTargetTokens(settings, budget);
        var checkpointTargetTokens = ResolveCheckpointTargetTokens(settings, postCompactionTargetTokens);
        var summarizerMaxOutputTokens = GetCompactionSummarizerMaxOutputTokens(settings, budget, postCompactionTargetTokens);
        var fixedPromptTokens = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage,
            developerInstructions,
            [],
            usage: null).Tokens;
        AgentCompactionPreparation? preparation = null;
        AgentCompactionResult? result = null;
        AgentCompactionCheckpoint? checkpoint = null;
        AgentConversationMessage? checkpointMessage = null;
        IReadOnlyList<AgentConversationMessage>? retainedConversation = null;
        long? checkpointTokenEstimate = null;
        var planningAttemptCount = 0;
        var shrinkAttempted = false;
        // An attempt that is planned again made its summary requests too: they are counted with the next ones.
        var summaryCallCount = 0;
        long summaryPromptInputTokens = 0;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            planningAttemptCount = attempt + 1;
            long? promptBudgetOverride = attempt == 2
                ? budget.InputContextLimit ?? currentPromptTokens
                : postCompactionTargetTokens;
            var keepAnchorOnly = attempt == 2;
            try
            {
                preparation = AgentCompactionPlanner.Prepare(
                    trigger,
                    systemMessage,
                    developerInstructions,
                    _conversation,
                    planningUsage,
                    budget,
                    settings,
                    FindLatestUserContentId(),
                    checkpointTokenEstimate,
                    promptBudgetOverride,
                    keepAnchorOnly,
                    allowOversizedAnchorReduction: attempt == 2);
            }
            catch (InvalidOperationException) when (attempt < 2)
            {
                preparation = null;
                continue;
            }

            if (preparation?.OversizedAnchorMessage is { } oversizedAnchorMessage &&
                AgentMediaCompaction.ContainsPrunableInlineImages(
                    [oversizedAnchorMessage],
                    ShouldPreserveInlineMediaInCompactedMessage))
            {
                preparation = TryCreateInlineMediaCompactionPreparation(
                    trigger,
                    systemMessage,
                    developerInstructions,
                    planningUsage) ?? preparation;
            }

            if (preparation is null)
            {
                preparation = TryCreateInlineMediaCompactionPreparation(
                    trigger,
                    systemMessage,
                    developerInstructions,
                    planningUsage);
                if (preparation is null)
                {
                    return null;
                }
            }

            var summaryResult = await _compactionSummarizer.SummarizeAsync(
                    ProviderId,
                    Provider,
                    SessionId,
                    NormalizeOptionalText(modelIdOverride) ?? modelInfo?.Id ?? _summary.ModelId ?? _options.Model,
                    modelInfo,
                    budget,
                    _summary.ExecutionDirectory,
                    _state,
                    preparation,
                    _history,
                    latestUserRequest,
                    summarizerMaxOutputTokens,
                    instructions,
                    cancellationToken)
                .ConfigureAwait(false);
            summaryResult = summaryResult with
            {
                SummaryCallCount = summaryCallCount + summaryResult.SummaryCallCount,
                SummaryPromptInputTokens = summaryPromptInputTokens + summaryResult.SummaryPromptInputTokens,
            };
            (summaryCallCount, summaryPromptInputTokens) = (summaryResult.SummaryCallCount, summaryResult.SummaryPromptInputTokens);

            checkpointTokenEstimate = AgentTokenEstimator.EstimateCheckpointTokens(summaryResult.Summary);
            var unprunedRetainedConversation = new List<AgentConversationMessage>(
                preparation.TurnPrefixMessages.Count + preparation.MessagesToKeep.Count);
            unprunedRetainedConversation.AddRange(preparation.TurnPrefixMessages);
            unprunedRetainedConversation.AddRange(preparation.MessagesToKeep);
            var firstKeptEventOffset = TryResolveFirstKeptEventOffset(unprunedRetainedConversation);
            var retainedMediaPruneResult = AgentMediaCompaction.PruneInlineImages(
                unprunedRetainedConversation,
                ShouldPreserveInlineMediaInCompactedMessage);
            retainedConversation = retainedMediaPruneResult.Messages;
            checkpoint = new AgentCompactionCheckpoint
            {
                Version = 2,
                ContentId = checkpointContentId,
                Trigger = trigger.ToString().ToLowerInvariant(),
                Summary = summaryResult.Summary,
                FirstKeptEventOffset = firstKeptEventOffset,
                AnchorContentId = preparation.AnchorContentId,
                IsSplitTurn = summaryResult.IsSplitTurn,
                TokensBefore = summaryResult.TokensBefore,
                SummarizedMessageCount = summaryResult.MessagesSummarized,
                KeptMessageCount = retainedConversation.Count,
                SummaryPromptInputTokens = summaryResult.SummaryPromptInputTokens,
                SummaryPromptIncludedMessageCount = summaryResult.SummaryPromptIncludedMessages,
                SummaryPromptTotalMessageCount = summaryResult.SummaryPromptTotalMessages,
                SummaryCallCount = summaryResult.SummaryCallCount,
                SummaryMaxOutputTokens = summaryResult.SummaryMaxOutputTokens,
                CompressionRatio = summaryResult.CompressionRatio,
                TargetRatio = postCompactionTargetRatio,
                TargetTokens = postCompactionTargetTokens,
                TargetMet = null,
                TargetMissReason = null,
                PlanningAttemptCount = planningAttemptCount,
                CheckpointTokens = checkpointTokenEstimate,
                FixedPromptTokens = fixedPromptTokens,
                RetainedMessageTokens = retainedConversation.Sum(AgentTokenEstimator.EstimateMessage),
                ModelVisibleReadFileCount = summaryResult.ModelVisibleReadFileCount,
                ModelVisibleModifiedFileCount = summaryResult.ModelVisibleModifiedFileCount,
                ReadFiles = summaryResult.ReadFiles,
                ModifiedFiles = summaryResult.ModifiedFiles,
                OmittedToolResultCount = summaryResult.SerializerStatistics.OmittedToolResultCount,
                OmittedReasoningCount = summaryResult.SerializerStatistics.OmittedReasoningCount,
                OmittedAttachmentCount = summaryResult.SerializerStatistics.OmittedAttachmentCount,
                DroppedMessageCount = summaryResult.SerializerStatistics.DroppedMessageCount,
                SerializedToolResultCharacters = summaryResult.SerializerStatistics.SerializedToolResultCharacters,
                SerializedReasoningCharacters = summaryResult.SerializerStatistics.SerializedReasoningCharacters,
                TotalToolCallCount = summaryResult.SerializerStatistics.TotalToolCallCount,
                SerializedToolCallCount = summaryResult.SerializerStatistics.SerializedToolCallCount,
                CollapsedToolCallCount = summaryResult.SerializerStatistics.CollapsedToolCallCount,
                TotalToolResultCount = summaryResult.SerializerStatistics.TotalToolResultCount,
                SerializedToolResultCount = summaryResult.SerializerStatistics.SerializedToolResultCount,
                SerializedToolResultExcerptCount = summaryResult.SerializerStatistics.SerializedToolResultExcerptCount,
                TotalReasoningCount = summaryResult.SerializerStatistics.TotalReasoningCount,
                SerializedReasoningCount = summaryResult.SerializerStatistics.SerializedReasoningCount,
                TotalAttachmentCount = summaryResult.SerializerStatistics.TotalAttachmentCount,
                SerializedAttachmentCount = summaryResult.SerializerStatistics.SerializedAttachmentCount,
                ChunkCount = summaryResult.ChunkCount,
                OversizedAnchorReduced = summaryResult.OversizedAnchorReduced,
                KeptMessages = retainedConversation,
            };
            checkpointMessage = checkpoint.CreateMessage();

            var candidateConversation = new List<AgentConversationMessage>(retainedConversation.Count + 1)
            {
                checkpointMessage,
            };
            candidateConversation.AddRange(retainedConversation);

            var tokensAfter = AgentTokenEstimator.EstimatePromptTokens(
                systemMessage,
                developerInstructions,
                candidateConversation,
                usage: null).Tokens;
            var compressionRatio = summaryResult.TokensBefore > 0
                ? (double)tokensAfter / summaryResult.TokensBefore
                : (double?)null;
            var targetMet = tokensAfter <= postCompactionTargetTokens;
            if (!targetMet &&
                !shrinkAttempted &&
                attempt < 2 &&
                ShouldShrinkCompactionSummary(postCompactionTargetTokens, checkpointTokenEstimate.Value, checkpointTargetTokens))
            {
                shrinkAttempted = true;
                summaryResult = await _compactionSummarizer.ShrinkSummaryAsync(
                        ProviderId,
                        Provider,
                        SessionId,
                        NormalizeOptionalText(modelIdOverride) ?? modelInfo?.Id ?? _summary.ModelId ?? _options.Model,
                        modelInfo,
                        _summary.ExecutionDirectory,
                        _state,
                        summaryResult,
                        latestUserRequest,
                        checkpointTargetTokens,
                        summarizerMaxOutputTokens,
                        instructions,
                        cancellationToken)
                    .ConfigureAwait(false);
                (summaryCallCount, summaryPromptInputTokens) = (summaryResult.SummaryCallCount, summaryResult.SummaryPromptInputTokens);

                checkpointTokenEstimate = AgentTokenEstimator.EstimateCheckpointTokens(summaryResult.Summary);
                checkpoint = checkpoint with
                {
                    Summary = summaryResult.Summary,
                    SummaryPromptInputTokens = summaryResult.SummaryPromptInputTokens,
                    SummaryCallCount = summaryResult.SummaryCallCount,
                    SummaryMaxOutputTokens = summaryResult.SummaryMaxOutputTokens,
                    CheckpointTokens = checkpointTokenEstimate,
                    ModelVisibleReadFileCount = summaryResult.ModelVisibleReadFileCount,
                    ModelVisibleModifiedFileCount = summaryResult.ModelVisibleModifiedFileCount,
                };
                checkpointMessage = checkpoint.CreateMessage();
                candidateConversation = new List<AgentConversationMessage>(retainedConversation.Count + 1)
                {
                    checkpointMessage,
                };
                candidateConversation.AddRange(retainedConversation);
                tokensAfter = AgentTokenEstimator.EstimatePromptTokens(
                    systemMessage,
                    developerInstructions,
                    candidateConversation,
                    usage: null).Tokens;
                compressionRatio = summaryResult.TokensBefore > 0
                    ? (double)tokensAfter / summaryResult.TokensBefore
                    : (double?)null;
                targetMet = tokensAfter <= postCompactionTargetTokens;
            }

            if (FitsResolvedPromptBudget(tokensAfter, budget))
            {
                if (!targetMet && attempt < 2)
                {
                    continue;
                }

                var retainedMessageTokens = retainedConversation.Sum(AgentTokenEstimator.EstimateMessage);
                var postCompactionInputRatio = budget.InputContextLimit is > 0
                    ? (double)tokensAfter / budget.InputContextLimit.Value
                    : (double?)null;
                var targetMissReason = DetermineTargetMissReason(
                    preparation,
                    summaryResult,
                    targetMet,
                    postCompactionTargetTokens,
                    fixedPromptTokens,
                    checkpointTokenEstimate.Value,
                    retainedMessageTokens);
                result = summaryResult with
                {
                    TokensAfter = tokensAfter,
                    CompressionRatio = compressionRatio,
                    TargetRatio = postCompactionTargetRatio,
                    TargetTokens = postCompactionTargetTokens,
                    TargetMet = targetMet,
                    TargetMissReason = targetMissReason,
                    PlanningAttemptCount = planningAttemptCount,
                    PostCompactionInputRatio = postCompactionInputRatio,
                    CheckpointTokens = checkpointTokenEstimate,
                    FixedPromptTokens = fixedPromptTokens,
                    RetainedMessageTokens = retainedMessageTokens,
                };
                checkpoint = checkpoint with
                {
                    TokensAfter = tokensAfter,
                    CompressionRatio = compressionRatio,
                    TargetRatio = postCompactionTargetRatio,
                    TargetTokens = postCompactionTargetTokens,
                    TargetMet = targetMet,
                    TargetMissReason = targetMissReason,
                    PlanningAttemptCount = planningAttemptCount,
                    PostCompactionInputRatio = postCompactionInputRatio,
                    CheckpointTokens = checkpointTokenEstimate,
                    FixedPromptTokens = fixedPromptTokens,
                    RetainedMessageTokens = retainedMessageTokens,
                };
                if (_activeRunConversationStartIndex is not null)
                {
                    // A split turn may keep only the anchor and a suffix. Map the first surviving
                    // active message by identity before pruning rewrites it. Skip the new checkpoint.
                    var firstActive = unprunedRetainedConversation.FindIndex(ShouldPreserveInlineMediaForActiveRun);
                    _activeRunConversationStartIndex = 1 + (firstActive < 0 ? retainedConversation.Count : firstActive);
                }

                break;
            }
        }

        if (preparation is null || result is null || checkpoint is null || checkpointMessage is null || retainedConversation is null)
        {
            throw new InvalidOperationException("Compaction summarization could not produce a prompt that fits the resolved limits after bounded replanning.");
        }

        if (SumCompactionSummaryUsage(_compactionSummaryOperations) is { } summaryUsage)
        {
            checkpoint = checkpoint with
            {
                SummaryInputTokens = summaryUsage.InputTokens,
                SummaryCachedInputTokens = summaryUsage.CachedInputTokens,
                SummaryCacheWriteTokens = summaryUsage.CacheWriteTokens,
                SummaryOutputTokens = summaryUsage.OutputTokens,
                SummaryCost = summaryUsage.Cost,
                SummaryCostUnit = summaryUsage.CostUnit,
            };
        }

        _conversation.Clear();
        _conversation.Add(checkpointMessage);
        _conversation.AddRange(retainedConversation);

        var completedAt = DateTimeOffset.UtcNow;
        var usage = CreateCompactionUsage(result, budget, _conversation.Count, _state.Usage);
        _lastUsagePrunedMediaCount = default;
        _state = _state with
        {
            CompactionEventOffset = CountDurableEvents() + 1,
            CompactionSummaryContentId = checkpoint.ContentId,
            CompactionCheckpointEventId = checkpoint.ContentId,
            LastCompactedAt = completedAt,
            LastCompactionTrigger = checkpoint.Trigger,
            LastCompactionTokensBefore = result.TokensBefore,
            LastCompactionTokensAfter = result.TokensAfter,
            Usage = usage,
            UpdatedAt = completedAt,
        };
        var rawCheckpoint = new AgentRawEvent(
            ProviderId,
            SessionId,
            completedAt,
            CompactionCheckpointEventType,
            JsonSerializer.SerializeToElement(checkpoint, AgentJsonSerializerContext.Default.AgentCompactionCheckpoint),
            runId);
        var completionMessage = result.MessagesSummarized == 0 && result.SerializerStatistics.OmittedAttachmentCount > 0
            ? $"{trigger} local compaction compacted inline media attachments in retained context."
            : $"{trigger} local compaction summarized {result.MessagesSummarized} messages.";
        var completed = new AgentSessionUpdateEvent(
            ProviderId,
            SessionId,
            completedAt,
            runId,
            AgentSessionUpdateKind.CompactionCompleted,
            completionMessage,
            Details: CreateCompactionDetailsElement(checkpoint),
            Usage: usage);
        await AppendEventsAsync([rawCheckpoint, completed], cancellationToken).ConfigureAwait(false);
        await _store.UpsertStateAsync(_state, cancellationToken).ConfigureAwait(false);
        await UpdateSummaryAsync(summary => summary with { Usage = usage, UpdatedAt = completedAt }, cancellationToken).ConfigureAwait(false);

        long? tokensRemoved = result.TokensAfter is null ? null : Math.Max(0, result.TokensBefore - result.TokensAfter.Value);
        return new AgentCompactionOutcome(
            Success: true,
            Message: completed.Message,
            MessagesRemoved: result.MessagesSummarized,
            TokensRemoved: tokensRemoved,
            PreCompactionTokens: result.TokensBefore,
            PostCompactionTokens: result.TokensAfter) { Summary = checkpoint.Summary };
    }

    // A summary request of a compaction is an operation of the session: its usage is recorded when it answers, so
    // that the statistics of the turn count it, also when the compaction fails afterwards. The window of the usage
    // stays the one of the conversation, which the summary request is not part of.
    private async ValueTask RecordCompactionSummaryUsageAsync(AgentOperationUsageSnapshot operation, CancellationToken cancellationToken)
    {
        _compactionSummaryOperations.Add(operation);
        var now = DateTimeOffset.UtcNow;
        var usage = (_state.Usage ?? new AgentSessionUsage(Scope: AgentUsageScope.LastOperation, Source: AgentUsageSource.ProviderUsage)) with
        {
            LastOperation = operation,
            UpdatedAt = now,
            // The provider counted this request: the usage is no longer only an estimate.
            Source = IsEstimateOnly(_state.Usage) ? AgentUsageSource.ProviderUsage : _state.Usage!.Source,
        };
        _state = _state with { Usage = usage, UpdatedAt = now };
        await UpdateSummaryAsync(summary => summary with { Usage = usage, UpdatedAt = now }, cancellationToken, persist: false).ConfigureAwait(false);
        var recorded = new AgentSessionUpdateEvent(
            ProviderId,
            SessionId,
            now,
            _compactionRunId,
            AgentSessionUpdateKind.UsageUpdated,
            "Compaction summary usage updated.",
            Usage: usage);
        await AppendEventsAsync([recorded], cancellationToken).ConfigureAwait(false);
    }

    // What the summary requests of one compaction used together. A cost adds up in one unit: the unit of the first
    // request that reports one.
    private static CompactionSummaryUsage? SumCompactionSummaryUsage(IReadOnlyList<AgentOperationUsageSnapshot> operations)
    {
        if (operations.Count == 0)
        {
            return null;
        }

        long input = 0, cached = 0, cacheWrite = 0, output = 0;
        double? cost = null;
        string? costUnit = null;
        foreach (var operation in operations)
        {
            var split = AgentInputTokenUsage.From(operation);
            input += split?.Total ?? 0;
            cached += split?.CacheRead ?? 0;
            cacheWrite += split?.CacheWrite ?? 0;
            output += Math.Max(0, operation.OutputTokens ?? 0);
            if (operation.Cost is { } operationCost && (cost is null || string.Equals(costUnit, operation.CostUnit, StringComparison.Ordinal)))
            {
                cost = (cost ?? 0) + operationCost;
                costUnit = operation.CostUnit;
            }
        }

        return new CompactionSummaryUsage(input, cached, cacheWrite, output, cost, costUnit);
    }

    private readonly record struct CompactionSummaryUsage(
        long InputTokens,
        long CachedInputTokens,
        long CacheWriteTokens,
        long OutputTokens,
        double? Cost,
        string? CostUnit);

    private static int GetCompactionSummarizerMaxOutputTokens(
        AgentCompactionSettings settings,
        AgentTokenBudget budget,
        long postCompactionTargetTokens)
    {
        var ratio = settings.SummaryOutputRatio > 0
            ? Math.Min(settings.SummaryOutputRatio, AgentCompactionSettings.MaxSummaryOutputRatio)
            : AgentCompactionSettings.DefaultSummaryOutputRatio;
        var hardCap = budget.InputContextLimit is > 0
            ? (long)Math.Ceiling(budget.InputContextLimit.Value * ratio)
            : 1L;
        var summaryShare = settings.SummaryShareOfTarget > 0
            ? Math.Min(settings.SummaryShareOfTarget, AgentCompactionSettings.MaxSummaryShareOfTarget)
            : AgentCompactionSettings.DefaultSummaryShareOfTarget;
        var desired = Math.Max((long)Math.Floor(postCompactionTargetTokens * summaryShare), 1L);
        desired = Math.Min(desired, hardCap);

        // An assumed limit is a guess: its ratios could ask for a summary too small to be accepted or worth keeping, or
        // too large for a model whose output limit is not known either. A known output limit still clamps below.
        if (budget.IsInputContextLimitAssumed)
        {
            var ceiling = budget.MaxOutputTokens is > 0 ? long.MaxValue : AgentCompactionSettings.MaxAssumedSummaryOutputTokens;
            desired = Math.Clamp(desired, AgentCompactionSettings.MinSummaryOutputTokens, ceiling);
        }

        if (budget.MaxOutputTokens is > 0)
        {
            desired = Math.Min(desired, budget.MaxOutputTokens.Value);
        }

        return (int)Math.Clamp(desired, 1L, int.MaxValue);
    }

    // Tracks which model/context size produced the last reported usage so overflow/threshold budgeting never reuses
    // token counts across a temporary skill override (in either direction) or a model/context switch.
    private string? _activeRunModelId;
    private long? _activeRunContextSize;
    private bool _activeRunIsTemporaryOverride;
    private string? _lastUsageModelId;
    private long? _lastUsageContextSize;
    private bool _lastUsageWasTemporaryOverride;

    // The input of the last request of the conversation the provider reported. The request that overflowed reported
    // nothing, so it is the size of one the model accepted; a summary request says nothing of that.
    private long? GetLastReportedInputTokens(string? currentModelId, long? currentContextSize)
    {
        if (_lastUsageWasTemporaryOverride)
        {
            return null;
        }

        var operation = _state.Usage?.LastOperation;
        if (operation is null ||
            operation.IsTemporaryOverride == true ||
            string.Equals(operation.Initiator, AgentCompactionSummarizer.UsageInitiator, StringComparison.Ordinal))
        {
            return null;
        }

        var effectiveModelId = string.IsNullOrWhiteSpace(currentModelId) ? (_summary.ModelId ?? _options.Model) : currentModelId;
        var recordedModelId = !string.IsNullOrWhiteSpace(operation.Model) ? operation.Model : _lastUsageModelId;
        if (!string.IsNullOrWhiteSpace(recordedModelId) &&
            !string.IsNullOrWhiteSpace(effectiveModelId) &&
            !string.Equals(recordedModelId, effectiveModelId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var recordedContextSize = operation.ContextSize ?? _lastUsageContextSize;
        if (recordedContextSize is not null && currentContextSize != recordedContextSize)
        {
            return null;
        }

        return AgentInputTokenUsage.From(operation)?.Total is > 0 and var total ? total : null;
    }

    private static double ResolvePostCompactionTargetRatio(AgentCompactionSettings settings)
        => settings.PostCompactionTargetRatio > 0
            ? Math.Min(settings.PostCompactionTargetRatio, AgentCompactionSettings.MaxPostCompactionTargetRatio)
            : AgentCompactionSettings.DefaultPostCompactionTargetRatio;

    private static long ResolvePostCompactionTargetTokens(AgentCompactionSettings settings, AgentTokenBudget budget)
    {
        var inputContextLimit = budget.InputContextLimit is > 0
            ? budget.InputContextLimit.Value
            : 1L;
        return Math.Max((long)Math.Floor(inputContextLimit * ResolvePostCompactionTargetRatio(settings)), 1L);
    }

    private static long ResolveCheckpointTargetTokens(AgentCompactionSettings settings, long postCompactionTargetTokens)
    {
        var summaryShare = settings.SummaryShareOfTarget > 0
            ? Math.Min(settings.SummaryShareOfTarget, AgentCompactionSettings.MaxSummaryShareOfTarget)
            : AgentCompactionSettings.DefaultSummaryShareOfTarget;
        return Math.Max((long)Math.Floor(postCompactionTargetTokens * summaryShare), 1L);
    }

    private static bool ShouldShrinkCompactionSummary(
        long postCompactionTargetTokens,
        long checkpointTokens,
        long checkpointTargetTokens)
    {
        var relativeSummarySizeThreshold = Math.Max(checkpointTargetTokens, postCompactionTargetTokens / 2);
        return checkpointTokens > checkpointTargetTokens || checkpointTokens >= relativeSummarySizeThreshold;
    }

    private static string DetermineTargetMissReason(
        AgentCompactionPreparation preparation,
        AgentCompactionResult result,
        bool targetMet,
        long postCompactionTargetTokens,
        long fixedPromptTokens,
        long checkpointTokens,
        long retainedMessageTokens)
    {
        if (targetMet)
        {
            return "none";
        }

        if (fixedPromptTokens >= postCompactionTargetTokens)
        {
            return "fixed_prompt";
        }

        if (result.OversizedAnchorReduced || preparation.OversizedAnchorMessage is not null)
        {
            return result.OversizedAnchorReduced ? "oversized_anchor_reduced" : "latest_user_anchor";
        }

        var anchorTokens = preparation.TurnPrefixMessages
            .Where(static message => message.Role is AgentConversationRole.User)
            .Sum(AgentTokenEstimator.EstimateMessage);
        if (anchorTokens > 0 && fixedPromptTokens + checkpointTokens + anchorTokens > postCompactionTargetTokens)
        {
            return "latest_user_anchor";
        }

        if (fixedPromptTokens + checkpointTokens > postCompactionTargetTokens || checkpointTokens >= postCompactionTargetTokens / 2)
        {
            return "summary_size";
        }

        if (retainedMessageTokens > 0)
        {
            return "retained_suffix";
        }

        return "input_fit_only";
    }

    private static JsonElement CreateCompactionDetailsElement(AgentCompactionCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", "codealta.localCompaction.v1");
            writer.WriteString("contentId", checkpoint.ContentId);
            writer.WriteString("trigger", checkpoint.Trigger);
            writer.WriteString("summaryMarkdown", checkpoint.Summary);
            writer.WriteString("anchorContentId", checkpoint.AnchorContentId);
            writer.WriteNumber("tokensBefore", checkpoint.TokensBefore);
            if (checkpoint.TokensAfter is { } tokensAfter)
            {
                writer.WriteNumber("tokensAfter", tokensAfter);
                writer.WriteNumber("tokensRemoved", Math.Max(0, checkpoint.TokensBefore - tokensAfter));
            }
            else
            {
                writer.WriteNull("tokensAfter");
                writer.WriteNull("tokensRemoved");
            }

            if (checkpoint.CompressionRatio is { } compressionRatio)
            {
                writer.WriteNumber("compressionRatio", compressionRatio);
            }
            else
            {
                writer.WriteNull("compressionRatio");
            }

            if (checkpoint.TargetRatio is { } targetRatio)
            {
                writer.WriteNumber("targetRatio", targetRatio);
            }
            else
            {
                writer.WriteNull("targetRatio");
            }

            if (checkpoint.TargetTokens is { } targetTokens)
            {
                writer.WriteNumber("targetTokens", targetTokens);
            }
            else
            {
                writer.WriteNull("targetTokens");
            }

            if (checkpoint.TargetMet is { } targetMet)
            {
                writer.WriteBoolean("targetMet", targetMet);
            }
            else
            {
                writer.WriteNull("targetMet");
            }

            writer.WriteString("targetMissReason", checkpoint.TargetMissReason);
            if (checkpoint.PlanningAttemptCount is { } planningAttemptCount)
            {
                writer.WriteNumber("planningAttemptCount", planningAttemptCount);
            }
            else
            {
                writer.WriteNull("planningAttemptCount");
            }

            if (checkpoint.PostCompactionInputRatio is { } postCompactionInputRatio)
            {
                writer.WriteNumber("postCompactionInputRatio", postCompactionInputRatio);
            }
            else
            {
                writer.WriteNull("postCompactionInputRatio");
            }

            if (checkpoint.CheckpointTokens is { } checkpointTokens)
            {
                writer.WriteNumber("checkpointTokens", checkpointTokens);
            }
            else
            {
                writer.WriteNull("checkpointTokens");
            }

            if (checkpoint.FixedPromptTokens is { } fixedPromptTokens)
            {
                writer.WriteNumber("fixedPromptTokens", fixedPromptTokens);
            }
            else
            {
                writer.WriteNull("fixedPromptTokens");
            }

            if (checkpoint.RetainedMessageTokens is { } retainedMessageTokens)
            {
                writer.WriteNumber("retainedMessageTokens", retainedMessageTokens);
            }
            else
            {
                writer.WriteNull("retainedMessageTokens");
            }

            writer.WriteNumber("summarizedMessageCount", checkpoint.SummarizedMessageCount);
            writer.WriteNumber("keptMessageCount", checkpoint.KeptMessageCount);
            writer.WriteNumber("messagesAfter", checkpoint.KeptMessageCount + 1);
            writer.WriteNumber("summaryPromptInputTokens", checkpoint.SummaryPromptInputTokens);
            // What the provider reported for the summary requests, beside the estimate made before them.
            if (checkpoint.SummaryInputTokens is { } summaryInputTokens)
            {
                writer.WriteNumber("summaryInputTokens", summaryInputTokens);
                writer.WriteNumber("summaryCachedInputTokens", checkpoint.SummaryCachedInputTokens ?? 0);
                writer.WriteNumber("summaryCacheWriteTokens", checkpoint.SummaryCacheWriteTokens ?? 0);
                writer.WriteNumber("summaryOutputTokens", checkpoint.SummaryOutputTokens ?? 0);
                if (checkpoint.SummaryCost is { } summaryCost)
                {
                    writer.WriteNumber("summaryCost", summaryCost);
                    if (!string.IsNullOrWhiteSpace(checkpoint.SummaryCostUnit))
                    {
                        writer.WriteString("summaryCostUnit", checkpoint.SummaryCostUnit);
                    }
                }
            }

            writer.WriteNumber("summaryPromptIncludedMessageCount", checkpoint.SummaryPromptIncludedMessageCount);
            writer.WriteNumber("summaryPromptTotalMessageCount", checkpoint.SummaryPromptTotalMessageCount);
            writer.WriteNumber("summaryCallCount", checkpoint.SummaryCallCount);
            writer.WriteNumber("summaryMaxOutputTokens", checkpoint.SummaryMaxOutputTokens);
            writer.WriteNumber("chunkCount", checkpoint.ChunkCount);
            writer.WriteBoolean("isSplitTurn", checkpoint.IsSplitTurn);
            writer.WriteBoolean("oversizedAnchorReduced", checkpoint.OversizedAnchorReduced);
            writer.WriteNumber("omittedToolResultCount", checkpoint.OmittedToolResultCount);
            writer.WriteNumber("omittedReasoningCount", checkpoint.OmittedReasoningCount);
            writer.WriteNumber("omittedAttachmentCount", checkpoint.OmittedAttachmentCount);
            writer.WriteNumber("droppedMessageCount", checkpoint.DroppedMessageCount);
            writer.WriteNumber("serializedToolResultCharacters", checkpoint.SerializedToolResultCharacters);
            writer.WriteNumber("serializedReasoningCharacters", checkpoint.SerializedReasoningCharacters);
            writer.WriteNumber("totalToolCallCount", checkpoint.TotalToolCallCount);
            writer.WriteNumber("serializedToolCallCount", checkpoint.SerializedToolCallCount);
            writer.WriteNumber("collapsedToolCallCount", checkpoint.CollapsedToolCallCount);
            writer.WriteNumber("totalToolResultCount", checkpoint.TotalToolResultCount);
            writer.WriteNumber("serializedToolResultCount", checkpoint.SerializedToolResultCount);
            writer.WriteNumber("serializedToolResultExcerptCount", checkpoint.SerializedToolResultExcerptCount);
            writer.WriteNumber("totalReasoningCount", checkpoint.TotalReasoningCount);
            writer.WriteNumber("serializedReasoningCount", checkpoint.SerializedReasoningCount);
            writer.WriteNumber("totalAttachmentCount", checkpoint.TotalAttachmentCount);
            writer.WriteNumber("serializedAttachmentCount", checkpoint.SerializedAttachmentCount);
            if (checkpoint.ModelVisibleReadFileCount is { } modelVisibleReadFileCount)
            {
                writer.WriteNumber("modelVisibleReadFileCount", modelVisibleReadFileCount);
            }
            else
            {
                writer.WriteNull("modelVisibleReadFileCount");
            }

            if (checkpoint.ModelVisibleModifiedFileCount is { } modelVisibleModifiedFileCount)
            {
                writer.WriteNumber("modelVisibleModifiedFileCount", modelVisibleModifiedFileCount);
            }
            else
            {
                writer.WriteNull("modelVisibleModifiedFileCount");
            }

            WriteStringArray(writer, "readFiles", checkpoint.ReadFiles);
            WriteStringArray(writer, "modifiedFiles", checkpoint.ModifiedFiles);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string propertyName, IReadOnlyList<string> values)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    private static bool FitsResolvedPromptBudget(long promptTokens, AgentTokenBudget budget)
    {
        return budget.InputContextLimit is null || promptTokens <= budget.InputContextLimit.Value;
    }

    private static AgentSessionUsage? CreateCompactionUsage(
        AgentCompactionResult result,
        AgentTokenBudget budget,
        int messageCount,
        AgentSessionUsage? previousUsage)
    {
        return new AgentSessionUsage(
            Window: new AgentWindowUsageSnapshot(
                CurrentTokens: result.TokensAfter,
                TokenLimit: budget.InputContextLimit,
                MessageCount: messageCount,
                Label: "Post-compaction window",
                TotalContextEnvelope: budget.TotalContextEnvelope,
                MaxOutputTokens: budget.MaxOutputTokens),
            LastOperation: previousUsage?.LastOperation,
            RateLimits: previousUsage?.RateLimits,
            Scope: AgentUsageScope.Compaction,
            Source: AgentUsageSource.RecoveredHistory,
            UpdatedAt: DateTimeOffset.UtcNow,
            Details: previousUsage?.Details,
            PromptCacheExpiresAt: previousUsage?.PromptCacheExpiresAt,
            SignInExpiresAt: previousUsage?.SignInExpiresAt);
    }

    private long CountDurableEvents()
        => EarlierDurableEventCount() + _history.Count(static @event => @event is not AgentContentDeltaEvent);

    private AgentCompactionPreparation? TryCreateInlineMediaCompactionPreparation(
        AgentCompactionTrigger trigger,
        string? systemMessage,
        string? developerInstructions,
        AgentSessionUsage? planningUsage)
    {
        if (_conversation.Count == 0)
        {
            return null;
        }

        var previousSummary = AgentCompactionCheckpoint.TryExtractSummary(_conversation[0]);
        var conversationStartIndex = previousSummary is null ? 0 : 1;
        var messagesToKeep = _conversation.Skip(conversationStartIndex).ToArray();
        if (messagesToKeep.Length == 0 ||
            !AgentMediaCompaction.ContainsPrunableInlineImages(messagesToKeep, ShouldPreserveInlineMediaInCompactedMessage))
        {
            return null;
        }

        var tokensBefore = AgentTokenEstimator.EstimatePromptTokens(
            systemMessage,
            developerInstructions,
            _conversation,
            planningUsage);

        return new AgentCompactionPreparation(
            trigger,
            MessagesToSummarize: [],
            TurnPrefixMessages: [],
            MessagesToKeep: messagesToKeep,
            AnchorContentId: FindLatestUserContentId(),
            IsSplitTurn: false,
            TokensBefore: tokensBefore,
            PreviousSummary: previousSummary);
    }

    private bool ShouldPreserveInlineMediaInCompactedMessage(AgentConversationMessage message)
    {
        // The provider has not seen the pending user input or the results of its latest tool calls.
        // A threshold compaction before the next request must not replace their media with notes.
        var start = _activeRunConversationStartIndex ?? _conversation.Count;
        for (var index = _conversation.Count - 1; index >= start; index--)
        {
            if (_conversation[index].Role is AgentConversationRole.Assistant)
            {
                break;
            }

            if (ReferenceEquals(message, _conversation[index]))
            {
                return true;
            }
        }

        return false;
    }

    private bool ShouldPreserveInlineMediaForActiveRun(AgentConversationMessage message)
    {
        if (_activeRunConversationStartIndex is not { } startIndex)
        {
            return false;
        }

        for (var index = Math.Max(startIndex, 0); index < _conversation.Count; index++)
        {
            if (ReferenceEquals(_conversation[index], message))
            {
                return true;
            }
        }

        return false;
    }

    private string? FindLatestUserContentId()
        => _history
            .OfType<AgentContentCompletedEvent>()
            .LastOrDefault(static @event => @event.Kind is AgentContentKind.User)
            ?.ContentId;

    private static string? GetLatestUserRequest(IReadOnlyList<AgentConversationMessage> conversation)
        => conversation
            .Reverse()
            .Where(static message => message.Role is AgentConversationRole.User)
            .SelectMany(static message => message.Parts.OfType<AgentMessagePart.Text>())
            .Select(static part => part.Value)
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private long? TryResolveFirstKeptEventOffset(IReadOnlyList<AgentConversationMessage> keptMessages)
    {
        if (keptMessages.Count == 0)
        {
            return null;
        }

        var conversationStartIndex = _conversation.Count > 0 &&
                                     AgentCompactionCheckpoint.TryExtractSummary(_conversation[0]) is not null
            ? 1
            : 0;
        var firstKeptConversationIndex = -1;
        for (var index = conversationStartIndex; index < _conversation.Count; index++)
        {
            if (ReferenceEquals(_conversation[index], keptMessages[0]))
            {
                firstKeptConversationIndex = index - conversationStartIndex;
                break;
            }
        }

        if (firstKeptConversationIndex < 0)
        {
            return null;
        }

        var replayableOffsets = GetReplayableRawEventOffsets();
        return firstKeptConversationIndex < replayableOffsets.Count
            ? replayableOffsets[firstKeptConversationIndex].Offset
            : null;
    }

    private IReadOnlyList<(long Offset, string BackendEventType)> GetReplayableRawEventOffsets()
    {
        var results = new List<(long Offset, string BackendEventType)>();
        var offset = EarlierDurableEventCount();
        foreach (var @event in _history)
        {
            if (@event is AgentContentDeltaEvent)
            {
                continue;
            }

            offset++;
            if (@event is not AgentRawEvent rawEvent)
            {
                continue;
            }

            if (rawEvent.BackendEventType == UserMessageEventType)
            {
                var input = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentInput);
                if (input is not null)
                {
                    results.Add((offset, rawEvent.BackendEventType));
                }

                continue;
            }

            if (rawEvent.BackendEventType is AssistantMessageEventType or ToolMessageEventType)
            {
                var message = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage);
                if (message is not null)
                {
                    results.Add((offset, rawEvent.BackendEventType));
                }
            }
        }

        return results;
    }

    private static IReadOnlyList<AgentMessagePart> MapInputItems(IReadOnlyList<AgentInputItem> items)
    {
        var parts = new List<AgentMessagePart>(items.Count);
        var imageNumber = 0;
        var pdfNumber = 0;
        foreach (var item in items)
        {
            switch (item)
            {
                case AgentInputItem.Text text:
                    parts.Add(new AgentMessagePart.Text(text.Value));
                    break;
                case AgentInputItem.HostContext context:
                    parts.Add(new AgentMessagePart.Text(context.Value));
                    break;
                case AgentInputItem.ImageUrl imageUrl:
                    if (AgentDataUri.TryParseBase64(imageUrl.Url, out var mediaType, out var base64Data))
                    {
                        byte[]? decoded = null;
                        try
                        {
                            decoded = Convert.FromBase64String(base64Data);
                        }
                        catch (FormatException)
                        {
                        }

                        parts.Add(decoded is null
                            ? new AgentMessagePart.Data(base64Data, mediaType, "image")
                            : MapPromptImage(decoded, base64Data, "image"));
                    }
                    else
                    {
                        // An image whatever the URL ends with: a client drops a URL whose media type it cannot read.
                        var guessed = GuessMediaType(imageUrl.Url);
                        parts.Add(new AgentMessagePart.Uri(imageUrl.Url, guessed?.StartsWith("image/", StringComparison.Ordinal) == true ? guessed : "image/*"));
                    }

                    break;
                case AgentInputItem.LocalImage localImage:
                    var name = string.IsNullOrWhiteSpace(localImage.DisplayName) ? Path.GetFileName(localImage.Path) : localImage.DisplayName;
                    var image = MapPromptImage(File.ReadAllBytes(localImage.Path), null, name);
                    // Some providers omit names from media blocks or group all media ahead of the text.
                    // Number the captions in attachment order, not the order of the references in the prompt.
                    if (image is AgentMessagePart.Data)
                    {
                        parts.Add(new AgentMessagePart.Text($"Attached image {++imageNumber}: {name}"));
                    }
                    parts.Add(image);
                    break;
                case AgentInputItem.LocalFile localFile:
                    var mapped = AgentAttachedFiles.Map(localFile);
                    if (mapped is AgentMessagePart.Uri { MediaType: AgentPdfInputs.MediaType } document)
                    {
                        parts.Add(new AgentMessagePart.Text($"Attached PDF {++pdfNumber}: {document.Name}"));
                    }
                    parts.Add(mapped);
                    break;
                case AgentInputItem.File file when AgentPdfInputs.IsPdf(file) && Path.IsPathFullyQualified(file.Path):
                    // Each request gives it to the model as a document or as the line of a file (AgentPdfInputs).
                    parts.Add(new AgentMessagePart.Uri(file.Path, AgentPdfInputs.MediaType, file.DisplayName));
                    break;
                case AgentInputItem.File file when AgentAudioInputs.IsAudio(file) && Path.IsPathFullyQualified(file.Path):
                    parts.Add(new AgentMessagePart.Uri(file.Path, AgentAudioMediaTypes.FromFileName(file.Path), file.DisplayName));
                    break;
                case AgentInputItem.File file:
                    parts.Add(new AgentMessagePart.Text(RenderFileInput(file)));
                    break;
                case AgentInputItem.Directory directory:
                    parts.Add(new AgentMessagePart.Text(
                        string.IsNullOrWhiteSpace(directory.DisplayName)
                            ? $"Directory: {directory.Path}"
                            : $"Directory ({directory.DisplayName}): {directory.Path}"));
                    break;
                case AgentInputItem.Selection selection:
                    parts.Add(new AgentMessagePart.Text(
                        $"""
                        Selection: {selection.DisplayName}
                        File: {selection.FilePath}
                        Text:
                        {selection.SelectedText}
                        """));
                    break;
                case AgentInputItem.Skill skill:
                    parts.Add(new AgentMessagePart.Text($"Skill: {skill.Name} ({skill.Path})"));
                    break;
                case AgentInputItem.Mention mention:
                    parts.Add(new AgentMessagePart.Text($"Mention: {mention.Name} ({mention.Path})"));
                    break;
            }
        }

        return parts;
    }

    // An image of a prompt follows the rules of the images of tools: a format every provider reads, within the size
    // and the dimensions a model accepts; one that cannot be sent is named in the prompt instead.
    private static AgentMessagePart MapPromptImage(byte[] bytes, string? base64, string name)
    {
        if (!AgentImagePreparation.TryPrepare(bytes, AgentImageLimits.Default, out var prepared, out var error))
        {
            return new AgentMessagePart.Text($"[Image omitted: {name}. {error}]");
        }

        return new AgentMessagePart.Data(
            ReferenceEquals(prepared.Bytes, bytes) && base64 is not null ? base64 : Convert.ToBase64String(prepared.Bytes),
            prepared.MediaType,
            name);
    }

    // What the user wrote and attached: a note of the host is not words of the user (the raw input keeps it).
    internal static string RenderUserInput(IReadOnlyList<AgentInputItem> items)
        => string.Join(
            Environment.NewLine,
            items.Where(static item => item is not AgentInputItem.HostContext).Select(static item => item switch
            {
                AgentInputItem.Text text => text.Value,
                AgentInputItem.ImageUrl imageUrl => $"Image URL: {imageUrl.Url}",
                AgentInputItem.LocalImage localImage => string.IsNullOrWhiteSpace(localImage.DisplayName)
                    ? $"Local image: {localImage.Path}"
                    : $"Local image ({localImage.DisplayName}): {localImage.Path}",
                AgentInputItem.LocalFile localFile => AgentAttachedFiles.RenderUserInput(localFile),
                AgentInputItem.File file => RenderFileInput(file),
                AgentInputItem.Directory directory => $"Directory: {directory.Path}",
                AgentInputItem.Selection selection => $"Selection: {selection.FilePath}",
                AgentInputItem.Skill skill => $"Skill: {skill.Name}",
                AgentInputItem.Mention mention => $"Mention: {mention.Name}",
                _ => string.Empty,
            }));

    private static string RenderFileInput(AgentInputItem.File file)
        => file.LineRange is null
            ? $"File: {file.Path}"
            : $"File: {file.Path} ({file.LineRange.StartLine}-{file.LineRange.EndLine})";

    internal static string RenderToolResult(AgentToolResult result)
    {
        var rendered = result.Items.Count == 0 ? string.Empty : AgentToolResultImages.RenderText(result);
        return string.IsNullOrWhiteSpace(rendered)
            ? (result.Error ?? "(no output)")
            : rendered;
    }

    private AgentToolResult CreateModelVisibleToolResult(
        AgentMessagePart.ToolCall toolCall,
        AgentToolResult result,
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(result);

        if (IsSkillActivationTool(toolCall))
        {
            return result;
        }

        // The budget is for text: an image of the result is kept beside the excerpt.
        var images = result.Items.Where(AgentToolResultImages.IsImage).ToArray();
        var rendered = images.Length == 0
            ? RenderToolResult(result)
            : RenderToolResult(result with { Items = [.. result.Items.Where(static item => !AgentToolResultImages.IsImage(item))] });
        var characterLimit = ResolveModelVisibleToolResultCharacterLimit(systemMessage, developerInstructions, modelInfo);
        if (characterLimit <= 0 || rendered.Length <= characterLimit)
        {
            return result;
        }

        var excerpt = CreateModelVisibleToolResultExcerpt(toolCall.Name, rendered, characterLimit);
        return result with
        {
            Items = [new AgentToolResultItem.Text(excerpt), .. images],
        };
    }

    private int ResolveModelVisibleToolResultCharacterLimit(
        string? systemMessage,
        string? developerInstructions,
        AgentModelInfo? modelInfo)
    {
        var settings = Provider.Compaction ?? AgentCompactionSettings.Default;
        var budget = AgentTokenBudgetResolver.Resolve(modelInfo, settings);
        var inputLimit = budget.InputContextLimit ?? _state.Usage?.TokenLimit;
        if (inputLimit is not > 0)
        {
            return FallbackModelVisibleToolResultCharacterLimit;
        }

        var thresholdTokens = AgentTokenBudgetResolver.ResolveCompactionThreshold(inputLimit.Value, modelInfo, settings);
        var perToolTokenLimit = Math.Max((long)Math.Floor(inputLimit.Value * AgentCompactionSettings.DefaultPostCompactionTargetRatio), 1L);
        var providerConversation = CreateProviderConversation();
        var currentEstimate = EstimateProviderPromptTokens(
            systemMessage,
            developerInstructions,
            providerConversation);
        var remainingTokens = Math.Max(thresholdTokens - currentEstimate.Tokens, 0L);
        // A provider that keeps its context can discard messages without notifying us. Its estimate
        // should not starve every subsequent tool call. Still enforce the per-tool limit.
        var allowedTokens = _turnExecutor is IAgentProviderCompaction && currentEstimate.IsEstimated
            ? perToolTokenLimit
            : Math.Min(perToolTokenLimit, remainingTokens);
        if (allowedTokens <= 0)
        {
            return ToolResultTruncationFooterReserve;
        }

        var allowedCharacters = allowedTokens * 4L;
        return (int)Math.Min(Math.Max(allowedCharacters, ToolResultTruncationFooterReserve), int.MaxValue);
    }

    private static string CreateModelVisibleToolResultExcerpt(string toolName, string output, int characterLimit)
    {
        var footer = Environment.NewLine + Environment.NewLine +
            FormattableString.Invariant($"[CodeAlta: tool '{toolName}' output was truncated from {output.Length:#,0} characters to keep the active context within the model input limit. Re-run the tool with narrower arguments if more detail is needed.]");
        if (characterLimit <= footer.Length + 32)
        {
            return footer.Trim();
        }

        var contentBudget = characterLimit - footer.Length;
        var headLength = Math.Max((int)Math.Floor(contentBudget * 0.70d), 0);
        var tailLength = Math.Max(contentBudget - headLength, 0);
        if (headLength + tailLength >= output.Length)
        {
            return output;
        }

        var head = output[..headLength].TrimEnd();
        var tail = tailLength == 0 ? string.Empty : output[^tailLength..].TrimStart();
        return string.IsNullOrEmpty(tail)
            ? head + footer
            : head + footer + Environment.NewLine + Environment.NewLine + tail;
    }

    private static AgentToolResult CreateToolExecutionFailureResult(string toolName, Exception exception)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(exception);

        var detail = string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().Name
            : exception.Message;
        var message = $"Tool '{toolName}' failed: {detail}";
        return new AgentToolResult(false, [new AgentToolResultItem.Text(message)], message);
    }

    private static string? ExtractAssistantSummary(AgentConversationMessage message)
        => message.Parts.OfType<AgentMessagePart.Text>().Select(static part => AgentSessionTitleTag.Strip(part.Value)).FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private static string? GuessMediaType(string pathOrUri)
        => Path.GetExtension(pathOrUri).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".tif" or ".tiff" => "image/tiff",
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            _ => null,
        };

    internal static JsonElement SerializeAgentInput(AgentInput input)
        => JsonSerializer.SerializeToElement(input, AgentJsonSerializerContext.Default.AgentInput);

    internal static JsonElement SerializeLocalMessage(AgentConversationMessage message)
        => JsonSerializer.SerializeToElement(message, AgentJsonSerializerContext.Default.AgentConversationMessage);

    internal static JsonElement? CreateReasoningDetails(
        AgentMessagePart.Reasoning reasoning,
        bool redactProtectedData = false)
    {
        if (string.IsNullOrWhiteSpace(reasoning.ProtectedData) && reasoning.SummaryParts is null)
        {
            return null;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (reasoning.SummaryParts is { } summaryParts)
            {
                writer.WritePropertyName("summaryParts");
                writer.WriteStartArray();
                foreach (var summaryPart in summaryParts)
                {
                    writer.WriteStringValue(summaryPart);
                }

                writer.WriteEndArray();
            }

            if (!string.IsNullOrWhiteSpace(reasoning.ProtectedData) && redactProtectedData)
            {
                writer.WriteBoolean("protectedDataRedacted", true);
            }
            else if (!string.IsNullOrWhiteSpace(reasoning.ProtectedData))
            {
                writer.WriteString("protectedData", reasoning.ProtectedData);
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static JsonElement CreateDiffDetails(string diff)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("diff", diff);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    internal static JsonElement CreateToolCallDetails(AgentMessagePart.ToolCall toolCall, string? workingDirectory)
    {
        var fileActivity = GetToolFileActivity(toolCall, workingDirectory);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("toolCallId", toolCall.CallId);
            writer.WriteString("toolName", toolCall.Name);
            writer.WritePropertyName("arguments");
            toolCall.Arguments.WriteTo(writer);
            WritePaths(writer, "readFiles", fileActivity.ReadFiles);
            WritePaths(writer, "modifiedFiles", fileActivity.ModifiedFiles);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    internal static JsonElement CreateToolResultDetails(AgentMessagePart.ToolCall toolCall, AgentToolResult result, string? workingDirectory, string? diff = null)
    {
        var fileActivity = GetToolFileActivity(toolCall, workingDirectory);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("toolCallId", toolCall.CallId);
            writer.WriteString("toolName", toolCall.Name);
            writer.WritePropertyName("arguments");
            toolCall.Arguments.WriteTo(writer);
            WritePaths(writer, "readFiles", fileActivity.ReadFiles);
            WritePaths(writer, "modifiedFiles", fileActivity.ModifiedFiles);
            if (!string.IsNullOrWhiteSpace(diff))
            {
                writer.WriteString("diff", diff);
            }

            writer.WritePropertyName("result");
            // The details name an image; its bytes, when the result holds them, stay in the tool message.
            var recorded = result.Items.Any(static item => item is AgentToolResultItem.Image)
                ? result with { Items = [.. result.Items.Select(static item => item is AgentToolResultItem.Image ? new AgentToolResultItem.Text(AgentToolResultImages.Describe(item)) : item)] }
                : result;
            JsonSerializer.Serialize(writer, recorded, AgentJsonSerializerContext.Default.AgentToolResult);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    private static void WritePaths(Utf8JsonWriter writer, string propertyName, IReadOnlyList<string> paths)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        foreach (var path in paths)
        {
            writer.WriteStringValue(path);
        }

        writer.WriteEndArray();
    }

    internal static IReadOnlyList<string> GetModifiedFiles(AgentMessagePart.ToolCall toolCall, string? workingDirectory)
        => GetToolFileActivity(toolCall, workingDirectory).ModifiedFiles;

    private static ToolFileActivity GetToolFileActivity(AgentMessagePart.ToolCall toolCall, string? workingDirectory)
    {
        static string? GetPath(JsonElement arguments, string propertyName)
            => arguments.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        string Resolve(string path)
            => Path.GetFullPath(Path.IsPathRooted(path)
                ? path
                : Path.Combine(workingDirectory ?? Environment.CurrentDirectory, path));

        var readFiles = new List<string>();
        var modifiedFiles = new List<string>();
        var seenReadFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenModifiedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddReadFile(string path)
        {
            if (seenReadFiles.Add(path))
            {
                readFiles.Add(path);
            }
        }

        void AddModifiedFile(string path)
        {
            if (seenModifiedFiles.Add(path))
            {
                modifiedFiles.Add(path);
            }
        }

        switch (toolCall.Name)
        {
            case "read_file":
            case "view_image":
                if (GetPath(toolCall.Arguments, "path") is { Length: > 0 } readPath)
                {
                    AddReadFile(Resolve(readPath));
                }

                break;
            case "grep":
                if (GetPath(toolCall.Arguments, "path") is { Length: > 0 } grepPath)
                {
                    var resolvedGrepPath = Resolve(grepPath);
                    if (File.Exists(resolvedGrepPath))
                    {
                        AddReadFile(resolvedGrepPath);
                    }
                }

                break;
            case "write_file":
            case "replace_in_file":
            case "delete_file_or_dir":
                if (GetPath(toolCall.Arguments, "path") is { Length: > 0 } modifiedPath)
                {
                    AddModifiedFile(Resolve(modifiedPath));
                }

                break;
            // The file tools of an agent CLI that runs them itself (Claude Code): they name the file `file_path`.
            case "Read":
                if (GetPath(toolCall.Arguments, "file_path") is { Length: > 0 } providerReadPath)
                {
                    AddReadFile(Resolve(providerReadPath));
                }

                break;
            case "Edit":
            case "MultiEdit":
            case "Write":
                if (GetPath(toolCall.Arguments, "file_path") is { Length: > 0 } providerModifiedPath)
                {
                    AddModifiedFile(Resolve(providerModifiedPath));
                }

                break;
            case "NotebookEdit":
                if (GetPath(toolCall.Arguments, "notebook_path") is { Length: > 0 } providerNotebookPath)
                {
                    AddModifiedFile(Resolve(providerNotebookPath));
                }

                break;
            case "rename_file_or_dir":
                if (GetPath(toolCall.Arguments, "old_path") is { Length: > 0 } oldPath)
                {
                    AddModifiedFile(Resolve(oldPath));
                }

                if (GetPath(toolCall.Arguments, "new_path") is { Length: > 0 } newPath)
                {
                    AddModifiedFile(Resolve(newPath));
                }

                break;
            case "apply_patch":
                if (toolCall.Arguments.TryGetProperty("input", out var patchInput) &&
                    patchInput.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(patchInput.GetString()))
                {
                    try
                    {
                        foreach (var path in AgentApplyPatch.GetTouchedPaths(patchInput.GetString()!, workingDirectory ?? Environment.CurrentDirectory))
                        {
                            AddModifiedFile(path);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }

                break;
        }

        return new ToolFileActivity(readFiles, modifiedFiles);
    }

    private static IReadOnlyList<string> GetTrackedFileMutationPaths(AgentMessagePart.ToolCall toolCall, string? workingDirectory)
    {
        if (!IsTrackedFileMutationTool(toolCall.Name))
        {
            return [];
        }

        return GetToolFileActivity(toolCall, workingDirectory).ModifiedFiles;
    }

    private static bool IsTrackedFileMutationTool(string toolName)
        => toolName is "write_file" or
            "replace_in_file" or
            "delete_file_or_dir" or
            "rename_file_or_dir" or
            "apply_patch" or
            "Edit" or
            "MultiEdit" or
            "Write" or
            "NotebookEdit";

    private static bool IsSkillActivationTool(AgentMessagePart.ToolCall toolCall)
        => string.Equals(toolCall.Name, "codealta_skills_activate", StringComparison.Ordinal) ||
           IsAltaSkillActivationCommand(toolCall);

    private static bool IsAltaSkillActivationCommand(AgentMessagePart.ToolCall toolCall)
    {
        if (!string.Equals(toolCall.Name, "alta", StringComparison.Ordinal) ||
            !toolCall.Arguments.TryGetProperty("args", out var argsElement) ||
            argsElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var args = argsElement.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String)
            .Select(static item => item.GetString())
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Select(static item => item!)
            .ToArray();
        return args is ["skills_activate", ..] ||
               args is ["skill", "activate", ..] ||
               args is ["skills", "activate", ..] ||
               // A skill of an MCP server, which the MCP plugin loads.
               args is ["mcp", "skill", "activate", ..];
    }

    private static AgentLoadedSkillState? TryCreateLoadedSkillState(
        AgentMessagePart.ToolCall toolCall,
        AgentToolResult result)
    {
        var renderedResult = result.Items.OfType<AgentToolResultItem.Text>()
            .Select(static item => item.Value)
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
        if (string.IsNullOrWhiteSpace(renderedResult))
        {
            return null;
        }

        var payload = renderedResult;
        var skillName = GetArgumentString(toolCall.Arguments, "skillName")
            ?? GetArgumentString(toolCall.Arguments, "skill_name");
        if (IsAltaSkillActivationCommand(toolCall))
        {
            var activationRecord = TryReadAltaSkillActivationRecord(renderedResult);
            if (activationRecord is null)
            {
                return null;
            }

            payload = activationRecord.Payload;
            skillName = activationRecord.SkillName ?? skillName;
        }

        return TryCreateLoadedSkillState(skillName, null, payload, "model", toolCall.CallId);
    }

    private static AltaSkillActivationRecord? TryReadAltaSkillActivationRecord(string transcript)
    {
        foreach (var line in transcript.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonDocument? document = null;
            try
            {
                document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String ||
                    !string.Equals(type.GetString(), "alta.skill.activated", StringComparison.Ordinal))
                {
                    continue;
                }

                var payload = root.TryGetProperty("payload", out var payloadElement) && payloadElement.ValueKind == JsonValueKind.String
                    ? payloadElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(payload))
                {
                    return null;
                }

                var skillName = root.TryGetProperty("skillName", out var skillNameElement) && skillNameElement.ValueKind == JsonValueKind.String
                    ? skillNameElement.GetString()
                    : null;
                return new AltaSkillActivationRecord(skillName, payload);
            }
            catch (JsonException)
            {
            }
            finally
            {
                document?.Dispose();
            }
        }

        return null;
    }

    // The skills the user activated with a prompt: the one of a skill item and the text of its content (the activation
    // of a skill by its name), and each skill the prompt names as `/name`, whose content the host gave as a note.
    private static List<AgentLoadedSkillState> CreateUserActivatedSkillStates(AgentInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var activated = new List<AgentLoadedSkillState>();
        var skill = input.Items.OfType<AgentInputItem.Skill>().FirstOrDefault();
        var payload = input.Items.OfType<AgentInputItem.Text>()
            .Select(static item => item.Value)
            .FirstOrDefault(IsSkillPayload);
        if (payload is not null && TryCreateLoadedSkillState(skill?.Name, skill?.Path, payload, "user", $"user-skill:{Guid.CreateVersion7()}") is { } named)
        {
            activated.Add(named);
        }

        foreach (var context in input.Items.OfType<AgentInputItem.HostContext>())
        {
            if (string.Equals(context.Kind, AgentInputItem.HostContext.SkillKind, StringComparison.Ordinal) && IsSkillPayload(context.Value)
                && TryCreateLoadedSkillState(null, null, context.Value, "user", $"user-skill:{Guid.CreateVersion7()}") is { } mentioned)
            {
                activated.Add(mentioned);
            }
        }

        return activated;

        static bool IsSkillPayload(string value)
            => !string.IsNullOrWhiteSpace(value) && value.Contains("<skill_content", StringComparison.OrdinalIgnoreCase);
    }

    private static AgentLoadedSkillState? TryCreateLoadedSkillState(
        string? skillName,
        string? skillPath,
        string payload,
        string activationMode,
        string activationId)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        var attributes = TryParseSkillPayloadAttributes(payload);
        skillName = string.IsNullOrWhiteSpace(skillName)
            ? GetAttribute(attributes, "name") ?? GetAttribute(attributes, "skill_name")
            : skillName.Trim();
        if (string.IsNullOrWhiteSpace(skillName))
        {
            return null;
        }

        var skillFilePath = GetAttribute(attributes, "path") ?? skillPath ?? string.Empty;
        var skillRootPath = GetAttribute(attributes, "root")
            ?? (string.IsNullOrWhiteSpace(skillFilePath) ? string.Empty : Path.GetDirectoryName(skillFilePath) ?? string.Empty);
        var sourceKind = GetAttribute(attributes, "source_kind") ?? GetAttribute(attributes, "source");
        var sourceId = GetAttribute(attributes, "source_id");
        var baseDirectoryUri = GetAttribute(attributes, "base_directory");
        // A skill of an MCP server is named by its server and its URI, never by a path.
        var mcp = string.Equals(sourceKind, AgentLoadedSkillState.McpSourceKind, StringComparison.OrdinalIgnoreCase);
        var activation = new AgentLoadedSkillState
        {
            Name = skillName,
            SkillFilePath = skillFilePath,
            SkillRootPath = skillRootPath,
            SourceKind = sourceKind,
            SourceId = sourceId,
            ActivatedAt = DateTimeOffset.UtcNow,
            ActivationMode = activationMode,
            ActivationId = activationId,
            Payload = payload,
            BaseDirectoryUri = baseDirectoryUri,
            RestoredFromHistory = false,
            McpServer = mcp ? GetAttribute(attributes, "server") : null,
            McpUri = mcp ? GetAttribute(attributes, "uri") : null,
        };
        return EnsureSkillAvailability(activation);
    }

    private static AgentSessionState RebuildLoadedSkillsState(
        AgentSessionState state,
        IReadOnlyList<AgentEvent> history)
    {
        var loadedSkills = new Dictionary<string, AgentLoadedSkillState>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in state.LoadedSkills ?? [])
        {
            if (!string.IsNullOrWhiteSpace(skill.Name))
            {
                loadedSkills[skill.Key] = EnsureSkillAvailability(skill);
            }
        }

        foreach (var rawEvent in history.OfType<AgentRawEvent>())
        {
            if (!string.Equals(rawEvent.BackendEventType, SkillActivationEventType, StringComparison.Ordinal))
            {
                continue;
            }

            AgentLoadedSkillState? loadedSkill;
            try
            {
                loadedSkill = rawEvent.Raw.Deserialize(
                    AgentJsonSerializerContext.Default.AgentLoadedSkillState);
            }
            catch (JsonException)
            {
                continue;
            }

            if (loadedSkill is null || string.IsNullOrWhiteSpace(loadedSkill.Name))
            {
                continue;
            }

            loadedSkills[loadedSkill.Key] = EnsureSkillAvailability(
                loadedSkill with
                {
                    RestoredFromHistory = true,
                });
        }

        return state with
        {
            LoadedSkills = loadedSkills.Values
                .OrderBy(static skill => skill.ActivatedAt)
                .ThenBy(static skill => skill.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
        };
    }

    // The tools the session loaded: those of its state, then those its journal records, so that a session whose state
    // was written before a load, or copied by a fork, still has them.
    private static AgentSessionState RebuildLoadedToolsState(AgentSessionState state, IReadOnlyList<AgentEvent> history)
    {
        var loaded = new List<string>(state.LoadedTools ?? []);
        foreach (var rawEvent in history.OfType<AgentRawEvent>())
        {
            if (!string.Equals(rawEvent.BackendEventType, ToolLoadEventType, StringComparison.Ordinal)) continue;
            AgentToolLoadRecord? record;
            try
            {
                record = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentToolLoadRecord);
            }
            catch (JsonException)
            {
                continue;
            }

            foreach (var reference in record?.References ?? [])
            {
                if (!string.IsNullOrWhiteSpace(reference) && !loaded.Contains(reference, StringComparer.Ordinal)) loaded.Add(reference);
            }
        }

        return loaded.Count == (state.LoadedTools?.Count ?? 0) && state.LoadedTools is not null ? state : state with { LoadedTools = loaded };
    }

    private static IReadOnlyList<AgentLoadedSkillState> MergeLoadedSkill(
        IReadOnlyList<AgentLoadedSkillState> existing,
        AgentLoadedSkillState loadedSkill)
    {
        var merged = existing
            .Where(skill => !string.Equals(skill.Key, loadedSkill.Key, StringComparison.OrdinalIgnoreCase))
            .Append(EnsureSkillAvailability(loadedSkill))
            .OrderBy(static skill => skill.ActivatedAt)
            .ThenBy(static skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return merged;
    }

    private static Dictionary<string, string> TryParseSkillPayloadAttributes(string payload)
    {
        var match = SkillContentTagRegex.Match(payload);
        if (!match.Success)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match attributeMatch in XmlAttributeRegex.Matches(match.Groups["attributes"].Value))
        {
            attributes[attributeMatch.Groups["name"].Value] = WebUtility.HtmlDecode(attributeMatch.Groups["value"].Value);
        }

        return attributes;
    }

    private static string? GetAttribute(IReadOnlyDictionary<string, string> attributes, string name)
        => attributes.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static string? GetArgumentString(JsonElement arguments, string propertyName)
        => arguments.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record AltaSkillActivationRecord(string? SkillName, string Payload);

    private static AgentLoadedSkillState EnsureSkillAvailability(AgentLoadedSkillState skill)
    {
        // A skill of an MCP server has no file on this computer: it is loaded again from its server, not checked here.
        if (skill.IsMcp)
        {
            return skill with { IsAvailable = true, MissingReason = null };
        }

        if (string.IsNullOrWhiteSpace(skill.SkillFilePath))
        {
            return skill with
            {
                IsAvailable = false,
                MissingReason = "The activated skill could not be resolved to a SKILL.md path.",
            };
        }

        if (File.Exists(skill.SkillFilePath))
        {
            return skill with
            {
                IsAvailable = true,
                MissingReason = null,
            };
        }

        return skill with
        {
            IsAvailable = false,
            MissingReason = $"The activated skill file '{skill.SkillFilePath}' is no longer available on disk.",
        };
    }

    // The conversation a history holds, as a session reads it again when it resumes: for a reader that does not run it,
    // such as a side question about the session.
    internal static IReadOnlyList<AgentConversationMessage> ReadConversation(IReadOnlyList<AgentEvent> history)
    {
        ArgumentNullException.ThrowIfNull(history);
        return ReplayConversation(history, new AgentSessionState { SessionId = string.Empty, UpdatedAt = DateTimeOffset.UtcNow });
    }

    private static List<AgentConversationMessage> ReplayConversation(
        IReadOnlyList<AgentEvent> history,
        AgentSessionState state)
        => ReplayConversation(history, state, out _);

    private static List<AgentConversationMessage> ReplayConversation(
        IReadOnlyList<AgentEvent> history,
        AgentSessionState state,
        out (int Images, int Audio) prunedMediaCount)
    {
        var conversation = new List<AgentConversationMessage>();
        AgentCompactionCheckpoint? latestCheckpoint = null;
        long durableOffset = 0;
        foreach (var @event in history)
        {
            if (@event is AgentContentDeltaEvent)
            {
                continue;
            }

            durableOffset++;
            if (@event is not AgentRawEvent rawEvent)
            {
                continue;
            }

            if (rawEvent.BackendEventType == CompactionCheckpointEventType)
            {
                var checkpoint = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
                if (checkpoint is not null &&
                    (string.IsNullOrWhiteSpace(state.CompactionCheckpointEventId) ||
                     string.Equals(checkpoint.ContentId, state.CompactionCheckpointEventId, StringComparison.Ordinal)))
                {
                    latestCheckpoint = checkpoint;
                }
            }
        }

        if (latestCheckpoint is not null)
        {
            conversation.Add(latestCheckpoint.CreateMessage());
            conversation.AddRange(latestCheckpoint.KeptMessages);
        }

        durableOffset = 0;
        var includeAfterCheckpoint = latestCheckpoint is null;
        var completedMessageCount = 0;
        foreach (var @event in history)
        {
            // Usage saved mid-turn can still include the active images and audio. Only the
            // messages through the last idle refresh are known to have been pruned.
            if (includeAfterCheckpoint && @event is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle })
            {
                completedMessageCount = conversation.Count;
            }

            if (@event is AgentContentDeltaEvent)
            {
                continue;
            }

            durableOffset++;
            if (@event is not AgentRawEvent rawEvent)
            {
                continue;
            }

            if (latestCheckpoint is not null && rawEvent.BackendEventType == CompactionCheckpointEventType)
            {
                var checkpoint = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionCheckpoint);
                includeAfterCheckpoint = checkpoint is not null &&
                                         string.Equals(checkpoint.ContentId, latestCheckpoint.ContentId, StringComparison.Ordinal);
                continue;
            }

            if (!includeAfterCheckpoint)
            {
                continue;
            }

            if (rawEvent.BackendEventType == UserMessageEventType)
            {
                var input = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentInput);
                if (input is not null)
                {
                    conversation.Add(new AgentConversationMessage(
                        AgentConversationRole.User,
                        MapInputItems(input.Items)));
                }

                continue;
            }

            if (rawEvent.BackendEventType is AssistantMessageEventType or ToolMessageEventType)
            {
                var message = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentConversationMessage);
                if (message is not null)
                {
                    conversation.Add(message);
                }

                continue;
            }

            if (rawEvent.BackendEventType == ToolCallUpdateEventType)
            {
                var update = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentToolCallUpdateRecord);
                if (update is not null)
                {
                    ApplyToolCallUpdate(conversation, update);
                }

                continue;
            }

            if (latestCheckpoint is null && rawEvent.BackendEventType == CompactionSnapshotEventType)
            {
                var snapshot = rawEvent.Raw.Deserialize(AgentJsonSerializerContext.Default.AgentCompactionSnapshot);
                conversation.Clear();
                completedMessageCount = 0;
                if (snapshot is not null)
                {
                    conversation.Add(snapshot.SummaryMessage);
                }
            }
        }

        prunedMediaCount = state.Usage is null ? default : AgentMediaCompaction.CountPrunableMedia(conversation, completedMessageCount);
        var normalized = AgentConversationToolCallRecovery.NormalizeForReplay(conversation);
        return ReferenceEquals(normalized, conversation) ? conversation : [.. normalized];
    }

    private static AgentCompactionSnapshot CreateCompactionSnapshot(
        int includedEventCount,
        IReadOnlyList<AgentConversationMessage> conversation)
    {
        var builder = new StringBuilder();
        builder.AppendLine("<compacted_history>");
        builder.AppendLine("This is a local summary of earlier conversation state. Treat it as authoritative context.");
        builder.AppendLine();

        foreach (var message in conversation)
        {
            var line = RenderCompactionLine(message);
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (builder.Length + line.Length + Environment.NewLine.Length > 12_000)
            {
                builder.AppendLine("- ... earlier messages omitted for brevity ...");
                break;
            }

            builder.Append("- ");
            builder.AppendLine(line);
        }

        builder.AppendLine("</compacted_history>");
        return new AgentCompactionSnapshot
        {
            IncludedEventCount = includedEventCount,
            SummarizedMessageCount = conversation.Count,
            SummaryMessage = new AgentConversationMessage(
                AgentConversationRole.System,
                [new AgentMessagePart.Text(builder.ToString().Trim())]),
        };
    }

    private static string RenderCompactionLine(AgentConversationMessage message)
    {
        var segments = new List<string>(message.Parts.Count);
        foreach (var part in message.Parts)
        {
            switch (part)
            {
                case AgentMessagePart.Text text when !string.IsNullOrWhiteSpace(text.Value):
                    segments.Add(CompactText(text.Value));
                    break;
                case AgentMessagePart.Reasoning reasoning when !string.IsNullOrWhiteSpace(reasoning.Value):
                    segments.Add($"reasoning: {CompactText(reasoning.Value)}");
                    break;
                case AgentMessagePart.ToolCall toolCall:
                    segments.Add($"tool call {toolCall.Name}#{toolCall.CallId}");
                    break;
                case AgentMessagePart.ToolResult toolResult:
                    segments.Add($"tool result {toolResult.CallId}: {CompactText(RenderToolResult(toolResult.Result))}");
                    break;
                case AgentMessagePart when AgentAudioInputs.IsAudio(part):
                    segments.Add(AgentMediaCompaction.OmittedAudio(part));
                    break;
                case AgentMessagePart.Uri uri:
                    segments.Add($"uri: {uri.Value}");
                    break;
                case AgentMessagePart.Data data:
                    segments.Add($"data: {data.Name ?? data.MediaType}");
                    break;
            }
        }

        if (segments.Count == 0)
        {
            return string.Empty;
        }

        var role = message.Role switch
        {
            AgentConversationRole.User => "User",
            AgentConversationRole.Assistant => "Assistant",
            AgentConversationRole.Tool => "Tool",
            AgentConversationRole.System => "System",
            _ => "Message",
        };
        return $"{role}: {string.Join(" | ", segments)}";
    }

    private static string CompactText(string text)
    {
        var condensed = string.Join(
            " ",
            text.Split(['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return condensed.Length <= 240
            ? condensed
            : condensed[..237] + "...";
    }

    // The boundary comes first: what is pseudonymized waits for no request slot of the provider while it is prepared.
    private IModelProviderTurnExecutor ComposeRequestExecutor()
    {
        IModelProviderTurnExecutor executor = _requestGate is { } gate ? new ProviderRequestGatedTurnExecutor(_turnExecutor, gate) : _turnExecutor;
        return _options.ProviderBoundary is { } boundary
            ? new ProviderBoundaryTurnExecutor(executor, boundary, _turnExecutor is IAgentProviderToolHost or IAgentProviderKeptConversation)
            : executor;
    }

    // Confidential requests get the converted text of PDFs and a note instead of each recording.
    private AgentConversationMessage[] ResolveAttachments(IReadOnlyList<AgentConversationMessage> conversation, AgentModelInfo? model)
    {
        var asText = _options.ProviderBoundary?.IsConfidential == true;
        var documents = AgentPdfInputs.Resolve(_toolImages.Resolve(conversation, model), model, _pdfInputs, asText);
        return AgentAudioInputs.Resolve(documents, model, Provider.Profile, _audioInputs, asText).ToArray();
    }

    // The requests of the compaction summaries go through the request executor of the session, known once it is initialized.
    private sealed class SessionRequestExecutor(AgentSession owner) : IModelProviderTurnExecutor
    {
        public Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
            => owner._requestExecutor.ExecuteTurnAsync(request, onUpdate, cancellationToken);

        public Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate,
            CancellationToken cancellationToken = default)
            => owner._requestExecutor.ExecuteTurnAsync(request, onUpdate, onSessionUpdate, cancellationToken);
    }

    private static IReadOnlyList<AgentModelInfo> LoadConstructorModelCache(
        ModelProviderRuntimeDescriptor provider,
        IModelProviderTurnExecutor turnExecutor)
    {
        if (turnExecutor is not IModelProviderModelCatalog modelCatalog)
        {
            return [];
        }

        try
        {
            return modelCatalog.ListModelsAsync(provider, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            return [];
        }
    }

    private sealed record StreamingDeltaDetails(string? AttemptId, bool IsDraft, JsonElement? Details);

    private sealed record ToolFileActivity(IReadOnlyList<string> ReadFiles, IReadOnlyList<string> ModifiedFiles);

    private sealed class SubscriberLease(Action dispose) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            dispose();
        }
    }

    private Task<AgentModelInfo?> ResolveModelInfoAsync(CancellationToken cancellationToken)
        => ResolveModelInfoAsync(modelIdOverride: null, contextSizeOverride: null, cancellationToken);

    private async Task<AgentModelInfo?> ResolveModelInfoAsync(string? modelIdOverride, long? contextSizeOverride, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(modelIdOverride) || contextSizeOverride is not null)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetModelId = NormalizeOptionalText(modelIdOverride) ?? _summary.ModelId ?? _options.Model;
                if (string.IsNullOrWhiteSpace(targetModelId))
                {
                    return null;
                }

                var modelCatalog = ModelCatalog ?? _turnExecutor as IModelProviderModelCatalog;
                var overrideModel = AgentModelIdentity.FindBestMatch(_cachedModels, targetModelId);
                var overrideProvisional = overrideModel is not null &&
                    overrideModel.Capabilities?.TryGetValue(AgentModelInfo.ContextProvisionalKey, out var provisionalFlag) == true &&
                    provisionalFlag is true;
                if (modelCatalog is not null && (_cachedModels.Count == 0 || overrideModel is null || overrideProvisional))
                {
                    var listed = await modelCatalog.ListModelsAsync(Provider, cancellationToken).ConfigureAwait(false);
                    if (listed.Count > 0)
                    {
                        _cachedModels = listed;
                        overrideModel = AgentModelIdentity.FindBestMatch(_cachedModels, targetModelId);
                    }
                }

                var effectiveContext = contextSizeOverride is { } requestedContext
                    ? overrideModel?.ChooseContextSize(requestedContext, _options.DefaultContextSize) ?? requestedContext
                    : overrideModel?.ChooseContextSize(_options.ContextSize, _options.DefaultContextSize);
                return overrideModel?.WithContextSize(effectiveContext);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        // A model resolved while it was not loaded yet reports no context of its own; the catalog marks it so, and the
        // session re-reads it until the model loads and reports the context it runs with, then latches it.
        var provisional = _resolvedModelInfoLoaded && _modelInfoProvisional;
        if (_resolvedModelInfoLoaded && !provisional)
        {
            return _resolvedModelInfo;
        }

        var modelId = _summary.ModelId ?? _options.Model;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            _resolvedModelInfoLoaded = true;
            return null;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var modelCatalog = ModelCatalog ?? _turnExecutor as IModelProviderModelCatalog;
            // A provisional model (not loaded yet) is read again; an empty catalog is read at all.
            if (modelCatalog is not null && (provisional || _cachedModels.Count == 0))
            {
                var listed = await modelCatalog.ListModelsAsync(Provider, cancellationToken).ConfigureAwait(false);
                if (provisional && listed.Count == 0)
                {
                    _resolvedModelInfoLoaded = true;
                    _modelInfoProvisional = true;
                    return _resolvedModelInfo;
                }

                _cachedModels = listed;
            }

            var model = AgentModelIdentity.FindBestMatch(_cachedModels, modelId);
            // The size the session chose, else the one of its provider, where the model has it.
            _contextSize = model?.ChooseContextSize(_options.ContextSize, _options.DefaultContextSize);
            _resolvedModelInfo = model?.WithContextSize(_contextSize);
            _resolvedModelInfoLoaded = true;
            // The context stays provisional while the model is not loaded yet, as the catalog marks it; a failed read
            // leaves it so too, to read it again.
            _modelInfoProvisional = model is not null &&
                model.Capabilities?.TryGetValue(AgentModelInfo.ContextProvisionalKey, out var provisionalContext) == true &&
                provisionalContext is true;
            // The fast mode the session chose, for a model that has one: without a choice the provider does as it does.
            _fastMode = model?.FastMode is not null ? _options.FastMode : null;
            // A session whose context CodeAlta measures takes the limit of its model as resolved here: a change of its
            // model or of its size of context leaves the one of its last usage behind until a request reports again.
            if (_turnExecutor is not IAgentProviderCompaction && _resolvedModelInfo?.GetContextSize() is { } limit &&
                _state.Usage is { Window: { } window } usage && window.TokenLimit != limit)
            {
                _state = _state with { Usage = usage with { Window = window with { TokenLimit = limit } } };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            if (!provisional)
            {
                _resolvedModelInfo = null;
            }

            _resolvedModelInfoLoaded = true;
            _modelInfoProvisional = true;
        }

        return _resolvedModelInfo;
    }
}
