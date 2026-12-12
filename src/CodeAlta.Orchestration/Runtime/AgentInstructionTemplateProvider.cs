using System.Globalization;
using System.Text;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Catalog.Search;
using CodeAlta.Catalog.Skills;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>
/// Produces optional orchestration instruction overrides for agent sessions.
/// </summary>
public sealed class AgentInstructionTemplateProvider
{
    private readonly SkillCatalog? _skillCatalog;
    private readonly CatalogOptions? _catalogOptions;
    private readonly CodeAltaConfigStore? _configStore;
    private readonly SystemPromptBuilder _promptBuilder;
    private readonly AgentPromptCatalog _prompts;

    // Kept for the life of the provider, so that the reads of each prompt reuse what they parsed: the store of the file
    // of the catalog options, which the tiers are read from, and the spaces of the catalog.
    private CodeAltaConfigStore? _modelSettingsStore;
    private SpaceCatalog? _spaceCatalog;

    internal SessionDiscoveryScope? DiscoveryScope { get; }

    /// <summary>
    /// Gets or initializes whether the sessions work under the identity of their space, so that the Runtime Context
    /// says when its commits are signed off. False, the default: the sessions keep the user's usual settings.
    /// </summary>
    public bool AppliesSpaceIdentities { get; init; }

    /// <summary>
    /// Gets or initializes the folder the Runtime Context names for the scratchpad files of the sessions; null, the
    /// default, for the <c>scratchpad</c> folder of the state root.
    /// </summary>
    public string? ScratchpadRoot { get; init; }

    /// <summary>
    /// Gets or initializes whether the prompt of a session lists the skills it can use. True, the default; false for a run
    /// that does without skills.
    /// </summary>
    public bool ListsSkills { get; init; } = true;

    /// <summary>
    /// Gets or initializes whether the sessions read what other tools keep in the home folder of the user: the skills of
    /// <c>~/.agents/skills</c> and <c>~/.copilot/skills</c>, the agents of <c>~/.copilot/agents</c> and
    /// <c>~/.copilot/copilot-instructions.md</c>. True, the default; false for a separate profile, which reads none of them.
    /// </summary>
    public bool ReadsUserHome { get; init; } = true;

    /// <summary>
    /// Gets or initializes the parts of the workflow the prompts of the sessions leave out
    /// (<see cref="SystemPrompts.PromptFeatures"/>): none, the default, as in CodeAlta Desktop and TUI.
    /// </summary>
    public IReadOnlySet<string> DisabledPromptFeatures { get; init; } = System.Collections.Frozen.FrozenSet<string>.Empty;

    /// <summary>
    /// Gets the parts of the workflow the prompt of a session leaves out: those of the host, and those its options turn
    /// off. The sub-agents (<see cref="PromptFeatures.SubAgents"/>) follow the session alone: a session that cannot start
    /// sessions of its own is not told about them.
    /// </summary>
    /// <param name="host">The parts the host leaves out.</param>
    /// <param name="session">The session.</param>
    /// <returns>The parts the prompt of the session leaves out.</returns>
    internal static IReadOnlySet<string> SessionPromptFeatures(IReadOnlySet<string> host, SessionViewDescriptor session)
    {
        var subSessions = CodeAlta.Agent.AgentSessionOptions.Of(session.Options).SubSessions;
        if (subSessions != host.Contains(PromptFeatures.SubAgents)) return host;
        var features = new HashSet<string>(host, StringComparer.Ordinal);
        if (subSessions) features.Remove(PromptFeatures.SubAgents);
        else features.Add(PromptFeatures.SubAgents);
        return features;
    }

    /// <summary>
    /// Gets the home folder whose resources of other tools the sessions read: the one of the discovery scope, else the one
    /// of the user; <see langword="null"/> when the sessions read none (<see cref="ReadsUserHome"/>).
    /// </summary>
    public string? UserHomeRoot => ReadsUserHome ? DiscoveryScope?.UserProfileRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : null;

    // The patterns over tool names the runtime gives a session (SessionRuntimeService.SetDisabledToolPatterns), expanded
    // over the built-in tools into the tools the session does without; none without a runtime.
    internal Func<string?, IReadOnlyList<string>>? SessionToolPatterns { get; set; }

    // The mode of Code Mode the runtime gives a session on a provider and a model (ISessionScriptRuns.CodeModeOf); off without a runtime.
    internal Func<string?, string?, string?, string>? CodeModeOf { get; set; }

    // When the headless run of the runtime ends (SessionRuntimeService.RunDeadline); null without a runtime or a limit.
    internal Func<DateTimeOffset?>? RunDeadline { get; set; }

    // Per-session frozen memory index snapshot (SessionRuntimeService.EnsureSessionMemorySnapshotAsync); null without a runtime.
    internal Func<SessionViewDescriptor, ProjectDescriptor?, string?, string?, CancellationToken, Task<string?>>? MemoryIndexOf { get; set; }

    // Optional repository key resolver for approved external instruction imports.
    internal Func<string?, CancellationToken, Task<string?>>? RepositoryKeyOf { get; set; }

    // Optional session process environment lookup for accurate Claude native instruction ownership resolution.
    internal Func<SessionViewDescriptor, ProjectDescriptor?, CancellationToken, Task<CodeAlta.Agent.AgentProcessEnvironment?>>? SessionEnvironmentOf { get; set; }

    /// <summary>Gets an optional provider of plugin-contributed agent prompt root folders.</summary>
    public Func<IReadOnlyList<string>>? PluginPromptRoots { get; init; }

