using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Snippets;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Manages reusable prompt snippets across global, space, and project scopes with
/// <c>project &gt; space &gt; global</c> shortcut precedence and live change notifications.
/// </summary>
[NeoRpcService("snippets", Version = 1)]
internal sealed class SnippetsService
{
    private readonly SnippetCatalog? _catalog;
    private readonly ProjectCatalog? _projects;
    private readonly SpaceCatalog? _spaces;
    private readonly string? _epoch;

    /// <summary>Creates an unavailable service for launches without an owned host.</summary>
    public SnippetsService()
    {
    }

    /// <summary>Creates the service for an owned host.</summary>
    internal SnippetsService(SnippetCatalog catalog, ProjectCatalog projects, SpaceCatalog spaces, string epoch)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(spaces);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        (_catalog, _projects, _spaces, _epoch) = (catalog, projects, spaces, epoch);
    }

    /// <summary>Lists all snippets visible for the requested project and space, with effective shortcut resolution.</summary>
    [NeoRpcMethod("list")]
    public async Task<SnippetsListResponse> ListAsync(SnippetsListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, [], []);

        ProjectDescriptor? project = null;
        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            project = await ResolveProjectAsync(request.ProjectId, cancellationToken).ConfigureAwait(false);
            if (project is null) return new("not_found", [], []);
        }

        string? spaceId = null;
        if (!string.IsNullOrWhiteSpace(request.SpaceId))
        {
            if (!SnippetCatalog.IsValidSpaceId(request.SpaceId)) return new("invalid", [], []);
            spaceId = request.SpaceId.Trim();
        }

        try
        {
            var inherited = project is not null ? ProjectResourceRoots.Inherited(project) : null;
            var projectRoot = project is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.ProjectPath));
            var items = _catalog!.List(projectRoot, spaceId, inherited);
            var knownSpaces = (await _spaces!.LoadAsync(cancellationToken).ConfigureAwait(false))
                .Select(static s => s.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var orphanSpaces = _catalog.ListOrphanSpaceIds(knownSpaces);
            return new("ok", [.. items.Select(item => ToItem(item) with { Inherited = item.ProjectPath is not null && item.ProjectPath != projectRoot })], orphanSpaces);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new("read_failed", [], []);
        }
    }

    /// <summary>Creates or updates a snippet in the requested scope.</summary>
    [NeoRpcMethod("save")]
    public async Task<SnippetMutationResponse> SaveAsync(SnippetSaveRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null, null, null);
        if (!SnippetCatalog.TryParseScope(request.Scope, out var scope))
        {
            return new("invalid", null, null, "Scope must be global, space, or project.");
        }

        var (scopeStatus, spaceId, projectPath) = await ResolveTargetScopeAsync(scope, request.ProjectId, request.SpaceId, cancellationToken).ConfigureAwait(false);
        if (scopeStatus is not null) return new(scopeStatus, null, null, null);

        try
        {
            var result = await _catalog!.SaveAsync(
                new SnippetSaveRequest(
                    scope,
                    spaceId,
                    projectPath,
                    request.Id,
                    request.Title ?? string.Empty,
                    request.Body ?? string.Empty,
                    request.Shortcut,
                    request.ExpectedRevision,
                    request.ReplaceShortcut),
                cancellationToken).ConfigureAwait(false);

            return new(
                MapSaveStatus(result.Status),
                result.Snippet is null ? null : ToItem(result.Snippet),
                result.Displaced is null ? null : ToItem(result.Displaced),
                result.Message);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new("write_failed", null, null, ex.Message);
        }
    }

    /// <summary>Deletes a snippet from the requested scope.</summary>
    [NeoRpcMethod("delete")]
    public async Task<SnippetMutationResponse> DeleteAsync(SnippetDeleteRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null, null, null);
        if (!SnippetCatalog.TryParseScope(request.Scope, out var scope) || !SnippetCatalog.IsValidId(request.Id))
        {
            return new("invalid", null, null, "Invalid scope or snippet id.");
        }

        var (scopeStatus, spaceId, projectPath) = await ResolveTargetScopeAsync(scope, request.ProjectId, request.SpaceId, cancellationToken).ConfigureAwait(false);
        if (scopeStatus is not null) return new(scopeStatus, null, null, null);

        try
        {
            var removal = new SnippetRemoval(request.ExpectedRevision, request.RestoreId, request.RestoreRevision);
            var result = await _catalog!.DeleteAsync(scope, request.Id!, spaceId, projectPath, cancellationToken, removal).ConfigureAwait(false);
            if (result.Status == SnippetDeleteStatus.Conflict) return new("conflict", null, null, null);
            return result.Status == SnippetDeleteStatus.Ok
                ? new("ok", result.Deleted is null ? null : ToItem(result.Deleted), null, null)
                : new("not_found", null, null, null);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new("write_failed", null, null, ex.Message);
        }
    }

    /// <summary>Moves a snippet from one scope to another atomically.</summary>
    [NeoRpcMethod("move")]
    public async Task<SnippetMutationResponse> MoveAsync(SnippetMoveRpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null, null, null);
        if (!SnippetCatalog.TryParseScope(request.SourceScope, out var sourceScope)
            || !SnippetCatalog.TryParseScope(request.TargetScope, out var targetScope)
            || !SnippetCatalog.IsValidId(request.Id))
        {
            return new("invalid", null, null, "Invalid source scope, target scope, or snippet id.");
        }

        var (srcStatus, srcSpaceId, srcProjectPath) = await ResolveTargetScopeAsync(sourceScope, request.ProjectId, request.SpaceId, cancellationToken).ConfigureAwait(false);
        if (srcStatus is not null) return new(srcStatus, null, null, null);

        var (dstStatus, dstSpaceId, dstProjectPath) = await ResolveTargetScopeAsync(
            targetScope,
            request.TargetProjectId ?? request.ProjectId,
            request.TargetSpaceId ?? request.SpaceId,
            cancellationToken).ConfigureAwait(false);
        if (dstStatus is not null) return new(dstStatus, null, null, null);

        try
        {
            var result = await _catalog!.MoveAsync(
                sourceScope,
                request.Id!,
                targetScope,
                srcSpaceId,
                srcProjectPath,
                dstSpaceId,
                dstProjectPath,
                request.ReplaceShortcut,
                cancellationToken,
                new SnippetRemoval(request.ExpectedRevision, request.RestoreId, request.RestoreRevision),
                request.Edits).ConfigureAwait(false);

            return new(
                MapSaveStatus(result.Status),
                result.Snippet is null ? null : ToItem(result.Snippet),
                result.Displaced is null ? null : ToItem(result.Displaced),
                result.Message);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new("write_failed", null, null, ex.Message);
        }
    }

    /// <summary>Streams change notifications whenever snippets are saved, deleted, or moved.</summary>
    [NeoRpcMethod("watch")]
    public NeoRpcChannel<SnippetsEvent> Watch(SnippetsWatchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(WatchAsync(request, cancellationToken), DesktopJsonContext.Default.SnippetsEvent);
    }

    internal async IAsyncEnumerable<SnippetsEvent> WatchAsync(
        SnippetsWatchRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Refuse(request.ExpectedEpoch) is not null) yield break;
        var notices = Channel.CreateBounded<SnippetChangeEvent>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        void OnChanged(SnippetChangeEvent change) => notices.Writer.TryWrite(change);
        _catalog!.Changed += OnChanged;
        try
        {
            var revision = 0;
            yield return new SnippetsEvent(revision, null, null);
            await foreach (var change in notices.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new SnippetsEvent(++revision, SnippetCatalog.FormatScope(change.Scope), change.Id);
            }
        }
        finally
        {
            _catalog.Changed -= OnChanged;
        }
    }

    private string? Refuse(string? expectedEpoch)
        => _catalog is null ? "unavailable" : string.Equals(expectedEpoch, _epoch, StringComparison.Ordinal) ? null : "stale_epoch";

    private async ValueTask<(string? ErrorStatus, string? SpaceId, string? ProjectPath)> ResolveTargetScopeAsync(
        SnippetScope scope,
        string? projectId,
        string? spaceId,
        CancellationToken cancellationToken)
    {
        switch (scope)
        {
            case SnippetScope.Global:
                return (null, null, null);
            case SnippetScope.Space:
                if (!SnippetCatalog.IsValidSpaceId(spaceId)) return ("invalid", null, null);
                return (null, spaceId!.Trim(), null);
            case SnippetScope.Project:
                if (string.IsNullOrWhiteSpace(projectId)) return ("invalid", null, null);
                var project = await ResolveProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
                if (project is null) return ("not_found", null, null);
                return (null, null, project.ProjectPath);
            default:
                return ("invalid", null, null);
        }
    }

    private async ValueTask<ProjectDescriptor?> ResolveProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var project = await SettingsProjectScope.ResolveAsync(_projects!, projectId, cancellationToken).ConfigureAwait(false);
        return project.Project;
    }

    private static string MapSaveStatus(SnippetSaveStatus status) => status switch
    {
        SnippetSaveStatus.Ok => "ok",
        SnippetSaveStatus.Invalid => "invalid",
        SnippetSaveStatus.Conflict => "conflict",
        SnippetSaveStatus.Exists => "exists",
        SnippetSaveStatus.ShortcutTaken => "shortcut_taken",
        SnippetSaveStatus.NotFound => "not_found",
        _ => "write_failed",
    };

    private static SnippetItem ToItem(Snippet snippet) => new(
        snippet.Id,
        SnippetCatalog.FormatScope(snippet.Scope),
        snippet.SpaceId,
        snippet.Title,
        snippet.Body,
        snippet.Shortcut,
        snippet.EffectiveShortcut,
        snippet.OverriddenByScope is { } by ? SnippetCatalog.FormatScope(by) : null,
        snippet.Revision,
        snippet.FilePath,
        snippet.Updated.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

    private static bool IsStorageFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or ArgumentException or TimeoutException;
}

