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
        if (!_isPrimaryInstance || _runtime.ReadOnlyGlobalState) return;
        if (_loopCts is not null) return;
        _loopCts = new CancellationTokenSource();
        _loopTask = RunLoopAsync(_loopCts.Token);
    }

    /// <summary>Runs zero-tool incremental extraction for one eligible session, saving candidates to <c>pending/</c>.</summary>
    public async Task<MemoryExtractionRunResult> ExtractSessionAsync(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        bool ignoreIdleCheck = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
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

        var conversation = AgentSession.ReadConversation(history);
        var localState = await _runtime.ReadSessionLocalStateForMemoryAsync(session, cancellationToken).ConfigureAwait(false);
        var watermark = localState?.LastExtractedMessageCount ?? 0;
        var knownSecrets = _runtime.ReadKnownSecrets?.Invoke();

        var (transcript, newUserTurns, nextWatermark) = MemoryTranscriptExtractor.BuildIncrementalTranscript(
            conversation,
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
        catch (Exception ex) when (IsQuotaError(ex))
        {
            _quotaCooldowns[choice.ProviderKey] = _timeProvider.GetUtcNow() + QuotaCooldownDuration;
            await _hygieneStore.AppendLogAsync(MemoryScope.Project, principal.ProjectKey,
                new(_timeProvider.GetUtcNow(), "extract", MemoryTaxonomy.ScopeKey(MemoryScope.Project, principal.ProjectKey),
                    "quota_cooldown", $"Provider '{choice.ProviderKey}' hit quota; cooling down for 1 hour.", session.SessionId),
                cancellationToken).ConfigureAwait(false);
            return new(false, "quota_cooldown", $"Provider '{choice.ProviderKey}' returned quota exhausted.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or KeyNotFoundException)
        {
            await _hygieneStore.AppendLogAsync(MemoryScope.Project, principal.ProjectKey,
                new(_timeProvider.GetUtcNow(), "extract", MemoryTaxonomy.ScopeKey(MemoryScope.Project, principal.ProjectKey),
                    "error", ex.Message, session.SessionId),
                cancellationToken).ConfigureAwait(false);
            return new(false, "error", ex.Message);
        }

        var candidates = MemoryTranscriptExtractor.ParseExtractionResponse(response, knownSecrets);
        var savedCount = 0;
        // Extracted memories ALWAYS route to pending/ (via tainted/pending-only principal or explicit pending routing)
        // and NEVER overwrite user-authored memories.
        var extractPrincipal = principal with { IsTainted = true, IgnoreExternalContext = true };
        foreach (var candidate in candidates)
        {
            var saveResult = await _runtime.MemoryStore.SaveAsync(
                extractPrincipal,
                new MemorySaveRequest(MemoryScope.Project, principal.ProjectKey, candidate.Type, candidate.Name, candidate.Description, candidate.Body),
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

        var (choice, resolveError) = await ResolveQuickModelAsync(spaceId ?? principal.SpaceId, projectId, sessionProviderKey: null, settings, cancellationToken).ConfigureAwait(false);
        if (choice is null)
        {
            return new(false, "skipped", resolveError ?? "No eligible quick-tier model available in this Space.");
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
        catch (Exception ex) when (IsQuotaError(ex))
        {
            _quotaCooldowns[choice.ProviderKey] = _timeProvider.GetUtcNow() + QuotaCooldownDuration;
            await _hygieneStore.AppendLogAsync(scope, resolvedScopeId,
                new(_timeProvider.GetUtcNow(), "consolidate", scopeKey, "quota_cooldown",
                    $"Provider '{choice.ProviderKey}' hit quota; cooling down for 1 hour."),
                cancellationToken).ConfigureAwait(false);
            return new(false, "quota_cooldown", $"Provider '{choice.ProviderKey}' returned quota exhausted.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or KeyNotFoundException)
        {
            await _hygieneStore.AppendLogAsync(scope, resolvedScopeId,
                new(_timeProvider.GetUtcNow(), "consolidate", scopeKey, "error", ex.Message),
                cancellationToken).ConfigureAwait(false);
            return new(false, "error", ex.Message);
        }

        var activeById = listed.Items.ToDictionary(static r => r.Id, StringComparer.Ordinal);
        var knownSecrets = _runtime.ReadKnownSecrets?.Invoke();
        var proposals = MemoryHygienePlanner.ParseHygieneResponse(response, scope, resolvedScopeId, activeById, knownSecrets);

        if (proposals.Count > 0)
        {
            await _hygieneStore.SaveProposalsAsync(scope, resolvedScopeId, proposals, cancellationToken).ConfigureAwait(false);
        }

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

        // Cross-provider local->cloud privacy guard: never send a local-provider session's conversation to a cloud quick model
        // unless the user explicitly opted into allow_cross_provider_background = true.
        if (!string.IsNullOrWhiteSpace(sessionProviderKey) && !settings.AllowCrossProviderBackground)
        {
            var definitions = _runtime.ConfigStore.LoadGlobalProviderDefinitions(includeDisabled: true);
            var sourceDef = definitions.FirstOrDefault(d => string.Equals(d.ProviderKey, sessionProviderKey, StringComparison.OrdinalIgnoreCase));
            var targetDef = definitions.FirstOrDefault(d => string.Equals(d.ProviderKey, choice.ProviderKey, StringComparison.OrdinalIgnoreCase));
            if (IsLocalProvider(sourceDef) && !IsLocalProvider(targetDef))
            {
                return (null, $"Blocked cross-provider background call from local provider '{sessionProviderKey}' to cloud provider '{choice.ProviderKey}'. Enable [memory] allow_cross_provider_background to permit.");
            }
        }

        return (choice, null);
    }

    private static bool IsLocalProvider(CodeAltaProviderDocument? definition)
    {
        if (definition is null) return false;
        if (string.Equals(definition.ProviderType, "llama-cpp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(definition.ProviderType, "llama", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(definition.ProviderType, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(definition.ApiUrl) &&
            Uri.TryCreate(definition.ApiUrl, UriKind.Absolute, out var uri) &&
            uri.IsLoopback)
        {
            return true;
        }

        return false;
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
                if (loaded is not null && string.Equals(loaded.UtcDate, today, StringComparison.Ordinal))
                {
                    state = loaded;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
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

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(BackgroundSweepInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var settings = _runtime.ConfigStore.LoadGlobalMemorySettings();
                if (!settings.Enabled || (!settings.AutoExtract && !settings.AutoConsolidate))
                {
                    continue;
                }

                // Sweep runs lazily and never throws unhandled exceptions out of the background loop.
                if (settings.AutoExtract)
                {
                    await SweepIdleSessionsForExtractionAsync(settings, cancellationToken).ConfigureAwait(false);
                }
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

    private static bool IsQuotaError(Exception ex)
    {
        var msg = ex.Message ?? string.Empty;
        return msg.Contains("quota", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("429", StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        if (_loopCts is null) return;
        await _loopCts.CancelAsync().ConfigureAwait(false);
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        _loopCts.Dispose();
        _loopCts = null;
        _loopTask = null;
    }
}

internal sealed class BackgroundRunStateDto
{
    [JsonPropertyName("utc_date")]
    public string? UtcDate { get; set; }

    [JsonPropertyName("runs_today")]
    public int RunsToday { get; set; }
}

[JsonSerializable(typeof(BackgroundRunStateDto))]
internal sealed partial class MemoryBackgroundJsonContext : JsonSerializerContext;