    /// <summary>
    /// Gets how the prompt lists the skills of a session of a project and a space: <c>full</c> (every skill with its
    /// description), <c>compact</c> (names and titles) or <c>auto</c> (full within a context budget). Null, or a host whose
    /// agents cannot search the skills, keeps the full list: the short forms rely on <c>alta search</c>.
    /// </summary>
    public Func<ProjectDescriptor?, string?, string>? SkillPromptCatalog { get; init; }

    /// <summary>
    /// Gets the skills the prompt of a session lists first, with priority for their whole description, and marks
    /// <c>preferred="true"</c>: the skills used most in the last days, in their order. A name that is not a skill the session can
    /// use is left out, and at most <see cref="MaxPreferredSkills"/> are taken. The prompt is built at each send and compared with the
    /// one the session runs with: the host gives a session the same answer as long as its prompt must stay the same, so that provider
    /// prompt caches survive. Null prefers none.
    /// </summary>
    public Func<PreferredSkillsRequest, IReadOnlyList<string>>? PreferredSkills { get; init; }

    /// <summary>The most skills the prompt lists as preferred.</summary>
    public const int MaxPreferredSkills = 8;

    /// <summary>The line that says what the preferred skills are.</summary>
    public const string PreferredHint = "Skills marked `preferred=\"true\"` are the ones used most in this project over the last days: consider them first when one fits the task.";

    /// <summary>The effective search settings for this scope, when the host manages them.</summary>
    public Func<ProjectDescriptor?, string?, SearchSettings>? SkillCatalogSettings { get; init; }

    internal Func<string, string?, long?, long?>? SkillContextSize { get; set; }

    /// <summary>The legacy Auto title threshold (no longer used).</summary>
    [Obsolete("Auto now uses the configured context budget.")]
    public const int SkillTitlesThreshold = 12;

    /// <summary>Beyond this number of skills, explicit compact mode gives the count per scope and how to find them.</summary>
    public const int SkillCountsThreshold = 60;

    /// <summary>The line that tells agents how to find skills and tools by purpose.</summary>
    public const string SearchHint = "Find skills, tools, MCP tools and documentation by purpose with `alta search --kind skill,tool,mcp,doc <need>`.";

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentInstructionTemplateProvider"/> class.
    /// </summary>
    /// <param name="skillCatalog">Optional skill catalog used to advertise available skills.</param>
    /// <param name="catalogOptions">Optional catalog options used to resolve user/global skill and prompt roots.</param>
    /// <param name="contentLocator">Optional prompt content locator.</param>
    public AgentInstructionTemplateProvider(
        SkillCatalog? skillCatalog = null,
        CatalogOptions? catalogOptions = null,
        ISystemPromptContentLocator? contentLocator = null,
        CodeAltaConfigStore? configStore = null)
        : this(skillCatalog, catalogOptions, contentLocator, configStore, discoveryScope: null)
    {
    }

    /// <summary>Initializes instruction discovery with an optional explicit lexical scope.</summary>
    /// <param name="skillCatalog">Optional skill catalog.</param>
    /// <param name="catalogOptions">Optional catalog roots.</param>
    /// <param name="contentLocator">Optional prompt content locator.</param>
    /// <param name="configStore">Optional configuration store.</param>
    /// <param name="discoveryScope">Optional explicit discovery home and instruction ancestry boundary.</param>
    /// <remarks>Working and project paths are validated when building instructions; invalid scoped paths throw <see cref="ArgumentException"/> before prompt or skill discovery.</remarks>
    public AgentInstructionTemplateProvider(
        SkillCatalog? skillCatalog,
        CatalogOptions? catalogOptions,
        ISystemPromptContentLocator? contentLocator,
        CodeAltaConfigStore? configStore,
        SessionDiscoveryScope? discoveryScope)
    {
        DiscoveryScope = discoveryScope;
        _skillCatalog = skillCatalog;
        _catalogOptions = catalogOptions;
        _configStore = configStore ?? (catalogOptions is not null && !string.IsNullOrWhiteSpace(catalogOptions.GlobalRoot)
            ? new CodeAltaConfigStore(catalogOptions)
            : null);
        // The store made here is the one of the catalog options: the tiers are read through it too.
        if (configStore is null) _modelSettingsStore = _configStore;
        _promptBuilder = new SystemPromptBuilder(contentLocator);
        _prompts = new AgentPromptCatalog(contentLocator);
    }

    /// <summary>
    /// Builds the instruction bundle for a coordinator session.
    /// </summary>
    /// <param name="session">The active session view.</param>
    /// <param name="project">The owning project, if any.</param>
    /// <param name="model">The selected model id, if known.</param>
    /// <param name="selectedPromptName">The selected agent prompt name, if any.</param>
    /// <returns>The file-backed instruction bundle selected for the session.</returns>
    /// <exception cref="ArgumentException">A supplied scoped working or project path is invalid or outside the instruction boundary.</exception>
    public AgentInstructionBundle BuildCoordinatorInstructions(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        string? model = null,
        string? selectedPromptName = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var bundle = BuildPromptBundle(session, project, model, selectedPromptName);
        session.AgentPromptId = bundle.Manifest.Composition.AgentPromptName;
        return new AgentInstructionBundle
        {
            SystemMessage = bundle.SystemMessage,
            DeveloperInstructions = bundle.DeveloperInstructions,
            SessionInstructions = bundle.SessionInstructions,
            PromptBundle = bundle,
        };
    }