/// <summary>Requests snippets visible for an optional project and space.</summary>
internal sealed record SnippetsListRequest(string ExpectedEpoch, string? ProjectId, string? SpaceId);

/// <summary>List response with effective shortcut resolution.</summary>
internal sealed record SnippetsListResponse(string Status, IReadOnlyList<SnippetItem> Items, IReadOnlyList<string> OrphanSpaceIds);

/// <summary>Wire representation of a prompt snippet.</summary>
internal sealed record SnippetItem(
    string Id,
    string Scope,
    string? SpaceId,
    string Title,
    string Body,
    int? Shortcut,
    int? EffectiveShortcut,
    string? OverriddenByScope,
    string Revision,
    string File,
    string Updated,
    bool Inherited = false);

/// <summary>Request to create or update a snippet.</summary>
internal sealed record SnippetSaveRpcRequest(
    string ExpectedEpoch,
    string Scope,
    string? ProjectId,
    string? SpaceId,
    string? Id,
    string Title,
    string Body,
    int? Shortcut,
    string? ExpectedRevision,
    bool ReplaceShortcut);

/// <summary>Request to delete a snippet.</summary>
internal sealed record SnippetDeleteRpcRequest(
    string ExpectedEpoch,
    string Scope,
    string? ProjectId,
    string? SpaceId,
    string Id,
    string ExpectedRevision,
    string? RestoreId = null,
    string? RestoreRevision = null);

/// <summary>Request to move a snippet between scopes.</summary>
internal sealed record SnippetMoveRpcRequest(
    string ExpectedEpoch,
    string SourceScope,
    string TargetScope,
    string? ProjectId,
    string? SpaceId,
    string? TargetProjectId,
    string? TargetSpaceId,
    string Id,
    bool ReplaceShortcut,
    string ExpectedRevision,
    string? RestoreId = null,
    string? RestoreRevision = null,
    SnippetEdit? Edits = null);

/// <summary>Result of saving, deleting, or moving a snippet.</summary>
internal sealed record SnippetMutationResponse(
    string Status,
    SnippetItem? Snippet,
    SnippetItem? Displaced,
    string? Message);

/// <summary>Request to watch snippet catalog changes.</summary>
internal sealed record SnippetsWatchRequest(string ExpectedEpoch);

/// <summary>Change event emitted when any snippet is saved, deleted, or moved.</summary>
internal sealed record SnippetsEvent(int Revision, string? Scope, string? Id);
