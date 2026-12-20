using System.Security.Cryptography;
using System.Text;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Scenes;
using CodeAlta.Catalog.Skills;

namespace CodeAlta.Desktop.Scenes;

/// <summary>Change notification emitted when the scene catalog, scoped selections, trust, or session previews change.</summary>
/// <param name="Kind"><c>catalog</c>, <c>selection</c>, <c>trust</c>, <c>session-preview</c>, or <c>resync</c>.</param>
/// <param name="SceneRef">Affected scene reference when applicable.</param>
/// <param name="SessionId">Affected session id for ephemeral previews.</param>
internal sealed record SceneStoreChange(string Kind, string? SceneRef = null, string? SessionId = null);

/// <summary>Live effective appearance state reported by an open Desktop window for <c>alta scene current</c>.</summary>
internal sealed record ReportedWindowSceneState(
    string ViewLabel,
    string? SessionId,
    string? SpaceId,
    string? ProjectId,
    string SceneRef,
    string? SceneName,
    string SceneSource,
    string? UnresolvedSceneRef,
    string? UnresolvedReason,
    bool MatchSceneTheme,
    string Theme,
    bool Darker,
    string ColorScheme,
    string Motion,
    bool CustomOpacity,
    int TimelineOpacity,
    int PromptOpacity,
    string BaselineTheme,
    bool BaselineDarker,
    string BaselineColorScheme,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Thread-safe Desktop host coordinator for customizable session scenes: owns <see cref="SceneCatalog"/>,
/// <see cref="DesktopSceneResources"/>, <see cref="ScenePreviewCapturer"/>, LRU-bounded ephemeral per-session previews,
/// per-window reported effective states, optimistic revision tokens, and scoped selection/approval mutations.
/// </summary>
internal sealed class DesktopSceneStore
{
    /// <summary>Maximum number of concurrent ephemeral per-session scene previews held in memory (LRU).</summary>
    internal const int MaximumSessionPreviews = 64;

    /// <summary>Maximum number of reported window states retained.</summary>
    internal const int MaximumReportedWindows = 32;

    private readonly CatalogOptions _options;
    private readonly CodeAltaConfigStore _configStore;
    private readonly ProjectCatalog _projects;
    private readonly SpaceCatalog _spaces;
    private readonly DesktopShell _shell;
    private readonly SceneCatalog _catalog;
    private readonly DesktopSceneResources _resources;
    private readonly ScenePreviewCapturer _capturer = new();
    private readonly bool _scenesDisabled;
    private readonly string? _otherToolsHome;
    private volatile bool _scopedAppearanceConfigured;
    private readonly Lock _gate = new();
    private readonly LinkedList<(string SessionId, string CanonicalRef)> _previewOrder = new();
    private readonly Dictionary<string, LinkedListNode<(string SessionId, string CanonicalRef)>> _sessionPreviews = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ReportedWindowSceneState> _windowStates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised whenever scenes, selections, approvals, or session previews change.</summary>
    internal event Action<SceneStoreChange>? Changed;

    internal DesktopSceneStore(
        CatalogOptions options,
        CodeAltaConfigStore configStore,
        ProjectCatalog projects,
        SpaceCatalog spaces,
        SkillCatalog? skillCatalog,
        DesktopShell shell,
        DesktopSceneResources resources,
        bool scenesDisabled = false,
        string? builtInScenesRoot = null,
        string? otherToolsHome = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configStore);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(spaces);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(resources);
        _options = options;
        _configStore = configStore;
        _projects = projects;
        _spaces = spaces;
        _shell = shell;
        _resources = resources;
        _scenesDisabled = scenesDisabled;
        _otherToolsHome = otherToolsHome;
        _catalog = new SceneCatalog(
            options,
            configStore,
            skillCatalog,
            builtInScenesRoot: builtInScenesRoot ?? ResolveBuiltInScenesRoot());
    }

    /// <summary>Gets whether scenes were disabled unconditionally via <c>--no-scenes</c>.</summary>
    internal bool ScenesDisabledByFlag => _scenesDisabled;

    /// <summary>Gets whether scenes are disabled either by <c>--no-scenes</c> or the user's safe-reset kill switch.</summary>
    internal bool ScenesDisabled => _scenesDisabled || _shell.Preferences.ScenesDisabled;

    /// <summary>
    /// Fast, zero-disk-scan check indicating whether any scene or scoped appearance is configured. When <see langword="false"/>,
    /// the frontend skips eager <c>scenes.resolve</c> / <c>scenes.list</c> / <c>scenes.reportEffective</c> work on tab mounts.
    /// </summary>
    internal bool HasConfiguredScenes()
    {
        if (ScenesDisabled) return false;
        if (!string.Equals(_shell.Preferences.Scene, ScopedAppearance.SceneNone, StringComparison.OrdinalIgnoreCase)) return true;
        if (_scopedAppearanceConfigured) return true;
        lock (_gate)
        {
            if (_sessionPreviews.Count > 0) return true;
        }

        return File.Exists(_options.SceneTrustPath);
    }

    /// <summary>Records that at least one space, project, or repository appearance setting exists.</summary>
    internal void MarkScopedAppearanceConfigured() => _scopedAppearanceConfigured = true;

    /// <summary>Seeds the cheap configured-scenes hint from already-loaded space and project metadata.</summary>
    internal async Task InitializeConfiguredHintAsync(CancellationToken cancellationToken)
    {
        if (ScenesDisabled) return;
        try
        {
            var spaces = await _spaces.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (spaces.Any(static s => s.Settings.Appearance is { IsEmpty: false }))
            {
                _scopedAppearanceConfigured = true;
                return;
            }

            var readable = await _projects.LoadReadableAsync(cancellationToken).ConfigureAwait(false);
            if (readable.Projects.Any(static p => p.Appearance is { IsEmpty: false } || p.InheritedAppearance is { IsEmpty: false }))
            {
                _scopedAppearanceConfigured = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException) { }
    }

    /// <summary>Gets the underlying headless catalog.</summary>
    internal SceneCatalog Catalog => _catalog;

    /// <summary>Gets the hardened asset provider serving <c>/_scenes/&lt;token&gt;</c>.</summary>
    internal DesktopSceneResources Resources => _resources;

    /// <summary>Gets the desktop shell owning global scene preferences.</summary>
    internal DesktopShell Shell => _shell;

    /// <summary>Gets the profile options.</summary>
    internal CatalogOptions Options => _options;

    /// <summary>Gets the project catalog.</summary>
    internal ProjectCatalog Projects => _projects;

    /// <summary>Gets the space catalog.</summary>
    internal SpaceCatalog Spaces => _spaces;

    /// <summary>Gets the config store.</summary>
    internal CodeAltaConfigStore ConfigStore => _configStore;

    /// <summary>Resolves the built-in scenes folder (dev source tree first so checkout runs stay outside gitignored bin/, else shipped <c>content/scenes</c>).</summary>
    internal static string? ResolveBuiltInScenesRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var devSource = Path.Combine(dir.FullName, "CodeAlta", "BuiltinScenes");
            if (Directory.Exists(devSource)) return devSource;
        }

        var shipped = Path.Combine(baseDir, "content", "scenes");
        return Directory.Exists(shipped) ? shipped : shipped;
    }

    /// <summary>Resolves the Desktop-only built-in skills root (dev source tree first so checkout runs avoid gitignored bin/, else shipped <c>content/skills</c>).</summary>
    internal static string? ResolveDesktopBuiltInSkillsRoot()
    {
        var baseDir = AppContext.BaseDirectory;
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            var devSource = Path.Combine(dir.FullName, "CodeAlta", "BuiltinSkills");
            if (Directory.Exists(devSource)) return devSource;
        }

        var shipped = Path.Combine(baseDir, "content", "skills");
        if (Directory.Exists(shipped)) return shipped;

        return null;
    }

    /// <summary>Lists scenes visible for the requested space and project.</summary>
    internal async Task<SceneCatalogListing> ListAsync(string? spaceId, string? projectId, CancellationToken cancellationToken)
    {
        var context = await BuildDiscoveryContextAsync(spaceId, projectId, cancellationToken).ConfigureAwait(false);
        return await _catalog.ListAsync(context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves a scene reference in the requested space and project context.</summary>
    internal async Task<SceneCatalogEntry?> ResolveAsync(string? reference, string? spaceId, string? projectId, CancellationToken cancellationToken)
    {
        var context = await BuildDiscoveryContextAsync(spaceId, projectId, cancellationToken).ConfigureAwait(false);
        return await _catalog.ResolveAsync(reference, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets the ephemeral session preview ref for <paramref name="sessionId"/>, or <see langword="null"/> when none is set.</summary>
    internal string? GetSessionPreview(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        lock (_gate)
        {
            if (!_sessionPreviews.TryGetValue(sessionId.Trim(), out var node)) return null;
            _previewOrder.Remove(node);
            _previewOrder.AddLast(node);
            return node.Value.CanonicalRef;
        }
    }

    /// <summary>Sets or clears an ephemeral per-session scene preview (LRU-bounded to <see cref="MaximumSessionPreviews"/>).</summary>
    internal bool SetSessionPreview(string sessionId, string? canonicalRef)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        var key = sessionId.Trim();
        string? evictedSession = null;
        lock (_gate)
        {
            if (canonicalRef is null)
            {
                if (_sessionPreviews.Remove(key, out var existing))
                    _previewOrder.Remove(existing);
            }
            else
            {
                if (_sessionPreviews.TryGetValue(key, out var existing))
                {
                    existing.Value = (key, canonicalRef);
                    _previewOrder.Remove(existing);
                    _previewOrder.AddLast(existing);
                }
                else
                {
                    if (_sessionPreviews.Count >= MaximumSessionPreviews && _previewOrder.First is { } oldest)
                    {
                        evictedSession = oldest.Value.SessionId;
                        _previewOrder.RemoveFirst();
                        _sessionPreviews.Remove(evictedSession);
                    }

                    var node = _previewOrder.AddLast((key, canonicalRef));
                    _sessionPreviews[key] = node;
                }
            }
        }

        if (evictedSession is not null) Notify("session-preview", null, evictedSession);
        Notify("session-preview", canonicalRef, key);
        return true;
    }

    /// <summary>Clears any ephemeral preview associated with a closed or deleted session.</summary>
    internal void ForgetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var key = sessionId.Trim();
        bool removed;
        lock (_gate)
        {
            if (_sessionPreviews.Remove(key, out var node))
            {
                _previewOrder.Remove(node);
                removed = true;
            }
            else
            {
                removed = false;
            }
        }

        if (removed) Notify("session-preview", null, key);
    }

    /// <summary>Records the live effective appearance reported by an open Desktop window.</summary>
    internal void ReportWindowState(ReportedWindowSceneState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            if (!_windowStates.ContainsKey(state.ViewLabel) && _windowStates.Count >= MaximumReportedWindows)
            {
                var oldestKey = _windowStates.OrderBy(static kv => kv.Value.UpdatedAtUtc).Select(static kv => kv.Key).FirstOrDefault();
                if (oldestKey is not null) _windowStates.Remove(oldestKey);
            }

            _windowStates[state.ViewLabel] = state;
        }
    }

    /// <summary>Removes a closed window's reported appearance state.</summary>
    internal void ForgetWindow(string viewLabel)
    {
        if (string.IsNullOrWhiteSpace(viewLabel)) return;
        lock (_gate) _windowStates.Remove(viewLabel.Trim());
    }

    /// <summary>Finds the most recent live reported window state matching <paramref name="sessionId"/>, or <see langword="null"/> if not shown.</summary>
    internal ReportedWindowSceneState? FindReportedWindowForSession(string? sessionId)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                return _windowStates.Values
                    .Where(s => string.Equals(s.SessionId, sessionId.Trim(), StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(static s => s.UpdatedAtUtc)
                    .FirstOrDefault();
            }

            return _windowStates.TryGetValue(Windows.DesktopWindows.MainLabel, out var main)
                ? main
                : _windowStates.Values.OrderByDescending(static s => s.UpdatedAtUtc).FirstOrDefault();
        }
    }

    /// <summary>Gets the main window's reported baseline theme/darker/scheme if available, else dark/false/blueprint.</summary>
    internal (string Theme, bool Darker, string ColorScheme) GetBaselineAppearance()
    {
        lock (_gate)
        {
            if (_windowStates.TryGetValue(Windows.DesktopWindows.MainLabel, out var main))
                return (main.BaselineTheme, main.BaselineDarker, main.BaselineColorScheme);
            if (_windowStates.Values.OrderByDescending(static s => s.UpdatedAtUtc).FirstOrDefault() is { } any)
                return (any.BaselineTheme, any.BaselineDarker, any.BaselineColorScheme);
        }

        return ("dark", false, "blueprint");
    }

    /// <summary>Computes a deterministic optimistic-concurrency revision token for global scene preferences.</summary>
    internal string ComputeGlobalRevision() => ComputeGlobalRevision(_shell.Preferences);

    internal static string ComputeGlobalRevision(DesktopPreferences p)
    {
        var payload = $"{p.Scene}|{p.ScenesDisabled}|{p.MatchSceneTheme}|{p.SceneMotion}|{p.SceneCustomOpacity}|{p.SceneTimelineOpacity}|{p.ScenePromptOpacity}";
        return ShortDigest(payload);
    }

    /// <summary>Computes an optimistic-concurrency revision token for a scoped appearance.</summary>
    internal static string ComputeAppearanceRevision(ScopedAppearance? appearance)
        => appearance is null or { IsEmpty: true } ? "empty" : appearance.ComputeContentDigest()[..16];

    private static string ShortDigest(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    /// <summary>Approves a repository's <c>[appearance]</c> block by content digest.</summary>
    internal void ApproveRepoAppearance(string projectRoot, string contentDigest)
    {
        _catalog.TrustStore.ApproveRepoAppearance(projectRoot, contentDigest);
        _scopedAppearanceConfigured = true;
        Notify("trust");
    }

    /// <summary>Approves a custom <c>shader.frag</c> by scene ref, path, and SHA-256.</summary>
    internal void ApproveCustomShader(SceneCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.CustomShaderSha256 is null || !entry.Assets.TryGetValue(SceneAssetRole.Shader, out var shader))
            return;
        _catalog.TrustStore.ApproveShader(entry.Ref.Canonical, shader.FullPath, entry.CustomShaderSha256);
        Notify("trust", entry.Ref.Canonical);
    }

    /// <summary>
    /// Captures and saves <c>preview.webp</c> for an editable scene after enforcing <c>--no-scenes</c> and custom
    /// shader approval state against a fresh re-validation of the scene folder.
    /// </summary>
    internal async Task<SceneCatalogEntry> CapturePreviewAsync(
        SceneCatalogEntry entry,
        double? timeSeconds,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (ScenesDisabled)
            throw new InvalidOperationException("Session scenes are disabled.");
        if (!entry.IsEditable)
            throw new InvalidOperationException($"Scene '{entry.Ref}' is read-only.");

        // Re-validate from disk so trust and asset SHA-256 digests are fresh immediately before rendering.
        var validation = _catalog.ValidateFolder(entry.FolderPath, entry.TrustedScopeRoot);
        if (!validation.IsValid || validation.Descriptor is null)
            throw new InvalidDataException("Scene failed validation before capture: " + string.Join("; ", validation.Errors));

        var freshTrust = SceneTrustStatus.Trusted;
        if (validation.Descriptor.Shader is { IsCustom: true }
            && entry.Scope != SceneScope.BuiltIn
            && validation.Assets.TryGetValue(SceneAssetRole.Shader, out var shaderInfo))
        {
            freshTrust = _catalog.TrustStore.IsShaderApproved(entry.Ref.Canonical, shaderInfo.FullPath, shaderInfo.Sha256)
                ? SceneTrustStatus.Trusted
                : SceneTrustStatus.ApprovalRequired;
        }

        if (freshTrust != SceneTrustStatus.Trusted)
            throw new UnauthorizedAccessException("Custom shader must be approved before capturing a preview.");

        var freshEntry = entry with
        {
            Descriptor = validation.Descriptor,
            TrustStatus = freshTrust,
            CustomShaderSha256 = validation.CustomShaderSha256,
            Assets = validation.Assets,
            Warnings = validation.Warnings,
        };

        var webp = await _capturer.CaptureWebpAsync(freshEntry, timeSeconds, width, height, cancellationToken).ConfigureAwait(false);
        var updated = await _catalog.SetAssetAsync(freshEntry, SceneAssetRole.Preview, "preview.webp", webp, cancellationToken).ConfigureAwait(false);
        _resources.RevokeScene(entry.Ref.Canonical);
        Notify("catalog", updated.Ref.Canonical);
        return updated;
    }

    /// <summary>Notifies watchers after a catalog or selection mutation.</summary>
    internal void Notify(string kind, string? sceneRef = null, string? sessionId = null)
        => Changed?.Invoke(new SceneStoreChange(kind, sceneRef, sessionId));

    /// <summary>Notifies watchers that global or space scene preferences changed.</summary>
    internal void NotifyPreferencesChanged() => Notify("selection");

    internal async Task<SceneDiscoveryContext> BuildDiscoveryContextAsync(string? spaceId, string? projectId, CancellationToken cancellationToken)
    {
        var effectiveSpaceId = !string.IsNullOrWhiteSpace(spaceId) && SpaceDescriptor.IsValidId(spaceId.Trim())
            ? spaceId.Trim()
            : SpaceDescriptor.DefaultId;

        var allProjects = await _projects.LoadAsync(cancellationToken).ConfigureAwait(false);
        ProjectDescriptor? project = null;
        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var idsByPath = new Dictionary<string, string>(pathComparer);
        foreach (var p in allProjects)
        {
            if (!string.IsNullOrWhiteSpace(projectId) && string.Equals(p.Id, projectId.Trim(), StringComparison.OrdinalIgnoreCase))
                project = p;
            if (!string.IsNullOrWhiteSpace(p.ProjectPath))
            {
                var normPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.ProjectPath));
                idsByPath.TryAdd(normPath, p.Id);
            }
        }

        var space = await _spaces.GetAsync(effectiveSpaceId, cancellationToken).ConfigureAwait(false);
        var filter = SpaceFilter.Load(_configStore, effectiveSpaceId, space is null ? null : [space]);

        return new SceneDiscoveryContext(
            SpaceId: effectiveSpaceId,
            Project: project,
            SpaceFilter: filter,
            UserProfileRoot: _otherToolsHome,
            ProjectIdsByPath: idsByPath);
    }

    /// <summary>Loads the raw repository <c>[appearance]</c> and its approval status for <paramref name="project"/>.</summary>
    internal (ScopedAppearance? Appearance, string? Digest, bool Approved) LoadRepoAppearance(ProjectDescriptor? project)
    {
        if (project is null || string.IsNullOrWhiteSpace(project.ProjectPath)) return (null, null, false);
        var appearance = _configStore.LoadProjectAppearance(project.ProjectPath);
        if (appearance is null || appearance.IsEmpty) return (null, null, false);
        var digest = appearance.ComputeContentDigest();
        var approved = _catalog.TrustStore.IsRepoAppearanceApproved(project.ProjectPath, digest);
        return (appearance, digest, approved);
    }
}
