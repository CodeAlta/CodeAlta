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

/// <summary>An actively running session holding Desktop UI automation tools that currently blocks person-only memory actions.</summary>
internal sealed record MemoryUiAutomationBlocker(string SessionId, string? Title);

/// <summary>Attempts to release Desktop UI tools from active sessions; returns <see langword="false"/> if a UI tool call is currently in flight.</summary>
internal delegate bool TryReleaseUiAutomationHandler(out int releasedCount);

/// <summary>
/// Desktop RPC service for CodeAlta's cross-provider glass-box memory system: browsing, editing, pending review,
/// reversible trash restore, hygiene consolidation proposals, Claude Code import, promotion preview/apply,
/// settings, and per-session memory mode.
/// </summary>
[NeoRpcService("memory", Version = 1)]
internal sealed class MemoryService
{
    private const string UiAutomationBlockedMessage = "Person-only memory actions are blocked while an agent is driving this window.";

    private readonly CodeAltaHost _host;
    private readonly CodeAltaConfigStore _configStore;
    private readonly string _epoch;
    private readonly Func<IReadOnlyList<MemoryUiAutomationBlocker>>? _getUiAutomationBlockers;
    private readonly TryReleaseUiAutomationHandler? _tryReleaseUiAutomation;

    internal MemoryService(
        CodeAltaHost host,
        string epoch,
        Func<IReadOnlyList<MemoryUiAutomationBlocker>>? getUiAutomationBlockers = null,
        TryReleaseUiAutomationHandler? tryReleaseUiAutomation = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _configStore = new CodeAltaConfigStore(host.CatalogOptions);
        _epoch = epoch ?? throw new ArgumentNullException(nameof(epoch));
        _getUiAutomationBlockers = getUiAutomationBlockers;
        _tryReleaseUiAutomation = tryReleaseUiAutomation;
    }

    private bool TryGetUiAutomationBlockedMessage(out string message)
    {
        var blockers = _getUiAutomationBlockers?.Invoke();
        if (blockers is null || blockers.Count == 0)
        {
            message = string.Empty;
            return false;
        }

        message = FormatUiAutomationBlockedMessage(blockers);
        return true;
    }

    internal static string FormatUiAutomationBlockedMessage(IReadOnlyList<MemoryUiAutomationBlocker> blockers)
    {
        var names = blockers
            .Select(static blocker =>
            {
                if (!string.IsNullOrWhiteSpace(blocker.Title)) return $"\"{blocker.Title.Trim()}\"";
                if (!string.IsNullOrWhiteSpace(blocker.SessionId)) return blocker.SessionId.Trim();
                return null;
            })
            .Where(static name => name is not null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return names.Length switch
        {
            0 => UiAutomationBlockedMessage,
            1 => $"Session {names[0]} is driving this window with UI tools.",
            _ => $"Sessions {string.Join(", ", names)} are driving this window with UI tools.",
        };
    }

    [NeoRpcMethod("releaseUiAutomation")]
    public MemoryReleaseUiAutomationResponse ReleaseUiAutomation(MemoryReleaseUiAutomationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", 0, "Host epoch changed.");
        if (_tryReleaseUiAutomation is null) return new("unavailable", 0, "UI automation controls are unavailable.");
        if (!_tryReleaseUiAutomation(out var released))
        {
            var message = TryGetUiAutomationBlockedMessage(out var blocked) ? blocked : UiAutomationBlockedMessage;
            return new("ui_automation_active", 0, message);
        }

        return new("ok", released, null);
    }

    [NeoRpcMethod("overview")]
    public async Task<MemoryOverviewResponse> OverviewAsync(MemoryOverviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemoryOverviewResponse.Error("stale_epoch");

        var (okTarget, targetStatus, _, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return MemoryOverviewResponse.Error(targetStatus);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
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

        var (okTarget, targetStatus, _, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, [], []);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        MemoryScope? scopeFilter = null;
        if (!string.IsNullOrWhiteSpace(request.Scope) && !string.Equals(request.Scope, "all", StringComparison.OrdinalIgnoreCase))
        {
            if (MemoryTaxonomy.ParseScope(request.Scope) is not { } parsedScope) return new("invalid_scope", [], []);
            scopeFilter = parsedScope;
        }

        MemoryType? typeFilter = null;
        if (!string.IsNullOrWhiteSpace(request.Type) && !string.Equals(request.Type, "all", StringComparison.OrdinalIgnoreCase))
        {
            if (MemoryTaxonomy.ParseType(request.Type) is not { } parsedType) return new("invalid_type", [], []);
            typeFilter = parsedType;
        }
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
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", null, uiBlocked);
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", null, "Invalid memory scope.");
        if (MemoryTaxonomy.ParseType(request.Type) is not { } type) return new("invalid", null, "Invalid memory type.");

        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, null, targetErr);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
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
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", uiBlocked);
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, targetErr);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var (ok, err) = await _host.RuntimeService.MemoryStore.DeleteAsync(principal, request.Id ?? string.Empty, scope, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not delete memory.");
    }

    [NeoRpcMethod("restore")]
    public async Task<MemoryActionResponse> RestoreAsync(MemoryIdActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", uiBlocked);
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, targetErr);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var (ok, err) = await _host.RuntimeService.MemoryStore.RestoreFromTrashAsync(principal, scope, null, request.Id ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not restore memory.");
    }

    [NeoRpcMethod("acceptPending")]
    public async Task<MemorySaveRpcResponse> AcceptPendingAsync(MemoryIdActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", null, uiBlocked);
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", null, "Scope is required.");
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, null, targetErr);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var res = await _host.RuntimeService.MemoryStore.AcceptPendingAsync(
            principal, scope, null, request.Id ?? string.Empty,
            edits: null, expectedRevision: request.ExpectedRevision, cancellationToken: cancellationToken).ConfigureAwait(false);
        return res.Succeeded && res.Record is not null
            ? new("ok", ToRecordDto(res.Record), null)
            : new(res.ErrorCode ?? "failed", null, res.ErrorMessage ?? "Could not accept pending memory.");
    }

