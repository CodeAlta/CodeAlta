using System.Globalization;
using System.Text.Json.Serialization;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.Hosting;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Memory;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Desktop RPC service for CodeAlta's cross-provider glass-box memory system: browsing, editing, pending review,
/// reversible trash restore, hygiene consolidation proposals, Claude Code import, promotion preview/apply,
/// settings, and per-session memory mode.
/// </summary>
[NeoRpcService("memory", Version = 1)]
internal sealed class MemoryService
{
    private readonly CodeAltaHost _host;
    private readonly CodeAltaConfigStore _configStore;
    private readonly string _epoch;

    internal MemoryService(CodeAltaHost host, string epoch)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _configStore = new CodeAltaConfigStore(host.CatalogOptions);
        _epoch = epoch ?? throw new ArgumentNullException(nameof(epoch));
    }

    [NeoRpcMethod("overview")]
    public async Task<MemoryOverviewResponse> OverviewAsync(MemoryOverviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemoryOverviewResponse.Error("stale_epoch");

        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var settings = _configStore.LoadGlobalMemorySettings();
        var spaces = await new SpaceCatalog(_host.ProjectCatalog).LoadAsync(cancellationToken).ConfigureAwait(false);
        var space = spaces.FirstOrDefault(s => string.Equals(s.Id, principal.SpaceId, StringComparison.Ordinal));
        var spaceEnabled = space?.Settings.Memory?.Enabled != false;
        var projectDisabled = _configStore.IsProjectMemoryDisabled(project?.ProjectPath);

        var active = await _host.RuntimeService.MemoryStore.ListAsync(principal, bucket: MemoryBucket.Active, cancellationToken: cancellationToken).ConfigureAwait(false);
        var pending = await _host.RuntimeService.MemoryStore.ListAsync(principal, bucket: MemoryBucket.Pending, cancellationToken: cancellationToken).ConfigureAwait(false);
        var trash = await _host.RuntimeService.MemoryStore.ListAsync(principal, bucket: MemoryBucket.Trash, cancellationToken: cancellationToken).ConfigureAwait(false);
        var projection = MemoryStore.BuildIndexProjection(active.Items, settings.IndexMaxLines, settings.IndexMaxBytes);

        var proposals = new List<MemoryHygieneProposalDto>();
        var logEntries = new List<MemoryHygieneLogDto>();
        if (_host.MemoryBackground is { } bg)
        {
            var scopesToInspect = new List<(MemoryScope Scope, string? Id)> { (MemoryScope.User, null) };
            if (!string.IsNullOrWhiteSpace(principal.SpaceId)) scopesToInspect.Add((MemoryScope.Space, principal.SpaceId));
            if (!string.IsNullOrWhiteSpace(principal.ProjectKey)) scopesToInspect.Add((MemoryScope.Project, principal.ProjectKey));
            foreach (var (s, sid) in scopesToInspect)
            {
                var scopeProps = await bg.HygieneStore.ListProposalsAsync(principal, s, sid, includeResolved: false, cancellationToken).ConfigureAwait(false);
                proposals.AddRange(scopeProps.Select(ToProposalDto));
                var scopeLogs = await bg.HygieneStore.ReadLogAsync(principal, s, sid, limit: 15, cancellationToken).ConfigureAwait(false);
                logEntries.AddRange(scopeLogs.Select(ToLogDto));
            }
        }

        var claudeDir = project?.ProjectPath is { } pPath ? ClaudeMemoryImporter.ResolveDefaultSourceDirectory(pPath) : null;

        return new MemoryOverviewResponse(
            Status: "ok",
            Settings: ToSettingsDto(settings),
            SpaceId: principal.SpaceId ?? SpaceDescriptor.DefaultId,
            SpaceEnabled: spaceEnabled,
            ProjectKey: principal.ProjectKey,
            ProjectDisabled: projectDisabled,
            ActiveCount: active.Items.Count,
            PendingCount: pending.Items.Count,
            TrashCount: trash.Items.Count,
            SnapshotLines: projection.LineCount,
            SnapshotMaxLines: settings.IndexMaxLines,
            SnapshotBytes: projection.Utf8Bytes,
            SnapshotMaxBytes: settings.IndexMaxBytes,
            SnapshotTruncated: projection.Truncated,
            Proposals: proposals,
            RecentLog: [.. logEntries.OrderByDescending(static l => l.Timestamp).Take(30)],
            ClaudeImportAvailable: claudeDir is not null,
            Diagnostics: [.. active.Diagnostics.Select(static d => new MemoryDiagnosticDto(d.Code, d.Message, d.Path))]);
    }

    [NeoRpcMethod("list")]
    public async Task<MemoryListRpcResponse> ListAsync(MemoryListRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", [], []);

        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var scopeFilter = string.IsNullOrWhiteSpace(request.Scope) || string.Equals(request.Scope, "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : MemoryTaxonomy.ParseScope(request.Scope);
        var typeFilter = string.IsNullOrWhiteSpace(request.Type) || string.Equals(request.Type, "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : MemoryTaxonomy.ParseType(request.Type);
        var bucket = (request.Bucket ?? "active").Trim().ToLowerInvariant() switch
        {
            "pending" => MemoryBucket.Pending,
            "trash" => MemoryBucket.Trash,
            _ => MemoryBucket.Active,
        };

        if (!string.IsNullOrWhiteSpace(request.Query) && bucket == MemoryBucket.Active)
        {
            var hits = await _host.RuntimeService.SearchMemoriesAsync(principal, request.Query.Trim(), scopeFilter, typeFilter, limit: 50, cancellationToken).ConfigureAwait(false);
            var items = new List<MemoryRecordDto>(hits.Count);
            foreach (var hit in hits)
            {
                var full = await _host.RuntimeService.MemoryStore.ReadAsync(principal, hit.Id, hit.Scope, MemoryBucket.Active, cancellationToken).ConfigureAwait(false);
                if (full is not null) items.Add(ToRecordDto(full));
            }

            return new("ok", items, []);
        }

        var listed = await _host.RuntimeService.MemoryStore.ListAsync(principal, scopeFilter, typeFilter, bucket, cancellationToken).ConfigureAwait(false);
        return new("ok",
            [.. listed.Items.Select(ToRecordDto)],
            [.. listed.Diagnostics.Select(static d => new MemoryDiagnosticDto(d.Code, d.Message, d.Path))]);
    }

    [NeoRpcMethod("save")]
    public async Task<MemorySaveRpcResponse> SaveAsync(MemorySaveRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, "Host epoch changed.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", null, "Invalid memory scope.");
        if (MemoryTaxonomy.ParseType(request.Type) is not { } type) return new("invalid", null, "Invalid memory type.");

        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var result = await _host.RuntimeService.MemoryStore.SaveAsync(
            principal,
            new MemorySaveRequest(scope, null, type, request.Name ?? string.Empty, request.Description ?? string.Empty, request.Body ?? string.Empty, request.Id, request.ExpectedRevision),
            internalOrigin: MemoryOrigin.User,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded || result.Record is null)
        {
            return new(result.ErrorCode ?? "failed", null, result.ErrorMessage ?? "Could not save memory.");
        }

        if (scope == MemoryScope.Project && !string.IsNullOrWhiteSpace(principal.ProjectKey) && !string.IsNullOrWhiteSpace(project?.ProjectPath))
        {
            try { await _host.RuntimeService.MemoryStore.ProjectKeys.RecordIdentitiesAsync(principal.ProjectKey, project.ProjectPath, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return new("ok", ToRecordDto(result.Record), null);
    }

    [NeoRpcMethod("delete")]
    public async Task<MemoryActionResponse> DeleteAsync(MemoryIdActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "Host epoch changed.");
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var scope = MemoryTaxonomy.ParseScope(request.Scope);
        var (ok, err) = await _host.RuntimeService.MemoryStore.DeleteAsync(principal, request.Id ?? string.Empty, scope, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not delete memory.");
    }

    [NeoRpcMethod("restore")]
    public async Task<MemoryActionResponse> RestoreAsync(MemoryIdActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "Host epoch changed.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var (ok, err) = await _host.RuntimeService.MemoryStore.RestoreFromTrashAsync(principal, scope, null, request.Id ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not restore memory.");
    }

    [NeoRpcMethod("acceptPending")]
    public async Task<MemorySaveRpcResponse> AcceptPendingAsync(MemoryIdActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, "Host epoch changed.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", null, "Scope is required.");
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var res = await _host.RuntimeService.MemoryStore.AcceptPendingAsync(principal, scope, null, request.Id ?? string.Empty, edits: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        return res.Succeeded && res.Record is not null
            ? new("ok", ToRecordDto(res.Record), null)
            : new(res.ErrorCode ?? "failed", null, res.ErrorMessage ?? "Could not accept pending memory.");
    }

    [NeoRpcMethod("rejectPending")]
    public async Task<MemoryActionResponse> RejectPendingAsync(MemoryIdActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "Host epoch changed.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var (ok, err) = await _host.RuntimeService.MemoryStore.RejectPendingAsync(principal, scope, null, request.Id ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not reject pending memory.");
    }

    [NeoRpcMethod("previewPromotion")]
    public async Task<MemoryPromotePreviewResponse> PreviewPromotionAsync(MemoryPromoteRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, null, null, null, "Host epoch changed.");
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project?.ProjectPath is not { Length: > 0 } projectPath) return new("no_project", null, null, null, null, "Select a project first.");
        if (ParsePromotionTarget(request.Target) is not { } target) return new("invalid", null, null, null, null, "Invalid promotion target.");

        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, projectPath, cancellationToken).ConfigureAwait(false);
        var service = new MemoryPromotionService(_host.RuntimeService.MemoryStore);
        var preview = await service.PreviewAsync(principal, request.Id ?? string.Empty, MemoryTaxonomy.ParseScope(request.Scope), projectPath, target, request.RulePaths, cancellationToken).ConfigureAwait(false);
        return preview.Succeeded
            ? new("ok", preview.RelativeTargetPath, preview.SourceRevision, preview.TargetHashBefore, preview.UnifiedDiff, null)
            : new("failed", null, null, null, null, preview.ErrorMessage ?? "Could not prepare preview.");
    }

    [NeoRpcMethod("applyPromotion")]
    public async Task<MemoryPromoteApplyResponse> ApplyPromotionAsync(MemoryPromoteApplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, false, "Host epoch changed.");
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project?.ProjectPath is not { Length: > 0 } projectPath) return new("no_project", null, false, "Select a project first.");
        if (ParsePromotionTarget(request.Target) is not { } target) return new("invalid", null, false, "Invalid promotion target.");

        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, projectPath, cancellationToken).ConfigureAwait(false);
        var service = new MemoryPromotionService(_host.RuntimeService.MemoryStore);
        var result = await service.ApplyAsync(
            principal,
            request.Id ?? string.Empty,
            MemoryTaxonomy.ParseScope(request.Scope),
            projectPath,
            target,
            request.ExpectedSourceRevision ?? string.Empty,
            request.ExpectedTargetHashBefore ?? string.Empty,
            request.RulePaths,
            request.MoveLocalToTrash ?? true,
            cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? new("ok", result.RelativeTargetPath, result.LocalMemoryMovedToTrash, null)
            : new("failed", result.RelativeTargetPath, false, result.ErrorMessage ?? "Could not apply promotion.");
    }

    [NeoRpcMethod("consolidateNow")]
    public async Task<MemoryConsolidateResponse> ConsolidateNowAsync(MemoryConsolidateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", 0, "Host epoch changed.");
        if (_host.MemoryBackground is null) return new("unavailable", 0, "Memory background service is unavailable.");

        var scope = MemoryTaxonomy.ParseScope(request.Scope) ?? MemoryScope.Project;
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var result = await _host.MemoryBackground.ConsolidateScopeAsync(
            principal,
            scope,
            scope == MemoryScope.User ? null : (scope == MemoryScope.Space ? principal.SpaceId : principal.ProjectKey),
            principal.SpaceId,
            project?.Id,
            project?.ProjectPath,
            isManualTrigger: true,
            cancellationToken).ConfigureAwait(false);
        return new(result.Outcome, result.ProposalsCreated, result.Summary);
    }

    [NeoRpcMethod("acceptProposal")]
    public async Task<MemoryActionResponse> AcceptProposalAsync(MemoryProposalActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "Host epoch changed.");
        if (_host.MemoryBackground is null) return new("unavailable", "Memory hygiene service is unavailable.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");

        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var scopeId = scope == MemoryScope.User ? null : (scope == MemoryScope.Space ? principal.SpaceId : principal.ProjectKey);
        var (ok, err) = await _host.MemoryBackground.HygieneStore.AcceptProposalAsync(principal, scope, scopeId, request.ProposalId ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not accept proposal.");
    }

    [NeoRpcMethod("rejectProposal")]
    public async Task<MemoryActionResponse> RejectProposalAsync(MemoryProposalActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "Host epoch changed.");
        if (_host.MemoryBackground is null) return new("unavailable", "Memory hygiene service is unavailable.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");

        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var scopeId = scope == MemoryScope.User ? null : (scope == MemoryScope.Space ? principal.SpaceId : principal.ProjectKey);
        var (ok, err) = await _host.MemoryBackground.HygieneStore.RejectProposalAsync(principal, scope, scopeId, request.ProposalId ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not reject proposal.");
    }

    [NeoRpcMethod("previewClaudeImport")]
    public async Task<MemoryClaudeImportResponse> PreviewClaudeImportAsync(MemoryClaudeImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", false, null, 0, 0, 0, 0, [], "Host epoch changed.");
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project?.ProjectPath is not { Length: > 0 } projectPath) return new("no_project", false, null, 0, 0, 0, 0, [], "Select a project first.");

        var sourceDir = ClaudeMemoryImporter.ResolveDefaultSourceDirectory(projectPath);
        if (sourceDir is null) return new("not_found", false, null, 0, 0, 0, 0, [], "No Claude Code memory folder found for this project.");

        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, projectPath, cancellationToken).ConfigureAwait(false);
        var preview = await ClaudeMemoryImporter.PreviewAsync(_host.RuntimeService.MemoryStore, principal, sourceDir, _host.RuntimeService.ReadKnownSecrets, cancellationToken).ConfigureAwait(false);
        return new("ok", preview.Found, preview.SourceDirectory, preview.CandidateCount, preview.NewCount, preview.DuplicateCount, preview.RejectedCount, preview.RejectedReasons, null);
    }

    [NeoRpcMethod("applyClaudeImport")]
    public async Task<MemoryClaudeImportResponse> ApplyClaudeImportAsync(MemoryClaudeImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", false, null, 0, 0, 0, 0, [], "Host epoch changed.");
        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project?.ProjectPath is not { Length: > 0 } projectPath) return new("no_project", false, null, 0, 0, 0, 0, [], "Select a project first.");

        var sourceDir = ClaudeMemoryImporter.ResolveDefaultSourceDirectory(projectPath);
        if (sourceDir is null) return new("not_found", false, null, 0, 0, 0, 0, [], "No Claude Code memory folder found for this project.");

        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, projectPath, cancellationToken).ConfigureAwait(false);
        var result = await ClaudeMemoryImporter.ImportAsync(_host.RuntimeService.MemoryStore, principal, sourceDir, _host.RuntimeService.ReadKnownSecrets, cancellationToken).ConfigureAwait(false);
        return new(result.Succeeded ? "ok" : "failed", true, result.SourceDirectory, result.ImportedCount + result.SkippedDuplicateCount + result.RejectedCount,
            result.ImportedCount, result.SkippedDuplicateCount, result.RejectedCount, result.RejectedReasons, result.ErrorMessage);
    }

    [NeoRpcMethod("saveSettings")]
    public MemorySaveSettingsResponse SaveSettings(MemorySaveSettingsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, "Host epoch changed.");
        if (request.Settings is not { } dto) return new("invalid", null, "Settings payload is required.");

        var settings = new MemorySettings(
            Enabled: dto.Enabled,
            DefaultSessionMode: MemoryModes.Parse(dto.DefaultSessionMode) ?? MemoryMode.ReadWrite,
            IndexMaxLines: Math.Clamp(dto.IndexMaxLines, 10, 200),
            IndexMaxBytes: Math.Clamp(dto.IndexMaxBytes, 1024, 32768),
            AutoRecall: dto.AutoRecall,
            AutoRecallMaxItems: Math.Clamp(dto.AutoRecallMaxItems, 1, 10),
            AutoExtract: dto.AutoExtract,
            ExtractIdleMinutes: Math.Clamp(dto.ExtractIdleMinutes, 1, 1440),
            ExtractMinTurns: Math.Clamp(dto.ExtractMinTurns, 1, 20),
            AutoConsolidate: dto.AutoConsolidate,
            ConsolidateMinHours: Math.Clamp(dto.ConsolidateMinHours, 1, 720),
            ConsolidateMinSessions: Math.Clamp(dto.ConsolidateMinSessions, 1, 100),
            IgnoreExternalContext: dto.IgnoreExternalContext,
            TrustedMcpServers: new HashSet<string>(
                dto.TrustedMcpServers?.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()) ?? [],
                StringComparer.OrdinalIgnoreCase),
            AllowCrossProviderBackground: dto.AllowCrossProviderBackground,
            MaxBackgroundRunsPerDay: Math.Clamp(dto.MaxBackgroundRunsPerDay, 1, 200));

        _configStore.SaveGlobalMemorySettings(settings);
        return new("ok", ToSettingsDto(settings), null);
    }

    [NeoRpcMethod("getSessionMode")]
    public async Task<MemorySessionModeResponse> GetSessionModeAsync(MemorySessionModeGetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "off", "off", false, false, "Host epoch changed.");
        if (string.IsNullOrWhiteSpace(request.SessionId)) return new("invalid", "off", "off", false, false, "SessionId is required.");

        var session = await _host.RuntimeService.TryGetResumableSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        if (session is null) return new("not_found", "off", "off", false, false, "Session was not found.");

        var principal = await _host.RuntimeService.ResolveSessionMemoryPrincipalAsync(session, null, cancellationToken).ConfigureAwait(false);
        return new("ok", MemoryModes.Format(principal.Mode), MemoryModes.Format(principal.EffectiveMode), principal.IsConfidential, principal.IsTainted, null);
    }

    [NeoRpcMethod("setSessionMode")]
    public async Task<MemorySessionModeResponse> SetSessionModeAsync(MemorySessionModeSetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "off", "off", false, false, "Host epoch changed.");
        if (string.IsNullOrWhiteSpace(request.SessionId)) return new("invalid", "off", "off", false, false, "SessionId is required.");
        if (MemoryModes.Parse(request.Mode) is not { } parsedMode) return new("invalid", "off", "off", false, false, "Invalid memory mode.");

        try
        {
            await _host.RuntimeService.SetSessionMemoryModeAsync(request.SessionId, parsedMode, cancellationToken).ConfigureAwait(false);
            var session = await _host.RuntimeService.TryGetResumableSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            if (session is null) return new("not_found", "off", "off", false, false, "Session was not found.");
            var principal = await _host.RuntimeService.ResolveSessionMemoryPrincipalAsync(session, null, cancellationToken).ConfigureAwait(false);
            return new("ok", MemoryModes.Format(principal.Mode), MemoryModes.Format(principal.EffectiveMode), principal.IsConfidential, principal.IsTainted, null);
        }
        catch (KeyNotFoundException ex)
        {
            return new("not_found", "off", "off", false, false, ex.Message);
        }
    }

    [NeoRpcMethod("forgetSession")]
    public async Task<MemoryForgetSessionResponse> ForgetSessionAsync(MemoryForgetSessionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", 0, "Host epoch changed.");
        if (string.IsNullOrWhiteSpace(request.SessionId)) return new("invalid", 0, "SessionId is required.");

        var project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(request.SpaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var removed = await _host.RuntimeService.MemoryStore.ForgetBySessionAsync(principal, request.SessionId, permanent: request.Permanent == true, cancellationToken).ConfigureAwait(false);
        return new("ok", removed, null);
    }

    private bool ValidEpoch(string? expected) => string.Equals(expected, _epoch, StringComparison.Ordinal);

    private async Task<ProjectDescriptor?> ResolveProjectAsync(string? projectId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return null;
        return await _host.ProjectCatalog.GetByIdAsync(projectId, cancellationToken).ConfigureAwait(false);
    }

    private static MemoryPromotionTarget? ParsePromotionTarget(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "agents" or "agents.md" => MemoryPromotionTarget.AgentsMd,
        "claude" or "claude.md" => MemoryPromotionTarget.ClaudeMd,
        "alta-rule" or "alta_rule" => MemoryPromotionTarget.AltaRule,
        "claude-rule" or "claude_rule" => MemoryPromotionTarget.ClaudeRule,
        _ => null,
    };

    private static MemorySettingsDto ToSettingsDto(MemorySettings s) => new(
        s.Enabled,
        MemoryModes.Format(s.DefaultSessionMode),
        s.IndexMaxLines,
        s.IndexMaxBytes,
        s.AutoRecall,
        s.AutoRecallMaxItems,
        s.AutoExtract,
        s.ExtractIdleMinutes,
        s.ExtractMinTurns,
        s.AutoConsolidate,
        s.ConsolidateMinHours,
        s.ConsolidateMinSessions,
        s.IgnoreExternalContext,
        [.. s.TrustedMcpServers],
        s.AllowCrossProviderBackground,
        s.MaxBackgroundRunsPerDay);

    private static MemoryRecordDto ToRecordDto(MemoryRecord r) => new(
        r.Id,
        MemoryTaxonomy.FormatScope(r.Scope),
        r.ScopeKey,
        r.Bucket.ToString().ToLowerInvariant(),
        MemoryTaxonomy.FormatType(r.Type),
        MemoryTaxonomy.FormatOrigin(r.Origin),
        r.Name,
        r.Description,
        r.Body,
        r.Created.ToString("O", CultureInfo.InvariantCulture),
        r.Modified.ToString("O", CultureInfo.InvariantCulture),
        r.Revision,
        [.. r.SourceSessions],
        r.PromotedTo);

    private static MemoryHygieneProposalDto ToProposalDto(MemoryHygieneProposal p) => new(
        p.Id,
        MemoryTaxonomy.FormatScope(p.Scope),
        MemoryHygieneStore.FormatProposalKind(p.Kind),
        [.. p.TargetIds],
        p.ProposedName,
        p.ProposedDescription,
        p.ProposedBody,
        p.ProposedType is { } t ? MemoryTaxonomy.FormatType(t) : null,
        p.Rationale,
        p.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        p.Status);

    private static MemoryHygieneLogDto ToLogDto(MemoryHygieneLogEntry e) => new(
        e.Timestamp.ToString("O", CultureInfo.InvariantCulture),
        e.Kind,
        e.ScopeKey,
        e.Outcome,
        e.Summary,
        e.SessionId,
        e.MemoriesAdded,
        e.ProposalsCreated);
}

