using CodeAlta.Catalog;
using CodeAlta.Catalog.Scenes;
using CodeAlta.LiveTool;

namespace CodeAlta.Desktop.Scenes;

/// <summary>
/// Implements <see cref="IAltaScenes"/> for CodeAlta Desktop over <see cref="DesktopSceneStore"/>.
/// </summary>
internal sealed class DesktopAltaScenes : IAltaScenes
{
    private readonly DesktopSceneStore _store;

    internal DesktopAltaScenes(DesktopSceneStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    public Task<SceneCatalogListing> ListAsync(string? spaceId, string? projectId, CancellationToken cancellationToken = default)
        => _store.ListAsync(spaceId, projectId, cancellationToken);

    public Task<SceneCatalogEntry?> ResolveAsync(string reference, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
        => _store.ResolveAsync(reference, spaceId, projectId, cancellationToken);

    public async Task<AltaSceneCurrentSnapshot> GetCurrentAsync(string? sessionId, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        var effectiveSpaceId = string.IsNullOrWhiteSpace(spaceId) ? SpaceDescriptor.DefaultId : spaceId.Trim();
        var space = await _store.Spaces.GetAsync(effectiveSpaceId, cancellationToken).ConfigureAwait(false);
        var project = string.IsNullOrWhiteSpace(projectId) ? null
            : await _store.Projects.GetByIdAsync(projectId.Trim(), cancellationToken).ConfigureAwait(false);
        var (repoApp, _, repoApproved) = _store.LoadRepoAppearance(project);
        var prefs = _store.Shell.Preferences;

        // Return live reported window state when an open window is currently showing this session (or main window when omitted).
        if (!_store.ScenesDisabled && _store.FindReportedWindowForSession(sessionId) is { } live
            && (string.IsNullOrWhiteSpace(spaceId) || string.Equals(live.SpaceId, effectiveSpaceId, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(projectId) || string.Equals(live.ProjectId, project?.Id, StringComparison.OrdinalIgnoreCase)))
        {
            return new AltaSceneCurrentSnapshot(
                SessionId: live.SessionId ?? sessionId,
                SpaceId: live.SpaceId ?? effectiveSpaceId,
                ProjectId: live.ProjectId ?? project?.Id,
                SceneRef: string.Equals(live.SceneRef, ScopedAppearance.SceneNone, StringComparison.OrdinalIgnoreCase) ? null : live.SceneRef,
                SceneName: live.SceneName,
                SceneSource: live.SceneSource,
                UnresolvedSceneRef: live.UnresolvedSceneRef,
                UnresolvedReason: live.UnresolvedReason,
                MatchSceneTheme: live.MatchSceneTheme,
                Theme: live.Theme,
                Darker: live.Darker,
                ColorScheme: live.ColorScheme,
                Motion: live.Motion,
                CustomOpacity: live.CustomOpacity,
                TimelineOpacity: live.TimelineOpacity,
                PromptOpacity: live.PromptOpacity,
                StateSource: "window",
                ViewLabel: live.ViewLabel);
        }

        var sessionPreview = _store.GetSessionPreview(sessionId);

        // Determine winning scene ref, rank & source in strict order:
        // session (5) > project-user (4) > project-repo(approved) (3) > space (2) > global (1).
        string? rawRef = null;
        var source = "global";
        var sceneRank = 1;
        if (_store.ScenesDisabled)
        {
            rawRef = ScopedAppearance.SceneNone;
            source = "disabled-flag";
            sceneRank = 6;
        }
        else if (sessionPreview is not null)
        {
            rawRef = sessionPreview;
            source = "session";
            sceneRank = 5;
        }
        else if (project?.EffectiveAppearance?.Scene is { } projUserScene)
        {
            rawRef = projUserScene;
            source = "project-user";
            sceneRank = 4;
        }
        else if (repoApproved && repoApp?.Scene is { } repoScene)
        {
            rawRef = repoScene;
            source = "project-repo";
            sceneRank = 3;
        }
        else if (space?.Settings.Appearance?.Scene is { } spaceScene)
        {
            rawRef = spaceScene;
            source = "space";
            sceneRank = 2;
        }
        else
        {
            rawRef = prefs.Scene;
            source = "global";
            sceneRank = 1;
        }

        SceneCatalogEntry? resolved = null;
        string? unresolvedRef = null;
        string? unresolvedReason = null;
        if (!string.IsNullOrWhiteSpace(rawRef) && !string.Equals(rawRef, ScopedAppearance.SceneNone, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = await _store.ResolveAsync(rawRef, effectiveSpaceId, project?.Id, cancellationToken).ConfigureAwait(false);
            if (candidate is null)
            {
                unresolvedRef = rawRef;
                unresolvedReason = "missing";
            }
            else if (candidate.TrustStatus == SceneTrustStatus.ApprovalRequired)
            {
                unresolvedRef = candidate.Ref.Canonical;
                unresolvedReason = "approval_required";
            }
            else
            {
                resolved = candidate;
            }
        }

        var (baseTheme, baseDarker, baseScheme) = _store.GetBaselineAppearance();

        var matchTheme = project?.EffectiveAppearance?.MatchSceneTheme
            ?? (repoApproved ? repoApp?.MatchSceneTheme : null)
            ?? space?.Settings.Appearance?.MatchSceneTheme
            ?? prefs.MatchSceneTheme;

        // Per-property precedence (Plan §6.2): explicit scoped overrides strictly above the winning scene's rank win
        // over the matched scene recommendation; equal-rank overrides and global baseline yield when matchTheme is ON.
        static T ResolveProp<T>(T? projUser, T? projRepo, T? spaceVal, T? sceneRec, bool matchOn, int sRank, T baseline)
            where T : class
        {
            if (projUser is not null && 4 > sRank) return projUser;
            if (projRepo is not null && 3 > sRank) return projRepo;
            if (spaceVal is not null && 2 > sRank) return spaceVal;
            if (matchOn && sceneRec is not null) return sceneRec;
            return projUser ?? projRepo ?? spaceVal ?? baseline;
        }

        static bool ResolveBool(bool? projUser, bool? projRepo, bool? spaceVal, bool? sceneRec, bool matchOn, int sRank, bool baseline)
        {
            if (projUser.HasValue && 4 > sRank) return projUser.Value;
            if (projRepo.HasValue && 3 > sRank) return projRepo.Value;
            if (spaceVal.HasValue && 2 > sRank) return spaceVal.Value;
            if (matchOn && sceneRec.HasValue) return sceneRec.Value;
            return projUser ?? projRepo ?? spaceVal ?? baseline;
        }

        var theme = ResolveProp(
            project?.EffectiveAppearance?.Theme,
            repoApproved ? repoApp?.Theme : null,
            space?.Settings.Appearance?.Theme,
            resolved?.Descriptor.Appearance.PreferredTheme,
            matchTheme, sceneRank, baseTheme);

        var darker = ResolveBool(
            project?.EffectiveAppearance?.Darker,
            repoApproved ? repoApp?.Darker : null,
            space?.Settings.Appearance?.Darker,
            resolved?.Descriptor.Appearance.PreferredDarker,
            matchTheme, sceneRank, baseDarker);

        var scheme = ResolveProp(
            project?.EffectiveAppearance?.ColorScheme,
            repoApproved ? repoApp?.ColorScheme : null,
            space?.Settings.Appearance?.ColorScheme,
            resolved?.Descriptor.Appearance.PreferredColorScheme,
            matchTheme, sceneRank, baseScheme);

        var isLight = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
        var defaultTl = resolved?.Descriptor.Surface.TimelineOpacity
            ?? (isLight ? ScopedAppearance.DefaultLightTimelineOpacity : ScopedAppearance.DefaultDarkTimelineOpacity);
        var defaultPr = resolved?.Descriptor.Surface.PromptOpacity
            ?? (isLight ? ScopedAppearance.DefaultLightPromptOpacity : ScopedAppearance.DefaultDarkPromptOpacity);

        var tlOpacity = project?.EffectiveAppearance?.TimelineOpacity
            ?? (repoApproved ? repoApp?.TimelineOpacity : null)
            ?? space?.Settings.Appearance?.TimelineOpacity
            ?? (prefs.SceneCustomOpacity ? prefs.SceneTimelineOpacity : defaultTl);

        var prOpacity = project?.EffectiveAppearance?.PromptOpacity
            ?? (repoApproved ? repoApp?.PromptOpacity : null)
            ?? space?.Settings.Appearance?.PromptOpacity
            ?? (prefs.SceneCustomOpacity ? prefs.ScenePromptOpacity : defaultPr);

        return new AltaSceneCurrentSnapshot(
            SessionId: sessionId,
            SpaceId: effectiveSpaceId,
            ProjectId: project?.Id,
            SceneRef: resolved?.Ref.Canonical,
            SceneName: resolved?.Descriptor.Name,
            SceneSource: source,
            UnresolvedSceneRef: unresolvedRef,
            UnresolvedReason: unresolvedReason,
            MatchSceneTheme: matchTheme,
            Theme: theme,
            Darker: darker,
            ColorScheme: scheme,
            Motion: prefs.SceneMotion,
            CustomOpacity: prefs.SceneCustomOpacity,
            TimelineOpacity: tlOpacity,
            PromptOpacity: prOpacity,
            StateSource: "computed",
            ViewLabel: null);
    }

    public async Task<AltaSceneOperationResult> CreateAsync(
        SceneScope scope, string id, SceneDescriptor? descriptor, string? fromRef, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        try
        {
            SceneCatalogEntry? source = null;
            if (!string.IsNullOrWhiteSpace(fromRef))
            {
                source = await _store.ResolveAsync(fromRef, spaceId, projectId, cancellationToken).ConfigureAwait(false);
                if (source is null)
                    return new(false, "scene.notFound", $"Source scene '{fromRef}' was not found.", ExitCode: AltaExitCodes.NotFound);
            }

            var effectiveDescriptor = descriptor
                ?? (source is not null
                    ? source.Descriptor with { Name = id }
                    : new SceneDescriptor(
                        SceneDescriptor.CurrentSchemaVersion,
                        id,
                        null,
                        null,
                        SceneCategories.Custom,
                        [],
                        null,
                        "#1c2127",
                        new SceneAppearanceHint(),
                        new SceneSurfaceDefaults(),
                        null,
                        null));

            var project = scope == SceneScope.Project && !string.IsNullOrWhiteSpace(projectId)
                ? await _store.Projects.GetByIdAsync(projectId.Trim(), cancellationToken).ConfigureAwait(false)
                : null;
            var created = await _store.Catalog.CreateAsync(scope, id, effectiveDescriptor, spaceId, project, source, cancellationToken).ConfigureAwait(false);
            _store.Notify("catalog", created.Ref.Canonical);
            return new(true, Entry: created);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new(false, "scene.createFailed", ex.Message);
        }
    }

    public async Task<AltaSceneOperationResult> UpdateAsync(
        string reference, SceneDescriptor descriptor, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        var entry = await _store.ResolveAsync(reference, spaceId, projectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new(false, "scene.notFound", $"No scene matched '{reference}'.", ExitCode: AltaExitCodes.NotFound);
        if (!entry.IsEditable) return new(false, "scene.readOnly", $"Scene '{entry.Ref}' is read-only.", ExitCode: AltaExitCodes.PolicyDenied);

        try
        {
            var updated = _store.Catalog.UpdateDescriptor(entry, descriptor);
            _store.Resources.RevokeScene(entry.Ref.Canonical);
            _store.Notify("catalog", updated.Ref.Canonical);
            return new(true, Entry: updated);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new(false, "scene.updateFailed", ex.Message);
        }
    }

    public async Task<AltaSceneOperationResult> SetAssetAsync(
        string reference, SceneAssetRole role, string relativeFileName, byte[] bytes, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        var entry = await _store.ResolveAsync(reference, spaceId, projectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new(false, "scene.notFound", $"No scene matched '{reference}'.", ExitCode: AltaExitCodes.NotFound);
        if (!entry.IsEditable) return new(false, "scene.readOnly", $"Scene '{entry.Ref}' is read-only.", ExitCode: AltaExitCodes.PolicyDenied);

        try
        {
            var updated = await _store.Catalog.SetAssetAsync(entry, role, relativeFileName, bytes, cancellationToken).ConfigureAwait(false);
            _store.Resources.RevokeScene(entry.Ref.Canonical);
            _store.Notify("catalog", updated.Ref.Canonical);
            return new(true, Entry: updated);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new(false, "scene.assetFailed", ex.Message);
        }
    }

    public async Task<AltaSceneOperationResult> CapturePreviewAsync(
        string reference, double? timeSeconds, int width, int height, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        var entry = await _store.ResolveAsync(reference, spaceId, projectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new(false, "scene.notFound", $"No scene matched '{reference}'.", ExitCode: AltaExitCodes.NotFound);
        if (!entry.IsEditable) return new(false, "scene.readOnly", $"Scene '{entry.Ref}' is read-only.", ExitCode: AltaExitCodes.PolicyDenied);

        try
        {
            var updated = await _store.CapturePreviewAsync(entry, timeSeconds, width, height, cancellationToken).ConfigureAwait(false);
            return new(true, Entry: updated, Detail: updated.Descriptor.Preview);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or global::CodeAlta.Browser.Tools.PagePrintException)
        {
            return new(false, "scene.captureFailed", ex.Message);
        }
    }

    public async Task<AltaSceneOperationResult> DeleteAsync(string reference, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        var entry = await _store.ResolveAsync(reference, spaceId, projectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new(false, "scene.notFound", $"No scene matched '{reference}'.", ExitCode: AltaExitCodes.NotFound);
        if (!entry.IsEditable) return new(false, "scene.readOnly", $"Scene '{entry.Ref}' is read-only.", ExitCode: AltaExitCodes.PolicyDenied);

        try
        {
            _store.Catalog.Delete(entry);
            _store.Resources.RevokeScene(entry.Ref.Canonical);
            _store.Notify("catalog", entry.Ref.Canonical);
            return new(true, Entry: entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(false, "scene.deleteFailed", ex.Message);
        }
    }

    public async Task<AltaSceneOperationResult> PreviewSessionAsync(
        string sessionId, string? reference, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        if (reference is null)
        {
            _store.SetSessionPreview(sessionId, null);
            return new(true, Detail: "cleared");
        }

        if (string.Equals(reference, ScopedAppearance.SceneNone, StringComparison.OrdinalIgnoreCase))
        {
            _store.SetSessionPreview(sessionId, ScopedAppearance.SceneNone);
            return new(true, Detail: ScopedAppearance.SceneNone);
        }

        var entry = await _store.ResolveAsync(reference, spaceId, projectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new(false, "scene.notFound", $"No scene matched '{reference}'.", ExitCode: AltaExitCodes.NotFound);
        if (entry.TrustStatus == SceneTrustStatus.ApprovalRequired)
            return new(false, "scene.approvalRequired", "This scene uses an unapproved custom shader; approve it in Settings > Appearance > Scene before previewing.", ExitCode: AltaExitCodes.PolicyDenied);

        _store.SetSessionPreview(sessionId, entry.Ref.Canonical);
        return new(true, Entry: entry);
    }

    public async Task<AltaSceneOperationResult> ApplyScopeAsync(
        SceneScope scope, string? reference, bool clearToInherit, bool? matchSceneTheme, int? timelineOpacity, int? promptOpacity,
        bool clearTimelineOpacity, bool clearPromptOpacity,
        string? spaceId, string? projectId, bool writeToRepoConfig, CancellationToken cancellationToken = default)
    {
        string? canonical = null;
        SceneCatalogEntry? resolved = null;
        if (!clearToInherit && reference is not null)
        {
            if (string.Equals(reference, ScopedAppearance.SceneNone, StringComparison.OrdinalIgnoreCase))
            {
                canonical = ScopedAppearance.SceneNone;
            }
            else
            {
                resolved = await _store.ResolveAsync(reference, spaceId, projectId, cancellationToken).ConfigureAwait(false);
                if (resolved is null) return new(false, "scene.notFound", $"No scene matched '{reference}'.", ExitCode: AltaExitCodes.NotFound);
                if (resolved.TrustStatus == SceneTrustStatus.ApprovalRequired)
                    return new(false, "scene.approvalRequired", "Approve this scene's custom shader in Settings > Appearance > Scene first.", ExitCode: AltaExitCodes.PolicyDenied);
                canonical = resolved.Ref.Canonical;
            }
        }

        try
        {
            if (scope == SceneScope.Space)
            {
                var targetSpaceId = string.IsNullOrWhiteSpace(spaceId) ? SpaceDescriptor.DefaultId : spaceId.Trim();
                var change = await _store.Spaces.UpdateSettingsAsync(targetSpaceId, settings =>
                {
                    var cur = settings.Appearance ?? ScopedAppearance.Empty;
                    var next = new ScopedAppearance(
                        Scene: clearToInherit ? null : canonical ?? cur.Scene,
                        MatchSceneTheme: matchSceneTheme ?? cur.MatchSceneTheme,
                        Theme: cur.Theme,
                        Darker: cur.Darker,
                        ColorScheme: cur.ColorScheme,
                        TimelineOpacity: clearTimelineOpacity ? null : timelineOpacity ?? cur.TimelineOpacity,
                        PromptOpacity: clearPromptOpacity ? null : promptOpacity ?? cur.PromptOpacity).Sanitized();
                    return settings with { Appearance = next };
                }, cancellationToken).ConfigureAwait(false);
                if (!change.Succeeded) return new(false, "scene.applyFailed", change.Message ?? "Could not update space appearance.");
                if (!clearToInherit || matchSceneTheme.HasValue || timelineOpacity.HasValue || promptOpacity.HasValue)
                    _store.MarkScopedAppearanceConfigured();
                _store.Notify("selection", canonical);
                return new(true, Entry: resolved, Detail: canonical ?? "inherit");
            }

            if (scope == SceneScope.Project)
            {
                if (string.IsNullOrWhiteSpace(projectId))
                    return new(false, "usage.missingProject", "A project is required for project scope.");
                var project = await _store.Projects.GetByIdAsync(projectId.Trim(), cancellationToken).ConfigureAwait(false);
                if (project is null) return new(false, "project.notFound", $"Project '{projectId}' was not found.", ExitCode: AltaExitCodes.NotFound);

                if (writeToRepoConfig)
                {
                    var cur = _store.ConfigStore.LoadProjectAppearance(project.ProjectPath) ?? ScopedAppearance.Empty;
                    // Inside a project's own .alta/config.toml, store project:<id> rather than machine-specific project IDs.
                    var repoSceneRef = resolved is { Scope: SceneScope.Project } ? $"project:{resolved.Id}" : canonical;
                    var next = new ScopedAppearance(
                        Scene: clearToInherit ? null : repoSceneRef ?? cur.Scene,
                        MatchSceneTheme: matchSceneTheme ?? cur.MatchSceneTheme,
                        Theme: cur.Theme,
                        Darker: cur.Darker,
                        ColorScheme: cur.ColorScheme,
                        TimelineOpacity: clearTimelineOpacity ? null : timelineOpacity ?? cur.TimelineOpacity,
                        PromptOpacity: clearPromptOpacity ? null : promptOpacity ?? cur.PromptOpacity).Sanitized();
                    _store.ConfigStore.SaveProjectAppearance(project.ProjectPath, next);
                }
                else
                {
                    var cur = project.Appearance ?? ScopedAppearance.Empty;
                    var next = new ScopedAppearance(
                        Scene: clearToInherit ? null : canonical ?? cur.Scene,
                        MatchSceneTheme: matchSceneTheme ?? cur.MatchSceneTheme,
                        Theme: cur.Theme,
                        Darker: cur.Darker,
                        ColorScheme: cur.ColorScheme,
                        TimelineOpacity: clearTimelineOpacity ? null : timelineOpacity ?? cur.TimelineOpacity,
                        PromptOpacity: clearPromptOpacity ? null : promptOpacity ?? cur.PromptOpacity).Sanitized();
                    var status = await _store.Projects.UpdateAppearanceAsync(project.Id, next, cancellationToken).ConfigureAwait(false);
                    if (status is not (ProjectSpacesStatus.Updated or ProjectSpacesStatus.Unchanged))
                        return new(false, "scene.applyFailed", $"Could not update project appearance ({status}).");
                }

                if (!clearToInherit || matchSceneTheme.HasValue || timelineOpacity.HasValue || promptOpacity.HasValue)
                    _store.MarkScopedAppearanceConfigured();
                _store.Notify("selection", canonical);
                return new(true, Entry: resolved, Detail: canonical ?? "inherit");
            }

            return new(false, "usage.invalidScope", "Scope must be space or project.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new(false, "scene.applyFailed", ex.Message);
        }
    }

    public async Task<AltaSceneExportResult> ExportToSkillAsync(
        string reference, string skillName, bool projectScope, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        var entry = await _store.ResolveAsync(reference, spaceId, projectId, cancellationToken).ConfigureAwait(false);
        if (entry is null) return new(false, "scene.notFound", $"No scene matched '{reference}'.");

        try
        {
            string skillsRoot;
            if (projectScope)
            {
                if (string.IsNullOrWhiteSpace(projectId))
                    return new(false, "usage.missingProject", "A project is required when exporting with --scope project.");
                var project = await _store.Projects.GetByIdAsync(projectId.Trim(), cancellationToken).ConfigureAwait(false);
                if (project is null) return new(false, "project.notFound", $"Project '{projectId}' was not found.");
                skillsRoot = Path.Combine(project.ProjectPath, ".alta", "skills");
            }
            else
            {
                skillsRoot = Path.Combine(_store.Options.GlobalRoot, "skills");
            }

            var (skillFolder, sceneFolder, createdDoc) = await _store.Catalog.ExportToSkillAsync(entry, skillsRoot, skillName, cancellationToken).ConfigureAwait(false);
            _store.Notify("catalog", SceneRef.Skill(skillName, entry.Id).Canonical);
            return new(true, SkillName: skillName, SkillFolder: skillFolder, SceneFolder: sceneFolder,
                SkillSceneRef: SceneRef.Skill(skillName, entry.Id).Canonical, CreatedSkillDoc: createdDoc);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new(false, "scene.exportFailed", ex.Message);
        }
    }

    public async Task<AltaSceneOperationResult> ImportAsync(
        string sourceReference, SceneScope targetScope, string? targetId, string? spaceId, string? projectId, CancellationToken cancellationToken = default)
    {
        var source = await _store.ResolveAsync(sourceReference, spaceId, projectId, cancellationToken).ConfigureAwait(false);
        if (source is null) return new(false, "scene.notFound", $"No scene matched '{sourceReference}'.", ExitCode: AltaExitCodes.NotFound);

        try
        {
            var project = targetScope == SceneScope.Project && !string.IsNullOrWhiteSpace(projectId)
                ? await _store.Projects.GetByIdAsync(projectId.Trim(), cancellationToken).ConfigureAwait(false)
                : null;
            var id = string.IsNullOrWhiteSpace(targetId) ? source.Id : targetId.Trim().ToLowerInvariant();
            var imported = await _store.Catalog.DuplicateAsync(source, targetScope, id, spaceId, project, cancellationToken: cancellationToken).ConfigureAwait(false);
            _store.Notify("catalog", imported.Ref.Canonical);
            return new(true, Entry: imported);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new(false, "scene.importFailed", ex.Message);
        }
    }
}