    [NeoRpcMethod("rejectPending")]
    public async Task<MemoryActionResponse> RejectPendingAsync(MemoryIdActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", uiBlocked);
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, targetErr);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var (ok, err) = await _host.RuntimeService.MemoryStore.RejectPendingAsync(principal, scope, null, request.Id ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not reject pending memory.");
    }

    [NeoRpcMethod("acceptPendingBatch")]
    public async Task<MemoryBatchActionResponse> AcceptPendingBatchAsync(MemoryBatchItemsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemoryBatchActionResponse.Error("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return MemoryBatchActionResponse.Error("ui_automation_active", uiBlocked);
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return MemoryBatchActionResponse.Error(targetStatus, targetErr ?? "Invalid target.");
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var parsed = ParseBatchTargetsWithRevisions(request.Items, out var invalidErrors);
        var res = await _host.RuntimeService.MemoryStore.AcceptPendingBatchAsync(principal, parsed, routineOnly: request.RoutineOnly == true, cancellationToken).ConfigureAwait(false);
        return ToBatchResponse(res, invalidErrors);
    }

    [NeoRpcMethod("rejectPendingBatch")]
    public async Task<MemoryBatchActionResponse> RejectPendingBatchAsync(MemoryBatchItemsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemoryBatchActionResponse.Error("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return MemoryBatchActionResponse.Error("ui_automation_active", uiBlocked);
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return MemoryBatchActionResponse.Error(targetStatus, targetErr ?? "Invalid target.");
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var parsed = ParseBatchTargets(request.Items, out var invalidErrors);
        var res = await _host.RuntimeService.MemoryStore.RejectPendingBatchAsync(principal, parsed, cancellationToken).ConfigureAwait(false);
        return ToBatchResponse(res, invalidErrors);
    }

    [NeoRpcMethod("deleteBatch")]
    public async Task<MemoryBatchActionResponse> DeleteBatchAsync(MemoryBatchItemsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemoryBatchActionResponse.Error("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return MemoryBatchActionResponse.Error("ui_automation_active", uiBlocked);
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return MemoryBatchActionResponse.Error(targetStatus, targetErr ?? "Invalid target.");
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var parsed = ParseBatchTargets(request.Items, out var invalidErrors);
        var res = await _host.RuntimeService.MemoryStore.DeleteBatchAsync(principal, [.. parsed.Select(static x => (x.Scope, x.Id))], cancellationToken).ConfigureAwait(false);
        return ToBatchResponse(res, invalidErrors);
    }

    [NeoRpcMethod("restoreBatch")]
    public async Task<MemoryBatchActionResponse> RestoreBatchAsync(MemoryBatchItemsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemoryBatchActionResponse.Error("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return MemoryBatchActionResponse.Error("ui_automation_active", uiBlocked);
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return MemoryBatchActionResponse.Error(targetStatus, targetErr ?? "Invalid target.");
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var parsed = ParseBatchTargets(request.Items, out var invalidErrors);
        var res = await _host.RuntimeService.MemoryStore.RestoreFromTrashBatchAsync(principal, parsed, cancellationToken).ConfigureAwait(false);
        return ToBatchResponse(res, invalidErrors);
    }

    [NeoRpcMethod("previewPromotion")]
    public async Task<MemoryPromotePreviewResponse> PreviewPromotionAsync(MemoryPromoteRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, null, null, null, false, "Host epoch changed.");
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, null, null, null, null, false, targetErr);
        if (project?.ProjectPath is not { Length: > 0 } projectPath) return new("no_project", null, null, null, null, false, "Select a project first.");
        if (ParsePromotionTarget(request.Target) is not { } target) return new("invalid", null, null, null, null, false, "Invalid promotion target.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", null, null, null, null, false, "Scope is required.");

        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, projectPath, cancellationToken).ConfigureAwait(false);
        var service = new MemoryPromotionService(_host.RuntimeService.MemoryStore);
        var preview = await service.PreviewAsync(principal, request.Id ?? string.Empty, scope, projectPath, target, request.RulePaths, cancellationToken).ConfigureAwait(false);
        return preview.Succeeded
            ? new("ok", preview.RelativeTargetPath, preview.SourceRevision, preview.TargetHashBefore, preview.UnifiedDiff, preview.TargetExists, null)
            : new("failed", null, null, null, null, false, preview.ErrorMessage ?? "Could not prepare preview.");
    }

    [NeoRpcMethod("applyPromotion")]
    public async Task<MemoryPromoteApplyResponse> ApplyPromotionAsync(MemoryPromoteApplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, false, "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", null, false, uiBlocked);
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, null, false, targetErr);
        if (project?.ProjectPath is not { Length: > 0 } projectPath) return new("no_project", null, false, "Select a project first.");
        if (ParsePromotionTarget(request.Target) is not { } target) return new("invalid", null, false, "Invalid promotion target.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", null, false, "Scope is required.");

        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, projectPath, cancellationToken).ConfigureAwait(false);
        var service = new MemoryPromotionService(_host.RuntimeService.MemoryStore);
        var result = await service.ApplyAsync(
            principal,
            request.Id ?? string.Empty,
            scope,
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
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", 0, uiBlocked);
        if (_host.MemoryBackground is null) return new("unavailable", 0, "Memory background service is unavailable.");

        var scope = MemoryTaxonomy.ParseScope(request.Scope) ?? MemoryScope.Project;
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, 0, targetErr ?? "Invalid target.");
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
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
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", uiBlocked);
        if (_host.MemoryBackground is null) return new("unavailable", "Memory hygiene service is unavailable.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");

        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, targetErr);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var scopeId = scope == MemoryScope.User ? null : (scope == MemoryScope.Space ? principal.SpaceId : principal.ProjectKey);
        var (ok, err) = await _host.MemoryBackground.HygieneStore.AcceptProposalAsync(principal, scope, scopeId, request.ProposalId ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not accept proposal.");
    }

    [NeoRpcMethod("rejectProposal")]
    public async Task<MemoryActionResponse> RejectProposalAsync(MemoryProposalActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", uiBlocked);
        if (_host.MemoryBackground is null) return new("unavailable", "Memory hygiene service is unavailable.");
        if (MemoryTaxonomy.ParseScope(request.Scope) is not { } scope) return new("invalid", "Scope is required.");

        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, targetErr);
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var scopeId = scope == MemoryScope.User ? null : (scope == MemoryScope.Space ? principal.SpaceId : principal.ProjectKey);
        var (ok, err) = await _host.MemoryBackground.HygieneStore.RejectProposalAsync(principal, scope, scopeId, request.ProposalId ?? string.Empty, cancellationToken).ConfigureAwait(false);
        return ok ? new("ok", null) : new("failed", err ?? "Could not reject proposal.");
    }

    [NeoRpcMethod("acceptProposalsBatch")]
    public async Task<MemoryBatchActionResponse> AcceptProposalsBatchAsync(MemoryBatchItemsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemoryBatchActionResponse.Error("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return MemoryBatchActionResponse.Error("ui_automation_active", uiBlocked);
        if (_host.MemoryBackground is null) return MemoryBatchActionResponse.Error("unavailable", "Memory hygiene service is unavailable.");
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return MemoryBatchActionResponse.Error(targetStatus, targetErr ?? "Invalid target.");
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var parsed = ParseBatchTargets(request.Items, out var invalidErrors, principal);
        var res = await _host.MemoryBackground.HygieneStore.AcceptProposalsBatchAsync(principal, parsed, routineOnly: request.RoutineOnly == true, cancellationToken).ConfigureAwait(false);
        return ToBatchResponse(res, invalidErrors);
    }

    [NeoRpcMethod("rejectProposalsBatch")]
    public async Task<MemoryBatchActionResponse> RejectProposalsBatchAsync(MemoryBatchItemsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemoryBatchActionResponse.Error("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return MemoryBatchActionResponse.Error("ui_automation_active", uiBlocked);
        if (_host.MemoryBackground is null) return MemoryBatchActionResponse.Error("unavailable", "Memory hygiene service is unavailable.");
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return MemoryBatchActionResponse.Error(targetStatus, targetErr ?? "Invalid target.");
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, project?.ProjectPath, cancellationToken).ConfigureAwait(false);
        var parsed = ParseBatchTargets(request.Items, out var invalidErrors, principal);
        var res = await _host.MemoryBackground.HygieneStore.RejectProposalsBatchAsync(principal, parsed, cancellationToken).ConfigureAwait(false);
        return ToBatchResponse(res, invalidErrors);
    }

    [NeoRpcMethod("previewClaudeImport")]
    public async Task<MemoryClaudeImportResponse> PreviewClaudeImportAsync(MemoryClaudeImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", false, null, 0, 0, 0, 0, [], "Host epoch changed.");
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, false, null, 0, 0, 0, 0, [], targetErr);
        if (project?.ProjectPath is not { Length: > 0 } projectPath) return new("no_project", false, null, 0, 0, 0, 0, [], "Select a project first.");

        var sourceDir = ClaudeMemoryImporter.ResolveDefaultSourceDirectory(projectPath);
        if (sourceDir is null) return new("not_found", false, null, 0, 0, 0, 0, [], "No Claude Code memory folder found for this project.");

        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, projectPath, cancellationToken).ConfigureAwait(false);
        var preview = await ClaudeMemoryImporter.PreviewAsync(_host.RuntimeService.MemoryStore, principal, sourceDir, _host.RuntimeService.ReadKnownSecrets, cancellationToken).ConfigureAwait(false);
        return new("ok", preview.Found, preview.SourceDirectory, preview.CandidateCount, preview.NewCount, preview.DuplicateCount, preview.RejectedCount, preview.RejectedReasons, null);
    }

    [NeoRpcMethod("applyClaudeImport")]
    public async Task<MemoryClaudeImportResponse> ApplyClaudeImportAsync(MemoryClaudeImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", false, null, 0, 0, 0, 0, [], "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", false, null, 0, 0, 0, 0, [], uiBlocked);
        var (okTarget, targetStatus, targetErr, project, spaceId) = await TryResolveTargetAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!okTarget) return new(targetStatus, false, null, 0, 0, 0, 0, [], targetErr);
        if (project?.ProjectPath is not { Length: > 0 } projectPath) return new("no_project", false, null, 0, 0, 0, 0, [], "Select a project first.");

        var sourceDir = ClaudeMemoryImporter.ResolveDefaultSourceDirectory(projectPath);
        if (sourceDir is null) return new("not_found", false, null, 0, 0, 0, 0, [], "No Claude Code memory folder found for this project.");

        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(spaceId, projectPath, cancellationToken).ConfigureAwait(false);
        var result = await ClaudeMemoryImporter.ImportAsync(_host.RuntimeService.MemoryStore, principal, sourceDir, _host.RuntimeService.ReadKnownSecrets, cancellationToken).ConfigureAwait(false);
        return new(result.Succeeded ? "ok" : "failed", true, result.SourceDirectory, result.ImportedCount + result.SkippedDuplicateCount + result.RejectedCount,
            result.ImportedCount, result.SkippedDuplicateCount, result.RejectedCount, result.RejectedReasons, result.ErrorMessage);
    }

    [NeoRpcMethod("saveSettings")]
    public MemorySaveSettingsResponse SaveSettings(MemorySaveSettingsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", null, "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", null, uiBlocked);
        if (request.Settings is not { } dto) return new("invalid", null, "Settings payload is required.");

        // Use exact MemorySettings catalog bounds (including MaxBackgroundRunsPerDay >= 0) under the global config lock.
        MemorySettings saved = MemorySettings.Default;
        _configStore.UpdateGlobal(() =>
        {
            saved = new MemorySettings(
                Enabled: dto.Enabled,
                DefaultSessionMode: MemoryModes.Parse(dto.DefaultSessionMode) ?? MemoryMode.ReadWrite,
                IndexMaxLines: Math.Clamp(dto.IndexMaxLines, 10, 400),
                IndexMaxBytes: Math.Clamp(dto.IndexMaxBytes, 1024, 32768),
                AutoRecall: dto.AutoRecall,
                AutoRecallMaxItems: Math.Clamp(dto.AutoRecallMaxItems, 1, 10),
                AutoExtract: dto.AutoExtract,
                ExtractIdleMinutes: Math.Clamp(dto.ExtractIdleMinutes, 1, 1440),
                ExtractMinTurns: Math.Clamp(dto.ExtractMinTurns, 1, 50),
                AutoConsolidate: dto.AutoConsolidate,
                ConsolidateMinHours: Math.Clamp(dto.ConsolidateMinHours, 1, 720),
                ConsolidateMinSessions: Math.Clamp(dto.ConsolidateMinSessions, 1, 100),
                IgnoreExternalContext: dto.IgnoreExternalContext,
                TrustedMcpServers: new HashSet<string>(
                    dto.TrustedMcpServers?.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()) ?? [],
                    StringComparer.OrdinalIgnoreCase),
                AllowCrossProviderBackground: dto.AllowCrossProviderBackground,
                MaxBackgroundRunsPerDay: Math.Clamp(dto.MaxBackgroundRunsPerDay, 0, 200));
            _configStore.SaveGlobalMemorySettings(saved);
        });

        return new("ok", ToSettingsDto(saved), null);
    }

    [NeoRpcMethod("getDraftMode")]
    public async Task<MemorySessionModeResponse> GetDraftModeAsync(MemoryDraftModeGetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemorySessionModeResponse.Error("stale_epoch", "Host epoch changed.");

        MemoryMode? requestedMode = null;
        if (!string.IsNullOrWhiteSpace(request.Mode))
        {
            requestedMode = MemoryModes.Parse(request.Mode);
            if (requestedMode is null) return MemorySessionModeResponse.Error("invalid", "Invalid memory mode.");
        }

        ProjectDescriptor? project = null;
        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            var resolved = await SettingsProjectScope.ResolveAsync(_host.ProjectCatalog, request.ProjectId, allowArchived: false, cancellationToken).ConfigureAwait(false);
            if (resolved.Status != "ok")
            {
                return MemorySessionModeResponse.Error("invalid_project", "The selected project is unavailable or archived.");
            }

            project = resolved.Project;
        }

        // Preserve null spaceId so ResolveSpaceAsync(null, project) selects the project's sole space, matching actual session creation.
        string? spaceId = null;
        if (!string.IsNullOrWhiteSpace(request.SpaceId))
        {
            var spaces = await new SpaceCatalog(_host.ProjectCatalog).LoadAsync(cancellationToken).ConfigureAwait(false);
            var matched = spaces.FirstOrDefault(s => string.Equals(s.Id, request.SpaceId.Trim(), StringComparison.Ordinal));
            if (matched is null)
            {
                return MemorySessionModeResponse.Error("invalid_space", $"Space '{request.SpaceId}' was not found.");
            }

            spaceId = matched.Id;
        }

        var principal = await _host.RuntimeService.ResolveDraftMemoryPrincipalAsync(
            spaceId,
            project,
            request.ProviderKey,
            request.ModelId,
            request.Sandbox,
            requestedMode,
            cancellationToken).ConfigureAwait(false);
        return ToSessionModeResponse(principal);
    }

    [NeoRpcMethod("getSessionMode")]
    public async Task<MemorySessionModeResponse> GetSessionModeAsync(MemorySessionModeGetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemorySessionModeResponse.Error("stale_epoch", "Host epoch changed.");
        if (string.IsNullOrWhiteSpace(request.SessionId)) return MemorySessionModeResponse.Error("invalid", "SessionId is required.");

        var session = await _host.RuntimeService.TryGetResumableSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        if (session is null) return MemorySessionModeResponse.Error("not_found", "Session was not found.");

        var principal = await _host.RuntimeService.ResolveSessionMemoryPrincipalAsync(session, null, cancellationToken).ConfigureAwait(false);
        return ToSessionModeResponse(principal);
    }

    [NeoRpcMethod("setSessionMode")]
    public async Task<MemorySessionModeResponse> SetSessionModeAsync(MemorySessionModeSetRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return MemorySessionModeResponse.Error("stale_epoch", "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return MemorySessionModeResponse.Error("ui_automation_active", uiBlocked);
        if (string.IsNullOrWhiteSpace(request.SessionId)) return MemorySessionModeResponse.Error("invalid", "SessionId is required.");
        if (MemoryModes.Parse(request.Mode) is not { } parsedMode) return MemorySessionModeResponse.Error("invalid", "Invalid memory mode.");

        try
        {
            await _host.RuntimeService.SetSessionMemoryModeAsync(request.SessionId, parsedMode, cancellationToken).ConfigureAwait(false);
            var session = await _host.RuntimeService.TryGetResumableSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            if (session is null) return MemorySessionModeResponse.Error("not_found", "Session was not found.");
            var principal = await _host.RuntimeService.ResolveSessionMemoryPrincipalAsync(session, null, cancellationToken).ConfigureAwait(false);
            return ToSessionModeResponse(principal);
        }
        catch (KeyNotFoundException ex)
        {
            return MemorySessionModeResponse.Error("not_found", ex.Message);
        }
    }

    [NeoRpcMethod("forgetSession")]
    public async Task<MemoryForgetSessionResponse> ForgetSessionAsync(MemoryForgetSessionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidEpoch(request.ExpectedEpoch)) return new("stale_epoch", 0, "Host epoch changed.");
        if (TryGetUiAutomationBlockedMessage(out var uiBlocked)) return new("ui_automation_active", 0, uiBlocked);
        if (string.IsNullOrWhiteSpace(request.SessionId)) return new("invalid", 0, "SessionId is required.");

        // Resolve the session's OWN scope server-side rather than trusting the window's active project/space.
        var session = await _host.RuntimeService.TryGetResumableSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        if (session is null) return new("not_found", 0, "Session was not found.");

        string? projectPath = null;
        if (!string.IsNullOrWhiteSpace(session.ProjectRef))
        {
            var proj = await _host.ProjectCatalog.GetByIdAsync(session.ProjectRef, cancellationToken).ConfigureAwait(false);
            projectPath = proj?.ProjectPath;
        }

        projectPath ??= session.WorkingDirectory;
        var principal = await _host.RuntimeService.ResolvePersonMemoryPrincipalAsync(session.SpaceId, projectPath, cancellationToken).ConfigureAwait(false);
        if (principal.EffectiveMode != MemoryMode.ReadWrite)
        {
            return new("disabled_or_readonly", 0, "Memory is disabled or read-only.");
        }

        var removed = await _host.RuntimeService.MemoryStore.ForgetBySessionAsync(principal, request.SessionId, permanent: request.Permanent == true, cancellationToken).ConfigureAwait(false);
        return new("ok", removed, null);
    }

    private bool ValidEpoch(string? expected) => string.Equals(expected, _epoch, StringComparison.Ordinal);

    private async Task<(bool Ok, string Status, string? Error, ProjectDescriptor? Project, string SpaceId)> TryResolveTargetAsync(
        string? requestedSpaceId,
        string? requestedProjectId,
        CancellationToken cancellationToken)
    {
        ProjectDescriptor? project = null;
        if (!string.IsNullOrWhiteSpace(requestedProjectId))
        {
            var resolved = await SettingsProjectScope.ResolveAsync(_host.ProjectCatalog, requestedProjectId, allowArchived: false, cancellationToken).ConfigureAwait(false);
            if (resolved.Status != "ok")
            {
                return (false, "invalid_project", "The selected project is unavailable or archived.", null, SpaceDescriptor.DefaultId);
            }

            project = resolved.Project;
        }

        var spaceId = SpaceDescriptor.DefaultId;
        if (!string.IsNullOrWhiteSpace(requestedSpaceId))
        {
            var spaces = await new SpaceCatalog(_host.ProjectCatalog).LoadAsync(cancellationToken).ConfigureAwait(false);
            var matched = spaces.FirstOrDefault(s => string.Equals(s.Id, requestedSpaceId.Trim(), StringComparison.Ordinal));
            if (matched is null)
            {
                return (false, "invalid_space", $"Space '{requestedSpaceId}' was not found.", null, SpaceDescriptor.DefaultId);
            }

            spaceId = matched.Id;
        }

        return (true, "ok", null, project, spaceId);
    }

    private static MemorySessionModeResponse ToSessionModeResponse(MemoryPrincipal principal)
    {
        var writesPendingOnly = principal.EffectiveMode == MemoryMode.ReadWrite &&
            (principal.IsSandboxed || (principal.IsTainted && principal.IgnoreExternalContext));
        return new(
            "ok",
            MemoryModes.Format(principal.Mode),
            MemoryModes.Format(principal.EffectiveMode),
            principal.IsConfidential,
            principal.IsTainted,
            principal.IsSandboxed,
            writesPendingOnly,
            principal.IsSandboxed,
            null);
    }

    private static List<(MemoryScope Scope, string? ScopeIdentifier, string Id, string? ExpectedRevision)> ParseBatchTargetsWithRevisions(
        IReadOnlyList<MemoryBatchItemTarget>? items,
        out List<MemoryBatchItemErrorDto> invalidErrors)
    {
        invalidErrors = [];
        var parsed = new List<(MemoryScope, string?, string, string?)>();
        if (items is null) return parsed;
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || MemoryTaxonomy.ParseScope(item.Scope) is not { } scope)
            {
                invalidErrors.Add(new(item?.Scope ?? string.Empty, item?.Id ?? string.Empty, "Invalid scope or id."));
                continue;
            }

            parsed.Add((scope, null, item.Id.Trim(), item.ExpectedRevision));
        }

        return parsed;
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

    private static List<(MemoryScope Scope, string? ScopeIdentifier, string Id)> ParseBatchTargets(
        IReadOnlyList<MemoryBatchItemTarget>? items,
        out List<MemoryBatchItemErrorDto> invalidErrors,
        MemoryPrincipal? principalForScopeId = null)
    {
        invalidErrors = [];
        var parsed = new List<(MemoryScope, string?, string)>();
        if (items is null) return parsed;
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || MemoryTaxonomy.ParseScope(item.Scope) is not { } scope)
            {
                invalidErrors.Add(new(item?.Scope ?? string.Empty, item?.Id ?? string.Empty, "Invalid scope or id."));
                continue;
            }

            string? scopeId = null;
            if (principalForScopeId is not null)
            {
                scopeId = scope == MemoryScope.User ? null : (scope == MemoryScope.Space ? principalForScopeId.SpaceId : principalForScopeId.ProjectKey);
            }

            parsed.Add((scope, scopeId, item.Id.Trim()));
        }

        return parsed;
    }

    private static MemoryBatchActionResponse ToBatchResponse(MemoryBatchActionResult res, List<MemoryBatchItemErrorDto> invalidErrors)
    {
        var allErrors = new List<MemoryBatchItemErrorDto>(invalidErrors.Count + res.Errors.Count);
        allErrors.AddRange(invalidErrors);
        allErrors.AddRange(res.Errors.Select(static e => new MemoryBatchItemErrorDto(e.Scope, e.Id, e.ErrorMessage)));
        var status = allErrors.Count == 0 ? "ok" : (res.SucceededCount > 0 ? "partial" : "failed");
        var firstErr = allErrors.FirstOrDefault()?.ErrorMessage;
        return new(status, res.SucceededCount, allErrors.Count, [.. res.SucceededIds], allErrors, firstErr);
    }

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
        r.PromotedTo,
        r.Bucket == MemoryBucket.Pending ? MemoryTaxonomy.FormatReviewTier(r.ReviewTier) : null,
        r.Bucket == MemoryBucket.Pending ? r.ReviewReason : null);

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
        p.Status,
        MemoryTaxonomy.FormatReviewTier(p.ReviewTier),
        p.ReviewReason);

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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PromotedTo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReviewTier = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReviewReason = null);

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
    string Status,
    string ReviewTier = "needs_review",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReviewReason = null);

