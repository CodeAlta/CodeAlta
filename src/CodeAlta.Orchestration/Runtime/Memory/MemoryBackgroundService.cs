using System.Collections.Concurrent;
using System.Globalization;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Core.IO;

namespace CodeAlta.Orchestration.Runtime.Memory;

/// <summary>Result of a single background or on-demand memory extraction run.</summary>
public sealed record MemoryExtractionRunResult(
    bool Executed,
    string Outcome,
    string Summary,
    int SavedPendingCount = 0);

/// <summary>Result of a single on-demand or periodic memory hygiene consolidation run.</summary>
public sealed record MemoryConsolidationRunResult(
    bool Executed,
    string Outcome,
    string Summary,
    int ProposalsCreated = 0);

/// <summary>
/// Coordinates opt-in zero-tool background extraction and proposal-based hygiene consolidation.
/// Enforces primary-instance ownership, Space-scoped <c>quick</c> tier resolution, local-to-cloud privacy guard,
/// quota cooldowns (without polling <c>ConfiguredProviderUsage</c>), and daily run caps.
/// </summary>
public sealed class MemoryBackgroundService : IAsyncDisposable
{
    private const string BackgroundStateFileName = ".background-state.json";
    private static readonly TimeSpan QuotaCooldownDuration = TimeSpan.FromHours(1);
    private static readonly TimeSpan BackgroundSweepInterval = TimeSpan.FromMinutes(5);

    private readonly SessionRuntimeService _runtime;
    private readonly MemoryHygieneStore _hygieneStore;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ModelProviderStateSnapshot>>>? _readProviderStates;
    private readonly Func<string, string?, AgentReasoningEffort?, string, string, string, string?, CancellationToken, Task<string>> _askModel;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _quotaCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly FilePathLocks _stateLocks = new();
    private readonly bool _isPrimaryInstance;
    private readonly CancellationTokenSource _disposeCts = new();
    private volatile bool _disposed;
    private int _disposeFinalized;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;

    /// <summary>Creates a new memory background service.</summary>
    public MemoryBackgroundService(
        SessionRuntimeService runtime,
        bool isPrimaryInstance = true,
        Func<CancellationToken, Task<IReadOnlyList<ModelProviderStateSnapshot>>>? readProviderStates = null,
        Func<string, string?, AgentReasoningEffort?, string, string, string, string?, CancellationToken, Task<string>>? askModel = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
        _hygieneStore = new MemoryHygieneStore(runtime.MemoryStore);
        _isPrimaryInstance = isPrimaryInstance;
        _readProviderStates = readProviderStates;
        _askModel = askModel ?? ((providerKey, modelId, effort, purpose, sys, prompt, folder, ct)
            => _runtime.AskWithoutSessionAsync(providerKey, modelId, effort, purpose, sys, prompt, folder, ct));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Gets the hygiene proposal & audit log store.</summary>
    public MemoryHygieneStore HygieneStore => _hygieneStore;

    /// <summary>Starts the opt-in background timer loop (no-op on secondary or read-only instances).</summary>
    public void Start()
    {
        if (_disposed || !_isPrimaryInstance || _runtime.ReadOnlyGlobalState) return;
        if (_loopCts is not null) return;
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        _loopTask = RunLoopAsync(_loopCts.Token);
    }

    /// <summary>Runs one background sweep pass (extraction and/or automatic consolidation) immediately.</summary>
    internal async Task SweepOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _runtime.ReadOnlyGlobalState) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var settings = _runtime.ConfigStore.LoadGlobalMemorySettings();
        if (!settings.Enabled || (!settings.AutoExtract && !settings.AutoConsolidate))
        {
            return;
        }

        if (settings.AutoExtract)
        {
            await SweepIdleSessionsForExtractionAsync(settings, linked.Token).ConfigureAwait(false);
        }

