namespace CodeAlta.Catalog.Skills;

/// <summary>
/// Controls skill discovery, filtering, and validation.
/// </summary>
public sealed record SkillCatalogQuery
{
    /// <summary>
    /// Gets the discovery context used to resolve roots.
    /// </summary>
    public SkillDiscoveryContext Discovery { get; init; } = new();

    /// <summary>
    /// Gets an optional case-insensitive skill-name filter.
    /// </summary>
    public string? SkillName { get; init; }

    /// <summary>
    /// Gets normalized skill names disabled by global configuration.
    /// </summary>
    public IReadOnlyCollection<string> GlobalDisabledSkillNames { get; init; } = [];

    /// <summary>
    /// Gets normalized skill names disabled by project configuration.
    /// </summary>
    public IReadOnlyCollection<string> ProjectDisabledSkillNames { get; init; } = [];

    /// <summary>
    /// Gets what the space of the session has; <see langword="null"/> to list the skills of every space. A skill the
    /// space does not have is disabled, before and whatever the global and project enablement says, and whatever
    /// folder it comes from: a project cannot bring into a space a skill the space does not have.
    /// </summary>
    public SpaceFilter? Space { get; init; }

    /// <summary>
    /// Gets the scopes whose roots are read; <see langword="null"/> to read every root. The roots of the other scopes are
    /// not walked at all, and shadowing is applied among the skills of the roots read: a project skill is the same with or
    /// without the roots of the user, which never shadow it, while a skill of the user can be shadowed only when the roots
    /// of the project are read too.
    /// </summary>
    public IReadOnlySet<SkillScopeKind>? Scopes { get; init; }

    /// <summary>
    /// Gets the effective execution project root (for example, a session's active git worktree) used when
    /// substituting <c>${CLAUDE_PROJECT_DIR}</c> during activation. When omitted, activation falls back to the first
    /// root in <see cref="SkillDiscoveryContext.ProjectRoots"/>.
    /// </summary>
    public string? ExecutionProjectRoot { get; init; }

    /// <summary>
    /// Gets a value indicating whether disabled skills should be returned.
    /// </summary>
    public bool IncludeDisabled { get; init; }