internal sealed record MemoryBatchItemTarget(string Scope, string Id, string? ExpectedRevision = null);
internal sealed record MemoryBatchItemsRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, IReadOnlyList<MemoryBatchItemTarget> Items, bool? RoutineOnly = null);
internal sealed record MemoryBatchItemErrorDto(string Scope, string Id, string ErrorMessage);
internal sealed record MemoryBatchActionResponse(
    string Status,
    int SucceededCount,
    int FailedCount,
    IReadOnlyList<string> SucceededIds,
    IReadOnlyList<MemoryBatchItemErrorDto> Errors,
    string? ErrorMessage)
{
    public static MemoryBatchActionResponse Error(string status, string message) => new(status, 0, 0, [], [], message);
}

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

internal sealed record MemoryIdActionRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string? Scope, string Id, string? ExpectedRevision = null);
internal sealed record MemoryActionResponse(string Status, string? ErrorMessage);

internal sealed record MemoryPromoteRpcRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string? Scope, string Id, string Target, string? RulePaths = null);
internal sealed record MemoryPromotePreviewResponse(string Status, string? RelativeTargetPath, string? SourceRevision, string? TargetHashBefore, string? UnifiedDiff, bool TargetExists, string? ErrorMessage);

internal sealed record MemoryPromoteApplyRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string? Scope, string Id, string Target, string ExpectedSourceRevision, string ExpectedTargetHashBefore, string? RulePaths = null, bool? MoveLocalToTrash = null);
internal sealed record MemoryPromoteApplyResponse(string Status, string? RelativeTargetPath, bool LocalMemoryMovedToTrash, string? ErrorMessage);