internal sealed record MemoryOverviewRequest(string ExpectedEpoch, string? SpaceId = null, string? ProjectId = null);

internal sealed record MemoryOverviewResponse(
    string Status,
    MemorySettingsDto? Settings,
    string SpaceId,
    bool SpaceEnabled,
    string? ProjectKey,
    bool ProjectDisabled,
    int ActiveCount,
    int PendingCount,
    int TrashCount,
    int SnapshotLines,
    int SnapshotMaxLines,
    int SnapshotBytes,
    int SnapshotMaxBytes,
    bool SnapshotTruncated,
    IReadOnlyList<MemoryHygieneProposalDto> Proposals,
    IReadOnlyList<MemoryHygieneLogDto> RecentLog,
    bool ClaudeImportAvailable,
    IReadOnlyList<MemoryDiagnosticDto> Diagnostics)
{
    public static MemoryOverviewResponse Error(string status) => new(status, null, "personal", true, null, false, 0, 0, 0, 0, 60, 0, 6144, false, [], [], false, []);
}

internal sealed record MemorySettingsDto(
    bool Enabled,
    string DefaultSessionMode,
    int IndexMaxLines,
    int IndexMaxBytes,
    bool AutoRecall,
    int AutoRecallMaxItems,
    bool AutoExtract,
    int ExtractIdleMinutes,
    int ExtractMinTurns,
    bool AutoConsolidate,
    int ConsolidateMinHours,
    int ConsolidateMinSessions,
    bool IgnoreExternalContext,
    IReadOnlyList<string> TrustedMcpServers,
    bool AllowCrossProviderBackground,
    int MaxBackgroundRunsPerDay);