    /// <summary>
    /// Gets a value indicating whether invalid skills should be returned.
    /// </summary>
    public bool IncludeInvalid { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether shadowed skills should be returned.
    /// </summary>
    public bool IncludeShadowed { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether untrusted skills should be returned.
    /// </summary>
    public bool IncludeUntrusted { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether only model-visible skills should be returned.
    /// </summary>
    public bool ModelVisibleOnly { get; init; }

    /// <summary>
    /// Builds the query of the skills a session can see: those of the user and of its project folders, filtered by
    /// its space, then by the global configuration and by the configuration of its project. Invalid, shadowed and
    /// untrusted skills are listed; what the model is offered narrows it with <see cref="ModelVisibleOnly"/>.
    /// </summary>
    /// <param name="configStore">The configuration store; <see langword="null"/> when the host keeps none, where nothing is disabled.</param>
    /// <param name="userCodeAltaRoot">The CodeAlta folder of the user; <see langword="null"/> to omit its skills.</param>
    /// <param name="userProfileRoot">The profile folder of the user; <see langword="null"/> to omit its common skills.</param>
    /// <param name="projectRoot">The folder of the project of the session, whose configuration disables skills; <see langword="null"/> for none.</param>
    /// <param name="otherProjectRoots">More folders whose skills the session sees; their configuration is not read.</param>
    /// <param name="space">What the space of the session has; <see langword="null"/> to list the skills of every space.</param>
    /// <returns>The query.</returns>
    /// <exception cref="InvalidDataException">A configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">A configuration file cannot be read.</exception>
    public static SkillCatalogQuery ForSession(
        CodeAltaConfigStore? configStore,
        string? userCodeAltaRoot,
        string? userProfileRoot,
        string? projectRoot,
        IEnumerable<string>? otherProjectRoots,
        SpaceFilter? space)
        => ForSession(configStore, userCodeAltaRoot, userProfileRoot, projectRoot, otherProjectRoots, space, projectSkillFolders: null);

    /// <summary>
    /// Builds the query of the skills a session can see, as
    /// <see cref="ForSession(CodeAltaConfigStore?, string?, string?, string?, IEnumerable{string}?, SpaceFilter?)"/> does,
    /// with the folders of skills the user added: those of every space (<c>[skills] folders</c> of the global
    /// configuration), those of the space (<see cref="SpaceFilter.SkillFolders"/>) and those of the project.
    /// </summary>
    /// <param name="configStore">The configuration store; <see langword="null"/> when the host keeps none, where nothing is disabled or added.</param>
    /// <param name="userCodeAltaRoot">The CodeAlta folder of the user; <see langword="null"/> to omit its skills.</param>
    /// <param name="userProfileRoot">The profile folder of the user; <see langword="null"/> to omit its common skills.</param>
    /// <param name="projectRoot">The folder of the project of the session, whose configuration disables skills; <see langword="null"/> for none.</param>
    /// <param name="otherProjectRoots">More folders whose skills the session sees; their configuration is not read.</param>
    /// <param name="space">What the space of the session has; <see langword="null"/> to list the skills of every space, without the folders of a space.</param>
    /// <param name="projectSkillFolders">The folders the user added for the project (<see cref="ProjectDescriptor.SkillFolders"/>); <see langword="null"/> for none.</param>
    /// <returns>The query.</returns>
    /// <exception cref="InvalidDataException">A configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">A configuration file cannot be read.</exception>
    public static SkillCatalogQuery ForSession(
        CodeAltaConfigStore? configStore,
        string? userCodeAltaRoot,
        string? userProfileRoot,
        string? projectRoot,
        IEnumerable<string>? otherProjectRoots,
        SpaceFilter? space,
        IEnumerable<string>? projectSkillFolders)
    {
        var roots = new List<string>();
        foreach (var root in (string.IsNullOrWhiteSpace(projectRoot) ? [] : new[] { projectRoot }).Concat(otherProjectRoots ?? []))
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var fullPath = Path.GetFullPath(root);
            if (!roots.Contains(fullPath, StringComparer.OrdinalIgnoreCase)) roots.Add(fullPath);
        }

        var effectiveProjectRoot = string.IsNullOrWhiteSpace(projectRoot) ? roots.FirstOrDefault() : Path.GetFullPath(projectRoot);

        return new SkillCatalogQuery
        {
            Discovery = new SkillDiscoveryContext
            {
                ProjectRoots = roots,
                UserCodeAltaRoot = userCodeAltaRoot,
                UserProfileRoot = userProfileRoot,
                OtherTools = configStore?.LoadOtherTools(userProfileRoot),
                AdditionalRoots = AddedSkillFolders.Roots(configStore?.LoadGlobalSkillFolders(), space?.SpaceId, space?.SkillFolders,
                    projectSkillFolders, userProfileRoot, userCodeAltaRoot, effectiveProjectRoot),
            },
            Space = space,
            GlobalDisabledSkillNames = (IReadOnlyCollection<string>?)configStore?.LoadGlobalDisabledSkillNames() ?? [],
            ProjectDisabledSkillNames = (IReadOnlyCollection<string>?)configStore?.LoadProjectDisabledSkillNames(effectiveProjectRoot) ?? [],
            IncludeInvalid = true,
            IncludeShadowed = true,
            IncludeUntrusted = true,
        };
    }

    /// <summary>
    /// Builds the query of the skills a session of a project can see, as
    /// <see cref="ForSession(CodeAltaConfigStore?, string?, string?, string?, IEnumerable{string}?, SpaceFilter?, IEnumerable{string}?)"/>
    /// does, with what the project takes from the descriptor: the skills of its folder, then those of the folders a
    /// sub-project inherits from (<see cref="ProjectResourceRoots"/>), the nearest winning on a name; the folders of skills
    /// added for it, else for its repository (<see cref="ProjectDescriptor.EffectiveSkillFolders"/>); and the skills that
    /// its configuration or the one of a folder it inherits from disables.
    /// </summary>
    /// <param name="configStore">The configuration store; <see langword="null"/> when the host keeps none, where nothing is disabled or added.</param>
    /// <param name="userCodeAltaRoot">The CodeAlta folder of the user; <see langword="null"/> to omit its skills.</param>
    /// <param name="userProfileRoot">The profile folder of the user; <see langword="null"/> to omit its common skills.</param>
    /// <param name="project">The project of the session; <see langword="null"/> for none.</param>
    /// <param name="otherProjectRoots">More folders whose skills the session sees, after those of the project; their configuration is not read.</param>
    /// <param name="space">What the space of the session has; <see langword="null"/> to list the skills of every space, without the folders of a space.</param>
    /// <returns>The query.</returns>
    /// <exception cref="InvalidDataException">A configuration file cannot be parsed.</exception>
    /// <exception cref="IOException">A configuration file cannot be read.</exception>
    public static SkillCatalogQuery ForProject(
        CodeAltaConfigStore? configStore,
        string? userCodeAltaRoot,
        string? userProfileRoot,
        ProjectDescriptor? project,
        IEnumerable<string>? otherProjectRoots,
        SpaceFilter? space)
    {
        var inherited = ProjectResourceRoots.Inherited(project);
        var query = ForSession(configStore, userCodeAltaRoot, userProfileRoot, project?.ProjectPath, [.. inherited, .. otherProjectRoots ?? []], space,
            project?.EffectiveSkillFolders);
        if (configStore is null || inherited.Count == 0) return query;
        var disabled = ReadInheritedDisabledSkillNames(inherited, configStore.LoadProjectDisabledSkillNames);
        disabled.UnionWith(query.ProjectDisabledSkillNames);
        return query with { ProjectDisabledSkillNames = disabled };
    }

    // Each inherited file can turn off names; no nearer file can turn them back on.
    internal static HashSet<string> ReadInheritedDisabledSkillNames(IReadOnlyList<string> roots, Func<string, IReadOnlyCollection<string>> read)
    {
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots) disabled.UnionWith(read(root));
        return disabled;
    }
}
