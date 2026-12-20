using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Scenes;
using CodeAlta.Desktop.Scenes;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// RPC service for customizable session scenes: lists visible scenes with opaque <c>/_scenes/&lt;token&gt;</c>
/// URLs, resolves scoped appearance layers, persists global/space/project selections, handles explicit content-pinned
/// approvals for repository appearance and custom shaders, and pushes live invalidations over <see cref="Watch"/>.
/// </summary>
[NeoRpcService("scenes", Version = 1)]
internal sealed class ScenesService
{
    private readonly DesktopSceneStore? _store;
    private readonly string? _epoch;
    private readonly Func<string, bool> _reveal;

    /// <summary>Creates an unavailable service for windows without an owned host.</summary>
    internal ScenesService()
    {
        _reveal = static _ => false;
    }

    internal ScenesService(DesktopSceneStore store, string epoch, Func<string, bool>? reveal = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        _store = store;
        _epoch = epoch;
        _reveal = reveal ?? DesktopFileReveal.Show;
    }

    /// <summary>Lists all scenes visible in the requested space and project context.</summary>
    [NeoRpcMethod("list")]
    public async Task<ScenesListResponse> ListAsync(ScenesListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, false, null, [], []);
        try
        {
            var listing = await _store!.ListAsync(request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
            var items = listing.Scenes.Select(entry => ToDto(entry, _store.Resources)).ToArray();
            var problems = listing.Problems.Select(static p => new SceneProblemDto(SceneRef.ScopeName(p.Scope), p.SceneId, p.Path, p.Message)).ToArray();
            return new("ok", _store.ScenesDisabled, _store.Options.ScenesRoot, items, problems)
            {
                ScenesDisabledByFlag = _store.ScenesDisabledByFlag ? true : null,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return new("read_failed", _store?.ScenesDisabled ?? false, null, [], []);
        }
    }

    /// <summary>Returns all scoped appearance layers (global, space, project repo + approval, project user, session preview).</summary>
    [NeoRpcMethod("resolve")]
    public async Task<SceneResolveResponse> ResolveAsync(SceneResolveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, false, null, null, null, null, null, null, false, null);
        try
        {
            var prefs = _store!.Shell.Preferences;
            var global = new SceneGlobalPreferencesDto(
                prefs.Scene,
                prefs.MatchSceneTheme,
                prefs.SceneMotion,
                prefs.SceneCustomOpacity,
                prefs.SceneTimelineOpacity,
                prefs.ScenePromptOpacity);

            ScopedAppearanceDto? spaceApp = null;
            string? spaceRev = null;
            if (!string.IsNullOrWhiteSpace(request.SpaceId) && SpaceDescriptor.IsValidId(request.SpaceId.Trim()))
            {
                var space = await _store.Spaces.GetAsync(request.SpaceId.Trim(), cancellationToken).ConfigureAwait(false);
                spaceApp = ToAppearanceDto(space?.Settings.Appearance);
                spaceRev = DesktopSceneStore.ComputeAppearanceRevision(space?.Settings.Appearance);
            }

            ScopedAppearanceDto? projectUser = null;
            ScopedAppearanceDto? projectInherited = null;
            ScopedAppearanceDto? projectRepo = null;
            string? projectUserRev = null;
            string? repoDigest = null;
            var repoApproved = false;
            if (!string.IsNullOrWhiteSpace(request.ProjectId))
            {
                var project = await _store.Projects.GetByIdAsync(request.ProjectId.Trim(), cancellationToken).ConfigureAwait(false);
                projectUser = ToAppearanceDto(project?.Appearance);
                projectInherited = ToAppearanceDto(project?.InheritedAppearance);
                projectUserRev = DesktopSceneStore.ComputeAppearanceRevision(project?.Appearance);
                var (repo, digest, approved) = _store.LoadRepoAppearance(project);
                projectRepo = ToAppearanceDto(repo);
                repoDigest = digest;
                repoApproved = approved;
            }

            var sessionPreview = _store.GetSessionPreview(request.SessionId);
            return new("ok", _store.ScenesDisabled, global, spaceApp, projectUser, projectRepo, repoDigest, sessionPreview, repoApproved, null)
            {
                ScenesDisabledByFlag = _store.ScenesDisabledByFlag ? true : null,
                ProjectInherited = projectInherited,
                GlobalRevision = _store.ComputeGlobalRevision(),
                SpaceRevision = spaceRev,
                ProjectUserRevision = projectUserRev,
                ProjectRepoRevision = repoDigest?[..Math.Min(16, repoDigest.Length)] ?? "empty",
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return new("read_failed", _store?.ScenesDisabled ?? false, null, null, null, null, null, null, false, null);
        }
    }

    /// <summary>Updates global, space, project-user, project-repo, or session-preview appearance selection.</summary>
    [NeoRpcMethod("setSelection")]
    public async Task<SceneStatusResponse> SetSelectionAsync(SceneSelectionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        var target = request.Target?.Trim().ToLowerInvariant();
        try
        {
            switch (target)
            {
                case "global":
                {
                    var shell = _store!.Shell;
                    // Validate every field before mutating anything so a rejected call never partially applies.
                    string? normScene = null;
                    if (request.Scene is not null)
                    {
                        normScene = ScopedAppearance.NormalizeSceneValue(request.Scene);
                        if (normScene is null) return new("invalid", "Invalid scene reference.");
                    }

                    var normMotion = request.Motion is { } checkMotion ? checkMotion.Trim().ToLowerInvariant() : null;
                    if (normMotion is not null && !DesktopPreferences.IsSceneMotion(normMotion))
                        return new("invalid", "Motion must be auto, on, or off.");
                    if (request.TimelineOpacity is { } checkTl
                        && checkTl is < ScopedAppearance.MinimumTimelineOpacity or > ScopedAppearance.MaximumOpacity)
                        return new("invalid", "Timeline opacity is out of range.");
                    if (request.PromptOpacity is { } checkPr
                        && checkPr is < ScopedAppearance.MinimumPromptOpacity or > ScopedAppearance.MaximumOpacity)
                        return new("invalid", "Prompt opacity is out of range.");

                    var applied = shell.TryUpdateScenePreferences(
                        request.ExpectedRevision,
                        DesktopSceneStore.ComputeGlobalRevision,
                        p => p with
                        {
                            Scene = normScene ?? p.Scene,
                            MatchSceneTheme = request.MatchSceneTheme ?? p.MatchSceneTheme,
                            SceneMotion = normMotion ?? p.SceneMotion,
                            SceneCustomOpacity = request.CustomOpacity ?? p.SceneCustomOpacity,
                            SceneTimelineOpacity = request.TimelineOpacity ?? p.SceneTimelineOpacity,
                            ScenePromptOpacity = request.PromptOpacity ?? p.ScenePromptOpacity,
                        });
                    if (!applied)
                        return new("conflict", "Global scene settings changed in another window; reload and try again.");

                    _store.Notify("selection", normScene ?? request.Scene);
                    return new("ok", null);
                }
                case "space":
                {
                    if (string.IsNullOrWhiteSpace(request.SpaceId) || !SpaceDescriptor.IsValidId(request.SpaceId.Trim()))
                        return new("invalid", "A valid space id is required.");
                    var spaceId = request.SpaceId.Trim();
                    var next = FromAppearanceDto(request.Appearance);
                    if (next is not null && next.Problem() is { } problem) return new("invalid", problem);
                    var conflicted = false;
                    var change = await _store!.Spaces.UpdateSettingsAsync(spaceId, s =>
                    {
                        if (!string.IsNullOrWhiteSpace(request.ExpectedRevision)
                            && !string.Equals(DesktopSceneStore.ComputeAppearanceRevision(s.Appearance), request.ExpectedRevision, StringComparison.Ordinal))
                        {
                            conflicted = true;
                            return s;
                        }

                        return s with { Appearance = next?.Sanitized() };
                    }, cancellationToken).ConfigureAwait(false);
                    if (conflicted) return new("conflict", "Space appearance changed elsewhere; reload and try again.");
                    if (!change.Succeeded) return new("write_failed", change.Message);
                    if (next is { IsEmpty: false }) _store.MarkScopedAppearanceConfigured();
                    _store.Notify("selection", next?.Scene);
                    return new("ok", null);
                }
                case "project-user":
                {
                    if (string.IsNullOrWhiteSpace(request.ProjectId)) return new("invalid", "A project id is required.");
                    var projectId = request.ProjectId.Trim();
                    var next = FromAppearanceDto(request.Appearance);
                    if (next is not null && next.Problem() is { } problem) return new("invalid", problem);
                    Func<ScopedAppearance?, bool>? expectedCheck = string.IsNullOrWhiteSpace(request.ExpectedRevision)
                        ? null
                        : current => string.Equals(DesktopSceneStore.ComputeAppearanceRevision(current), request.ExpectedRevision, StringComparison.Ordinal);

                    var status = await _store!.Projects.UpdateAppearanceAsync(projectId, next?.Sanitized(), expectedCheck, cancellationToken).ConfigureAwait(false);
                    if (status == ProjectSpacesStatus.Conflict)
                        return new("conflict", "Project appearance changed elsewhere; reload and try again.");
                    if (status is not (ProjectSpacesStatus.Updated or ProjectSpacesStatus.Unchanged))
                        return new("write_failed", $"Project appearance could not be saved ({status}).");
                    if (next is { IsEmpty: false }) _store.MarkScopedAppearanceConfigured();
                    _store.Notify("selection", next?.Scene);
                    return new("ok", null);
                }
                case "project-repo":
                {
                    if (string.IsNullOrWhiteSpace(request.ProjectId)) return new("invalid", "A project id is required.");
                    var project = await _store!.Projects.GetByIdAsync(request.ProjectId.Trim(), cancellationToken).ConfigureAwait(false);
                    if (project is null) return new("not_found", "Project not found.");
                    if (project.Archived) return new("invalid", "Archived projects are read-only.");
                    var next = FromAppearanceDto(request.Appearance);
                    if (next is not null && next.Problem() is { } problem) return new("invalid", problem);

                    // Normalize project-local references to portable `project:<id>` inside `.alta/config.toml` (no machine-specific project IDs).
                    var sanitized = next?.Sanitized();
                    if (sanitized?.Scene is { } rawRepoScene
                        && SceneRef.TryParse(rawRepoScene, out var parsedRepoRef)
                        && parsedRepoRef.Scope == SceneScope.Project
                        && !string.IsNullOrWhiteSpace(parsedRepoRef.Owner)
                        && string.Equals(parsedRepoRef.Owner, project.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        sanitized = sanitized with { Scene = $"project:{parsedRepoRef.Id}" };
                    }

                    Func<ScopedAppearance?, bool>? expectedCheck = string.IsNullOrWhiteSpace(request.ExpectedRevision)
                        ? null
                        : current =>
                        {
                            var digest = current is null or { IsEmpty: true } ? null : current.ComputeContentDigest();
                            var rev = digest?[..Math.Min(16, digest.Length)] ?? "empty";
                            return string.Equals(rev, request.ExpectedRevision, StringComparison.Ordinal);
                        };

                    if (!_store.ConfigStore.TrySaveProjectAppearance(project.ProjectPath, sanitized, expectedCheck))
                        return new("conflict", "Repository appearance changed on disk; reload and try again.");

                    if (sanitized is not null)
                    {
                        _store.ApproveRepoAppearance(project.ProjectPath, sanitized.ComputeContentDigest());
                        _store.MarkScopedAppearanceConfigured();
                    }
                    _store.Notify("selection", sanitized?.Scene);
                    return new("ok", null);
                }
                case "session":
                {
                    if (string.IsNullOrWhiteSpace(request.SessionId)) return new("invalid", "A session id is required.");
                    var norm = string.IsNullOrWhiteSpace(request.Scene) ? null : ScopedAppearance.NormalizeSceneValue(request.Scene);
                    if (!string.IsNullOrWhiteSpace(request.Scene) && norm is null) return new("invalid", "Invalid scene reference.");
                    _store!.SetSessionPreview(request.SessionId.Trim(), norm);
                    return new("ok", null);
                }
                default:
                    return new("invalid", "Target must be global, space, project-user, project-repo, or session.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new("write_failed", ex.Message);
        }
    }

    /// <summary>Records explicit user approval for a repository <c>[appearance]</c> digest or a custom shader SHA-256.</summary>
    [NeoRpcMethod("approve")]
    public async Task<SceneStatusResponse> ApproveAsync(SceneApproveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        try
        {
            if (string.Equals(request.Kind, "repo-appearance", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(request.ProjectId) || string.IsNullOrWhiteSpace(request.ExpectedSha256))
                    return new("invalid", "Project id and digest are required.");
                var project = await _store!.Projects.GetByIdAsync(request.ProjectId.Trim(), cancellationToken).ConfigureAwait(false);
                if (project is null) return new("not_found", "Project not found.");
                var (repo, digest, _) = _store.LoadRepoAppearance(project);
                if (repo is null || !string.Equals(digest, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    return new("conflict", "Repository appearance changed since it was inspected; review again.");
                _store.ApproveRepoAppearance(project.ProjectPath, digest!);
                return new("ok", null);
            }

            if (string.Equals(request.Kind, "custom-shader", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(request.SceneRef) || string.IsNullOrWhiteSpace(request.ExpectedSha256))
                    return new("invalid", "Scene ref and shader SHA-256 are required.");
                var entry = await _store!.ResolveAsync(request.SceneRef, request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
                if (entry is null) return new("not_found", "Scene not found.");
                if (!string.Equals(entry.CustomShaderSha256, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    return new("conflict", "Shader file changed since it was inspected; review again.");
                _store.ApproveCustomShader(entry);
                return new("ok", null);
            }

            return new("invalid", "Kind must be 'repo-appearance' or 'custom-shader'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new("write_failed", ex.Message);
        }
    }

    /// <summary>Toggles the unconditional safe-reset kill switch for all session scenes.</summary>
    [NeoRpcMethod("setDisabled")]
    public SceneStatusResponse SetDisabled(SceneSetDisabledRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        if (!request.Disabled && _store!.ScenesDisabledByFlag)
            return new("disabled_by_flag", "Session scenes were disabled at startup with --no-scenes.");
        _store!.Shell.SetScenesDisabled(request.Disabled);
        return new("ok", null);
    }

    /// <summary>Reads the custom GLSL shader source and SHA-256 atomically from the same verified bytes so approval always matches what the user reviewed.</summary>
    [NeoRpcMethod("shaderSource")]
    public async Task<SceneShaderSourceResponse> ShaderSourceAsync(SceneShaderSourceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null, null, null);
        if (string.IsNullOrWhiteSpace(request.SceneRef)) return new("invalid", null, null, "Scene ref is required.");
        var entry = await _store!.ResolveAsync(request.SceneRef, request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new("not_found", null, null, "Scene not found.");
        if (!entry.Assets.TryGetValue(SceneAssetRole.Shader, out var shader))
            return new("not_found", null, null, "Scene has no custom shader file.");
        try
        {
            var bytes = await File.ReadAllBytesAsync(shader.FullPath, cancellationToken).ConfigureAwait(false);
            var actualSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            if (!string.Equals(actualSha, shader.Sha256, StringComparison.OrdinalIgnoreCase))
                return new("conflict", null, null, "Shader file changed while loading; retry to inspect the current source.");
            var source = Encoding.UTF8.GetString(bytes);
            return new("ok", source, actualSha, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new("read_failed", null, null, ex.Message);
        }
    }

    /// <summary>Duplicates a scene into an editable scope (global, space, or project).</summary>
    [NeoRpcMethod("duplicate")]
    public async Task<SceneDuplicateResponse> DuplicateAsync(SceneDuplicateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null, null);
        if (string.IsNullOrWhiteSpace(request.SourceRef) || !SceneRef.TryParseScope(request.TargetScope, out var scope)
            || scope is not (SceneScope.Global or SceneScope.Space or SceneScope.Project))
            return new("invalid", null, "Provide a source scene and target scope (global, space, or project).");
        var source = await _store!.ResolveAsync(request.SourceRef, request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (source is null) return new("not_found", null, "Source scene not found.");
        try
        {
            var targetId = string.IsNullOrWhiteSpace(request.TargetId) ? $"{source.Id}-copy" : request.TargetId.Trim().ToLowerInvariant();
            var project = scope == SceneScope.Project && !string.IsNullOrWhiteSpace(request.ProjectId)
                ? await _store.Projects.GetByIdAsync(request.ProjectId.Trim(), cancellationToken).ConfigureAwait(false)
                : null;
            var created = await _store.Catalog.DuplicateAsync(source, scope, targetId, request.SpaceId, project, request.NewName, cancellationToken).ConfigureAwait(false);
            _store.Notify("catalog", created.Ref.Canonical);
            return new("ok", created.Ref.Canonical, null);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new("write_failed", null, ex.Message);
        }
    }

    /// <summary>Deletes an editable scene folder.</summary>
    [NeoRpcMethod("delete")]
    public async Task<SceneStatusResponse> DeleteAsync(SceneIdRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        if (string.IsNullOrWhiteSpace(request.SceneRef)) return new("invalid", "Scene ref is required.");
        var entry = await _store!.ResolveAsync(request.SceneRef, request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new("not_found", "Scene not found.");
        if (!entry.IsEditable) return new("invalid", "This scene is read-only.");
        try
        {
            _store.Catalog.Delete(entry);
            _store.Resources.RevokeScene(entry.Ref.Canonical);
            _store.Notify("catalog", entry.Ref.Canonical);
            return new("ok", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new("write_failed", ex.Message);
        }
    }

    /// <summary>Reveals a scene folder (or the global scenes folder) in the OS file manager.</summary>
    [NeoRpcMethod("reveal")]
    public async Task<SceneStatusResponse> RevealAsync(SceneIdRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        try
        {
            string target;
            if (string.IsNullOrWhiteSpace(request.SceneRef))
            {
                Directory.CreateDirectory(_store!.Options.ScenesRoot);
                target = _store.Options.ScenesRoot;
            }
            else
            {
                var entry = await _store!.ResolveAsync(request.SceneRef, request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
                if (entry is null) return new("not_found", "Scene not found.");
                target = entry.FolderPath;
            }

            return _reveal(target) ? new("ok", null) : new("failed", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new("failed", ex.Message);
        }
    }

    /// <summary>Captures a deterministic <c>preview.webp</c> for an editable scene.</summary>
    [NeoRpcMethod("capturePreview")]
    public async Task<SceneStatusResponse> CapturePreviewAsync(SceneCaptureRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        if (string.IsNullOrWhiteSpace(request.SceneRef)) return new("invalid", "Scene ref is required.");
        var entry = await _store!.ResolveAsync(request.SceneRef, request.SpaceId, request.ProjectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new("not_found", "Scene not found.");
        if (!entry.IsEditable) return new("invalid", "Scene is read-only.");
        try
        {
            await _store.CapturePreviewAsync(entry, request.TimeSeconds, request.Width ?? 480, request.Height ?? 270, cancellationToken).ConfigureAwait(false);
            return new("ok", null);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or global::CodeAlta.Browser.Tools.PagePrintException)
        {
            return new("failed", ex.Message);
        }
    }

    /// <summary>Reports the active window's resolved appearance so <c>alta scene current</c> reflects the live window.</summary>
    [NeoRpcMethod("reportEffective")]
    public SceneStatusResponse ReportEffective(SceneEffectiveReportRequest request, NeoRpcContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        var label = string.IsNullOrWhiteSpace(context.ViewLabel) ? Windows.DesktopWindows.MainLabel : context.ViewLabel;
        if (request.Visible == false)
        {
            _store!.ForgetWindow(label);
            return new("ok", null);
        }

        _store!.ReportWindowState(new ReportedWindowSceneState(
            ViewLabel: label,
            SessionId: request.SessionId,
            SpaceId: request.SpaceId,
            ProjectId: request.ProjectId,
            SceneRef: string.IsNullOrWhiteSpace(request.SceneRef) ? ScopedAppearance.SceneNone : request.SceneRef,
            SceneName: request.SceneName,
            SceneSource: string.IsNullOrWhiteSpace(request.SceneSource) ? "global" : request.SceneSource,
            UnresolvedSceneRef: request.UnresolvedSceneRef,
            UnresolvedReason: request.UnresolvedReason,
            MatchSceneTheme: request.MatchSceneTheme,
            Theme: request.Theme is "light" ? "light" : "dark",
            Darker: request.Darker,
            ColorScheme: string.IsNullOrWhiteSpace(request.ColorScheme) ? "blueprint" : request.ColorScheme,
            Motion: DesktopPreferences.IsSceneMotion(request.Motion) ? request.Motion! : "auto",
            CustomOpacity: request.CustomOpacity,
            TimelineOpacity: Math.Clamp(request.TimelineOpacity, ScopedAppearance.MinimumTimelineOpacity, ScopedAppearance.MaximumOpacity),
            PromptOpacity: Math.Clamp(request.PromptOpacity, ScopedAppearance.MinimumPromptOpacity, ScopedAppearance.MaximumOpacity),
            BaselineTheme: request.BaselineTheme is "light" ? "light" : "dark",
            BaselineDarker: request.BaselineDarker,
            BaselineColorScheme: string.IsNullOrWhiteSpace(request.BaselineColorScheme) ? "blueprint" : request.BaselineColorScheme,
            UpdatedAtUtc: DateTimeOffset.UtcNow));
        return new("ok", null);
    }

    /// <summary>Streams scene catalog, selection, trust, and session-preview invalidations to the page.</summary>
    [NeoRpcMethod("watch")]
    public NeoRpcChannel<SceneWatchEvent> Watch(ScenesWatchRequest request, NeoRpcContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(WatchAsync(request, context.ViewLabel, cancellationToken), DesktopJsonContext.Default.SceneWatchEvent);
    }

    internal async IAsyncEnumerable<SceneWatchEvent> WatchAsync(
        ScenesWatchRequest request,
        string? viewLabel = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Refuse(request.ExpectedEpoch) is not null) yield break;

        var overflowed = 0;
        var notices = Channel.CreateBounded<SceneStoreChange>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        }, _ => Interlocked.Exchange(ref overflowed, 1));
        void OnChanged(SceneStoreChange change) => notices.Writer.TryWrite(change);
        _store!.Changed += OnChanged;
        try
        {
            var revision = 0;
            yield return new SceneWatchEvent(revision, "ready", _store.HasConfiguredScenes() ? "configured" : null, null);
            await foreach (var change in notices.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref overflowed, 0) != 0)
                    yield return new SceneWatchEvent(++revision, "resync", null, null);
                yield return new SceneWatchEvent(++revision, change.Kind, change.SceneRef, change.SessionId);
            }
        }
        finally
        {
            _store.Changed -= OnChanged;
            if (!string.IsNullOrWhiteSpace(viewLabel)) _store.ForgetWindow(viewLabel);
        }
    }

    private string? Refuse(string? expectedEpoch)
        => _store is null ? "unavailable" : string.Equals(expectedEpoch, _epoch, StringComparison.Ordinal) ? null : "stale_epoch";

    private static SceneItemDto ToDto(SceneCatalogEntry entry, DesktopSceneResources resources)
    {
        var d = entry.Descriptor;
        var previewUrl = resources.Publish(entry, SceneAssetRole.Preview);
        var imageUrl = resources.Publish(entry, SceneAssetRole.Image);
        var maskUrl = resources.Publish(entry, SceneAssetRole.Mask);
        var shaderUrl = entry.TrustStatus == SceneTrustStatus.Trusted ? resources.Publish(entry, SceneAssetRole.Shader) : null;

        var uniforms = d.Shader?.Uniforms?.Select(static kv =>
            new SceneUniformDto(kv.Key, kv.Value.Kind, kv.Value.Numbers, kv.Value.Color)).ToArray();

        return new SceneItemDto(
            Ref: entry.Ref.Canonical,
            Id: entry.Id,
            Scope: SceneRef.ScopeName(entry.Scope),
            ScopeOwner: entry.ScopeOwner,
            Editable: entry.IsEditable,
            Inherited: entry.IsInherited,
            Trusted: entry.TrustStatus == SceneTrustStatus.Trusted,
            CustomShaderSha256: entry.CustomShaderSha256,
            ContentStamp: entry.ContentStamp,
            Name: d.Name,
            Description: d.Description,
            Author: d.Author,
            Category: d.Category,
            Tags: [.. d.Tags],
            Fill: d.Fill,
            PreviewUrl: previewUrl,
            Appearance: new SceneAppearanceHintDto(d.Appearance.PreferredTheme, d.Appearance.PreferredDarker, d.Appearance.PreferredColorScheme, d.Appearance.Tone),
            Surface: new SceneSurfaceDefaultsDto(d.Surface.TimelineOpacity, d.Surface.PromptOpacity, d.Surface.PromptBlur),
            Image: d.Image is null ? null : new SceneImageLayerDto(imageUrl, d.Image.Fit, d.Image.Position, d.Image.Opacity, d.Image.Blur),
            Shader: d.Shader is null ? null : new SceneShaderLayerDto(
                d.Shader.Preset, d.Shader.Mode, shaderUrl, maskUrl, d.Shader.BlendMode,
                d.Shader.Speed, d.Shader.Intensity, d.Shader.Opacity, d.Shader.Fps, d.Shader.StillTime, uniforms));
    }

    private static ScopedAppearanceDto? ToAppearanceDto(ScopedAppearance? app)
        => app is null or { IsEmpty: true } ? null
            : new ScopedAppearanceDto(app.Scene, app.MatchSceneTheme, app.Theme, app.Darker, app.ColorScheme, app.TimelineOpacity, app.PromptOpacity);

    private static ScopedAppearance? FromAppearanceDto(ScopedAppearanceDto? dto)
        => dto is null ? null
            : new ScopedAppearance(dto.Scene, dto.MatchSceneTheme, dto.Theme, dto.Darker, dto.ColorScheme, dto.TimelineOpacity, dto.PromptOpacity);
}

internal sealed record ScenesListRequest(string? ExpectedEpoch, string? SpaceId = null, string? ProjectId = null);
internal sealed record ScenesWatchRequest(string? ExpectedEpoch);
internal sealed record SceneResolveRequest(string? ExpectedEpoch, string? SpaceId = null, string? ProjectId = null, string? SessionId = null);
internal sealed record SceneIdRequest(string? ExpectedEpoch, string? SceneRef = null, string? SpaceId = null, string? ProjectId = null);
internal sealed record SceneCaptureRequest(string? ExpectedEpoch, string? SceneRef, double? TimeSeconds = null, int? Width = null, int? Height = null, string? SpaceId = null, string? ProjectId = null);
internal sealed record SceneShaderSourceRequest(string? ExpectedEpoch, string? SceneRef, string? SpaceId = null, string? ProjectId = null);
internal sealed record SceneShaderSourceResponse(string Status, string? Source, string? Sha256, string? Message);
internal sealed record SceneApproveRequest(string? ExpectedEpoch, string? Kind, string? ExpectedSha256, string? ProjectId = null, string? SceneRef = null, string? SpaceId = null);
internal sealed record SceneDuplicateRequest(string? ExpectedEpoch, string? SourceRef, string? TargetScope, string? TargetId = null, string? NewName = null, string? SpaceId = null, string? ProjectId = null);
internal sealed record SceneDuplicateResponse(string Status, string? SceneRef, string? Message);
internal sealed record SceneStatusResponse(string Status, string? Message);
internal sealed record SceneWatchEvent(int Revision, string Kind, string? SceneRef, string? SessionId);
internal sealed record SceneProblemDto(string Scope, string SceneId, string Path, string Message);
internal sealed record SceneAppearanceHintDto(string? PreferredTheme, bool? PreferredDarker, string? PreferredColorScheme, string Tone);
internal sealed record SceneSurfaceDefaultsDto(int? TimelineOpacity, int? PromptOpacity, int PromptBlur);
internal sealed record SceneImageLayerDto(string? Url, string Fit, string Position, double Opacity, int Blur);
internal sealed record SceneUniformDto(string Name, string Kind, double[]? Numbers, string? Color);
internal sealed record SceneShaderLayerDto(string Preset, string Mode, string? ShaderUrl, string? MaskUrl, string BlendMode, double Speed, double Intensity, double Opacity, int Fps, double StillTime, SceneUniformDto[]? Uniforms);
internal sealed record SceneItemDto(
    string Ref, string Id, string Scope, string? ScopeOwner, bool Editable, bool Inherited, bool Trusted,
    string? CustomShaderSha256, string ContentStamp, string Name, string? Description, string? Author,
    string Category, string[] Tags, string? Fill, string? PreviewUrl, SceneAppearanceHintDto Appearance,
    SceneSurfaceDefaultsDto Surface, SceneImageLayerDto? Image, SceneShaderLayerDto? Shader);
internal sealed record ScenesListResponse(string Status, bool ScenesDisabled, string? GlobalDirectory, SceneItemDto[] Scenes, SceneProblemDto[] Problems)
{
    /// <summary>True when scenes were disabled via <c>--no-scenes</c> CLI flag (cannot be toggled on in UI).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ScenesDisabledByFlag { get; init; }
}
internal sealed record SceneSetDisabledRequest(string? ExpectedEpoch, bool Disabled);
internal sealed record SceneGlobalPreferencesDto(string Scene, bool MatchSceneTheme, string Motion, bool CustomOpacity, int TimelineOpacity, int PromptOpacity);
internal sealed record ScopedAppearanceDto(string? Scene, bool? MatchSceneTheme, string? Theme, bool? Darker, string? ColorScheme, int? TimelineOpacity, int? PromptOpacity);
internal sealed record SceneSelectionRequest(
    string? ExpectedEpoch, string? Target, string? SpaceId = null, string? ProjectId = null, string? SessionId = null,
    string? Scene = null, bool? MatchSceneTheme = null, string? Motion = null, bool? CustomOpacity = null,
    int? TimelineOpacity = null, int? PromptOpacity = null, ScopedAppearanceDto? Appearance = null)
{
    /// <summary>Optional optimistic-concurrency revision returned by <c>scenes.resolve</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedRevision { get; init; }
}

internal sealed record SceneResolveResponse(
    string Status, bool ScenesDisabled, SceneGlobalPreferencesDto? Global, ScopedAppearanceDto? Space,
    ScopedAppearanceDto? ProjectUser, ScopedAppearanceDto? ProjectRepo, string? ProjectRepoDigest,
    string? SessionPreview, bool ProjectRepoApproved, string? Message)
{
    /// <summary>True when scenes were disabled via <c>--no-scenes</c> CLI flag (cannot be toggled on in UI).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ScenesDisabledByFlag { get; init; }
    /// <summary>Inherited ancestor monorepo appearance (separate from local <c>ProjectUser</c>).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ScopedAppearanceDto? ProjectInherited { get; init; }

    /// <summary>Optimistic-concurrency revision token for global scene preferences.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GlobalRevision { get; init; }

    /// <summary>Optimistic-concurrency revision token for space appearance.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SpaceRevision { get; init; }

    /// <summary>Optimistic-concurrency revision token for personal project appearance.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectUserRevision { get; init; }

    /// <summary>Optimistic-concurrency revision token for repository appearance.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectRepoRevision { get; init; }
}

internal sealed record SceneEffectiveReportRequest(
    string? ExpectedEpoch,
    string? SessionId,
    string? SpaceId,
    string? ProjectId,
    string? SceneRef,
    string? SceneName,
    string? SceneSource,
    bool MatchSceneTheme,
    string? Theme,
    bool Darker,
    string? ColorScheme,
    string? Motion,
    bool CustomOpacity,
    int TimelineOpacity,
    int PromptOpacity,
    string? BaselineTheme,
    bool BaselineDarker,
    string? BaselineColorScheme)
{
    /// <summary>When false, clears the window's reported live state (e.g. non-session tab active).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Visible { get; init; }

    /// <summary>Scene ref that failed to resolve or awaits approval, when applicable.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UnresolvedSceneRef { get; init; }

    /// <summary>Reason why <see cref="UnresolvedSceneRef"/> is inactive (e.g. <c>missing</c>, <c>approval_required</c>).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UnresolvedReason { get; init; }
}