    /// <summary>
    /// Builds the instruction bundle for a coordinator session, as <see cref="BuildCoordinatorInstructions"/> does, waiting for
    /// the skills of the session without holding the thread.
    /// </summary>
    /// <param name="session">The active session view.</param>
    /// <param name="project">The owning project, if any.</param>
    /// <param name="model">The selected model id, if known.</param>
    /// <param name="selectedPromptName">The selected agent prompt name, if any.</param>
    /// <param name="cancellationToken">Cancels the listing of the skills.</param>
    /// <returns>The file-backed instruction bundle selected for the session.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A supplied scoped working or project path is invalid or outside the instruction boundary.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public Task<AgentInstructionBundle> BuildCoordinatorInstructionsAsync(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        string? model,
        string? selectedPromptName,
        CancellationToken cancellationToken)
        => BuildCoordinatorInstructionsAsync(session, project, model, selectedPromptName, sessionScratchpad: null, cancellationToken);

    /// <summary>
    /// Builds the instruction bundle for a coordinator session whose scratchpad file is in a folder of its own, as
    /// <see cref="BuildCoordinatorInstructionsAsync(SessionViewDescriptor, ProjectDescriptor?, string?, string?, CancellationToken)"/> does.
    /// </summary>
    /// <param name="session">The active session view.</param>
    /// <param name="project">The owning project, if any.</param>
    /// <param name="model">The selected model id, if known.</param>
    /// <param name="selectedPromptName">The selected agent prompt name, if any.</param>
    /// <param name="sessionScratchpad">
    /// The scratchpad folder of the session alone, which the Session Context names its scratchpad file in: the one a
    /// sandboxed session writes. Null for the scratchpad of every session.
    /// </param>
    /// <param name="cancellationToken">Cancels the listing of the skills.</param>
    /// <returns>The file-backed instruction bundle selected for the session.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A supplied scoped working or project path is invalid or outside the instruction boundary.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public Task<AgentInstructionBundle> BuildCoordinatorInstructionsAsync(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        string? model,
        string? selectedPromptName,
        string? sessionScratchpad,
        CancellationToken cancellationToken)
        => BuildCoordinatorInstructionsAsync(session, project, model, selectedPromptName, sessionScratchpad, providerKey: null, cancellationToken);

    internal async Task<AgentInstructionBundle> BuildCoordinatorInstructionsAsync(
        SessionViewDescriptor session, ProjectDescriptor? project, string? model, string? selectedPromptName,
        string? sessionScratchpad, string? providerKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ValidateDiscoveryPaths(session, project);
        var context = ResolvePromptContext(session, project);
        var skills = await ListSessionSkillsAsync(project, selectedPromptName ?? session.AgentPromptId, session.SessionKind, context, cancellationToken).ConfigureAwait(false);
        var resolvedProviderKey = providerKey ?? session.ResolvedProviderKey;
        var memoryIndexMarkdown = MemoryIndexOf is { } readMemory
            ? await readMemory(session, project, resolvedProviderKey, model, cancellationToken).ConfigureAwait(false)
            : null;
        var repositoryKey = RepositoryKeyOf is { } resolveRepoKey
            ? await resolveRepoKey(project?.ProjectPath ?? session.WorkingDirectory, cancellationToken).ConfigureAwait(false)
            : null;
        var sessionEnv = SessionEnvironmentOf is { } resolveEnv
            ? await resolveEnv(session, project, cancellationToken).ConfigureAwait(false)
            : null;
        var bundle = BuildPromptBundle(session, project, model, selectedPromptName, context, skills, sessionScratchpad, providerKey, memoryIndexMarkdown, repositoryKey, sessionEnv);
        session.AgentPromptId = bundle.Manifest.Composition.AgentPromptName;
        return new AgentInstructionBundle
        {
            SystemMessage = bundle.SystemMessage,
            DeveloperInstructions = bundle.DeveloperInstructions,
            SessionInstructions = bundle.SessionInstructions,
            PromptBundle = bundle,
        };
    }

    /// <summary>
    /// Builds the instruction bundle for a general scoped agent session.
    /// </summary>
    /// <param name="session">The active session view.</param>
    /// <param name="project">The owning project, if any.</param>
    /// <param name="model">The selected model id, if known.</param>
    /// <param name="selectedPromptName">The selected agent prompt name, if any.</param>
    /// <returns>The file-backed instruction bundle selected for the session.</returns>
    /// <exception cref="ArgumentException">A supplied scoped working or project path is invalid or outside the instruction boundary.</exception>
    public AgentInstructionBundle BuildGeneralInstructions(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        string? model = null,
        string? selectedPromptName = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var bundle = BuildPromptBundle(session, project, model, selectedPromptName);
        session.AgentPromptId = bundle.Manifest.Composition.AgentPromptName;
        return new AgentInstructionBundle
        {
            SystemMessage = bundle.SystemMessage,
            DeveloperInstructions = bundle.DeveloperInstructions,
            SessionInstructions = bundle.SessionInstructions,
            PromptBundle = bundle,
        };
    }

    /// <summary>Validates scoped paths before composing skills and file-backed prompt content.</summary>
    /// <exception cref="ArgumentException">A supplied scoped working or project path is invalid or outside the instruction boundary.</exception>
    private SystemPromptBundle BuildPromptBundle(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        string? model = null,
        string? selectedPromptName = null)
    {
        ValidateDiscoveryPaths(session, project);
        var context = ResolvePromptContext(session, project);
        // The prompt is built synchronously here: the skills are listed on this thread, which their cache answers at once
        // while nothing changed in their folders.
        var skills = ListSessionSkillsAsync(project, selectedPromptName ?? session.AgentPromptId, session.SessionKind, context, CancellationToken.None)
            .ConfigureAwait(false)
            .GetAwaiter()
            .GetResult();
        return BuildPromptBundle(session, project, model, selectedPromptName, context, skills);
    }

    // What the prompt of a session is built from beside the session itself: the tiers of the settings and its space.
    private sealed record PromptContext(ModelSettings Models, IReadOnlyList<SpaceDescriptor> Spaces, SpaceDescriptor Space, SpaceFilter SpaceResources, IReadOnlyList<AgentPromptDescriptor> Prompts, IReadOnlyList<string> PluginRoots);

    private PromptContext ResolvePromptContext(SessionViewDescriptor session, ProjectDescriptor? project)
    {
        var models = LoadModelSettings();
        var spaces = LoadSpaces();
        var spaceId = SpaceCatalog.ResolveSessionSpace(session.SpaceId, project, spaces);
        var spaceResources = SpaceFilter.Load(_configStore, spaceId, spaces);
        var space = spaces.First(space => string.Equals(space.Id, spaceId, StringComparison.Ordinal));
        var pluginRoots = PluginPromptRoots?.Invoke() ?? [];
        var prompts = _promptBuilder.ListPrompts(project?.ProjectPath, project, UserHomeRoot, _catalogOptions?.GlobalRoot, pluginRoots, _configStore?.LoadOtherTools(UserHomeRoot));
        return new PromptContext(models, spaces, space, spaceResources, prompts, pluginRoots);
    }

    private SystemPromptBundle BuildPromptBundle(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        string? model,
        string? selectedPromptName,
        PromptContext context,
        SessionSkills skills,
        string? sessionScratchpad = null,
        string? providerKey = null,
        string? memoryIndexMarkdown = null,
        string? repositoryKey = null,
        CodeAlta.Agent.AgentProcessEnvironment? sessionEnv = null)
    {
        var projectRoots = string.IsNullOrWhiteSpace(project?.ProjectPath)
            ? Array.Empty<string>()
            : [project.ProjectPath];
        var (models, spaces, space, spaceResources, prompts, pluginRoots) = context;
        // The tiers and the fallback of the space (its own, or the global ones), with the providers it has.
        var tiers = ModelTierScope.Of(models, space, spaceResources.Assignments);
        var attribution = space.Settings.Attribution ?? _configStore?.LoadGlobalAttributionSettings() ?? AttributionSettings.Default;
        var instructionSettings = _configStore?.LoadGlobalInstructionSettings() ?? InstructionSettings.Default;
        var resolvedProviderKey = providerKey ?? session.ResolvedProviderKey;
        var (delegateClaude, account) = ResolveClaudeInstructions(resolvedProviderKey, session, sessionEnv);
        return _promptBuilder.Build(new SystemPromptBuildRequest
        {
            ProviderKey = session.ResolvedProviderKey,
            ProviderType = session.ProviderId,
            ProtocolFamily = session.ProviderId,
            Model = model,
            Session = session,
            Project = project,
            SessionKind = session.SessionKind,
            EffectivePrompts = prompts,
            WorkingDirectory = session.WorkingDirectory,
            ProjectRoots = projectRoots,
            SelectedPromptName = selectedPromptName ?? session.AgentPromptId,
            PluginPromptRoots = pluginRoots,
            UserProfileRoot = UserHomeRoot,
            OtherTools = _configStore?.LoadOtherTools(UserHomeRoot),
            ReadsUserHome = ReadsUserHome,
            UserCodeAltaRoot = _catalogOptions?.GlobalRoot,
            InstanceStateRoot = _catalogOptions?.StateRoot,
            ScratchpadRoot = ScratchpadRoot,
            SessionScratchpad = sessionScratchpad,
            DiscoveryScope = DiscoveryScope,
            AvailableSkillsMarkdown = BuildSkillsDeveloperInstructions(session, project, spaceResources, skills.Available, providerKey ?? session.ResolvedProviderKey, model),
            ActiveSkillsMarkdown = skills.Active.Count == 0 ? null : string.Join("\n\n", skills.Active.Select(static activation => activation.Payload)),
            BoundSkillNames = [.. skills.Active.Select(static activation => activation.Descriptor.Name)],
            BoundSkills = [.. skills.Active.Select(static activation => FormatScopedBoundSkill(activation.Descriptor))],
            SpaceResources = spaceResources,
            DisabledTools = WithSessionPatterns(HostDisabledTools(space), session.SessionId),
            DisabledFeatures = SessionPromptFeatures(DisabledPromptFeatures, session),
            // The Runtime Context names the space only when there is another one than the default, where it tells something.
            Space = spaces.Count < 2 ? null : space,
            GitIdentity = AppliesSpaceIdentities ? space.Settings.Identity?.Git : null,
            // On by default: a host without a configuration file asks for the lines too.
            CommitCoAuthor = attribution.CoAuthor,
            CommitCoAuthorTrailer = attribution.CoAuthorTrailer,
            ExternalWritingInstruction = attribution.ExternalWriting ? attribution.ExternalWritingInstruction : null,
            ModelTiers = ModelTierResolver.DescribeForAgents(tiers.Tiers, tiers.IsProviderAvailable),
            ModelFallback = tiers.Fallback.Enabled,
            ModelResume = tiers.Fallback is { Enabled: true, OnQuota: true, Resume: true },
            // The provider and the model of this send, as its tools resolve them.
            CodeMode = CodeModeOf?.Invoke(session.SessionId, session.ResolvedProviderKey, model) ?? "off",
            RunDeadline = RunDeadline?.Invoke(),
            InstructionSettings = instructionSettings,
            ExcludeClaudeProjectInstructions = delegateClaude,
            ExcludeClaudeAccountInstructions = delegateClaude,
            ClaudeAccountFolder = account,
            ApprovedExternalInstructionImports = instructionSettings.GetApprovedImportsForProject(project?.ProjectPath ?? session.WorkingDirectory, repositoryKey),
            MemoryIndexMarkdown = memoryIndexMarkdown,
            PlansFolder = _configStore?.LoadEffectivePlansFolder(project?.ProjectPath),
        });
    }

    private (bool Delegate, string? Account) ResolveClaudeInstructions(string? providerKey, SessionViewDescriptor session,
        CodeAlta.Agent.AgentProcessEnvironment? sessionEnvironment)
    {
        var isClaude = string.Equals(session.ProviderId, "claude-code", StringComparison.OrdinalIgnoreCase);
        CodeAltaProviderDocument? definition = null;
        if (_configStore is not null && !string.IsNullOrWhiteSpace(providerKey))
        {
            try
            {
                definition = _configStore.LoadGlobalProviderDefinitions(includeDisabled: true)
                    .FirstOrDefault(p => string.Equals(p.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));
                if (definition is not null)
                {
                    isClaude = string.Equals(definition.ProviderType, "claude-code", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            {
            }
        }

        if (!isClaude) return (false, null);

        string? account = null;
        if (UserHomeRoot is { } home)
        {
            try
            {
                account = ClaudeInstructionOwnership.ResolveAccountFolder(definition?.ConfigDir, definition?.Env, sessionEnvironment, null, home);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                // Invalid provider paths are diagnosed at launch, not while previewing the prompt.
            }
        }

        var disabled = ClaudeInstructionOwnership.SettingsDisableClaudeMds(definition?.Arguments, account, session.WorktreeDirectory ?? session.WorkingDirectory)
            ?? ClaudeInstructionOwnership.IsNativeClaudeMdsDisabled(definition?.DisableClaudeMds == true, definition?.Env, sessionEnvironment);
        return (!disabled, account);
    }

    /// <summary>
    /// Works out the built-in tools a session does without, as its instructions do: those the user turns off for
    /// every session, those its space does without and the <c>disabled_tools</c> of its agent prompt.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="project">Its project, or <see langword="null"/>.</param>
    /// <param name="agentPromptId">Its agent prompt; <see langword="null"/> for the default one.</param>
    /// <returns>The names of the tools.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed.</exception>
    public IReadOnlySet<string> ResolveDisabledTools(SessionViewDescriptor session, ProjectDescriptor? project, string? agentPromptId)
    {
        ArgumentNullException.ThrowIfNull(session);
        var spaces = LoadSpaces();
        var spaceId = SpaceCatalog.ResolveSessionSpace(session.SpaceId, project, spaces);
        var disabled = new HashSet<string>(HostDisabledTools(spaces.First(space => string.Equals(space.Id, spaceId, StringComparison.Ordinal))), StringComparer.Ordinal);
        var prompt = _prompts.ResolvePrompt(new AgentPromptCatalogQuery
        {
            ProjectRoot = project?.ProjectPath,
            InheritedProjectRoots = ProjectResourceRoots.Inherited(project),
            ProjectPromptResourcesTrusted = project is not null,
            UserCodeAltaRoot = _catalogOptions?.GlobalRoot,
            UserProfileRoot = UserHomeRoot,
            OtherTools = _configStore?.LoadOtherTools(UserHomeRoot),
            PluginPromptRoots = PluginPromptRoots?.Invoke() ?? [],
        }, agentPromptId);
        disabled.UnionWith(prompt?.DisabledTools ?? []);
        disabled.UnionWith(SessionPatternTools(session.SessionId));
        return disabled;
    }

    // The tools the user turns off for every session, and those the space of the session does without.
    private IReadOnlySet<string> HostDisabledTools(SpaceDescriptor space)
    {
        var disabled = new HashSet<string>(_configStore?.LoadGlobalDisabledTools() ?? new HashSet<string>(), StringComparer.Ordinal);
        disabled.UnionWith(space.Settings.Tools?.Disabled ?? []);
        return disabled;
    }

    private IReadOnlySet<string> WithSessionPatterns(IReadOnlySet<string> disabled, string? sessionId)
    {
        var fromPatterns = SessionPatternTools(sessionId);
        if (fromPatterns.Count == 0) return disabled;
        var union = new HashSet<string>(disabled, StringComparer.Ordinal);
        union.UnionWith(fromPatterns);
        return union;
    }

    private IReadOnlySet<string> SessionPatternTools(string? sessionId)
        => SessionToolPatterns?.Invoke(sessionId) is { Count: > 0 } patterns
            ? CodeAlta.Agent.AgentToolPatterns.Expand(CodeAlta.Agent.AgentToolPatterns.KnownToolNames, patterns)
            : new HashSet<string>();

    // The spaces of the catalog; the default one alone while the catalog keeps no space.
    private IReadOnlyList<SpaceDescriptor> LoadSpaces()
    {
        if (_catalogOptions is null || string.IsNullOrWhiteSpace(_catalogOptions.GlobalRoot) || !Directory.Exists(_catalogOptions.SpacesRoot))
        {
            return [SpaceDescriptor.CreateDefault()];
        }

        // Read on this thread: the prompt is built synchronously, and waiting on asynchronous reads would hold a second one.
        var spaces = Volatile.Read(ref _spaceCatalog);
        if (spaces is null)
        {
            spaces = new SpaceCatalog(new ProjectCatalog(_catalogOptions));
            spaces = Interlocked.CompareExchange(ref _spaceCatalog, spaces, null) ?? spaces;
        }

        return spaces.Load();
    }

    // The tiers of the settings; a file that cannot be read, or whose tiers are not valid, gives none.
    private ModelSettings LoadModelSettings()
    {
        if (_catalogOptions is null) return ModelSettings.Default;
        var store = Volatile.Read(ref _modelSettingsStore);
        if (store is null)
        {
            // A root that is not valid throws here at each build, as before.
            store = new CodeAltaConfigStore(_catalogOptions);
            store = Interlocked.CompareExchange(ref _modelSettingsStore, store, null) ?? store;
        }

        try { return store.LoadGlobalModelSettings(); }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return ModelSettings.Default;
        }
    }

    private void ValidateDiscoveryPaths(SessionViewDescriptor session, ProjectDescriptor? project)
    {
        if (DiscoveryScope is null)
        {
            return;
        }

        if (session.WorkingDirectory is not null)
        {
            DiscoveryScope.ValidateProjectPath(session.WorkingDirectory, nameof(session.WorkingDirectory));
        }

        if (project?.ProjectPath is not null)
        {
            DiscoveryScope.ValidateProjectPath(project.ProjectPath, nameof(project.ProjectPath));
        }
    }

    private sealed record SessionSkills(IReadOnlyList<SkillDescriptor> Available, IReadOnlyList<SkillActivation> Active);

    // Bindings belong to the prompt, never to the journal of manual skill activations.
    private async Task<SessionSkills> ListSessionSkillsAsync(
        ProjectDescriptor? project,
        string? promptName,
        string? sessionKind,
        PromptContext context,
        CancellationToken cancellationToken)
    {
        if (!ListsSkills || _skillCatalog is null || _catalogOptions is null)
        {
            return new([], []);
        }

        var query = SkillCatalogQuery.ForProject(
            _configStore,
            _catalogOptions.GlobalRoot,
            UserHomeRoot,
            project,
            otherProjectRoots: null,
            context.SpaceResources) with { IncludeInvalid = false, IncludeShadowed = false, IncludeUntrusted = false };
        var listed = await _skillCatalog.ListAsync(query, cancellationToken).ConfigureAwait(false);
        var selected = context.Prompts.FirstOrDefault(p => string.Equals(p.PromptName, promptName, StringComparison.OrdinalIgnoreCase))
            ?? SystemPromptBuilder.SelectFallback(context.Prompts, sessionKind, context.SpaceResources);
        var active = new List<SkillActivation>();
        foreach (var name in selected?.Skills ?? [])
        {
            // A binding is explicit: a skill hidden from model invocation can be bound, but a disabled,
            // untrusted, shadowed or out-of-space skill cannot.
            if (listed.Any(s => s.Name == name) && await _skillCatalog.ActivateAsync(query, name, cancellationToken).ConfigureAwait(false)
                is { Descriptor: { IsEnabled: true, IsTrusted: true, IsValid: true, IsShadowed: false } } activation)
                active.Add(activation);
        }
        return new([.. listed.Where(s => s.IsModelVisible && !active.Any(a => a.Descriptor.Name == s.Name))], active);
    }

    private string? BuildSkillsDeveloperInstructions(
        SessionViewDescriptor session,
        ProjectDescriptor? project,
        SpaceFilter space,
        IReadOnlyList<SkillDescriptor>? descriptors,
        string providerKey, string? model)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (descriptors is null || descriptors.Count == 0)
        {
            return null;
        }
        // The rank of each preferred skill that the session can use; the others have none.
        var preferredRanks = PreferredRanks(session, project, space.SpaceId, descriptors);
        bool IsPreferred(SkillDescriptor skill) => preferredRanks.ContainsKey(skill.Name);
        // Compact lists these in full. Auto spends its budget in the same order.
        bool InFull(SkillDescriptor skill) => skill.SourceKind == SkillSourceKind.Builtin || IsPreferred(skill);
        var ordered = descriptors
            .OrderBy(static skill => skill.SourceKind == SkillSourceKind.Builtin ? 0 : 1)
            .ThenBy(skill => preferredRanks.TryGetValue(skill.Name, out var rank) ? rank : int.MaxValue)
            .ThenBy(static skill => skill.Precedence)
            .ThenBy(static skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var builder = new StringBuilder();
        builder.AppendLine("Filesystem skills are available for this session.");
        builder.AppendLine("Activate a skill only when it clearly matches the current task.");
        builder.AppendLine("When the `alta` live tool is available, inspect skills with `alta skill list`/`alta skill show` and activate with `alta skill activate <skill-name>`; prefer the singular `skill` group over compatibility aliases.");
        if (preferredRanks.Count > 0)
        {
            builder.AppendLine(PreferredHint);
        }

        builder.AppendLine("When a skill is activated, relative paths inside that skill resolve against the skill root.");
        // The list depends only on what is installed and on the setting: it is the same from turn to turn, and
        // provider prompt caches survive.
        var settings = SkillCatalogSettings?.Invoke(project, space.SpaceId);
        var mode = settings?.PromptCatalog ?? SkillPromptCatalog?.Invoke(project, space.SpaceId) ?? SearchSettings.PromptCatalogFull;
        var shortForm = mode == SearchSettings.PromptCatalogCompact;
        var budget = int.MaxValue;
        if (mode == SearchSettings.PromptCatalogAuto)
        {
            // During a switch the descriptor still names the previous provider and its model.
            if (model is null && string.Equals(providerKey, session.ResolvedProviderKey, StringComparison.OrdinalIgnoreCase)) model = session.ModelId;
            var contextSize = SkillContextSize?.Invoke(providerKey, model, session.Options?.ContextSize);
            budget = (settings ?? _configStore?.LoadGlobalSearchSettings() ?? SearchSettings.Default).PromptCatalogBudget(contextSize);
        }
        if (shortForm)
        {
            builder.AppendLine(SearchHint);
            builder.AppendLine("Read a skill with `alta skill show <skill-name>` before you activate it.");
        }

        builder.AppendLine();
        var headerLength = builder.Length;
        if (shortForm && descriptors.Count > SkillCountsThreshold)
        {
            builder.AppendLine("<available_skills>");
            foreach (var descriptor in ordered.Where(InFull))
            {
                AppendSkill(builder, descriptor, IsPreferred(descriptor), PromptDescription(descriptor));
            }

            foreach (var group in descriptors.Where(skill => !InFull(skill)).GroupBy(static skill => ToLocationLabel(skill)).OrderBy(static group => group.Key, StringComparer.Ordinal))
            {
                builder.Append("  <scope location=\"").Append(EscapeXml(group.Key)).Append("\" count=\"")
                    .Append(group.Count().ToString(System.Globalization.CultureInfo.InvariantCulture)).AppendLine("\" />");
            }

            builder.Append("</available_skills>");
            return builder.ToString();
        }

        builder.AppendLine("<available_skills>");
        foreach (var descriptor in ordered)
        {
            AppendSkill(builder, descriptor, IsPreferred(descriptor), shortForm && !InFull(descriptor) ? ShortLine(descriptor) : PromptDescription(descriptor));
            if ((long)builder.Length + "</available_skills>".Length > budget)
            {
                builder.Length = headerLength;
                return BudgetedSkills(builder, ordered, preferredRanks, budget);
            }
        }

        builder.Append("</available_skills>");
        return builder.ToString();
    }

    // Under pressure paths and locations are less valuable than a description. Reserve room for names first,
    // then spend the remaining characters in rank order, starting with built-in and preferred skills.
    private static string BudgetedSkills(StringBuilder builder, List<SkillDescriptor> ordered, Dictionary<string, int> preferred, int budget)
    {
        const string end = "</available_skills>";
        builder.AppendLine("<available_skills>");
        var remaining = budget - builder.Length - end.Length;
        var rows = new List<(SkillDescriptor Skill, string Tag, string Full, string Text)>(ordered.Count);
        var shortened = 0;
        var omitted = 0;

        static string Summary(int shortCount, int omitCount) => string.Create(CultureInfo.InvariantCulture,
            $"{Environment.NewLine}Descriptions shortened: {shortCount}; skills omitted: {omitCount}. See `alta skill list` / `alta skill show <name>`.");

        // If removing the paths alone suffices, keep all descriptions and don't reserve a warning.
        long leanLength = 0;
        foreach (var skill in ordered)
        {
            var tag = $"  <skill name=\"{EscapeXml(skill.Name)}\"" + (preferred.ContainsKey(skill.Name) ? " preferred=\"true\"" : "");
            var full = EscapeXml(PromptDescription(skill));
            leanLength += (long)tag.Length + 1 + full.Length + "</skill>".Length + Environment.NewLine.Length;
            rows.Add((skill, tag, full, ""));
        }
        if (leanLength <= remaining)
        {
            foreach (var row in rows) builder.Append(row.Tag).Append('>').Append(row.Full).AppendLine("</skill>");
            return builder.Append(end).ToString();
        }

        remaining -= Summary(ordered.Count, ordered.Count).Length;
        rows.RemoveAll(row =>
        {
            var cost = row.Tag.Length + " />".Length + Environment.NewLine.Length;
            if (cost > remaining) { omitted++; return true; }
            remaining -= cost;
            return false;
        });

        var overhead = "></skill>".Length - " />".Length;
        void SetText(int index, string text)
        {
            var row = rows[index];
            remaining -= text.Length - row.Text.Length + (row.Text.Length == 0 ? overhead : 0);
            rows[index] = (row.Skill, row.Tag, row.Full, text);
        }

        // Give each ordinary skill a short identifying cue before upgrading cues to full descriptions.
        for (var i = 0; i < rows.Count; i++)
        {
            var skill = rows[i].Skill;
            var priority = skill.SourceKind == SkillSourceKind.Builtin || preferred.ContainsKey(skill.Name);
            var room = Math.Min(remaining - overhead, priority ? int.MaxValue : 100);
            if (room <= 0) continue;
            var full = rows[i].Full;
            if (full.Length <= room) SetText(i, full);
            else if (Cue(skill.Description, room) is { Length: > 0 } cue) SetText(i, cue);
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var full = row.Full;
            if (row.Text != full)
            {
                if (full.Length - row.Text.Length + (row.Text.Length == 0 ? overhead : 0) <= remaining)
                    SetText(i, full);
                else shortened++;
            }
            builder.Append(row.Tag);
            if (rows[i].Text.Length == 0) builder.AppendLine(" />");
            else builder.Append('>').Append(rows[i].Text).AppendLine("</skill>");
        }
        builder.Append(end);
        if (shortened + omitted > 0) builder.Append(Summary(shortened, omitted));
        return builder.ToString();
    }

    private static string Cue(string description, int room)
    {
        // Start at the applicability clause when there is one, even if it follows a generic introduction.
        var start = description.IndexOf("when ", StringComparison.OrdinalIgnoreCase);
        // Keep the beginning of that sentence, including qualifiers like "Never use when".
        var clause = start <= 0 ? 0 : description.AsSpan(0, start).LastIndexOfAny(".;:\n") + 1;
        var text = description.AsSpan(clause).Trim();
        var result = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            var escaped = EscapeXml(rune.ToString());
            if (escaped.Length > room - result.Length - 1) return result.Length == 0 ? "" : result.Append('…').ToString();
            result.Append(escaped);
        }
        return result.ToString();
    }

    private static string PromptDescription(SkillDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(descriptor.Frontmatter.WhenToUse))
        {
            return descriptor.Description;
        }

        var combined = $"{descriptor.Description} {descriptor.Frontmatter.WhenToUse}".Trim();
        return combined.Length <= 1536 ? combined : combined[..1535].TrimEnd() + "…";
    }

    private static void AppendSkill(StringBuilder builder, SkillDescriptor descriptor, bool preferred, string text)
    {
        builder.Append("  <skill name=\"")
            .Append(EscapeXml(descriptor.Name))
            .Append("\" preferred=\"")
            .Append(preferred ? "true" : "false")
            .Append("\" location=\"")
            .Append(EscapeXml(ToLocationLabel(descriptor)))
            .Append("\" path=\"")
            .Append(EscapeXml(descriptor.SkillFilePath))
            .Append('"');
        if (descriptor.Frontmatter.Paths.Count > 0)
        {
            builder.Append(" paths=\"")
                .Append(EscapeXml(string.Join(", ", descriptor.Frontmatter.Paths)))
                .Append('"');
        }

        builder.Append('>')
            .Append(EscapeXml(text))
            .AppendLine("</skill>");
    }

    // The preferred skills the host names, in its order, among the skills the session can use: at most MaxPreferredSkills.
    private Dictionary<string, int> PreferredRanks(SessionViewDescriptor session, ProjectDescriptor? project, string spaceId, IReadOnlyList<SkillDescriptor> descriptors)
    {
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (PreferredSkills is null)
        {
            return ranks;
        }

        var available = descriptors.Select(static skill => skill.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in PreferredSkills(new PreferredSkillsRequest(session.SessionId ?? string.Empty, project, spaceId)))
        {
            if (ranks.Count >= MaxPreferredSkills)
            {
                break;
            }

            if (available.Contains(name) && !ranks.ContainsKey(name))
            {
                ranks[name] = ranks.Count;
            }
        }

        return ranks;
    }

    // The one line of a skill in the short form: its title, or the start of its description when the title is its name.
    internal static string ShortLine(SkillDescriptor skill)
    {
        if (!string.IsNullOrWhiteSpace(skill.Title) && !string.Equals(skill.Title.Trim(), skill.Name, StringComparison.OrdinalIgnoreCase)) return skill.Title.Trim();
        var description = skill.Description.ReplaceLineEndings(" ").Trim();
        var end = description.IndexOf(". ", StringComparison.Ordinal);
        if (end > 0) description = description[..(end + 1)];
        return description.Length <= 100 ? description : description[..99].TrimEnd() + "…";
    }

    private static string FormatScopedBoundSkill(SkillDescriptor skill)
    {
        var source = skill.SourceKind switch
        {
            SkillSourceKind.ProjectAlta or SkillSourceKind.ProjectCommon or SkillSourceKind.ProjectClaude or SkillSourceKind.ProjectCopilot or SkillSourceKind.ProjectFolder => "project",
            SkillSourceKind.UserAlta or SkillSourceKind.UserCommon or SkillSourceKind.UserClaude or SkillSourceKind.UserCopilot or SkillSourceKind.UserFolder => "user",
            SkillSourceKind.Builtin => "builtin",
            SkillSourceKind.Plugin => "plugin",
            _ => null,
        };
        return source is null ? skill.Name : $"{source}/{skill.Name}";
    }

    private static string ToLocationLabel(SkillDescriptor skill)
    {
        return skill.MovedSkillsFolder is { } folder ? $"user {folder}" : skill.SourceKind switch
        {
            SkillSourceKind.ProjectAlta => "project .alta/skills",
            SkillSourceKind.ProjectCommon => "project .agents/skills",
            SkillSourceKind.UserAlta => "user ~/.alta/skills",
            SkillSourceKind.UserCommon => "user ~/.agents/skills",
            SkillSourceKind.ProjectClaude => "project .claude/skills",
            SkillSourceKind.UserClaude => "user ~/.claude/skills",
            SkillSourceKind.ProjectCopilot => "project .github/skills",
            SkillSourceKind.UserCopilot => "user ~/.copilot/skills",
            SkillSourceKind.UserFolder => "user added folder",
            SkillSourceKind.SpaceFolder => "space added folder",
            SkillSourceKind.ProjectFolder => "project added folder",
            SkillSourceKind.Plugin => "plugin",
            SkillSourceKind.Builtin => "builtin",
            _ => "temporary",
        };
    }

    private static string EscapeXml(string value)
        => value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

}