internal sealed record MemoryRecordDto(
    string Id,
    string Scope,
    string ScopeKey,
    string Bucket,
    string Type,
    string Origin,
    string Name,
    string Description,
    string Body,
    string Created,
    string Modified,
    string Revision,
    IReadOnlyList<string> SourceSessions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PromotedTo = null);

internal sealed record MemoryDiagnosticDto(string Code, string Message, string? Path);

internal sealed record MemoryHygieneProposalDto(
    string Id,
    string Scope,
    string Kind,
    IReadOnlyList<string> TargetIds,
    string? ProposedName,
    string? ProposedDescription,
    string? ProposedBody,
    string? ProposedType,
    string Rationale,
    string CreatedAt,
    string Status);

internal sealed record MemoryHygieneLogDto(
    string Timestamp,
    string Kind,
    string ScopeKey,
    string Outcome,
    string Summary,
    string? SessionId,
    int MemoriesAdded,
    int ProposalsCreated);

internal sealed record MemoryListRpcRequest(string ExpectedEpoch, string? SpaceId = null, string? ProjectId = null, string? Scope = null, string? Type = null, string? Bucket = null, string? Query = null);
internal sealed record MemoryListRpcResponse(string Status, IReadOnlyList<MemoryRecordDto> Items, IReadOnlyList<MemoryDiagnosticDto> Diagnostics);

