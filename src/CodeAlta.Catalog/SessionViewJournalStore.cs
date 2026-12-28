using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Catalog;

/// <summary>
/// Stores durable session metadata in the session JSONL journal.
/// </summary>
public sealed partial class SessionViewJournalStore
{
    /// <summary>
    /// Provider raw-event type used for the first-line session header.
    /// </summary>
    public const string SessionHeaderEventType = "codealta.sessionHeader";

    /// <summary>
    /// Provider raw-event type used for append-only session state snapshots.
    /// </summary>
    public const string SessionStateEventType = "codealta.sessionState";

    private const int LineageProbeHeadByteCount = 128 * 1024;
    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan ReadRetryTime = TimeSpan.FromMilliseconds(250);

    private readonly AgentRuntimePathLayout _layout;
    private readonly AgentSessionJournalFile _journalFile;
    private readonly SessionJournalSqliteCache _sessionCache;

    /// <summary>
    /// Initializes a new instance of the <see cref="SessionViewJournalStore" /> class.
    /// </summary>
    /// <param name="options">Catalog options.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options" /> is <see langword="null" />.</exception>
    public SessionViewJournalStore(CatalogOptions options)
        : this(options, new AgentSessionJournalFile())
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SessionViewJournalStore" /> class on a database that is shared
    /// with other owners, such as the plugins.
    /// </summary>
    /// <param name="options">Catalog options.</param>
    /// <param name="database">The application database that holds the list of sessions.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options" /> or <paramref name="database" /> is <see langword="null" />.</exception>
    public SessionViewJournalStore(CatalogOptions options, ApplicationDatabase database)
        : this(options, new AgentSessionJournalFile(), database)
    {
    }

    internal SessionViewJournalStore(CatalogOptions options, AgentSessionJournalFile journalFile, ApplicationDatabase? database = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(journalFile);
        _layout = new AgentRuntimePathLayout(options.StateRoot);
        _journalFile = journalFile;
        _sessionCache = database is null ? new SessionJournalSqliteCache(options) : new SessionJournalSqliteCache(database);
    }

    /// <summary>
    /// Creates a session store that shares this journal store's in-memory per-file locks.
    /// </summary>
    /// <returns>A session store for the same agent-runtime layout.</returns>
    public FileSystemAgentSessionStore CreateSessionStore()
        => new(_layout, _journalFile, _sessionCache);

    /// <summary>
    /// Creates a catalog of the journal files of the sessions folder of this store, for readers that follow the journals from an
    /// offset without holding the lock of a session.
    /// </summary>
    /// <returns>A catalog that lists every journal of the store, whatever its session.</returns>
    public ISessionJournalCatalog CreateJournalCatalog() => new FileSystemSessionJournalCatalog(_layout);

    internal IAgentSessionProjectionCache ProjectionCache => _sessionCache;

    /// <summary>
    /// Gets or sets what is told after each journal read while the list of sessions in the application database is
    /// rebuilt from the journals (the first time, or after a repair): how many so far, and of how many. A listing from
    /// the database tells nothing.
    /// </summary>
    /// <remarks>Called on the thread of the listing, once per journal; null for nothing.</remarks>
    public Action<int, int>? RebuildProgress
    {
        get => _sessionCache.RebuildProgress;
        set => _sessionCache.RebuildProgress = value;
    }

    /// <summary>
    /// Gets the application database that holds the list of sessions of this store: the one it was given, or the one
    /// it opened for its state root.
    /// </summary>
    public IApplicationDatabase ApplicationDatabase => _sessionCache.Database;

    /// <summary>
    /// Ensures a missing or empty session journal starts with a CodeAlta session header.
    /// </summary>
    /// <param name="session">Session descriptor.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task EnsureHeaderAsync(SessionViewDescriptor session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.SessionId) || session.CreatedAt == default)
        {
            return;
        }