internal sealed record MemoryConsolidateRequest(string ExpectedEpoch, string? SpaceId = null, string? ProjectId = null, string? Scope = null);
internal sealed record MemoryConsolidateResponse(string Status, int ProposalsCreated, string Summary);

internal sealed record MemoryProposalActionRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string Scope, string ProposalId);

internal sealed record MemoryClaudeImportRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId);
internal sealed record MemoryClaudeImportResponse(string Status, bool Found, string? SourceDirectory, int CandidateCount, int ImportedOrNewCount, int DuplicateCount, int RejectedCount, IReadOnlyList<string> RejectedReasons, string? ErrorMessage);

internal sealed record MemorySaveSettingsRequest(string ExpectedEpoch, MemorySettingsDto Settings);
internal sealed record MemorySaveSettingsResponse(string Status, MemorySettingsDto? Settings, string? ErrorMessage);

internal sealed record MemoryDraftModeGetRequest(
    string ExpectedEpoch,
    string? SpaceId,
    string? ProjectId,
    string? ProviderKey,
    string? ModelId,
    string? Sandbox,
    string? Mode);
internal sealed record MemorySessionModeGetRequest(string ExpectedEpoch, string SessionId);
internal sealed record MemorySessionModeSetRequest(string ExpectedEpoch, string SessionId, string Mode);
internal sealed record MemorySessionModeResponse(
    string Status,
    string RequestedMode,
    string EffectiveMode,
    bool IsConfidential,
    bool IsTainted,
    bool IsSandboxed,
    bool WritesPendingOnly,
    bool ProjectScopeOnly,
    string? ErrorMessage)
{
    public static MemorySessionModeResponse Error(string status, string message) => new(status, "off", "off", false, false, false, false, false, message);
}

internal sealed record MemoryForgetSessionRequest(string ExpectedEpoch, string? SpaceId, string? ProjectId, string SessionId, bool? Permanent = null);
internal sealed record MemoryForgetSessionResponse(string Status, int RemovedCount, string? ErrorMessage);

internal sealed record MemoryReleaseUiAutomationRequest(string ExpectedEpoch);
internal sealed record MemoryReleaseUiAutomationResponse(string Status, int ReleasedCount, string? ErrorMessage);