internal sealed record MemorySaveRpcRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string Scope, string Type, string Name, string Description, string Body, string? Id = null, string? ExpectedRevision = null);
internal sealed record MemorySaveRpcResponse(string Status, MemoryRecordDto? Record, string? ErrorMessage);

internal sealed record MemoryIdActionRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string? Scope, string Id);
internal sealed record MemoryActionResponse(string Status, string? ErrorMessage);

internal sealed record MemoryPromoteRpcRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string? Scope, string Id, string Target, string? RulePaths = null);
internal sealed record MemoryPromotePreviewResponse(string Status, string? RelativeTargetPath, string? SourceRevision, string? TargetHashBefore, string? UnifiedDiff, string? ErrorMessage);

internal sealed record MemoryPromoteApplyRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string? Scope, string Id, string Target, string ExpectedSourceRevision, string ExpectedTargetHashBefore, string? RulePaths = null, bool? MoveLocalToTrash = null);
internal sealed record MemoryPromoteApplyResponse(string Status, string? RelativeTargetPath, bool LocalMemoryMovedToTrash, string? ErrorMessage);

internal sealed record MemoryConsolidateRequest(string ExpectedEpoch, string? SpaceId = null, string? ProjectId = null, string? Scope = null);
internal sealed record MemoryConsolidateResponse(string Status, int ProposalsCreated, string Summary);

internal sealed record MemoryProposalActionRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string Scope, string ProposalId);

internal sealed record MemoryClaudeImportRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId);
internal sealed record MemoryClaudeImportResponse(string Status, bool Found, string? SourceDirectory, int CandidateCount, int ImportedOrNewCount, int DuplicateCount, int RejectedCount, IReadOnlyList<string> RejectedReasons, string? ErrorMessage);

internal sealed record MemorySaveSettingsRequest(string ExpectedEpoch, MemorySettingsDto Settings);
internal sealed record MemorySaveSettingsResponse(string Status, MemorySettingsDto? Settings, string? ErrorMessage);

internal sealed record MemorySessionModeGetRequest(string ExpectedEpoch, string SessionId);
internal sealed record MemorySessionModeSetRequest(string ExpectedEpoch, string SessionId, string Mode);
internal sealed record MemorySessionModeResponse(string Status, string RequestedMode, string EffectiveMode, bool IsConfidential, bool IsTainted, string? ErrorMessage);

internal sealed record MemoryForgetSessionRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string SessionId, bool? Permanent = null);
internal sealed record MemoryForgetSessionResponse(string Status, int RemovedCount, string? ErrorMessage);
