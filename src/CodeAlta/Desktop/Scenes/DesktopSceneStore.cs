using CodeAlta.Catalog;
using CodeAlta.Catalog.Scenes;
using CodeAlta.Catalog.Skills;

namespace CodeAlta.Desktop.Scenes;

/// <summary>Change notification emitted when the scene catalog, scoped selections, trust, or session previews change.</summary>
/// <param name="Kind"><c>catalog</c>, <c>selection</c>, <c>trust</c>, or <c>session-preview</c>.</param>
/// <param name="SceneRef">Affected scene reference when applicable.</param>
/// <param name="SessionId">Affected session id for ephemeral previews.</param>
internal sealed record SceneStoreChange(string Kind, string? SceneRef = null, string? SessionId = null);

/// <summary>
/// Thread-safe Desktop host coordinator for customizable session scenes: owns <see cref="SceneCatalog"/>,
/// <see cref="DesktopSceneResources"/>, <see cref="ScenePreviewCapturer"/>, bounded ephemeral per-session previews,
/// and scoped selection/approval mutations across Global, Space, Project, and Session scopes.
/// </summary>
internal sealed class DesktopSceneStore
{
    /// <summary>Maximum number of concurrent ephemeral per-session scene previews held in memory.</summary>
    internal const int MaximumSessionPreviews = 64;

    private readonly CatalogOptions _options;
    private readonly CodeAltaConfigStore _configStore;
    private readonly ProjectCatalog _projects;
    private readonly SpaceCatalog _spaces;
    private readonly DesktopShell _shell;
    private readonly SceneCatalog _catalog;
    private readonly DesktopSceneResources _resources;
    private readonly ScenePreviewCapturer _capturer = new();
    private readonly bool _scenesDisabled;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _sessionPreviews = new(StringComparer.OrdinalIgnoreCase);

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
        string? builtInScenesRoot = null)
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
        _catalog = new SceneCatalog(
            options,
            configStore,
            skillCatalog,
            builtInScenesRoot: builtInScenesRoot ?? ResolveBuiltInScenesRoot());
    }

    /// <summary>Gets whether scenes were disabled for this host via <c>--no-scenes</c>.</summary>
    internal bool ScenesDisabled => _scenesDisabled;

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
        lock (_gate) return _sessionPreviews.TryGetValue(sessionId.Trim(), out var r) ? r : null;
    }

    /// <summary>Sets or clears an ephemeral per-session scene preview (bounded to <see cref="MaximumSessionPreviews"/>).</summary>
    internal bool SetSessionPreview(string sessionId, string? canonicalRef)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        var key = sessionId.Trim();
        lock (_gate)
        {
            if (canonicalRef is null)
            {
                _sessionPreviews.Remove(key);
            }
            else
            {
                if (!_sessionPreviews.ContainsKey(key) && _sessionPreviews.Count >= MaximumSessionPreviews)
                {
                    var oldest = _sessionPreviews.Keys.FirstOrDefault();
                    if (oldest is not null) _sessionPreviews.Remove(oldest);
                }

                _sessionPreviews[key] = canonicalRef;
            }
        }

        Notify("session-preview", canonicalRef, key);
        return true;
    }

    /// <summary>Clears any ephemeral preview associated with a closed or deleted session.</summary>
    internal void ForgetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        bool removed;
        lock (_gate) removed = _sessionPreviews.Remove(sessionId.Trim());
        if (removed) Notify("session-preview", null, sessionId.Trim());
    }

    /// <summary>Approves a repository's <c>[appearance]</c> block by content digest.</summary>
    internal void ApproveRepoAppearance(string projectRoot, string contentDigest)
    {
        _catalog.TrustStore.ApproveRepoAppearance(projectRoot, contentDigest);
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

    /// <summary>Captures and saves <c>preview.webp</c> for an editable scene.</summary>
    internal async Task<SceneCatalogEntry> CapturePreviewAsync(
        SceneCatalogEntry entry,
        double? timeSeconds,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        var webp = await _capturer.CaptureWebpAsync(entry, timeSeconds, width, height, cancellationToken).ConfigureAwait(false);
        var updated = await _catalog.SetAssetAsync(entry, SceneAssetRole.Preview, "preview.webp", webp, cancellationToken).ConfigureAwait(false);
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
        ProjectDescriptor? project = null;
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            project = await _projects.GetByIdAsync(projectId.Trim(), cancellationToken).ConfigureAwait(false);
        }

        SpaceFilter? filter = null;
        if (!string.IsNullOrWhiteSpace(spaceId) && SpaceDescriptor.IsValidId(spaceId.Trim()))
        {
            var space = await _spaces.GetAsync(spaceId.Trim(), cancellationToken).ConfigureAwait(false);
            if (space is not null)
            {
                filter = SpaceFilter.Load(_configStore, space.Id, [space]);
            }
        }

        return new SceneDiscoveryContext(
            SpaceId: string.IsNullOrWhiteSpace(spaceId) ? SpaceDescriptor.DefaultId : spaceId.Trim(),
            Project: project,
            SpaceFilter: filter,
            UserProfileRoot: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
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