        var path = GetPath(session.SessionId, session.CreatedAt);
        var ensured = await _journalFile.AppendLinesWithRequiredFirstLineTrackedAsync(
                path,
                CreateHeaderEvent(session).ToJson(),
                [],
                Utf8WithoutBom,
                IsSessionHeaderLine,
                static _ => false,
                cancellationToken)
            .ConfigureAwait(false);
        // The journal first, then the index of its records.
        await CreateSessionStore().AdvanceIndexAsync(path, ensured.ToAppend(), cancellationToken).ConfigureAwait(false);
        if (ensured is { Before: { } before, After: { } after })
        {
            await _sessionCache.UpsertSessionViewHeaderAsync(
                    session.SessionId,
                    path,
                    SessionViewJournalHeader.FromDescriptor(session),
                    HeaderJsonOfLine(ensured.FirstLine),
                    ToCacheStamp(before),
                    ToCacheStamp(after),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Appends a session state snapshot to the session journal, and writes it to the row of the session in the list of
    /// sessions, which the next read of the state of the session takes it from.
    /// </summary>
    /// <param name="session">Session descriptor.</param>
    /// <param name="state">State snapshot.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>
    /// The journal is not read when the row of the session is the projection of the journal and knows the header the
    /// journal starts with: the record is only appended. Otherwise the first line of the journal is checked, and the
    /// header written when it is missing.
    /// </remarks>
    public async Task AppendStateAsync(SessionViewDescriptor session, SessionViewLocalState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(session.SessionId) || session.CreatedAt == default)
        {
            return;
        }

        var path = GetPath(session.SessionId, session.CreatedAt);
        // Only the stamp and the header of the row are compared: its state record is not read.
        var row = await TryReadStateRowAsync(session.SessionId, path, cancellationToken, withState: false).ConfigureAwait(false);
        var compact = CompactForJournal(state);
        // Nor is its end looked at, when the index read the journal to its end as it is.
        var store = CreateSessionStore();
        await store.TrustIndexedEndAsync(path, cancellationToken).ConfigureAwait(false);
        var append = await _journalFile.AppendLinesWithRequiredFirstLineTrackedAsync(
                path,
                CreateHeaderEvent(session).ToJson(),
                [CreateCompactStateEvent(session, compact).ToJson()],
                Utf8WithoutBom,
                IsSessionHeaderLine,
                stamp => row is { HeaderRead: true, HeaderJson: not null } && stamp is { } current && row.Stamp == ToCacheStamp(current),
                cancellationToken)
            .ConfigureAwait(false);
        await store.AdvanceIndexAsync(path, append.ToAppend(), cancellationToken).ConfigureAwait(false);
        // The journal is written: the row follows it, with the stamp the journal has just after the record, in one write.
        // A row that was not the projection of the journal before (another writer changed it) is projected again.
        await _sessionCache.UpsertSessionViewStateAsync(
                new SessionViewStateRowWrite(
                    session.SessionId,
                    path,
                    state,
                    SessionJournalSqliteCache.SerializeLocalState(compact),
                    append.After is { } after ? ToCacheStamp(after) : null)
                {
                    Header = SessionViewJournalHeader.FromDescriptor(session),
                    HeaderJson = HeaderJsonOfLine(append.FirstLine),
                    ExpectedStamp = append.Before is { } before ? ToCacheStamp(before) : new AgentSessionCacheFileStamp(default, -1),
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (StateAppended is { } stateAppended)
        {
            foreach (Func<string, Task> handler in stateAppended.GetInvocationList())
            {
                await handler(session.SessionId).ConfigureAwait(false);
            }
        }
    }

    // The row of a session in the list of sessions when it is the one of this journal; null when there is none, or the
    // database cannot be read now. withState: false when the state record is not needed (LocalStateJson is then null).
    private async Task<SessionViewStateRow?> TryReadStateRowAsync(string sessionId, string path, CancellationToken cancellationToken, bool withState = true)
    {
        SessionViewStateRow? row;
        try
        {
            row = await _sessionCache.TryReadSessionStateRowAsync(sessionId, cancellationToken, withState).ConfigureAwait(false);
        }
        catch (AgentSessionCacheLockedException)
        {
            return null;
        }

        return row is not null && string.Equals(Path.GetFullPath(row.JournalPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
            ? row
            : null;
    }

    // The header a journal line is, as the row of its session keeps it; null when the line is not known.
    private static string? HeaderJsonOfLine(string? line)
    {
        if (line is null)
        {
            return null;
        }

        return TryDeserializeRawEvent(line, out var rawEvent) && rawEvent.BackendEventType == SessionHeaderEventType
            && rawEvent.Raw.Deserialize(SessionViewJournalJsonSerializerContext.Default.SessionViewJournalHeader) is { } header
                ? header.ToJson()
                : null;
    }

    private static AgentSessionCacheFileStamp ToCacheStamp(JournalStamp stamp)
        => new(stamp.LastWriteTimeUtc, stamp.Length);

    /// <summary>
    /// Raised with the identifier of a session once <see cref="AppendStateAsync"/> wrote a state of it to its journal and
    /// to its row of the list of sessions: a list that keeps the sessions in memory reads that one again.
    /// </summary>
    internal event Func<string, Task>? StateAppended;

    /// <summary>
    /// Reads the first-line session header for a journal.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="createdAt">Session creation timestamp.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The header, or <see langword="null" /> when the journal has no header.</returns>
    public async Task<SessionViewJournalHeader?> ReadHeaderAsync(string sessionId, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (createdAt == default)
        {
            return null;
        }

        return await ReadHeaderFromPathAsync(GetPath(sessionId, createdAt), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists first-line session headers from all session journals.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The discovered headers.</returns>
    public async Task<IReadOnlyList<SessionViewJournalHeader>> ListHeadersAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_layout.SessionsRootPath))
        {
            return [];
        }

        var results = new List<SessionViewJournalHeader>();
        foreach (var path in Directory.EnumerateFiles(_layout.SessionsRootPath, "*.jsonl", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var header = await ReadHeaderFromPathAsync(path, cancellationToken).ConfigureAwait(false);
            if (header is not null)
            {
                results.Add(header);
            }
        }

        return results;
    }

    /// <summary>
    /// Reads the latest state snapshot of a session: from its row in the list of sessions, which holds the last state
    /// record of its journal, or from the end of the journal when the row does not hold it.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="createdAt">Session creation timestamp.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The latest state snapshot, or <see langword="null" />.</returns>
    /// <remarks>
    /// The journal is read only for a session without a row, a row that is not the projection of the journal as it is
    /// (another process wrote it), or a row written before the state was kept: such a row is given the state read, and
    /// the next read takes it from there.
    /// </remarks>
    public async Task<SessionViewLocalState?> ReadLatestStateAsync(string sessionId, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (createdAt == default)
        {
            return null;
        }

        var path = GetPath(sessionId, createdAt);
        var before = GetFileStamp(path);
        if (before is null)
        {
            return null;
        }

        var stamp = new AgentSessionCacheFileStamp(before.Value.LastWriteTimeUtc, before.Value.Length);
        var row = await TryReadStateRowAsync(sessionId, path, cancellationToken).ConfigureAwait(false);
        if (row is { LocalStateJson: { } json } && row.Stamp == stamp &&
            SessionJournalSqliteCache.TryDeserializeLocalState(json, out var rowState) &&
            TryMergeHeaderLineage(rowState, row, out var merged))
        {
            return merged;
        }

        Interlocked.Increment(ref _journalStateReadCount);
        var latestState = await ReadLatestStateFromPathAsync(path, cancellationToken).ConfigureAwait(false);
        if (row is not null && row.Stamp == stamp && GetFileStamp(path) == before)
        {
            await _sessionCache.FillLocalStateAsync(sessionId, path, stamp, latestState,
                SessionJournalSqliteCache.SerializeLocalState(latestState), cancellationToken).ConfigureAwait(false);
        }

        return latestState;
    }

    // How many times the last state of a session was read from its journal instead of its row, for tests.
    internal int JournalStateReadCount => Volatile.Read(ref _journalStateReadCount);

    private int _journalStateReadCount;

    // The state of a row as a read of its journal gives it: a state record that names no lineage takes the one of the header
    // the journal starts with. False when that header is not known: the journal is read.
    private static bool TryMergeHeaderLineage(SessionViewLocalState? state, SessionViewStateRow row, out SessionViewLocalState? merged)
    {
        merged = state;
        if (HasLineage(state))
        {
            return true;
        }

        if (!row.HeaderRead)
        {
            return false;
        }

        var header = SessionViewJournalHeader.FromJson(row.HeaderJson);
        if (row.HeaderJson is not null && header is null)
        {
            return false;
        }

        var lineage = MergeLineage(null, header?.ParentSessionId, header?.CreatedBy);
        if (lineage is null)
        {
            return true;
        }

        if (state is null)
        {
            merged = lineage;
            return true;
        }

        state.ParentSessionId = string.IsNullOrWhiteSpace(state.ParentSessionId) ? lineage.ParentSessionId : state.ParentSessionId;
        state.CreatedBy ??= lineage.CreatedBy;
        return true;
    }

    internal static async Task<SessionViewLocalState?> ReadLatestStateFromPathAsync(string path, CancellationToken cancellationToken)
    {
        var latestState = await TryReadLatestStateFromEndAsync(path, 64 * 1024, cancellationToken).ConfigureAwait(false);
        return HasLineage(latestState)
            ? latestState
            : await MergeMissingLineageFromJournalAsync(path, latestState, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SessionViewLocalState?> TryReadLatestStateFromEndAsync(
        string path,
        int chunkSize,
        CancellationToken cancellationToken)
    {
        SessionViewLocalState? latestState = null;
        await ReadLinesFromEndAsync(
                path,
                chunkSize,
                line =>
                {
                    if (!TryDeserializeRawEvent(line, out var rawEvent) || rawEvent.BackendEventType != SessionStateEventType)
                    {
                        return true;
                    }

                    latestState = rawEvent.Raw.Deserialize(SessionViewJournalJsonSerializerContext.Default.SessionViewLocalState);
                    return false;
                },
                cancellationToken)
            .ConfigureAwait(false);
        return latestState;
    }

    private static async Task<SessionViewLocalState?> MergeMissingLineageFromJournalAsync(
        string path,
        SessionViewLocalState? latestState,
        CancellationToken cancellationToken)
    {
        SessionViewLocalState? headLatestState = null;
        SessionViewLocalState? lineageState = null;
        await ReadLinesFromStartAsync(
                path,
                line =>
                {
                    if (!TryDeserializeRawEvent(line, out var rawEvent))
                    {
                        return true;
                    }

                    if (rawEvent.BackendEventType == SessionHeaderEventType)
                    {
                        var header = rawEvent.Raw.Deserialize(SessionViewJournalJsonSerializerContext.Default.SessionViewJournalHeader);
                        if (header is not null)
                        {
                            lineageState = MergeLineage(lineageState, header.ParentSessionId, header.CreatedBy);
                            if (HasLineage(lineageState))
                            {
                                return false;
                            }
                        }

                        return NeedsMoreLineage(latestState, lineageState);
                    }

                    if (rawEvent.BackendEventType == SessionStateEventType)
                    {
                        var state = rawEvent.Raw.Deserialize(SessionViewJournalJsonSerializerContext.Default.SessionViewLocalState);
                        if (state is not null)
                        {
                            headLatestState = state;
                            lineageState = MergeLineage(lineageState, state.ParentSessionId, state.CreatedBy);
                        }
                    }

                    return NeedsMoreLineage(latestState, lineageState);
                },
                cancellationToken)
            .ConfigureAwait(false);

        latestState ??= headLatestState;

        if (latestState is null)
        {
            return lineageState;
        }

        if (lineageState is null)
        {
            return latestState;
        }

        latestState.ParentSessionId = string.IsNullOrWhiteSpace(latestState.ParentSessionId)
            ? lineageState.ParentSessionId
            : latestState.ParentSessionId;
        latestState.CreatedBy ??= lineageState.CreatedBy;
        return latestState;
    }

    private static bool HasLineage(SessionViewLocalState? state)
        => !string.IsNullOrWhiteSpace(state?.ParentSessionId) || state?.CreatedBy is not null;

    private static bool NeedsMoreLineage(SessionViewLocalState? latestState, SessionViewLocalState? lineageState)
    {
        if (latestState is null)
        {
            return true;
        }

        return !HasLineage(lineageState);
    }

    private static SessionViewLocalState? MergeLineage(
        SessionViewLocalState? current,
        string? parentSessionId,
        AltaActorProvenance? createdBy)
    {
        if (string.IsNullOrWhiteSpace(parentSessionId) && createdBy is null)
        {
            return current;
        }

        current ??= new SessionViewLocalState();
        if (!string.IsNullOrWhiteSpace(parentSessionId))
        {
            current.ParentSessionId = parentSessionId;
        }

        if (createdBy is not null)
        {
            current.CreatedBy = createdBy;
        }

        return current;
    }

    private static async Task ReadLinesFromStartAsync(
        string path,
        Func<string, bool> handleLine,
        CancellationToken cancellationToken)
    {
        await using var stream = await OpenReadStreamAsync(path, 16 * 1024, cancellationToken).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var lineBuffer = ArrayPool<byte>.Shared.Rent(4096);
        var remainingBytes = Math.Min(LineageProbeHeadByteCount, stream.Length);
        var lineLength = 0;
        var isFirstLine = true;
        try
        {
            while (remainingBytes > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, remainingBytes);
                var read = await stream.ReadAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                remainingBytes -= read;
                for (var index = 0; index < read; index++)
                {
                    var value = buffer[index];
                    if (value == (byte)'\n')
                    {
                        var line = DecodeForwardLine(lineBuffer, lineLength, isFirstLine).TrimEnd('\r');
                        isFirstLine = false;
                        lineLength = 0;
                        if (!handleLine(line))
                        {
                            return;
                        }

                        continue;
                    }

                    if (lineLength == lineBuffer.Length)
                    {
                        var replacement = ArrayPool<byte>.Shared.Rent(lineBuffer.Length * 2);
                        Array.Copy(lineBuffer, replacement, lineLength);
                        ArrayPool<byte>.Shared.Return(lineBuffer);
                        lineBuffer = replacement;
                    }

                    lineBuffer[lineLength++] = value;
                }
            }

            if (lineLength > 0 && stream.Position == stream.Length)
            {
                var line = DecodeForwardLine(lineBuffer, lineLength, isFirstLine).TrimEnd('\r');
                _ = handleLine(line);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(lineBuffer);
        }
    }

    private string GetPath(string sessionId, DateTimeOffset createdAt)
        => _layout.GetSessionFilePath(sessionId, createdAt);

    private static AgentRawEvent CreateHeaderEvent(SessionViewDescriptor session)
        => new(
            new ModelProviderId(session.ProviderId),
            session.SessionId,
            session.CreatedAt,
            SessionHeaderEventType,
            JsonSerializer.SerializeToElement(SessionViewJournalHeader.FromDescriptor(session), SessionViewJournalJsonSerializerContext.Default.SessionViewJournalHeader));

    private static AgentRawEvent CreateStateEvent(SessionViewDescriptor session, SessionViewLocalState state)
        => CreateCompactStateEvent(session, CompactForJournal(state));

    /// <summary>
    /// The record of the local state of a session, to be appended with other records of its journal in one write, so that
    /// they are kept or lost together. The row of the session is projected again from its journal after such a write.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="state">Its local state.</param>
    /// <returns>The record.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static AgentEvent CreateLocalStateRecord(SessionViewDescriptor session, SessionViewLocalState state)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(state);
        return CreateStateEvent(session, state);
    }

    // The record of a state already compacted for the journal (CompactForJournal).
    private static AgentRawEvent CreateCompactStateEvent(SessionViewDescriptor session, SessionViewLocalState compact)
        => new(
            new ModelProviderId(session.ProviderId),
            session.SessionId,
            DateTimeOffset.UtcNow,
            SessionStateEventType,
            JsonSerializer.SerializeToElement(compact, SessionViewJournalJsonSerializerContext.Default.SessionViewLocalState));

    // Writes a state that was just written to a journal, by a replacement of the journal that holds the gate of the session
    // (a fork, a rewind, an import), to the row of its session. headerLine: the header the journal starts with; null when
    // the journal keeps the one it had.
    private Task WriteStateRowAsync(SessionViewDescriptor session, SessionViewLocalState local, string? headerLine, bool withHeader)
        => _sessionCache.UpsertSessionViewStateAsync(
            new SessionViewStateRowWrite(session.SessionId, GetPath(session.SessionId, session.CreatedAt), local,
                SessionJournalSqliteCache.SerializeLocalState(CompactForJournal(local)), Stamp: null)
            {
                Header = withHeader ? SessionViewJournalHeader.FromDescriptor(session) : null,
                HeaderJson = HeaderJsonOfLine(headerLine),
            },
            CancellationToken.None);

    /// <summary>
    /// Maximum number of prompt provenance entries a state record keeps (the newest ones), besides those of pending queued
    /// prompts: the runtime reads only those, and the events of the journal record where each prompt came from.
    /// </summary>
    internal const int MaxPromptProvenanceRecords = 20;

    /// <summary>
    /// Maximum number of handled (submitted, failed or otherwise not pending) queued prompts a state record keeps.
    /// </summary>
    internal const int MaxHandledQueuedPromptRecords = 20;

    /// <summary>
    /// Builds the copy of a state that is written to the journal, so that the size of a state record does not grow with
    /// the number of prompts already handled. Pending queued prompts (<c>queued</c>, <c>submitting</c>) are kept whole;
    /// handled ones keep their small fields but lose their text (the preview stands in for it), and only the newest
    /// ones are kept. Provenance entries are capped, except those of pending queued prompts.
    /// </summary>
    internal static SessionViewLocalState CompactForJournal(SessionViewLocalState state)
    {
        var queued = state.QueuedPrompts ?? [];
        var pendingIds = new HashSet<string>(StringComparer.Ordinal);
        var handledCount = 0;
        foreach (var prompt in queued)
        {
            if (SessionViewQueuedPrompt.IsPendingState(prompt.State))
            {
                pendingIds.Add(prompt.QueueItemId);
            }
            else
            {
                handledCount++;
            }
        }

        var dropHandled = Math.Max(0, handledCount - MaxHandledQueuedPromptRecords);
        var compactQueue = new List<SessionViewQueuedPrompt>(queued.Count - dropHandled);
        foreach (var prompt in queued)
        {
            if (SessionViewQueuedPrompt.IsPendingState(prompt.State))
            {
                compactQueue.Add(prompt);
            }
            else if (dropHandled > 0)
            {
                dropHandled--;
            }
            else
            {
                var preview = prompt.PromptPreview;
                if (string.IsNullOrEmpty(preview))
                {
                    preview = prompt.Prompt.Length <= 160 ? prompt.Prompt : prompt.Prompt[..160];
                }

                // The text of a handled prompt is not needed again. A non-empty preview stands in for it, so that a
                // binary that validates the field still reads the record.
                compactQueue.Add(new SessionViewQueuedPrompt
                {
                    QueueItemId = prompt.QueueItemId,
                    Kind = prompt.Kind,
                    Prompt = preview,
                    PromptPreview = preview,
                    State = prompt.State,
                    RunId = prompt.RunId,
                    SubmittedBy = prompt.SubmittedBy,
                    CreatedAt = prompt.CreatedAt,
                    DrainedAt = prompt.DrainedAt,
                    LastError = prompt.LastError,
                    InterruptedSends = prompt.InterruptedSends,
                });
            }
        }

        var provenance = state.PromptProvenance ?? [];
        var dropProvenance = Math.Max(0, provenance.Count - MaxPromptProvenanceRecords);
        var compactProvenance = new List<SessionViewPromptProvenance>(provenance.Count - dropProvenance);
        foreach (var entry in provenance)
        {
            if (dropProvenance > 0 && !pendingIds.Contains(entry.PromptId))
            {
                dropProvenance--;
                continue;
            }

            compactProvenance.Add(entry);
        }

        return new SessionViewLocalState
        {
            ProviderKey = state.ProviderKey,
            ModelId = state.ModelId,
            ReasoningEffort = state.ReasoningEffort,
            PermissionMode = state.PermissionMode,
            Sandbox = state.Sandbox,
            TitleMode = state.TitleMode,
            ReviewBeforeCommit = state.ReviewBeforeCommit,
            Confidential = state.Confidential,
            ReviewNoted = state.ReviewNoted,
            MemoryMode = state.MemoryMode,
            MemoryModeNoted = state.MemoryModeNoted,
            MemoryIndexSnapshot = state.MemoryIndexSnapshot,
            MemoryTainted = state.MemoryTainted,
            LastExtractedMessageCount = state.LastExtractedMessageCount,
            AutoRecalledMemoryIds = state.AutoRecalledMemoryIds is { Count: > 0 } recalled ? [.. recalled] : null,
            Options = state.Options,
            SandboxNoted = state.SandboxNoted,
            AdaptiveNoted = state.AdaptiveNoted,
            Tier = state.Tier,
            Adaptive = state.Adaptive,
            AdaptiveLevel = state.AdaptiveLevel,
            AgentPromptId = state.AgentPromptId,
            SessionKind = state.SessionKind,
            Archived = state.Archived,
            ArchivedAt = state.ArchivedAt,
            SideForkOpened = state.SideForkOpened,
            Labels = LabelDescriptor.NormalizeIds(state.Labels) is { Count: > 0 } labels ? labels : null,
            MessageCount = state.MessageCount,
            ParentSessionId = state.ParentSessionId,
            CreatedBy = state.CreatedBy,
            WorkflowContinued = state.WorkflowContinued,
            PromptProvenance = compactProvenance,
            QueuedPrompts = compactQueue,
            Cloud = state.Cloud,
        };
    }

    internal static async Task<SessionViewJournalHeader?> ReadHeaderFromPathAsync(string path, CancellationToken cancellationToken)
        => (await ReadHeaderRawFromPathAsync(path, cancellationToken).ConfigureAwait(false))?.Deserialize(
            SessionViewJournalJsonSerializerContext.Default.SessionViewJournalHeader);

    // The raw value of the first-line header, or null when the journal is missing or does not start with one.
    private static async Task<JsonElement?> ReadHeaderRawFromPathAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        await using var stream = await OpenReadStreamAsync(path, 4096, cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Utf8WithoutBom, detectEncodingFromByteOrderMarks: true);
        var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(line) || !TryDeserializeRawEvent(line, out var rawEvent) || rawEvent.BackendEventType != SessionHeaderEventType)
        {
            return null;
        }

        return rawEvent.Raw;
    }

    private static async Task ReadLinesFromEndAsync(
        string path,
        int chunkSize,
        Func<string, bool> handleLine,
        CancellationToken cancellationToken)
    {
        await using var stream = await OpenReadStreamAsync(path, 4096, cancellationToken).ConfigureAwait(false);
        var length = stream.Length;
        var position = length;
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        var lineBuffer = ArrayPool<byte>.Shared.Rent(4096);
        var lineLength = 0;
        var previousByteWasLineFeed = false;
        try
        {
            while (position > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(chunkSize, position);
                position -= count;
                var read = 0;
                stream.Seek(position, SeekOrigin.Begin);
                while (read < count)
                {
                    var current = await stream.ReadAsync(buffer.AsMemory(read, count - read), cancellationToken).ConfigureAwait(false);
                    if (current == 0)
                    {
                        break;
                    }

                    read += current;
                }

                for (var index = read - 1; index >= 0; index--)
                {
                    var value = buffer[index];
                    if (value == (byte)'\n')
                    {
                        if (lineLength > 0)
                        {
                            var line = DecodeReversedLine(lineBuffer, lineLength).TrimEnd('\r');
                            lineLength = 0;
                            if (!handleLine(line))
                            {
                                return;
                            }
                        }

                        previousByteWasLineFeed = true;
                        continue;
                    }

                    if (previousByteWasLineFeed && value == (byte)'\r')
                    {
                        previousByteWasLineFeed = false;
                        continue;
                    }

                    previousByteWasLineFeed = false;
                    if (lineLength == lineBuffer.Length)
                    {
                        var replacement = ArrayPool<byte>.Shared.Rent(lineBuffer.Length * 2);
                        Array.Copy(lineBuffer, replacement, lineLength);
                        ArrayPool<byte>.Shared.Return(lineBuffer);
                        lineBuffer = replacement;
                    }

                    lineBuffer[lineLength++] = value;
                }
            }

            if (lineLength > 0)
            {
                _ = handleLine(DecodeReversedLine(lineBuffer, lineLength).TrimEnd('\r'));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(lineBuffer);
        }
    }

    private static Task<FileStream> OpenReadStreamAsync(string path, int bufferSize, CancellationToken cancellationToken)
        => AgentSessionJournalFile.RetryFileOperationAsync(
            () => Task.FromResult(new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize,
                useAsync: true)),
            ReadRetryTime,
            cancellationToken);

    private static string DecodeForwardLine(byte[] line, int length, bool stripBom)
    {
        const int Utf8BomLength = 3;
        if (stripBom &&
            length >= Utf8BomLength &&
            line[0] == 0xEF &&
            line[1] == 0xBB &&
            line[2] == 0xBF)
        {
            return Utf8WithoutBom.GetString(line, Utf8BomLength, length - Utf8BomLength);
        }

        return Utf8WithoutBom.GetString(line, 0, length);
    }

    private static string DecodeReversedLine(byte[] reversedLine, int length)
    {
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            for (var index = 0; index < length; index++)
            {
                rented[index] = reversedLine[length - index - 1];
            }

            return Utf8WithoutBom.GetString(rented, 0, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static FileStamp? GetFileStamp(string path)
    {
        var fileInfo = new FileInfo(path);
        return fileInfo.Exists
            ? new FileStamp(fileInfo.LastWriteTimeUtc, fileInfo.Length)
            : null;
    }

    private static bool TryDeserializeRawEvent(string? line, out RawJournalEvent rawEvent)
    {
        rawEvent = default;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("$type", out var typeElement) ||
                !string.Equals(typeElement.GetString(), "raw", StringComparison.Ordinal) ||
                !root.TryGetProperty("backendEventType", out var eventTypeElement) ||
                !root.TryGetProperty("raw", out var rawElement))
            {
                return false;
            }

            rawEvent = new RawJournalEvent(eventTypeElement.GetString() ?? string.Empty, rawElement.Clone());
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsSessionHeaderLine(string? line)
        => TryDeserializeRawEvent(line, out var rawEvent) && rawEvent.BackendEventType == SessionHeaderEventType;

    private readonly record struct RawJournalEvent(string BackendEventType, JsonElement Raw);

    private readonly record struct FileStamp(DateTime LastWriteTimeUtc, long Length);
}

/// <summary>
/// Describes durable first-line session metadata stored in a session journal.
/// </summary>
public sealed class SessionViewJournalHeader
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public SessionViewKind Kind { get; set; }

    // Persisted session-view journals used backend_id before provider terminology; keep the wire name stable.
    [JsonPropertyName("backend_id")]
    public string ProviderId { get; set; } = string.Empty;

    [JsonPropertyName("provider_key")]
    public string? ProviderKey { get; set; }

    [JsonPropertyName("project_ref")]
    public string? ProjectRef { get; set; }

    [JsonPropertyName("parent_session_id")]
    public string? ParentSessionId { get; set; }

    [JsonPropertyName("created_by")]
    public AltaActorProvenance? CreatedBy { get; set; }

    /// <summary>
    /// Gets or sets the space the session belongs to, written when it is created; absent for a session created
    /// before sessions had a space (see <see cref="SpaceCatalog.ResolveSessionSpace"/>).
    /// </summary>
    [JsonPropertyName("space_id")]
    public string? SpaceId { get; set; }

    /// <summary>Gets or sets where the session comes from when it starts with the turns of another one.</summary>
    [JsonPropertyName("forked_from")]
    public SessionViewJournalForkOrigin? ForkedFrom { get; set; }

    /// <summary>
    /// Gets or sets the number of times the session was rewound; absent for a session that never was. A rewind writes
    /// the header again with the next number: a reader that recognizes a journal by its first line then sees another
    /// journal, and reads it from its start instead of from an offset it remembers.
    /// </summary>
    [JsonPropertyName("rewind_count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RewindCount { get; set; }

    [JsonPropertyName("working_directory")]
    public string WorkingDirectory { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Serializes the header as the list of sessions records it, for <see cref="FromJson"/>.</summary>
    /// <returns>The header as JSON.</returns>
    public string ToJson() => JsonSerializer.Serialize(this, SessionViewJournalJsonSerializerContext.Default.SessionViewJournalHeader);

    /// <summary>Reads a header that <see cref="ToJson"/> serialized, such as the one the list of sessions gives.</summary>
    /// <param name="json">The serialized header, or null.</param>
    /// <returns>The header, or null when <paramref name="json"/> is null, blank or not a header.</returns>
    public static SessionViewJournalHeader? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, SessionViewJournalJsonSerializerContext.Default.SessionViewJournalHeader);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static SessionViewJournalHeader FromDescriptor(SessionViewDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return new SessionViewJournalHeader
        {
            SessionId = descriptor.SessionId,
            Kind = descriptor.Kind,
            ProviderId = descriptor.ProviderId,
            ProviderKey = descriptor.ProviderKey,
            ProjectRef = descriptor.ProjectRef,
            ParentSessionId = descriptor.ParentSessionId,
            CreatedBy = descriptor.CreatedBy,
            SpaceId = string.IsNullOrWhiteSpace(descriptor.SpaceId) ? null : descriptor.SpaceId.Trim(),
            ForkedFrom = SessionViewJournalForkOrigin.From(descriptor.ForkedFrom),
            RewindCount = descriptor.RewindCount,
            WorkingDirectory = descriptor.WorkingDirectory,
            Title = string.IsNullOrWhiteSpace(descriptor.Title) ? null : descriptor.Title,
            CreatedAt = descriptor.CreatedAt,
        };
    }

    public SessionViewDescriptor ToDescriptor()
        => new()
        {
            SessionId = SessionId,
            Kind = Kind,
            ProviderId = ProviderId,
            ProviderKey = ProviderKey,
            ProjectRef = ProjectRef,
            ParentSessionId = ParentSessionId,
            CreatedBy = CreatedBy,
            // As written, also when it names no space: SpaceCatalog.ResolveSessionSpace reads that as the default one.
            SpaceId = string.IsNullOrWhiteSpace(SpaceId) ? null : SpaceId.Trim(),
            ForkedFrom = ForkedFrom?.ToOrigin(),
            RewindCount = RewindCount,
            WorkingDirectory = WorkingDirectory,
            Title = string.IsNullOrWhiteSpace(Title) ? SessionId : Title,
            Status = SessionViewStatus.Active,
            CreatedAt = CreatedAt,
            UpdatedAt = CreatedAt,
            LastActiveAt = CreatedAt,
        };
}

/// <summary>
/// The lineage of a session that starts with the turns of another one, as the first line of its journal records it.
/// A reader of journals that counts what sessions did, such as the statistics, leaves out the records older than
/// <see cref="CountedFrom"/>: they are those of the source session, which are counted there.
/// </summary>
public sealed class SessionViewJournalForkOrigin
{
    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("root_session_id")]
    public string RootSessionId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("kind")]
    public AgentSessionForkKind Kind { get; set; }

    [JsonPropertyName("turn_count")]
    public int TurnCount { get; set; }

    [JsonPropertyName("before_run_id")]
    public string? BeforeRunId { get; set; }

    [JsonPropertyName("forked_at")]
    public DateTimeOffset ForkedAt { get; set; }

    [JsonPropertyName("counted_from")]
    public DateTimeOffset CountedFrom { get; set; }

    /// <summary>Converts the lineage of a session to what its journal header records.</summary>
    /// <param name="origin">The lineage, or null.</param>
    /// <returns>The header value, or null.</returns>
    public static SessionViewJournalForkOrigin? From(AgentSessionForkOrigin? origin)
        => origin is null
            ? null
            : new()
            {
                SessionId = origin.SessionId,
                RootSessionId = origin.RootSessionId,
                Title = origin.Title,
                Kind = origin.Kind,
                TurnCount = origin.TurnCount,
                BeforeRunId = origin.BeforeRunId,
                ForkedAt = origin.ForkedAt,
                CountedFrom = origin.CountedFrom,
            };

    /// <summary>Converts what a journal header records to the lineage of a session.</summary>
    /// <returns>The lineage, or null when the header names no source session.</returns>
    public AgentSessionForkOrigin? ToOrigin()
        => string.IsNullOrWhiteSpace(SessionId)
            ? null
            : new()
            {
                SessionId = SessionId,
                RootSessionId = string.IsNullOrWhiteSpace(RootSessionId) ? SessionId : RootSessionId,
                Title = Title,
                Kind = Kind,
                TurnCount = TurnCount,
                BeforeRunId = BeforeRunId,
                ForkedAt = ForkedAt,
                CountedFrom = CountedFrom,
            };
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SessionViewJournalHeader))]
[JsonSerializable(typeof(SessionViewLocalState))]
[JsonSerializable(typeof(CodeAlta.Agent.AgentSessionCloud))]
[JsonSerializable(typeof(SessionViewPreference))]
[JsonSerializable(typeof(AltaActorProvenance))]
[JsonSerializable(typeof(SessionViewQueuedPrompt))]
[JsonSerializable(typeof(SessionViewPromptProvenance))]
internal sealed partial class SessionViewJournalJsonSerializerContext : JsonSerializerContext;
