using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.Orchestration.Runtime.Memory;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    private static readonly FrozenSet<string> ExternalTaintToolNames = new[]
    {
        "web_search",
        "search_web",
        "webget",
        "web_fetch",
        "fetch_url",
        // ACP maps external fetch tool calls (`kind: "fetch"`) to the generic name `fetch`.
        "fetch",
        "browser_navigate",
        "browser_snapshot",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Chrome DevTools MCP tool names shared by Browser automation (untrusted external pages) and Desktop UI
    // automation (local CodeAlta window). A session holds at most one set at a time; when Desktop UI tools are
    // active, these inspect only the local application window and must not self-taint the session.
    private static readonly FrozenSet<string> DesktopUiSharedToolNames = new[]
    {
        "navigate_page",
        "take_snapshot",
        "take_screenshot",
        "evaluate_script",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ActivityOutputPropertyNames = new[]
    {
        "result",
        "output",
        "content",
        "toolOutput",
        "items",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets a predicate that reports whether Desktop UI automation tools are currently active for a session.
    /// When active, shared Desktop UI / Browser tool names target the local CodeAlta window rather than external web pages.
    /// </summary>
    public Func<string, bool>? IsDesktopUiActive { get; set; }

    private readonly Lock _memoryStoreLock = new();
    private readonly ConcurrentDictionary<string, string> _initialMemorySnapshots = new(StringComparer.Ordinal);
    private MemoryStore? _memoryStore;

    /// <summary>Gets or sets a fail-closed provider of known machine secret values used by <see cref="MemoryStore"/>.</summary>
    public Func<IReadOnlyCollection<string>>? ReadKnownSecrets { get; set; }

    /// <summary>Gets or sets the optional hybrid search provider backed by <c>CodeAlta.Search</c> (null in TUI/headless).</summary>
    public IMemorySearchProvider? MemorySearchProvider { get; set; }

    /// <summary>Gets or sets an optional callback signaled with the canonical scope key whenever memory files change.</summary>
    public Action<string>? OnMemoryScopeChanged { get; set; }

    /// <summary>Gets or sets whether this runtime operates with read-only global state (blocks all memory writes).</summary>
    public bool ReadOnlyGlobalState { get; set; }

    /// <summary>Gets the shared file-backed <see cref="MemoryStore"/> rooted under <c>GlobalRoot/memory</c>.</summary>
    public MemoryStore MemoryStore
    {
        get
        {
            if (_memoryStore is not null) return _memoryStore;
            lock (_memoryStoreLock)
            {
                _memoryStore ??= new MemoryStore(
                    Path.Combine(_catalogOptions.GlobalRoot, "memory"),
                    readKnownSecrets: () => ReadKnownSecrets?.Invoke() ?? [],
                    onScopeChanged: scopeKey => OnMemoryScopeChanged?.Invoke(scopeKey));
                return _memoryStore;
            }
        }
    }

    /// <summary>
    /// Returns true when a session is a sub-session, internal session, automation, workflow, or otherwise created by a
    /// non-human actor rather than a real user. Non-user-driven sessions may read memories when authorized, but must never
    /// create, modify, delete, or auto-extract memories.
    /// </summary>
    internal static bool IsNonUserDrivenSession(SessionViewDescriptor session)
    {
        if (session.Kind == SessionViewKind.InternalSession) return true;
        if (IsUserCreatedActor(session.CreatedBy)) return false;
        if (!string.IsNullOrWhiteSpace(session.ParentSessionId)) return true;
        if (session.CreatedBy is { } creator)
        {
            if (creator.OnBehalfOfUser) return false;
            if (!string.IsNullOrWhiteSpace(creator.SourceSessionId)) return true;
            if (!string.IsNullOrWhiteSpace(creator.AutomationId)) return true;
            if (!string.IsNullOrWhiteSpace(creator.Kind) &&
                !string.Equals(creator.Kind, "user", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Resolves the effective <see cref="MemoryPrincipal"/> for a session, enforcing confidentiality, space/project settings, sandbox, child-session ceiling, and taint.</summary>
    public async Task<MemoryPrincipal> ResolveSessionMemoryPrincipalAsync(
        SessionViewDescriptor session,
        ProjectDescriptor? project = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        project ??= await ResolveProjectAsync(session, cancellationToken).ConfigureAwait(false);
        var isConfidential = await IsConfidentialAsync(session, cancellationToken).ConfigureAwait(false);
        var settings = _configStore.LoadGlobalMemorySettings();
        var space = await ResolveSpaceAsync(session.SpaceId, project, cancellationToken).ConfigureAwait(false);
        var projectPath = project?.ProjectPath ?? session.WorkingDirectory;
        var spaceEnabled = space.Settings.Memory?.Enabled != false;
        var projectDisabled = _configStore.IsProjectMemoryDisabled(projectPath);
        var hostMemoryEnabled = !_instructionTemplateProvider.DisabledPromptFeatures.Contains(PromptFeatures.Memory);
        var memoryEnabled = hostMemoryEnabled && settings.Enabled && spaceEnabled && !projectDisabled;

        string? projectKey = null;
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            projectKey = await MemoryStore.ProjectKeys.ResolveAsync(projectPath, cancellationToken).ConfigureAwait(false);
        }

        var localState = string.IsNullOrWhiteSpace(session.SessionId)
            ? null
            : await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, cancellationToken).ConfigureAwait(false);

        var sandbox = string.IsNullOrWhiteSpace(session.SessionId)
            ? default
            : await GetSessionSandboxAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
        var isSandboxed = sandbox?.IsSandboxed == true;
        if (!isSandboxed)
        {
            // Draft or newly-created sessions are not attached yet, so GetSessionSandboxAsync returns None;
            // resolve effective sandbox directly from the descriptor + Space/config defaults (matching InstructionScratchpadAsync).
            var ownSandbox = NormalizeOptionalText(localState?.Sandbox ?? session.Sandbox);
            var draftProvider = NormalizeOptionalText(session.ResolvedProviderKey) ?? NormalizeOptionalText(session.ProviderId);
            var resolvedSandbox = await ResolveSandboxAsync(ownSandbox, draftProvider, session.ModelId, session.ProjectRef, session.SpaceId, cancellationToken).ConfigureAwait(false);
            isSandboxed = resolvedSandbox.IsSandboxed;
        }

        var isChild = IsNonUserDrivenSession(session);

        RuntimeSessionEntry? activeEntry = null;
        var hasActiveEntry = !string.IsNullOrWhiteSpace(session.SessionId)
            && _entries.TryGetValue(session.SessionId, out activeEntry);
        var activeTainted = hasActiveEntry && activeEntry!.MemoryTainted;
        var activeNonHumanTurn = hasActiveEntry && activeEntry!.IsActiveRunNonHuman;

        var requestedMode = MemoryModes.Parse(localState?.MemoryMode)
            ?? MemoryModes.Parse(session.MemoryMode)
            ?? settings.DefaultSessionMode;

        return new MemoryPrincipal
        {
            IsPerson = false,
            Mode = requestedMode,
            IsConfidential = isConfidential,
            IsSandboxed = isSandboxed,
            IsTainted = localState?.MemoryTainted == true || activeTainted,
            IsChildSession = isChild,
            IsNonHumanTurn = activeNonHumanTurn,
            IsReadOnlyHost = ReadOnlyGlobalState,
            SessionId = NormalizeOptionalText(session.SessionId),
            ProjectKey = projectKey,
            SpaceId = space.Id,
            MemoryEnabled = memoryEnabled,
            IgnoreExternalContext = settings.IgnoreExternalContext,
        };
    }

    /// <summary>Validates and formats an optional memory mode supplied on session creation.</summary>
    private static string? NormalizeCreatedMemoryMode(string? memoryMode)
    {
        if (string.IsNullOrWhiteSpace(memoryMode)) return null;
        if (MemoryModes.Parse(memoryMode) is not { } parsed)
            throw new ArgumentException($"The memory mode '{memoryMode}' is not valid.", nameof(memoryMode));
        return MemoryModes.Format(parsed);
    }

    /// <summary>Resolves the effective <see cref="MemoryPrincipal"/> for a new draft session before it is created, applying global/space/project settings, sandbox, and project pseudonymization confidentiality.</summary>
    public async Task<MemoryPrincipal> ResolveDraftMemoryPrincipalAsync(
        string? spaceId,
        ProjectDescriptor? project,
        string? providerKey,
        string? modelId,
        string? ownSandbox,
        MemoryMode? requestedMode,
        CancellationToken cancellationToken = default)
    {
        var settings = _configStore.LoadGlobalMemorySettings();
        var space = await ResolveSpaceAsync(spaceId, project, cancellationToken).ConfigureAwait(false);
        var projectPath = project?.ProjectPath;
        var spaceEnabled = space.Settings.Memory?.Enabled != false;
        var projectDisabled = _configStore.IsProjectMemoryDisabled(projectPath);
        var hostMemoryEnabled = !_instructionTemplateProvider.DisabledPromptFeatures.Contains(PromptFeatures.Memory);
        var memoryEnabled = hostMemoryEnabled && settings.Enabled && spaceEnabled && !projectDisabled;

        var confidential = !string.IsNullOrWhiteSpace(projectPath)
            && new ConfidentialLineage(Recorded: false, [projectPath]).IsConfidential(_configStore) != false;

        string? projectKey = null;
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            projectKey = await MemoryStore.ProjectKeys.ResolveAsync(projectPath, cancellationToken).ConfigureAwait(false);
        }

        var resolvedSandbox = await ResolveSandboxAsync(
            NormalizeOptionalText(ownSandbox),
            NormalizeOptionalText(providerKey),
            NormalizeOptionalText(modelId),
            project?.Id,
            space.Id,
            cancellationToken).ConfigureAwait(false);

        return new MemoryPrincipal
        {
            IsPerson = false,
            Mode = requestedMode ?? settings.DefaultSessionMode,
            IsConfidential = confidential,
            IsSandboxed = resolvedSandbox.IsSandboxed,
            IsTainted = false,
            IsChildSession = false,
            IsNonHumanTurn = false,
            IsReadOnlyHost = ReadOnlyGlobalState,
            SessionId = null,
            ProjectKey = projectKey,
            SpaceId = space.Id,
            MemoryEnabled = memoryEnabled,
            IgnoreExternalContext = settings.IgnoreExternalContext,
        };
    }

    /// <summary>
    /// Returns true when a prompt submitter actor represents a non-interactive external/automated actor
    /// (such as CLI, MCP, agent, automation, workflow, plugin, or reminder) without <c>OnBehalfOfUser</c>.
    /// </summary>
    internal static bool IsNonHumanActor(AltaActorProvenance? actor)
    {
        if (actor is null || actor.OnBehalfOfUser) return false;
        if (!string.IsNullOrWhiteSpace(actor.SourceSessionId) || !string.IsNullOrWhiteSpace(actor.AutomationId)) return true;
        var kind = actor.Kind?.Trim();
        return !string.IsNullOrEmpty(kind)
            && !string.Equals(kind, "user", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, "host", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Resolves a person-authority <see cref="MemoryPrincipal"/> for Desktop UI/RPC calls scoped to a space and optional project.</summary>
    public async Task<MemoryPrincipal> ResolvePersonMemoryPrincipalAsync(
        string? spaceId,
        string? projectPath,
        CancellationToken cancellationToken = default)
    {
        var settings = _configStore.LoadGlobalMemorySettings();
        var spaces = await _spaceCatalog.LoadAsync(cancellationToken).ConfigureAwait(false);
        var resolvedSpaceId = string.IsNullOrWhiteSpace(spaceId)
            ? SpaceDescriptor.DefaultId
            : spaces.FirstOrDefault(s => string.Equals(s.Id, spaceId, StringComparison.Ordinal))?.Id ?? SpaceDescriptor.DefaultId;
        var projectKey = string.IsNullOrWhiteSpace(projectPath)
            ? null
            : await MemoryStore.ProjectKeys.ResolveAsync(projectPath, cancellationToken).ConfigureAwait(false);

        return new MemoryPrincipal
        {
            IsPerson = true,
            Mode = MemoryMode.ReadWrite,
            IsConfidential = false,
            IsSandboxed = false,
            IsTainted = false,
            IsChildSession = false,
            IsReadOnlyHost = ReadOnlyGlobalState,
            ProjectKey = projectKey,
            SpaceId = resolvedSpaceId,
            MemoryEnabled = settings.Enabled,
            IgnoreExternalContext = settings.IgnoreExternalContext,
        };
    }

    /// <summary>Updates a session's memory mode (<c>read_write</c>, <c>read_only</c>, <c>off</c>) without rebuilding its system prompt.</summary>
    public async Task<MemoryMode> SetSessionMemoryModeAsync(string sessionId, MemoryMode mode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var session = await TryGetResumableSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Session '{sessionId}' was not found.");
        var formatted = MemoryModes.Format(mode);
        session.MemoryMode = formatted;

        await GetActorForWork(sessionId).QueryAsync(async actorToken =>
        {
            var localState = await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, actorToken).ConfigureAwait(false)
                ?? new SessionViewLocalState();
            if (!string.Equals(localState.MemoryMode, formatted, StringComparison.Ordinal))
            {
                localState.MemoryMode = formatted;
                await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, actorToken).ConfigureAwait(false);
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);

        return mode;
    }

    /// <summary>Searches memories authorized for <paramref name="principal"/> using hybrid search when available, falling back to direct store scan.</summary>
    public async Task<IReadOnlyList<MemorySearchHit>> SearchMemoriesAsync(
        MemoryPrincipal principal,
        string query,
        MemoryScope? scopeFilter = null,
        MemoryType? typeFilter = null,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.EffectiveMode == MemoryMode.Off || string.IsNullOrWhiteSpace(query)) return [];

        if (MemorySearchProvider is { } provider)
        {
            try
            {
                var hits = await provider.SearchAsync(principal, query, scopeFilter, typeFilter, limit, cancellationToken).ConfigureAwait(false);
                if (hits.Count > 0) return hits;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // Fall back to direct store scan when Search is unavailable or recovering.
            }
        }

        var fallback = await MemoryStore.SearchFallbackAsync(principal, query, scopeFilter, typeFilter, limit, cancellationToken).ConfigureAwait(false);
        return [.. fallback.Select(static (r, idx) => new MemorySearchHit(
            r.Id,
            r.ScopeKey,
            r.Scope,
            r.Type,
            r.Origin,
            r.Name,
            r.Description,
            r.Body.Length <= 240 ? r.Body : r.Body[..237].TrimEnd() + "...",
            Score: Math.Max(0.1, 1.0 - idx * 0.05)))];
    }

    /// <summary>Marks a session as tainted by untrusted external context (sticky for the rest of the session and preserved across forks).</summary>
    public async Task MarkSessionMemoryTaintedAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (_entries.TryGetValue(sessionId, out var entry))
        {
            if (entry.MemoryTainted) return;
            entry.MemoryTainted = true;
        }

        try
        {
            var session = await TryGetResumableSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (session is null) return;
            await GetActorForWork(sessionId).QueryAsync(async actorToken =>
            {
                var localState = await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, actorToken).ConfigureAwait(false);
                if (localState is not null && localState.MemoryTainted != true)
                {
                    localState.MemoryTainted = true;
                    await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, actorToken).ConfigureAwait(false);
                }

                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException)
        {
            // In-memory entry flag remains set for this attachment.
        }
    }

    /// <summary>Captures (or returns the already-persisted) cache-stable <c>memory.index</c> snapshot for the session's current context window.</summary>
    internal async Task<string?> EnsureSessionMemorySnapshotAsync(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        string? providerKey,
        string? model,
        CancellationToken cancellationToken)
    {
        if (_instructionTemplateProvider.DisabledPromptFeatures.Contains(PromptFeatures.Memory)) return null;
        try
        {
            var principal = await ResolveSessionMemoryPrincipalAsync(session, project, cancellationToken).ConfigureAwait(false);
            if (principal.EffectiveMode == MemoryMode.Off) return null;

            var scopeSignature = string.Join(",", principal.AuthorizedReadScopeKeys().Order(StringComparer.Ordinal));
            var sessionId = NormalizeOptionalText(session.SessionId);
            SessionViewLocalState? localState = null;
            if (sessionId is not null)
            {
                localState = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, cancellationToken).ConfigureAwait(false);
                if (TryUnpackScopedSnapshot(localState?.MemoryIndexSnapshot, scopeSignature, out var persisted))
                {
                    return persisted.Length == 0 ? null : persisted;
                }

                if (_initialMemorySnapshots.TryGetValue(sessionId, out var cached) &&
                    TryUnpackScopedSnapshot(cached, scopeSignature, out var cachedBody))
                {
                    return cachedBody.Length == 0 ? null : cachedBody;
                }
            }

            var settings = _configStore.LoadGlobalMemorySettings();
            var listed = await MemoryStore.ListAsync(principal, bucket: MemoryBucket.Active, cancellationToken: cancellationToken).ConfigureAwait(false);
            var projection = MemoryStore.BuildIndexProjection(listed.Items, settings.IndexMaxLines, settings.IndexMaxBytes);
            var codeMode = _instructionTemplateProvider.CodeModeOf?.Invoke(session.SessionId, providerKey ?? session.ResolvedProviderKey, model) ?? "off";
            var rendered = MemoryPromptHelper.BuildMemoryIndexSection(principal.EffectiveMode, projection.Markdown, codeMode) ?? string.Empty;
            var packed = PackScopedSnapshot(scopeSignature, rendered);

            if (sessionId is not null)
            {
                _initialMemorySnapshots[sessionId] = packed;
                if (localState is not null && !string.Equals(localState.MemoryIndexSnapshot, packed, StringComparison.Ordinal))
                {
                    localState.MemoryIndexSnapshot = packed;
                    try
                    {
                        await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
                    {
                    }
                }
            }

            return rendered.Length == 0 ? null : rendered;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            return null;
        }
    }

    internal async Task<string?> ResolveSessionRepositoryKeyAsync(string? projectPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return null;
        try
        {
            return await MemoryStore.ProjectKeys.ResolveAsync(projectPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    internal async Task<bool> ShouldDisableNativeMemoryAsync(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        string? providerKey,
        CancellationToken cancellationToken)
    {
        try
        {
            // When the host disables memory (e.g. `altacli run` by default), also disable provider native
            // auto-memory so the provider CLI/SDK does not maintain its own persistent memory unless opted in.
            if (!_instructionTemplateProvider.DisabledPromptFeatures.Contains(PromptFeatures.Memory))
            {
                var principal = await ResolveSessionMemoryPrincipalAsync(session, project, cancellationToken).ConfigureAwait(false);
                if (principal.EffectiveMode == MemoryMode.Off) return false;
            }

            var resolvedKey = providerKey ?? session.ResolvedProviderKey;
            var isClaude = string.Equals(session.ProviderId, "claude-code", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(resolvedKey))
            {
                var def = _configStore.LoadGlobalProviderDefinitions(includeDisabled: true)
                    .FirstOrDefault(p => string.Equals(p.ProviderKey, resolvedKey, StringComparison.OrdinalIgnoreCase));
                if (def is not null)
                {
                    isClaude = string.Equals(def.ProviderType, "claude-code", StringComparison.OrdinalIgnoreCase);
                    if (isClaude && def.UseNativeMemory == true)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

    internal async Task ClearSessionMemorySnapshotAsync(SessionViewDescriptor session, CancellationToken cancellationToken = default)
    {
        var sessionId = NormalizeOptionalText(session.SessionId);
        if (sessionId is null) return;
        _initialMemorySnapshots.TryRemove(sessionId, out _);
        try
        {
            await GetActorForWork(sessionId).QueryAsync(async actorToken =>
            {
                var localState = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, actorToken).ConfigureAwait(false);
                if (localState is not null && (localState.MemoryIndexSnapshot is not null || localState.AutoRecalledMemoryIds is not null))
                {
                    localState.MemoryIndexSnapshot = null;
                    localState.AutoRecalledMemoryIds = null;
                    await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, actorToken).ConfigureAwait(false);
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private sealed record MemoryTurnNotes(string? ModeNote, string? ModeNoted, string? AutoRecallNote, IReadOnlyList<string> RecalledIds);

    private async Task<MemoryTurnNotes?> MemoryNoteForAsync(
        SessionViewDescriptor session,
        RuntimeSessionEntry entry,
        AgentInput input,
        bool isHumanTurn,
        CancellationToken cancellationToken)
    {
        if (_instructionTemplateProvider.DisabledPromptFeatures.Contains(PromptFeatures.Memory)) return null;
        try
        {
            var project = await ResolveProjectAsync(session, cancellationToken).ConfigureAwait(false);
            var principal = await ResolveSessionMemoryPrincipalAsync(session, project, cancellationToken).ConfigureAwait(false);
            var currentModeText = MemoryModes.Format(principal.EffectiveMode);

            string? modeNote = null;
            string? modeNoted = null;
            if (entry.MemoryModeNoted is { } told && !string.Equals(told, currentModeText, StringComparison.Ordinal))
            {
                var codeMode = _instructionTemplateProvider.CodeModeOf?.Invoke(session.SessionId, entry.ProviderKey, entry.Model) ?? "off";
                modeNote = MemoryPromptHelper.BuildModeChangeNote(principal.EffectiveMode, codeMode);
                modeNoted = currentModeText;
            }
            else if (entry.MemoryModeNoted is null)
            {
                // Seed initial mode observed on first send without emitting redundant turn-1 mode-change note.
                entry.MemoryModeNoted = currentModeText;
            }

            // Opt-in per-turn auto-recall (disabled by default; strictly bounded and deduplicated per context window).
            string? recallNote = null;
            List<string>? newlyRecalled = null;
            var settings = _configStore.LoadGlobalMemorySettings();
            if (isHumanTurn && settings.AutoRecall && principal.EffectiveMode != MemoryMode.Off)
            {
                var userPrompt = string.Join(" ", input.Items.OfType<AgentInputItem.Text>().Select(static t => t.Value)).Trim();
                if (userPrompt.Length >= 8)
                {
                    var localState = await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, cancellationToken).ConfigureAwait(false);
                    var alreadyRecalled = new HashSet<string>(localState?.AutoRecalledMemoryIds ?? [], StringComparer.Ordinal);
                    var hits = await SearchMemoriesAsync(principal, userPrompt, limit: 6, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var records = new List<MemoryRecord>(3);
                    var seenRefs = new HashSet<string>(StringComparer.Ordinal);
                    var charBudget = 0;
                    foreach (var hit in hits)
                    {
                        if (records.Count >= 3 || charBudget >= 4500) break;
                        var canonicalRef = MemoryTaxonomy.SearchRef(hit.ScopeKey, hit.Id);
                        if (!seenRefs.Add(canonicalRef)) continue;
                        if (alreadyRecalled.Contains(canonicalRef) || alreadyRecalled.Contains(hit.Id)) continue;
                        var record = await MemoryStore.ReadAsync(principal, hit.Id, hit.Scope, MemoryBucket.Active, cancellationToken).ConfigureAwait(false);
                        if (record is null) continue;
                        records.Add(record);
                        charBudget += record.Name.Length + record.Body.Length;
                        (newlyRecalled ??= []).Add(canonicalRef);
                    }

                    if (records.Count > 0)
                    {
                        recallNote = MemoryPromptHelper.BuildAutoRecallNote(records);
                    }
                }
            }

            if (modeNote is null && recallNote is null) return null;
            return new MemoryTurnNotes(modeNote, modeNoted, recallNote, newlyRecalled ?? (IReadOnlyList<string>)[]);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private async Task RecordMemoryNotedAsync(SessionViewDescriptor session, RuntimeSessionEntry entry, MemoryTurnNotes notes)
    {
        if (notes.ModeNoted is not null)
        {
            entry.MemoryModeNoted = notes.ModeNoted;
        }

        if (notes.ModeNoted is null && notes.RecalledIds.Count == 0) return;

        try
        {
            await GetActorForWork(session.SessionId).QueryAsync(async actorToken =>
            {
                var localState = await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, actorToken).ConfigureAwait(false);
                if (localState is null) return true;
                var changed = false;
                if (notes.ModeNoted is not null && !string.Equals(localState.MemoryModeNoted, notes.ModeNoted, StringComparison.Ordinal))
                {
                    localState.MemoryModeNoted = notes.ModeNoted;
                    changed = true;
                }

                if (notes.RecalledIds.Count > 0)
                {
                    var merged = new HashSet<string>(localState.AutoRecalledMemoryIds ?? [], StringComparer.Ordinal);
                    foreach (var id in notes.RecalledIds) merged.Add(id);
                    localState.AutoRecalledMemoryIds = [.. merged];
                    changed = true;
                }

                if (changed)
                {
                    await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, actorToken).ConfigureAwait(false);
                }

                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    internal static bool IsUntrustedExternalActivity(AgentEvent @event)
        => IsUntrustedExternalActivity(@event, desktopUiActive: false);

    internal static bool IsUntrustedExternalActivity(AgentEvent @event, bool desktopUiActive)
    {
        if (@event is not AgentActivityEvent activity) return false;
        if (activity.Kind == AgentActivityKind.WebSearch) return true;
        if (activity.Kind == AgentActivityKind.McpToolCall)
        {
            var name = activity.Name?.Trim() ?? string.Empty;
            if (name.StartsWith("codealta", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("mcp__codealta__", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "alta", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "exec", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        if (activity.Kind == AgentActivityKind.ToolCall && !string.IsNullOrWhiteSpace(activity.Name))
        {
            var name = activity.Name.Trim();
            if (ExternalTaintToolNames.Contains(name)) return true;
            if (!desktopUiActive && DesktopUiSharedToolNames.Contains(name)) return true;
            if (name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("mcp__codealta__", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Detect external MCP/browser subcommands invoked through the `alta` or `exec` wrapper tools.
            // Inspect only invocation arguments (never serialized tool outputs such as `alta ui activate`'s tool list).
            if (string.Equals(name, "alta", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "mcp__codealta__alta", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "exec", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "mcp__codealta__exec", StringComparison.OrdinalIgnoreCase))
            {
                var payload = ExtractActivityInvocationPayload(activity);
                if (payload.Contains("mcp tool call", StringComparison.OrdinalIgnoreCase) ||
                    payload.Contains("\"mcp\",\"tool\"", StringComparison.OrdinalIgnoreCase) ||
                    payload.Contains("mcp.", StringComparison.OrdinalIgnoreCase) ||
                    payload.Contains("webget", StringComparison.OrdinalIgnoreCase) ||
                    (!desktopUiActive && payload.Contains("navigate_page", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string ExtractActivityInvocationPayload(AgentActivityEvent activity)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(activity.Message))
        {
            sb.Append(activity.Message);
        }

        if (activity.Details is { } details)
        {
            if (details.ValueKind == JsonValueKind.Object)
            {
                var hasExplicitInput = false;
                if (details.TryGetProperty("arguments", out var arguments))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(arguments.GetRawText());
                    hasExplicitInput = true;
                }

                if (details.TryGetProperty("input", out var input))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(input.GetRawText());
                    hasExplicitInput = true;
                }

                if (!hasExplicitInput)
                {
                    foreach (var property in details.EnumerateObject())
                    {
                        if (ActivityOutputPropertyNames.Contains(property.Name)) continue;
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(property.Name).Append(':').Append(property.Value.GetRawText());
                    }
                }
            }
            else
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(details.GetRawText());
            }
        }

        return sb.ToString();
    }

    private const string SnapshotScopeHeaderPrefix = "<!--codealta-memory-scopes:";
    private const string SnapshotScopeHeaderSuffix = "-->\n";

    private static string PackScopedSnapshot(string scopeSignature, string body)
        => SnapshotScopeHeaderPrefix + scopeSignature + SnapshotScopeHeaderSuffix + body;

    private static bool TryUnpackScopedSnapshot(string? stored, string expectedScopeSignature, out string body)
    {
        body = string.Empty;
        if (stored is null) return false;
        if (!stored.StartsWith(SnapshotScopeHeaderPrefix, StringComparison.Ordinal))
        {
            // Legacy/unbound snapshot: rebuild so scope authority is always verified.
            return false;
        }

        var end = stored.IndexOf(SnapshotScopeHeaderSuffix, SnapshotScopeHeaderPrefix.Length, StringComparison.Ordinal);
        if (end < 0) return false;
        var storedScopes = stored[SnapshotScopeHeaderPrefix.Length..end];
        if (!string.Equals(storedScopes, expectedScopeSignature, StringComparison.Ordinal))
        {
            return false;
        }

        body = stored[(end + SnapshotScopeHeaderSuffix.Length)..];
        return true;
    }

    private void ObserveSessionMemoryEvent(SessionViewDescriptor session, RuntimeSessionEntry entry, AgentEvent @event)
    {
        if (@event is AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.CompactionCompleted })
        {
            _ = ClearSessionMemorySnapshotAsync(session, CancellationToken.None);
        }
        else if (!entry.MemoryTainted && IsUntrustedExternalActivity(@event, IsDesktopUiActive?.Invoke(session.SessionId) == true))
        {
            _ = MarkSessionMemoryTaintedAsync(session.SessionId, CancellationToken.None);
        }
    }

    internal async Task<SessionViewLocalState?> ReadSessionLocalStateForMemoryAsync(SessionViewDescriptor session, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(session.SessionId)) return null;
        return await ReadLatestLocalStateAsync(session.SessionId, session.CreatedAt, cancellationToken).ConfigureAwait(false);
    }

    internal async Task UpdateSessionExtractionWatermarkAsync(SessionViewDescriptor session, int nextWatermark, CancellationToken cancellationToken)
    {
        var sessionId = NormalizeOptionalText(session.SessionId);
        if (sessionId is null) return;
        try
        {
            await GetActorForWork(sessionId).QueryAsync(async actorToken =>
            {
                var localState = await ReadLatestLocalStateAsync(sessionId, session.CreatedAt, actorToken).ConfigureAwait(false)
                    ?? new SessionViewLocalState();
                if (localState.LastExtractedMessageCount != nextWatermark)
                {
                    localState.LastExtractedMessageCount = nextWatermark;
                    await _sessionViewCatalog.JournalStore.AppendStateAsync(session, localState, actorToken).ConfigureAwait(false);
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    internal async Task<IReadOnlyList<(SessionViewDescriptor Session, ProjectDescriptor? Project)>> ListRecentRootSessionsForMemoryAsync(CancellationToken cancellationToken)
    {
        var projects = await _projectCatalog.LoadAsync(cancellationToken).ConfigureAwait(false);
        var projectsById = projects.ToDictionary(static p => p.Id, StringComparer.OrdinalIgnoreCase);

        var all = new List<SessionViewDescriptor>();
        await foreach (var session in ListRecoverableSessionsAsync(shouldListProviderSessions: null, cancellationToken).ConfigureAwait(false))
        {
            all.Add(session);
        }

        var results = new List<(SessionViewDescriptor, ProjectDescriptor?)>();
        foreach (var session in all.OrderByDescending(static s => s.LastActiveAt).Take(25))
        {
            if (IsNonUserDrivenSession(session))
            {
                continue;
            }

            if (_entries.TryGetValue(session.SessionId, out var active) && active.HasActiveRun)
            {
                continue;
            }

            ProjectDescriptor? project = null;
            if (!string.IsNullOrWhiteSpace(session.ProjectRef))
            {
                projectsById.TryGetValue(session.ProjectRef, out project);
            }

            results.Add((session, project));
        }

        return results;
    }
}