        if (settings.AutoConsolidate)
        {
            await SweepScopesForConsolidationAsync(settings, linked.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Runs zero-tool incremental extraction for one eligible session, saving candidates to <c>pending/</c>.</summary>
    public async Task<MemoryExtractionRunResult> ExtractSessionAsync(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        bool ignoreIdleCheck = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_disposed)
        {
            return new(false, "skipped", "Background memory service is shutting down.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        cancellationToken = linked.Token;

        if (_runtime.ReadOnlyGlobalState)
        {
            return new(false, "skipped", "Host is running with read-only global state.");
        }

        // Only interactive root sessions are eligible (never child/sub-agent sessions).
        if (!string.IsNullOrWhiteSpace(session.ParentSessionId) || !string.IsNullOrWhiteSpace(session.CreatedBy?.SourceSessionId))
        {
            return new(false, "skipped", "Child sessions are not extracted.");
        }

        var settings = _runtime.ConfigStore.LoadGlobalMemorySettings();
        if (!settings.Enabled)
        {
            return new(false, "skipped", "Memory is disabled globally.");
        }

        var principal = await _runtime.ResolveSessionMemoryPrincipalAsync(session, project, cancellationToken).ConfigureAwait(false);
        if (principal.IsConfidential)
        {
            return new(false, "skipped", "Confidential (pseudonymized) sessions are never extracted.");
        }

        if (principal.EffectiveMode != MemoryMode.ReadWrite || string.IsNullOrWhiteSpace(principal.ProjectKey))
        {
            return new(false, "skipped", $"Session memory mode is '{MemoryModes.Format(principal.EffectiveMode)}' or has no project scope.");
        }

        if (principal.IsTainted && settings.IgnoreExternalContext)
        {
            return new(false, "skipped", "Tainted session skipped while ignore_external_context is enabled.");
        }

        if (!ignoreIdleCheck)
        {
            var idle = _timeProvider.GetUtcNow() - session.LastActiveAt;
            if (idle < TimeSpan.FromMinutes(settings.ExtractIdleMinutes))
            {
                return new(false, "skipped", "Session has not been idle long enough for extraction.");
            }
        }

        var history = await _runtime.TryReadStoredHistoryAsync(session, cancellationToken).ConfigureAwait(false);
        if (history is null || history.Count == 0)
        {
            return new(false, "skipped", "Session has no stored history.");
        }

        var localState = await _runtime.ReadSessionLocalStateForMemoryAsync(session, cancellationToken).ConfigureAwait(false);
        var watermark = localState?.LastExtractedMessageCount ?? 0;
        if (!TryReadKnownSecretsFailClosed(out var knownSecrets))
        {
            return new(false, "skipped", "Known secret store is unavailable; extraction skipped fail-closed.");
        }

        var (transcript, newUserTurns, nextWatermark) = MemoryTranscriptExtractor.BuildIncrementalTranscriptFromJournal(
            history,
            watermark,
            settings.ExtractMinTurns,
            knownSecrets);
        if (transcript is null)
        {
            return new(false, "skipped", $"Only {newUserTurns} new user turns since watermark (minimum {settings.ExtractMinTurns}).");
        }

        var (choice, resolveError) = await ResolveQuickModelAsync(
            session.SpaceId,
            project?.Id ?? session.ProjectRef,
            session.ResolvedProviderKey,
            requireLocalSourceCheck: true,
            settings,
            cancellationToken).ConfigureAwait(false);
        if (choice is null)
        {
            return new(false, "skipped", resolveError ?? "No eligible quick-tier model available in this Space.");
        }

        if (!await TryReserveDailyBudgetAsync(settings.MaxBackgroundRunsPerDay, cancellationToken).ConfigureAwait(false))
        {
            return new(false, "daily_cap", $"Daily background memory run cap ({settings.MaxBackgroundRunsPerDay}) reached.");
        }

        var existing = await _runtime.MemoryStore.ListAsync(principal, MemoryScope.Project, bucket: MemoryBucket.Active, cancellationToken: cancellationToken).ConfigureAwait(false);
        var todayIso = _timeProvider.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var prompt = MemoryTranscriptExtractor.BuildExtractionPrompt(transcript, existing.Items, todayIso);
        var folder = project?.ProjectPath ?? session.WorkingDirectory;

        string response;
        try
        {
            response = await _askModel(
                choice.ProviderKey,
                choice.ModelId,
                choice.Reasoning,
                "memory-extract",
                MemoryTranscriptExtractor.ExtractionSystemMessage,
                prompt,
                folder,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (TryGetQuotaCooldownUntil(ex, _timeProvider.GetUtcNow(), out var cooldownUntil))
        {
            _quotaCooldowns[choice.ProviderKey] = cooldownUntil;
            await _hygieneStore.AppendLogAsync(MemoryScope.Project, principal.ProjectKey,
                new(_timeProvider.GetUtcNow(), "extract", MemoryTaxonomy.ScopeKey(MemoryScope.Project, principal.ProjectKey),
                    "quota_cooldown", $"Provider '{choice.ProviderKey}' rate/quota limited; cooling down until {cooldownUntil:HH:mm} UTC.", session.SessionId),
                cancellationToken).ConfigureAwait(false);
            return new(false, "quota_cooldown", $"Provider '{choice.ProviderKey}' returned quota/rate limit.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or KeyNotFoundException or HttpRequestException)
        {
            var code = ClassifySafeErrorCode(ex);
            var safeSummary = $"Background extraction failed ({code}).";
            await _hygieneStore.AppendLogAsync(MemoryScope.Project, principal.ProjectKey,
                new(_timeProvider.GetUtcNow(), "extract", MemoryTaxonomy.ScopeKey(MemoryScope.Project, principal.ProjectKey),
                    code, safeSummary, session.SessionId),
                cancellationToken).ConfigureAwait(false);
            return new(false, code, safeSummary);
        }

        var candidates = MemoryTranscriptExtractor.ParseExtractionResponse(response, knownSecrets);
        var savedCount = 0;
        // Extracted memories ALWAYS route to pending/ (enforced by MemoryPrincipal.AuthorizeSave for MemoryOrigin.Extracted)
        // while preserving truthful principal.IsTainted so clean-session additive notes can classify as routine
        // and genuinely tainted sessions fail closed into needs_review.
        foreach (var candidate in candidates)
        {
            var saveResult = await _runtime.MemoryStore.SaveAsync(
                principal,
                new MemorySaveRequest(
                    MemoryScope.Project,
                    principal.ProjectKey,
                    candidate.Type,
                    candidate.Name,
                    candidate.Description,
                    candidate.Body,
                    ProposedReviewTier: candidate.ProposedReviewTier,
                    ProposedReviewReason: candidate.ProposedReviewReason),
                internalOrigin: MemoryOrigin.Extracted,
                cancellationToken).ConfigureAwait(false);
            if (saveResult.Succeeded)
            {
                savedCount++;
            }
        }

        await _runtime.UpdateSessionExtractionWatermarkAsync(session, nextWatermark, cancellationToken).ConfigureAwait(false);
        var summary = savedCount == 0
            ? $"Reviewed {newUserTurns} turns; no new durable memories to add."
            : $"Extracted {savedCount} candidate memory item(s) into pending review.";
        await _hygieneStore.AppendLogAsync(MemoryScope.Project, principal.ProjectKey,
            new(_timeProvider.GetUtcNow(), "extract", MemoryTaxonomy.ScopeKey(MemoryScope.Project, principal.ProjectKey),
                "ok", summary, session.SessionId, MemoriesAdded: savedCount),
            cancellationToken).ConfigureAwait(false);

        return new(true, "ok", summary, savedCount);
    }

    /// <summary>
    /// Runs zero-tool hygiene analysis for a scope and writes reviewable proposals into <c>.hygiene-proposals.json</c>.
    /// Never silently deletes or overwrites active memories.
    /// </summary>
    public async Task<MemoryConsolidationRunResult> ConsolidateScopeAsync(
        MemoryPrincipal principal,
        MemoryScope scope,
        string? scopeIdentifier,
        string? spaceId,
        string? projectId,
        string? projectRoot,
        bool isManualTrigger = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (_disposed)
        {
            return new(false, "skipped", "Background memory service is shutting down.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        cancellationToken = linked.Token;

        if (_runtime.ReadOnlyGlobalState)
        {
            return new(false, "skipped", "Host is running with read-only global state.");
        }

        var settings = _runtime.ConfigStore.LoadGlobalMemorySettings();
        if (!settings.Enabled)
        {
            return new(false, "skipped", "Memory is disabled globally.");
        }

        if (!isManualTrigger && !settings.AutoConsolidate)
        {
            return new(false, "skipped", "Automatic consolidation is off.");
        }

        var resolvedScopeId = scope == MemoryScope.User ? null : scopeIdentifier ?? (scope == MemoryScope.Space ? principal.SpaceId : principal.ProjectKey);
        if (!principal.CanReadScope(scope, resolvedScopeId))
        {
            return new(false, "unauthorized", "Not authorized for the requested memory scope.");
        }

        var listed = await _runtime.MemoryStore.ListAsync(principal, scope, bucket: MemoryBucket.Active, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (listed.Items.Count < 2)
        {
            return new(false, "skipped", "Fewer than 2 active memories in scope; nothing to consolidate.");
        }

        var (choice, resolveError) = await ResolveQuickModelAsync(
            spaceId ?? principal.SpaceId,
            projectId,
            sessionProviderKey: null,
            requireLocalSourceCheck: false,
            settings,
            cancellationToken).ConfigureAwait(false);
        if (choice is null)
        {
            return new(false, "skipped", resolveError ?? "No eligible quick-tier model available in this Space.");
        }

        if (!TryReadKnownSecretsFailClosed(out var knownSecrets))
        {
            return new(false, "skipped", "Known secret store is unavailable; hygiene consolidation skipped fail-closed.");
        }

        if (!isManualTrigger && !await TryReserveDailyBudgetAsync(settings.MaxBackgroundRunsPerDay, cancellationToken).ConfigureAwait(false))
        {
            return new(false, "daily_cap", $"Daily background memory run cap ({settings.MaxBackgroundRunsPerDay}) reached.");
        }

        var hints = MemoryHygienePlanner.InspectDeterministically(listed.Items, scope == MemoryScope.Project ? projectRoot : null);
        var todayIso = _timeProvider.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var prompt = MemoryHygienePlanner.BuildHygienePrompt(listed.Items, hints, todayIso);
        var scopeKey = MemoryTaxonomy.ScopeKey(scope, resolvedScopeId);

        string response;
        try
        {
            response = await _askModel(
                choice.ProviderKey,
                choice.ModelId,
                choice.Reasoning,
                "memory-hygiene",
                MemoryHygienePlanner.HygieneSystemMessage,
                prompt,
                scope == MemoryScope.Project ? projectRoot : null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (TryGetQuotaCooldownUntil(ex, _timeProvider.GetUtcNow(), out var cooldownUntil))
        {
            _quotaCooldowns[choice.ProviderKey] = cooldownUntil;
            await _hygieneStore.AppendLogAsync(scope, resolvedScopeId,
                new(_timeProvider.GetUtcNow(), "consolidate", scopeKey, "quota_cooldown",
                    $"Provider '{choice.ProviderKey}' rate/quota limited; cooling down until {cooldownUntil:HH:mm} UTC."),
                cancellationToken).ConfigureAwait(false);
            return new(false, "quota_cooldown", $"Provider '{choice.ProviderKey}' returned quota/rate limit.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or KeyNotFoundException or HttpRequestException)
        {
            var code = ClassifySafeErrorCode(ex);
            var safeSummary = $"Hygiene consolidation failed ({code}).";
            await _hygieneStore.AppendLogAsync(scope, resolvedScopeId,
                new(_timeProvider.GetUtcNow(), "consolidate", scopeKey, code, safeSummary),
                cancellationToken).ConfigureAwait(false);
            return new(false, code, safeSummary);
        }

        var activeById = listed.Items.ToDictionary(static r => r.Id, StringComparer.Ordinal);
        var proposals = MemoryHygienePlanner.ParseHygieneResponse(response, scope, resolvedScopeId, activeById, knownSecrets);

        if (proposals.Count > 0)
        {
            await _hygieneStore.SaveProposalsAsync(scope, resolvedScopeId, proposals, cancellationToken).ConfigureAwait(false);
        }

        await RecordScopeConsolidatedAsync(scopeKey, cancellationToken).ConfigureAwait(false);

        var summary = proposals.Count == 0
            ? $"Reviewed {listed.Items.Count} memories; all look clean and up to date."
            : $"Created {proposals.Count} reviewable hygiene proposal(s) from {listed.Items.Count} memories.";
        await _hygieneStore.AppendLogAsync(scope, resolvedScopeId,
            new(_timeProvider.GetUtcNow(), "consolidate", scopeKey, "ok", summary, ProposalsCreated: proposals.Count),
            cancellationToken).ConfigureAwait(false);

        return new(true, "ok", summary, proposals.Count);
    }

    internal async Task<(ModelTierChoice? Choice, string? Error)> ResolveQuickModelAsync(
        string? spaceId,
        string? projectId,
        string? sessionProviderKey,
        bool requireLocalSourceCheck,
        MemorySettings settings,
        CancellationToken cancellationToken)
    {
        if (_readProviderStates is null)
        {
            return (null, "Provider state lookup is not configured.");
        }

        var tierScope = await _runtime.LoadModelTierScopeAsync(spaceId, projectId, cancellationToken).ConfigureAwait(false);
        var states = await _readProviderStates(cancellationToken).ConfigureAwait(false);
        var choice = ModelTierResolver.Resolve(tierScope, ModelTier.Quick, states);
        if (choice is null)
        {
            return (null, "No ready `quick` tier model is available in this Space.");
        }

        if (_quotaCooldowns.TryGetValue(choice.ProviderKey, out var until) && _timeProvider.GetUtcNow() < until)
        {
            return (null, $"Provider '{choice.ProviderKey}' is in quota cooldown until {until:HH:mm} UTC.");
        }

        // Cross-provider local->cloud privacy guard (fail-closed):
        // - For extraction: if the source provider is local OR unknown (missing definition/key), require a trusted local destination.
        // - For consolidation (scope-level): if any configured provider is local, memories in the scope may originate from local sessions,
        //   so require a trusted local destination unless allow_cross_provider_background is explicitly enabled.
        if (!settings.AllowCrossProviderBackground)
        {
            var definitions = _runtime.ConfigStore.LoadGlobalProviderDefinitions(includeDisabled: true);
            var targetDef = definitions.FirstOrDefault(d => string.Equals(d.ProviderKey, choice.ProviderKey, StringComparison.OrdinalIgnoreCase));
            var targetIsTrustedLocal = IsTrustedLocalDestination(targetDef);
            if (!targetIsTrustedLocal)
            {
                if (requireLocalSourceCheck)
                {
                    var sourceDef = string.IsNullOrWhiteSpace(sessionProviderKey)
                        ? null
                        : definitions.FirstOrDefault(d => string.Equals(d.ProviderKey, sessionProviderKey, StringComparison.OrdinalIgnoreCase));
                    if (MayBeLocalSource(sourceDef))
                    {
                        var srcLabel = string.IsNullOrWhiteSpace(sessionProviderKey) ? "unknown" : sessionProviderKey;
                        return (null, $"Blocked cross-provider background call from local/unknown provider '{srcLabel}' to non-local provider '{choice.ProviderKey}'. Enable [memory] allow_cross_provider_background to permit.");
                    }
                }
                else
                {
                    // Hygiene consolidation: fail closed if any local provider is configured (memories may include local-session facts).
                    if (definitions.Any(MayBeLocalSource))
                    {
                        return (null, $"Blocked cross-provider hygiene consolidation to non-local provider '{choice.ProviderKey}' while local providers are configured. Enable [memory] allow_cross_provider_background to permit.");
                    }
                }
            }
        }

        return (choice, null);
    }

    private static bool IsTrustedLocalDestination(CodeAltaProviderDocument? definition)
    {
        if (definition is null) return false;
        // A configured ApiUrl MUST be loopback to qualify as a trusted local destination (even for llama-cpp/ollama).
        if (!string.IsNullOrWhiteSpace(definition.ApiUrl))
        {
            return Uri.TryCreate(definition.ApiUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;
        }

        // Fleet/remote model server without explicit loopback URI is not guaranteed to be local to this machine.
        if (!string.IsNullOrWhiteSpace(definition.Server))
        {
            return false;
        }

        // Ollama defaults to 127.0.0.1:11434 when ApiUrl is omitted.
        return string.Equals(definition.ProviderType, "ollama", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MayBeLocalSource(CodeAltaProviderDocument? definition)
    {
        // Fail closed when source provider provenance is unknown.
        if (definition is null) return true;
        if (IsTrustedLocalDestination(definition)) return true;
        if (string.Equals(definition.ProviderType, "llama-cpp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(definition.ProviderType, "llama", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(definition.ProviderType, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(definition.Server);
    }

    private bool TryReadKnownSecretsFailClosed(out IReadOnlyCollection<string> knownSecrets)
    {
        knownSecrets = [];
        if (_runtime.ReadKnownSecrets is null) return true;
        try
        {
            knownSecrets = _runtime.ReadKnownSecrets();
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private async Task<bool> TryReserveDailyBudgetAsync(int maxRunsPerDay, CancellationToken cancellationToken)
    {
        if (maxRunsPerDay <= 0) return false;
        var root = _runtime.MemoryStore.MemoryRoot;
        Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, BackgroundStateFileName);
        var lockPath = Path.Combine(root, ".background.lock");

        using var processLock = await _stateLocks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
        await using var fileLock = await LockFile.AcquireAsync(lockPath, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        var today = _timeProvider.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        BackgroundRunStateDto state = new() { UtcDate = today, RunsToday = 0 };
        if (File.Exists(statePath))
        {
            try
            {
                var raw = await File.ReadAllBytesAsync(statePath, cancellationToken).ConfigureAwait(false);
                var loaded = JsonSerializer.Deserialize(raw, MemoryBackgroundJsonContext.Default.BackgroundRunStateDto);
                if (loaded is null || string.IsNullOrWhiteSpace(loaded.UtcDate) || loaded.RunsToday < 0)
                {
                    // Fail closed on corrupted/malformed counter state so daily caps cannot be bypassed.
                    return false;
                }

                if (string.Equals(loaded.UtcDate, today, StringComparison.Ordinal))
                {
                    state = loaded;
                }
                else
                {
                    state.LastConsolidatedUtc = loaded.LastConsolidatedUtc;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
                return false;
            }
        }

        if (state.RunsToday >= maxRunsPerDay)
        {
            return false;
        }

        state.RunsToday++;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, MemoryBackgroundJsonContext.Default.BackgroundRunStateDto);
        await SafeFile.WritePrivateBytesAsync(statePath, bytes, hideOnWindows: false, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<DateTimeOffset?> ReadLastConsolidatedUtcAsync(string scopeKey, CancellationToken cancellationToken)
    {
        var root = _runtime.MemoryStore.MemoryRoot;
        var statePath = Path.Combine(root, BackgroundStateFileName);
        if (!File.Exists(statePath)) return null;
        try
        {
            var raw = await File.ReadAllBytesAsync(statePath, cancellationToken).ConfigureAwait(false);
            var loaded = JsonSerializer.Deserialize(raw, MemoryBackgroundJsonContext.Default.BackgroundRunStateDto);
            if (loaded?.LastConsolidatedUtc is not null &&
                loaded.LastConsolidatedUtc.TryGetValue(scopeKey, out var iso) &&
                DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return parsed.ToUniversalTime();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
        {
        }

        return null;
    }

    private async Task RecordScopeConsolidatedAsync(string scopeKey, CancellationToken cancellationToken)
    {
        var root = _runtime.MemoryStore.MemoryRoot;
        Directory.CreateDirectory(root);
        var statePath = Path.Combine(root, BackgroundStateFileName);
        var lockPath = Path.Combine(root, ".background.lock");
        using var processLock = await _stateLocks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
        await using var fileLock = await LockFile.AcquireAsync(lockPath, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        var now = _timeProvider.GetUtcNow();
        var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        BackgroundRunStateDto state = new() { UtcDate = today, RunsToday = 0 };
        if (File.Exists(statePath))
        {
            try
            {
                var raw = await File.ReadAllBytesAsync(statePath, cancellationToken).ConfigureAwait(false);
                var loaded = JsonSerializer.Deserialize(raw, MemoryBackgroundJsonContext.Default.BackgroundRunStateDto);
                if (loaded is not null) state = loaded;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
                return;
            }
        }

        state.UtcDate ??= today;
        state.LastConsolidatedUtc ??= new Dictionary<string, string>(StringComparer.Ordinal);
        state.LastConsolidatedUtc[scopeKey] = now.ToString("O", CultureInfo.InvariantCulture);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, MemoryBackgroundJsonContext.Default.BackgroundRunStateDto);
        await SafeFile.WritePrivateBytesAsync(statePath, bytes, hideOnWindows: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(BackgroundSweepInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
                await SweepOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task SweepIdleSessionsForExtractionAsync(MemorySettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var sessions = await _runtime.ListRecentRootSessionsForMemoryAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (session, project) in sessions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await ExtractSessionAsync(session, project, ignoreIdleCheck: false, cancellationToken).ConfigureAwait(false);
                if (result.Outcome is "daily_cap" or "quota_cooldown") break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
        }
    }

    private async Task SweepScopesForConsolidationAsync(MemorySettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var now = _timeProvider.GetUtcNow();
            var minInterval = TimeSpan.FromHours(Math.Max(1, settings.ConsolidateMinHours));
            var minSessions = Math.Max(1, settings.ConsolidateMinSessions);
            var recentSessions = await _runtime.ListRecentRootSessionsForMemoryAsync(cancellationToken).ConfigureAwait(false);

            foreach (var (scope, scopeId, scopeKey, _) in _runtime.MemoryStore.EnumerateExistingScopes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var lastRun = await ReadLastConsolidatedUtcAsync(scopeKey, cancellationToken).ConfigureAwait(false);
                if (lastRun is not null && now - lastRun.Value < minInterval)
                {
                    continue;
                }

                // Count sessions touching this scope since the last consolidation (or overall if never consolidated).
                var cutoff = lastRun ?? DateTimeOffset.MinValue;
                ProjectDescriptor? matchedProject = null;
                string? matchedSpaceId = scope == MemoryScope.Space ? scopeId : null;
                var qualifyingSessions = 0;

                foreach (var (session, project) in recentSessions)
                {
                    if (session.LastActiveAt <= cutoff) continue;
                    if (scope == MemoryScope.User)
                    {
                        qualifyingSessions++;
                    }
                    else if (scope == MemoryScope.Space && string.Equals(session.SpaceId ?? SpaceDescriptor.DefaultId, scopeId, StringComparison.Ordinal))
                    {
                        qualifyingSessions++;
                    }
                    else if (scope == MemoryScope.Project)
                    {
                        var projectPath = project?.ProjectPath ?? session.WorkingDirectory;
                        if (!string.IsNullOrWhiteSpace(projectPath))
                        {
                            var key = await _runtime.MemoryStore.ProjectKeys.ResolveAsync(projectPath, cancellationToken).ConfigureAwait(false);
                            if (string.Equals(key, scopeId, StringComparison.Ordinal))
                            {
                                qualifyingSessions++;
                                matchedProject ??= project;
                                matchedSpaceId ??= session.SpaceId;
                            }
                        }
                    }
                }

                if (qualifyingSessions < minSessions)
                {
                    continue;
                }

                var principal = new MemoryPrincipal
                {
                    IsPerson = true,
                    Mode = MemoryMode.ReadOnly,
                    MemoryEnabled = settings.Enabled,
                    SpaceId = matchedSpaceId ?? SpaceDescriptor.DefaultId,
                    ProjectKey = scope == MemoryScope.Project ? scopeId : null,
                };

                var result = await ConsolidateScopeAsync(
                    principal,
                    scope,
                    scopeId,
                    matchedSpaceId ?? SpaceDescriptor.DefaultId,
                    matchedProject?.Id,
                    matchedProject?.ProjectPath,
                    isManualTrigger: false,
                    cancellationToken).ConfigureAwait(false);
                if (result.Outcome is "daily_cap" or "quota_cooldown") break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
        }
    }

    private static bool TryGetQuotaCooldownUntil(Exception ex, DateTimeOffset now, out DateTimeOffset until)
    {
        until = default;
        var failure = AgentFailureClassifier.Classify(ex);
        if (failure is not { Kind: AgentFailureKind.QuotaExhausted or AgentFailureKind.RateLimited })
        {
            return false;
        }

        if (failure.ResetsAt is { } resetsAt && resetsAt > now)
        {
            until = resetsAt;
            return true;
        }

        if (failure.RetryAfterSeconds is > 0 and var retrySeconds)
        {
            until = now + TimeSpan.FromSeconds(retrySeconds);
            return true;
        }

        until = now + QuotaCooldownDuration;
        return true;
    }

    private static string ClassifySafeErrorCode(Exception ex) => ex switch
    {
        HttpRequestException => "provider_http_error",
        IOException => "provider_io_error",
        KeyNotFoundException => "provider_not_found",
        NotSupportedException => "provider_not_supported",
        InvalidOperationException => "provider_invalid_operation",
        _ => "provider_error",
    };

    /// <summary>Synchronously signals shutdown so no new background work starts and in-flight work cancels immediately.</summary>
    internal void BeginShutdown()
    {
        _disposed = true;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _loopCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeFinalized, 1) != 0) return;
        _disposed = true;
        try { await _disposeCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }

        if (_loopCts is not null)
        {
            try { await _loopCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
            if (_loopTask is not null)
            {
                try { await _loopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }

            _loopCts.Dispose();
            _loopCts = null;
            _loopTask = null;
        }

        _disposeCts.Dispose();
    }
}

internal sealed class BackgroundRunStateDto
{
    [JsonPropertyName("utc_date")]
    public string? UtcDate { get; set; }

    [JsonPropertyName("runs_today")]
    public int RunsToday { get; set; }

    [JsonPropertyName("last_consolidated_utc")]
    public Dictionary<string, string>? LastConsolidatedUtc { get; set; }
}

[JsonSerializable(typeof(BackgroundRunStateDto))]
internal sealed partial class MemoryBackgroundJsonContext : JsonSerializerContext;
