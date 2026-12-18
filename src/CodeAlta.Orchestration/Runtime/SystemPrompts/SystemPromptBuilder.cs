using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.Catalog;

namespace CodeAlta.Orchestration.Runtime.SystemPrompts;

/// <summary>
/// Builds file-backed CodeAlta system prompt bundles.
/// </summary>
public sealed class SystemPromptBuilder
{
    /// <summary>The trailer that names CodeAlta as a co-author of a commit of its agents, unless the user writes another.</summary>
    public const string CoAuthorTrailer = AttributionSettings.DefaultCoAuthorTrailer;

    // The line of the Runtime Context that asks for the trailer, beside those the harness of a provider asks for.
    internal static string CoAuthorLine(string trailer)
        => $"- Commit messages: end the message of every git commit you create with the trailer `{trailer}`, in its last paragraph with the other trailers. Add it beside the co-author or attribution lines your own tools ask for, never in place of them.";

    private const string DefaultName = "default";
    private const int MaximumSpaceDescriptionLength = 300;
    private static readonly string[] KnownTopLevelEntries = ["system", "agents"];
    private readonly ISystemPromptContentLocator _contentLocator;

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemPromptBuilder"/> class.
    /// </summary>
    /// <param name="contentLocator">Content locator used to resolve prompt roots.</param>
    public SystemPromptBuilder(ISystemPromptContentLocator? contentLocator = null)
    {
        _contentLocator = contentLocator ?? new FileSystemPromptContentLocator();
    }

    /// <summary>
    /// Builds a system prompt bundle from file-backed resources and generated runtime parts.
    /// </summary>
    /// <param name="request">Build inputs.</param>
    /// <returns>The composed prompt bundle.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when required prompt content is missing or invalid.</exception>
    /// <exception cref="ArgumentException">A supplied scoped working or project path is invalid or outside the instruction boundary.</exception>
    public SystemPromptBundle Build(SystemPromptBuildRequest request)
        => Build(request, new AgentInstructionFileReader());

    internal SystemPromptBundle Build(SystemPromptBuildRequest request, AgentInstructionFileReader instructionFiles)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(instructionFiles);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProviderKey);
        ArgumentNullException.ThrowIfNull(request.Session);
        ValidateDiscoveryPaths(request);

        var diagnostics = new List<SystemPromptDiagnostic>();
        var sources = SourcesOf(request);
        WarnIfInvalid("Claude Code", sources.Claude);
        WarnIfInvalid("GitHub Copilot", sources.Copilot);
        WarnIfInvalid("Shared skills", sources.Shared);

        void WarnIfInvalid(string name, OtherToolFolder tool)
        {
            if (tool.Error is { } error)
                diagnostics.Add(SystemPromptDiagnostic.Warning("invalid_other_tool_folder", $"{name}: {error} Check Settings > Other tools.", tool.Folder));
        }

        var projectRoot = NormalizeOptionalRoot(request.Project?.ProjectPath ?? FirstNonBlank(request.ProjectRoots));
        var roots = _contentLocator.GetRoots(new SystemPromptDiscoveryContext
        {
            UserProfileRoot = UserHomeOf(request),
            OtherTools = sources,
            UserCodeAltaRoot = request.UserCodeAltaRoot,
            ProjectRoot = projectRoot,
            InheritedProjectRoots = ProjectResourceRoots.Inherited(request.Project),
            ProjectPromptResourcesTrusted = projectRoot is not null,
        });

        ValidateRoots(roots, diagnostics);
        WarnForIgnoredFiles(roots, diagnostics);

        var composition = ResolveCompositionRequest(request);
        var prompts = request.EffectivePrompts ?? ListPrompts(projectRoot, request.Project, UserHomeOf(request), request.UserCodeAltaRoot, request.PluginPromptRoots, sources);
        var sessionKind = request.SessionKind ?? request.Session.SessionKind;
        var selected = prompts.FirstOrDefault(p => string.Equals(p.PromptName, composition.AgentPromptName, StringComparison.OrdinalIgnoreCase));
        if (selected is not null && !selected.IsSelectable(sessionKind))
            throw new InvalidOperationException(selected.IsAbstract ? $"Agent prompt '{selected.PromptName}' is abstract."
                : $"Agent prompt '{selected.PromptName}' does not target session kind '{PromptTargets.Normalize(sessionKind)}'.");
        if (selected is not null && request.SpaceResources is { } space && !space.Allows(SpaceResourceKind.Prompt, selected.PromptName))
            throw new ResourceNotInSpaceException(SpaceResourceKind.Prompt, selected.PromptName, space.SpaceId);
        var promptResolution = ResolveResource(roots, "agents", ".prompt.md", composition.AgentPromptName, diagnostics, SystemPromptResourceKind.AgentPrompt, pluginPromptRoots: request.PluginPromptRoots);
        if (promptResolution.Selected is null
            && SelectFallback(prompts, sessionKind, request.SpaceResources) is { } fallback
            && !string.Equals(composition.AgentPromptName, fallback.PromptName, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(SystemPromptDiagnostic.Warning("agent_prompt_fallback_default", $"Agent prompt 'agents/{composition.AgentPromptName}.prompt.md' was not found; using '{fallback.PromptName}'.", null));
            promptResolution = ResolveResource(roots, "agents", ".prompt.md", fallback.PromptName, diagnostics, SystemPromptResourceKind.AgentPrompt, pluginPromptRoots: request.PluginPromptRoots);
            composition = composition with { AgentPromptName = fallback.PromptName, AgentPromptReason = "fallback-default" };
        }

        if (promptResolution.Selected is null)
        {
            throw new InvalidOperationException($"Missing required agent prompt 'agents/{composition.AgentPromptName}.prompt.md'.");
        }

        // The agent prompts the selected one inherits come first, each as it is in effect; the files of the selected
        // prompt come last, so that what they set wins.
        var inherited = ResolveInherited(roots, composition.AgentPromptName, promptResolution, diagnostics, request.PluginPromptRoots);
        var composedApplied = inherited.SelectMany(static prompt => prompt.Resolution.Applied).Concat(promptResolution.Applied).ToArray();

        // What the session does without: what the host says (the user's settings, the space), and what the agent
        // prompt turns off, with the files it adds to and the prompts it inherits.
        var disabledTools = new HashSet<string>(request.DisabledTools ?? new HashSet<string>(), StringComparer.Ordinal);
        foreach (var applied in composedApplied)
        {
            disabledTools.UnionWith(applied.Resource.DisabledTools);
        }

        var selectedSystemOverride = NormalizeName(request.SelectedBaseName);
        var agentSystemPromptName = LastNonBlank(composedApplied.Select(static resource => resource.Resource.SystemPromptName));
        var selectedSystemName = selectedSystemOverride ?? agentSystemPromptName ?? DefaultName;
        var selectedSystemReason = selectedSystemOverride is not null
            ? "runtime"
            : agentSystemPromptName is not null
                ? $"agent:{composition.AgentPromptName}"
                : "default-name";
        var effectivePartOptions = SystemPromptPartOptions.Default;
        foreach (var applied in composedApplied)
        {
            effectivePartOptions = applied.Resource.PartOptions.MergeOver(effectivePartOptions);
        }

        effectivePartOptions = request.PartOptionsOverride?.MergeOver(effectivePartOptions) ?? effectivePartOptions;
        var systemResolution = ResolveResource(roots, "system", ".system-prompt.md", selectedSystemName, diagnostics, SystemPromptResourceKind.SystemPrompt);

        if (systemResolution.Selected is null)
        {
            throw new InvalidOperationException($"Missing required system prompt 'system/{selectedSystemName}.system-prompt.md'.");
        }

        var parts = new List<SystemPromptManifestPart>();
        var disabledFeatures = request.DisabledFeatures;
        var plansFolder = CodeAlta.Catalog.WorkItems.WorkItemFiles.NormalizePlansFolderOrDefault(request.PlansFolder);
        var conditionTools = ConditionTools(request, disabledTools);
        var systemMessage = ApplyConditions(systemResolution.Body!, conditionTools, disabledFeatures, plansFolder).Trim();
        foreach (var applied in systemResolution.Applied)
        {
            parts.Add(CreateResourcePart(applied.Resource, "system", selectedSystemName, "system", 100, applied.Status, applied.Replaces));
        }

        foreach (var skipped in systemResolution.Skipped)
        {
            parts.Add(CreateResourcePart(skipped.Resource, "system", selectedSystemName, "system", 100, skipped.Status, null));
        }

        var developerParts = new List<RenderedPromptPart>();
        foreach (var (name, resolution) in inherited)
        {
            foreach (var applied in resolution.Applied)
            {
                parts.Add(CreateResourcePart(applied.Resource, "agent_prompt", name, "developer", 300, applied.Status == "selected" ? "inherited" : applied.Status, applied.Replaces));
            }
        }

        foreach (var applied in promptResolution.Applied)
        {
            parts.Add(CreateResourcePart(applied.Resource, "agent_prompt", composition.AgentPromptName, "developer", 300, applied.Status, applied.Replaces));
        }

        var agentPromptBody = JoinPromptBodies(inherited.Select(static prompt => prompt.Resolution.Body!).Append(promptResolution.Body!));
        developerParts.Add(new RenderedPromptPart($"agents/{composition.AgentPromptName}", RenderSection("Agent Prompt", ApplyConditions(agentPromptBody, conditionTools, disabledFeatures, plansFolder))));
        foreach (var skipped in promptResolution.Skipped)
        {
            parts.Add(CreateResourcePart(skipped.Resource, "agent_prompt", composition.AgentPromptName, "developer", 300, skipped.Status, null));
        }

        composition = composition with { SystemPromptName = selectedSystemName, SystemPromptReason = selectedSystemReason, PartOptions = effectivePartOptions };

        // What is of this session alone (where it works, its parent, its scratchpad) is a part of its own, sent last: the
        // text before it is then the same for the sessions of a prompt, which the prompt cache of a provider serves to all.
        var sessionParts = new List<RenderedPromptPart>();
        if (composition.PartOptions.RuntimeContext)
        {
            var (shared, session) = BuildRuntimeContext(request, projectRoot, roots, disabledTools);
            AddGeneratedPart(developerParts, parts, "runtime.context", "runtime_context", "Runtime Context", 400, shared);
            if (session.Length > 0)
            {
                var part = AddGeneratedPart(sessionParts, parts, "session.context", "session_context", "Session Context", 900, session);
                parts[^1] = part with { Target = "session" };
            }
        }

        if (composition.PartOptions.ToolGuidance)
        {
            AddGeneratedPart(developerParts, parts, "tool.guidance", "tool_guidance", "Tool Guidance", 500, BuildToolGuidance(request));
            if (BuildCodeModeGuidance(request, disabledTools) is { } codeMode)
            {
                AddGeneratedPart(developerParts, parts, "tool.codemode", "code_mode", "Code Mode", 510, codeMode);
            }

            // The agent prompts are listed for a session that may switch to another one (Mode handoff).
            var agentPromptGuidance = IsOff(disabledFeatures, PromptFeatures.ModeHandoff) ? null : BuildAgentPromptGuidance(request, prompts, composition.AgentPromptName);
            if (!string.IsNullOrWhiteSpace(agentPromptGuidance))
            {
                AddGeneratedPart(developerParts, parts, "prompt.discovery", "agent_prompts", "Agent Prompts", 525, agentPromptGuidance);
            }
        }

        if (composition.PartOptions.Skills && !string.IsNullOrWhiteSpace(request.AvailableSkillsMarkdown))
        {
            AddGeneratedPart(developerParts, parts, "skills.available", "available_skills", "Available Skills", 550, request.AvailableSkillsMarkdown!);
        }

        if (composition.PartOptions.Skills && !string.IsNullOrWhiteSpace(request.ActiveSkillsMarkdown))
        {
            var activeSkills = ApplyVariables(request.ActiveSkillsMarkdown!, plansFolder);
            AddGeneratedPart(developerParts, parts, "skills.active", "active_skills", "Active Skills", 575, activeSkills);
        }

        if (composition.PartOptions.ProjectContext)
        {
            var projectContext = BuildProjectContext(request, projectRoot, diagnostics, instructionFiles, out var projectContextFiles, out var projectContextReceipts);
            if (!string.IsNullOrWhiteSpace(projectContext))
            {
                var projectPart = AddGeneratedPart(developerParts, parts, "project.context", "project_context", "Project Context", 600, projectContext);
                projectPart = projectPart with { SourcePaths = projectContextFiles, Receipts = projectContextReceipts };
                parts[^1] = projectPart;
            }
            else if (projectContextReceipts.Count > 0)
            {
                // Preserve audit receipts (for example, delegated native files or blocked imports) even when no text was injected.
                parts.Add(new SystemPromptManifestPart(
                    "project.context", "project_context", "Project Context", "developer", 600, "generated", null,
                    HashText(string.Empty), 0, projectContextReceipts.Any(r => r.Status == "delegated") ? "delegated" : "skipped", null, projectContextFiles)
                {
                    Receipts = projectContextReceipts,
                });
            }
        }

        diagnostics.AddRange(instructionFiles.Diagnostics.Select(static diagnostic =>
            SystemPromptDiagnostic.Warning("unreadable_project_context_file", diagnostic.Message, diagnostic.Path)));

        // Per-session persisted memory index snapshot goes in the session-specific suffix (order 950, after session.context)
        // so the shared developer prefix (orders 100..600) remains byte-identical across all sessions of a project.
        if (!IsOff(disabledFeatures, PromptFeatures.Memory) && !string.IsNullOrWhiteSpace(request.MemoryIndexMarkdown))
        {
            var memoryPart = AddGeneratedPart(sessionParts, parts, "memory.index", "memory_index", "Memory", 950, request.MemoryIndexMarkdown!);
            parts[^1] = memoryPart with { Target = "session" };
        }

        var developerInstructions = developerParts.Count == 0
            ? null
            : string.Join(Environment.NewLine + Environment.NewLine, developerParts.Select(static part => part.Markdown.Trim()));
        var sessionInstructions = sessionParts.Count == 0
            ? null
            : string.Join(Environment.NewLine + Environment.NewLine, sessionParts.Select(static part => part.Markdown.Trim()));
        var allDeveloperInstructions = sessionInstructions is null ? developerInstructions
            : developerInstructions is null ? sessionInstructions
            : developerInstructions + Environment.NewLine + Environment.NewLine + sessionInstructions;
        var statistics = SystemPromptStatistics.FromMessages(systemMessage, allDeveloperInstructions, parts);
        var effectiveHash = ComputeHash(systemMessage, allDeveloperInstructions, request.ProviderKey, request.ProviderType, request.ProtocolFamily, request.Model, "native-system-and-developer");
        var provider = new SystemPromptProviderMapping(
            request.ProviderKey,
            request.ProviderType,
            request.ProtocolFamily,
            request.Model,
            "native-system-and-developer",
            AppliedToProvider: true,
            Lossy: false,
            Notes: []);
        var manifest = new SystemPromptManifest(
            Version: 1,
            PromptId: CreatePromptId(effectiveHash),
            EffectivePromptHash: effectiveHash,
            Composition: composition.ToManifest(),
            Provider: provider,
            Parts: parts,
            Statistics: statistics,
            Diagnostics: diagnostics);

        return new SystemPromptBundle
        {
            SystemMessage = systemMessage,
            DeveloperInstructions = developerInstructions,
            SessionInstructions = sessionInstructions,
            EffectivePromptHash = effectiveHash,
            Manifest = manifest,
            Statistics = statistics,
            Diagnostics = diagnostics,
            BoundSkillNames = composition.PartOptions.Skills ? request.BoundSkillNames : [],
            BoundSkills = composition.PartOptions.Skills ? request.BoundSkills : [],
            DisabledTools = disabledTools.ToFrozenSet(StringComparer.Ordinal),
        };
    }

    // The text of a prompt file for the tools, features and variables of the session: the tools first, whose `else` would
    // otherwise be read as the one of a feature.
    private static string ApplyConditions(string text, IReadOnlySet<string> disabledTools, IReadOnlySet<string>? disabledFeatures, string plansFolder)
        => ApplyVariables(PromptFeatureConditions.Apply(PromptToolConditions.Apply(text, disabledTools), disabledFeatures), plansFolder);

    private static string ApplyVariables(string text, string plansFolder)
        => text.Contains("{{plans_folder}}", StringComparison.Ordinal)
            ? text.Replace("{{plans_folder}}", plansFolder, StringComparison.Ordinal)
            : text;

    // The tools the text of the prompt files is read for: a session has exec only in Code Mode, so the text written for it
    // is left out of the others, as for a tool turned off.
    private static IReadOnlySet<string> ConditionTools(SystemPromptBuildRequest request, HashSet<string> disabledTools)
        => request.CodeMode is "on" or "only" || disabledTools.Contains(PromptToolConditions.Exec)
            ? disabledTools
            : new HashSet<string>(disabledTools, StringComparer.Ordinal) { PromptToolConditions.Exec };

    private static bool IsOff(IReadOnlySet<string>? disabledFeatures, string feature)
        => disabledFeatures?.Contains(feature) == true;

    private static void ValidateRoots(SystemPromptContentRoots roots, List<SystemPromptDiagnostic> diagnostics)
    {
        if (!Directory.Exists(roots.ShippedPromptRoot))
        {
            diagnostics.Add(SystemPromptDiagnostic.Error("missing_shipped_content_root", $"Shipped prompt root '{roots.ShippedPromptRoot}' was not found.", roots.ShippedPromptRoot));
            throw new InvalidOperationException($"Shipped prompt root '{roots.ShippedPromptRoot}' was not found.");
        }

        var systemPath = Path.Combine(roots.ShippedPromptRoot, "system", "default.system-prompt.md");
        if (!File.Exists(systemPath))
        {
            diagnostics.Add(SystemPromptDiagnostic.Error("missing_shipped_system", $"Required shipped system prompt '{systemPath}' was not found.", systemPath));
            throw new InvalidOperationException($"Required shipped system prompt '{systemPath}' was not found.");
        }

        var promptPath = Path.Combine(roots.ShippedPromptRoot, "agents", "default.prompt.md");
        if (!File.Exists(promptPath))
        {
            diagnostics.Add(SystemPromptDiagnostic.Error("missing_shipped_prompt", $"Required shipped default agent prompt '{promptPath}' was not found.", promptPath));
            throw new InvalidOperationException($"Required shipped default agent prompt '{promptPath}' was not found.");
        }
    }

    private static void WarnForIgnoredFiles(SystemPromptContentRoots roots, List<SystemPromptDiagnostic> diagnostics)
    {
        foreach (var root in EnumerateExistingRoots(roots))
        {
            foreach (var directory in Directory.EnumerateDirectories(root.Path))
            {
                var name = Path.GetFileName(directory);
                if (!string.Equals(name, "system", StringComparison.OrdinalIgnoreCase) && !string.Equals(name, "agents", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(SystemPromptDiagnostic.Warning("ignored_unknown_prompt_folder", $"Ignoring unknown prompt resource folder '{directory}'.", directory));
                }
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(root.Path))
            {
                if (KnownTopLevelEntries.Contains(Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (File.Exists(entry))
                {
                    diagnostics.Add(SystemPromptDiagnostic.Warning("ignored_unknown_prompt_file", $"Ignoring unknown prompt resource file '{entry}'.", entry));
                }
            }

            WarnWrongSuffix(roots, root.Path, "system", ".system-prompt.md", diagnostics);
            WarnWrongSuffix(roots, root.Path, "agents", ".prompt.md", diagnostics);
        }
    }

    private static void WarnWrongSuffix(SystemPromptContentRoots roots, string root, string folder, string suffix, List<SystemPromptDiagnostic> diagnostics)
    {
        var directory = Path.Combine(root, folder);
        if (!roots.PrivatePlugins.Allows(directory) || !Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            if (!file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(SystemPromptDiagnostic.Warning("ignored_wrong_suffix", $"Ignoring prompt resource file with wrong suffix '{file}'.", file));
            }
        }
    }

    private static SystemPromptResolvedComposition ResolveCompositionRequest(SystemPromptBuildRequest request)
    {
        var selectedPromptName = NormalizeName(request.SelectedPromptName) ?? NormalizeName(request.SelectedInstructionName);
        return new SystemPromptResolvedComposition(
            SystemPromptName: DefaultName,
            SystemPromptReason: "default-name",
            AgentPromptName: selectedPromptName ?? DefaultName,
            AgentPromptReason: selectedPromptName is null ? "default-name" : "runtime",
            PartOptions: SystemPromptPartOptions.Default);
    }

    private static bool? ParseFrontmatterBool(string value, string field, string path, List<SystemPromptDiagnostic> diagnostics, ref bool hasErrors)
    {
        if (bool.TryParse(value, out var parsed))
        {
            return parsed;
        }

        diagnostics.Add(SystemPromptDiagnostic.Error("invalid_agent_prompt_frontmatter", $"Agent prompt '{path}' frontmatter field '{field}' must be true or false.", path));
        hasErrors = true;
        return null;
    }

    private static PromptCompositionMode? ParsePromptCompositionMode(IReadOnlyDictionary<string, string> frontmatter, string path, List<SystemPromptDiagnostic> diagnostics, ref bool hasErrors)
    {
        bool? appendFlag = null;
        if (frontmatter.TryGetValue("append", out var appendValue))
        {
            if (bool.TryParse(appendValue, out var append))
            {
                appendFlag = append;
            }
            else
            {
                diagnostics.Add(SystemPromptDiagnostic.Error("invalid_prompt_frontmatter", $"Prompt resource '{path}' frontmatter field 'append' must be true or false.", path));
                hasErrors = true;
                return null;
            }
        }

        PromptCompositionMode? mode = null;
        if (frontmatter.TryGetValue("mode", out var modeValue))
        {
            mode = NormalizeName(modeValue)?.ToLowerInvariant() switch
            {
                null or "replace" => PromptCompositionMode.Replace,
                "append" => PromptCompositionMode.Append,
                _ => null,
            };
            if (mode is null)
            {
                diagnostics.Add(SystemPromptDiagnostic.Error("invalid_prompt_frontmatter", $"Prompt resource '{path}' frontmatter field 'mode' must be 'replace' or 'append'.", path));
                hasErrors = true;
                return null;
            }
        }

        if (appendFlag is not null && mode is not null && appendFlag.Value != (mode.Value == PromptCompositionMode.Append))
        {
            diagnostics.Add(SystemPromptDiagnostic.Error("invalid_prompt_frontmatter", $"Prompt resource '{path}' frontmatter fields 'append' and 'mode' conflict.", path));
            hasErrors = true;
            return null;
        }

        return mode ?? (appendFlag == true ? PromptCompositionMode.Append : PromptCompositionMode.Replace);
    }

    /// <summary>Largest depth of agent prompts that inherit prompts that inherit.</summary>
    private const int MaximumInheritanceDepth = 16;

    // The agent prompts the selected one inherits (`inherit`), in the order of their text: the prompts each one
    // inherits come before it, and a prompt met twice comes once, at its first place. A prompt that would inherit the
    // prompt that inherits it, or one that no file has, is left out with a warning.
    private static IReadOnlyList<(string Name, ResourceResolution Resolution)> ResolveInherited(SystemPromptContentRoots roots, string self,
        ResourceResolution selected, List<SystemPromptDiagnostic> diagnostics, IReadOnlyList<string> pluginPromptRoots)
    {
        var order = new List<(string Name, ResourceResolution Resolution)>();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { self };
        void Visit(string name, int depth)
        {
            if (placed.Contains(name)) return;
            if (visiting.Contains(name) || depth > MaximumInheritanceDepth)
            {
                diagnostics.Add(SystemPromptDiagnostic.Warning("circular_inherited_prompt", $"Agent prompt '{name}' is not inherited again: it inherits the prompt that inherits it.", null));
                return;
            }

            var resolution = ResolveResource(roots, "agents", ".prompt.md", name, diagnostics, SystemPromptResourceKind.AgentPrompt, required: false, pluginPromptRoots: pluginPromptRoots);
            if (resolution.Selected is null)
            {
                diagnostics.Add(SystemPromptDiagnostic.Warning("missing_inherited_prompt", $"Inherited agent prompt 'agents/{name}.prompt.md' was not found.", null));
                return;
            }

            visiting.Add(name);
            foreach (var inherited in Inherits(resolution)) Visit(inherited, depth + 1);
            visiting.Remove(name);
            placed.Add(name);
            order.Add((name, resolution));
        }

        foreach (var name in Inherits(selected)) Visit(name, 1);
        return order;

        static IEnumerable<string> Inherits(ResourceResolution resolution)
            => resolution.Applied.SelectMany(static applied => applied.Resource.Inherits).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static ResourceResolution ResolveResource(SystemPromptContentRoots roots, string folder, string suffix, string name, List<SystemPromptDiagnostic> diagnostics, SystemPromptResourceKind resourceKind,
        bool required = true, IReadOnlyList<string>? pluginPromptRoots = null)
    {
        var candidates = EnumerateExistingRoots(roots, resourceKind == SystemPromptResourceKind.AgentPrompt ? pluginPromptRoots : null)
            .Where(root => roots.PrivatePlugins.Allows(Path.Combine(root.Path, folder, name + suffix)))
            .Select(root => LoadResource(root, folder, suffix, name, diagnostics, resourceKind))
            .Concat(resourceKind == SystemPromptResourceKind.AgentPrompt ? ExternalAgents(roots, name) : [])
            .Where(static resource => resource is not null)
            .Cast<PromptResource>()
            .OrderBy(static resource => resource.Precedence)
            .ToArray();
        if (candidates.Length == 0)
        {
            if (required) diagnostics.Add(SystemPromptDiagnostic.Error("missing_prompt_resource", $"Prompt resource '{folder}/{name}{suffix}' was not found.", null));
            return new ResourceResolution(null, null, [], []);
        }

        var selected = candidates[^1];
        if (!string.Equals(selected.SourceKind, "built-in", StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(SystemPromptDiagnostic.Warning($"active_{folder}_override", $"Active {folder} resource comes from {selected.SourceKind}: {selected.Path}", selected.Path));
        }

        var chainStart = FindCompositionChainStart(candidates);
        var applied = candidates.Skip(chainStart)
            .Select((resource, index) => new AppliedResource(
                resource,
                index == 0 ? "selected" : "appended",
                index == 0 && chainStart > 0 ? candidates[chainStart - 1].Path : null))
            .ToArray();
        var skipped = candidates.Take(chainStart)
            .Select(static resource => new SkippedResource(resource, "replaced"))
            .ToArray();
        var body = JoinPromptBodies(applied.Select(static resource => resource.Resource.Body));
        return new ResourceResolution(selected, body, applied, skipped);
    }

    // The agents of GitHub Copilot (`.github/agents`, `~/.copilot/agents`) and Claude Code (`.claude/agents`,
    // `~/.claude/agents`) with this id, below every prompt of CodeAlta: the text of the file is the agent prompt.
    private static IEnumerable<PromptResource?> ExternalAgents(SystemPromptContentRoots roots, string name)
    {
        foreach (var (kind, precedence, folder) in ExternalAgentFiles.Folders(roots))
        {
            if (roots.PrivatePlugins.Allows(folder) && ExternalAgentFiles.Read(kind, folder, name, roots.PrivatePlugins) is { } agent)
            {
                yield return new PromptResource(ToPromptSourceLabel(kind), precedence, agent.Path, agent.Body, agent.Description, agent.Name, null,
                    PartialSystemPromptPartOptions.Empty, HashText(agent.Body), PromptCompositionMode.Replace);
            }
        }
    }

    private static PromptResource? LoadResource(PromptRoot root, string folder, string suffix, string name, List<SystemPromptDiagnostic> diagnostics, SystemPromptResourceKind resourceKind)
    {
        var path = Path.Combine(root.Path, folder, name + suffix);
        if (!File.Exists(path))
        {
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(SystemPromptDiagnostic.Error("unreadable_prompt_resource", $"Prompt resource '{path}' could not be read: {ex.Message}", path));
            return null;
        }

        var (frontmatter, body) = SplitFrontmatter(text, path, diagnostics);
        var allowedFields = resourceKind == SystemPromptResourceKind.AgentPrompt
            ? new HashSet<string>(["name", "description", "system", "skills", "project_context", "runtime_context", "tool_guidance", "disabled_tools", "inherit", "abstract", "targets", "mode", "append", "version", "max_tokens", "id", "kind", "path"], StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(["description", "mode", "append", "version", "max_tokens", "id", "kind", "path"], StringComparer.OrdinalIgnoreCase);
        var partOptions = PartialSystemPromptPartOptions.Empty;
        var hasErrors = false;
        var mode = ParsePromptCompositionMode(frontmatter, path, diagnostics, ref hasErrors);
        foreach (var key in frontmatter.Keys)
        {
            if (!allowedFields.Contains(key))
            {
                diagnostics.Add(SystemPromptDiagnostic.Warning("unknown_frontmatter_field", $"Prompt resource '{path}' contains unknown frontmatter field '{key}'.", path));
            }
            else if (key is "id" or "kind" or "path")
            {
                diagnostics.Add(SystemPromptDiagnostic.Warning("derived_frontmatter_field", $"Prompt resource '{path}' frontmatter field '{key}' is ignored because kind/name/path are derived from the file location.", path));
            }
            else if (resourceKind == SystemPromptResourceKind.AgentPrompt)
            {
                switch (key.ToLowerInvariant())
                {
                    case "skills" when frontmatter[key].StartsWith('['):
                        partOptions = partOptions with { Skills = true };
                        break;
                    case "skills":
                        partOptions = partOptions with { Skills = ParseFrontmatterBool(frontmatter[key], key, path, diagnostics, ref hasErrors) };
                        break;
                    case "project_context":
                        partOptions = partOptions with { ProjectContext = ParseFrontmatterBool(frontmatter[key], key, path, diagnostics, ref hasErrors) };
                        break;
                    case "runtime_context":
                        partOptions = partOptions with { RuntimeContext = ParseFrontmatterBool(frontmatter[key], key, path, diagnostics, ref hasErrors) };
                        break;
                    case "tool_guidance":
                        partOptions = partOptions with { ToolGuidance = ParseFrontmatterBool(frontmatter[key], key, path, diagnostics, ref hasErrors) };
                        break;
                }
            }
        }

        if (hasErrors || mode is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            diagnostics.Add(SystemPromptDiagnostic.Error("empty_prompt_resource", $"Prompt resource '{path}' is empty.", path));
            return null;
        }

        var displayName = NormalizeName(frontmatter.GetValueOrDefault("name"));
        if (resourceKind == SystemPromptResourceKind.AgentPrompt && displayName is null && mode == PromptCompositionMode.Replace)
        {
            diagnostics.Add(SystemPromptDiagnostic.Error("missing_prompt_name", $"Agent prompt '{path}' is missing required frontmatter field 'name'.", path));
            return null;
        }

        var systemPromptName = resourceKind == SystemPromptResourceKind.AgentPrompt
            ? NormalizeName(frontmatter.GetValueOrDefault("system"))
            : null;
        PromptFileContent? agent = null;
        if (resourceKind == SystemPromptResourceKind.AgentPrompt)
        {
            try { agent = PromptFileFormat.Parse(PromptResourceKind.Agent, frontmatter, body); }
            catch (ArgumentException error)
            {
                diagnostics.Add(SystemPromptDiagnostic.Error("invalid_agent_prompt_frontmatter", error.Message, path));
                return null;
            }
        }
        var trimmed = body.Trim();
        return new PromptResource(root.SourceKind, root.Precedence, path, trimmed, frontmatter.GetValueOrDefault("description"), displayName, systemPromptName, partOptions, HashText(trimmed), mode.Value)
        {
            DisabledTools = agent?.DisabledTools ?? [],
            Inherits = agent?.Inherits ?? [],
        };
    }

    private static Dictionary<string, string> ParseFlatKeyValueFile(string text, List<SystemPromptDiagnostic> diagnostics, string path, bool allowFrontmatterDelimiters)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var list = new CodeAlta.Catalog.PromptFileFormat.BlockList();
        var lineNumber = 0;
        foreach (var rawLine in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            lineNumber++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (allowFrontmatterDelimiters && line == "---")
            {
                continue;
            }

            // The items of a block list below a key without a value (`inherit:` then `- default` lines).
            if (allowFrontmatterDelimiters && list.TryAdd(line))
            {
                continue;
            }

            list.Close(values);

            var colonIndex = line.IndexOf(':', StringComparison.Ordinal);
            if (colonIndex <= 0)
            {
                diagnostics.Add(SystemPromptDiagnostic.Error("invalid_yaml", $"File '{path}' has invalid key/value syntax on line {lineNumber}.", path));
                continue;
            }

            var key = line[..colonIndex].Trim();
            var rawValue = line[(colonIndex + 1)..].Trim();
            var value = allowFrontmatterDelimiters
                ? CodeAlta.Catalog.PromptFileFormat.DecodeScalar(rawValue)
                : rawValue.Trim('"', '\'');
            values[key] = value;
            if (allowFrontmatterDelimiters && rawValue.Length == 0)
            {
                list.Open(key);
            }
        }

        list.Close(values);
        return values;
    }

    private static (Dictionary<string, string> Frontmatter, string Body) SplitFrontmatter(string text, string path, List<SystemPromptDiagnostic> diagnostics)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), text);
        }

        var end = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        if (end < 0)
        {
            diagnostics.Add(SystemPromptDiagnostic.Error("invalid_frontmatter", $"Prompt resource '{path}' has unterminated frontmatter.", path));
            return (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), text);
        }

        var frontmatterText = normalized[4..end];
        var body = normalized[(end + 5)..];
        return (ParseFlatKeyValueFile(frontmatterText, diagnostics, path, allowFrontmatterDelimiters: true), body);
    }

    private static SystemPromptManifestPart CreateResourcePart(PromptResource resource, string kind, string name, string target, int order, string status, string? replaces)
        => new(
            Key: kind == "system" ? $"system/{name}" : $"agents/{name}",
            Kind: kind,
            Name: name,
            Target: target,
            Order: order,
            SourceKind: resource.SourceKind,
            Path: resource.Path,
            Hash: resource.Hash,
            ApproxTokens: EstimateTokens(resource.Body),
            Status: status,
            Replaces: replaces,
            SourcePaths: []);

    private static SystemPromptManifestPart AddGeneratedPart(List<RenderedPromptPart> developerParts, List<SystemPromptManifestPart> manifestParts, string key, string kind, string title, int order, string body)
    {
        var trimmed = body.Trim();
        var part = new SystemPromptManifestPart(
            Key: key,
            Kind: kind,
            Name: null,
            Target: "developer",
            Order: order,
            SourceKind: "generated",
            Path: null,
            Hash: HashText(trimmed),
            ApproxTokens: EstimateTokens(trimmed),
            Status: "selected",
            Replaces: null,
            SourcePaths: []);
        manifestParts.Add(part);
        developerParts.Add(new RenderedPromptPart(key, RenderSection(title, trimmed)));
        return part;
    }

    // The lines of the Runtime Context, and those of the Session Context: what is of this session alone (where it works,
    // its parent, its scratchpad), which goes last, so that the text before it is the same for the sessions of a prompt.
    private static (string Shared, string Session) BuildRuntimeContext(SystemPromptBuildRequest request, string? projectRoot, SystemPromptContentRoots? roots = null,
        IReadOnlySet<string>? disabledTools = null)
    {
        var lines = new List<string>
        {
            $"- Current date: {DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            $"- Platform: {GetPlatformLabel()}",
        };
        var sessionLines = new List<string>();
        // A session without the shell is not told which one it would have.
        if (disabledTools?.Contains(PromptToolConditions.ShellCommand) != true) lines.Add($"- Default shell for shell commands: {GetDefaultShellLabel()}");
        // A session in a git worktree works there: the folder of its project is then named as what it is, the
        // main checkout, which is not where this session writes.
        var worktree = ExistingWorktree(request.Session);
        var workingDirectory = worktree ?? NormalizeOptionalRoot(request.Session.WorkingDirectory) ?? NormalizeOptionalRoot(request.WorkingDirectory);
        if (workingDirectory is not null)
        {
            sessionLines.Add($"- Current working directory: {MarkdownCode(workingDirectory)}");
        }

        if (worktree is not null)
        {
            sessionLines.Add($"- Project root: {MarkdownCode(worktree)}");
            sessionLines.Add(projectRoot is null
                ? "- Git worktree: the working directory is a git worktree, a checkout of its own with its own branch."
                : $"- Git worktree: the working directory is a git worktree of the project, a checkout of its own with its own branch. The main checkout of the project is {MarkdownCode(projectRoot)}: work in the working directory, and leave the main checkout as it is unless asked.");
        }
        else if (projectRoot is not null)
        {
            sessionLines.Add($"- Project root: {MarkdownCode(projectRoot)}");
        }

        var plansFolder = CodeAlta.Catalog.WorkItems.WorkItemFiles.NormalizePlansFolderOrDefault(request.PlansFolder);
        if (!string.Equals(plansFolder, CodeAlta.Catalog.WorkItems.WorkItemFiles.PlansFolder, StringComparison.Ordinal))
        {
            sessionLines.Add($"- Plans folder: {MarkdownCode(plansFolder)}");
        }

        // A sub-project is a folder of the repository whose map declares it: the agent knows where it is and how to
        // reach the other projects of the repository. What it says comes from the descriptor, the same at each build.
        if (request.Project is { IsSubProject: true, RepositoryPath: { } repositoryPath, SubPath: { } subPath } subProject)
        {
            // A repository that is a sub-project itself (a nested map) names the repositories above it, the nearest first.
            var outer = string.Concat(subProject.OuterRepositories.Select(static above => $", itself a sub-project of {above.Name} ({above.Path})"));
            sessionLines.Add($"- Repository: {subProject.RepositoryName ?? Path.GetFileName(repositoryPath)} ({repositoryPath}){outer}; this project is its folder `{subPath}`. "
                + $"Other projects of the repository: `alta project list --parent {subProject.RepositorySlug ?? subProject.ParentId}`.");
        }

        // How an answer names a file: the frontends open such a link on the file, at its line. A relative path is
        // read from the folder the session works in, which is the root the Session Context names.
        if (worktree is not null || projectRoot is not null || workingDirectory is not null)
        {
            var root = worktree is not null || projectRoot is not null ? "the project root" : "the current working directory";
            lines.Add($"- Links to files: to point the user to a file, write a Markdown link whose target is the path of the file relative to {root}, with forward slashes, and `#L<line>` after it for a place in the file, as in `[Program.cs](src/Program.cs#L42)`. The user opens the file from the link. Give a full path only to a file outside {root}.");
        }

        // How an answer names a session, such as a child it delegated to: CodeAlta Desktop shows such a link as a chip
        // that says what the session is doing, and opens it.
        lines.Add("- Links to sessions: to point the user to a session, such as one you delegated to, write a Markdown link whose target is `session:` and the id of the session, as in `[Review the parser](session:01a1c0e2-5e37-770c-acd2-7cf2590445c5)`, with `#<offset>` after it for one of its messages (the `offset` of a bookmark). The user opens the session from the link.");

        if (!string.IsNullOrWhiteSpace(request.Session.ParentSessionId)
            && !SessionRuntimeService.IsUserCreatedActor(request.Session.CreatedBy))
        {
            sessionLines.Add($"- Parent session: {request.Session.ParentSessionId}");
        }

        // A headless run with a time limit is ended then, whatever is left: the agent sizes its work to it.
        if (request.RunDeadline is { } deadline)
        {
            sessionLines.Add($"- Run deadline: this run is ended at {deadline.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC, whatever is left to do. "
                + "Size your work and your commands to the time left (a shell command such as `date -u` gives the time), and give your final answer before then. "
                + "A job of `alta job start` is ended before the run, with or without `--timeout`, so that its result comes back to you in time.");
        }

        lines.Add($"- Session kind: {request.Session.Kind.ToString().ToLowerInvariant()}");
        if (request.Space is { } space)
        {
            lines.Add(SpaceLine(space));
        }

        if (SignOffLine(request.GitIdentity) is { } signOff)
        {
            lines.Add(signOff);
        }

        // CodeAlta is named as a co-author of the commits of its agents, as the harness of a provider names itself,
        // with the trailer the user wrote, if any.
        if (request.CommitCoAuthor)
        {
            lines.Add(CoAuthorLine(string.IsNullOrWhiteSpace(request.CommitCoAuthorTrailer) ? CoAuthorTrailer : request.CommitCoAuthorTrailer.Trim()));
        }

        // The models the user prefers for each kind of work: an agent asks for a tier instead of naming a model.
        if (!string.IsNullOrWhiteSpace(request.ModelTiers) && !IsOff(request.DisabledFeatures, PromptFeatures.SubAgents))
        {
            lines.Add($"- Model tiers: {request.ModelTiers}. Give a session one with `alta session create --tier <name>` instead of naming a model."
                + (request.ModelFallback ? " When its provider fails (quota, outage), a session goes on with the next model of its tier." : string.Empty)
                + (request.ModelFallback && request.ModelResume ? " When every model of its tier reached its limit, it resumes by itself once a limit resets: a session that waits for it has not failed." : string.Empty));
        }

        // Where an agent writes down long instructions of the user, so that they outlive a compaction of the context.
        // The agent names the file after the day and the request; the end of the name is a short hash of the session,
        // so that two agents never write the same file.
        if (!IsOff(request.DisabledFeatures, PromptFeatures.Scratchpad) && ScratchpadFile(request) is { } scratchpad)
        {
            sessionLines.Add($"- Scratchpad file: {MarkdownCode(scratchpad)}");
        }

        // The user guide that ships with the application: the agent answers questions about CodeAlta from it.
        if (roots is not null && File.Exists(Path.Combine(roots.ShippedUserGuideRoot, "readme.md")))
        {
            lines.Add($"- CodeAlta user guide: {MarkdownCode(roots.ShippedUserGuideRoot)} (start with `readme.md`; the pictures its pages name are in `img/`). For a question about CodeAlta itself (what a feature does, where a setting is, how to do something in its interface), read the guide and answer from it; you can guide the user step by step.");
        }

        return (string.Join(Environment.NewLine, lines), string.Join(Environment.NewLine, sessionLines));
    }

    // The space of the session, with what it is for on the same line: a description of several lines is joined, and
    // a long one is cut, since it is read on every turn.
    internal static string SpaceLine(SpaceDescriptor space)
    {
        var line = $"- Space: {space.Name} ({space.Id})";
        if (string.IsNullOrWhiteSpace(space.Description))
        {
            return line;
        }

        var about = string.Join(' ', space.Description.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (about.Length > MaximumSpaceDescriptionLength)
        {
            var end = MaximumSpaceDescriptionLength - 1;
            if (char.IsHighSurrogate(about[end - 1])) end--;
            about = about[..end].TrimEnd() + "…";
        }

        return $"{line}: {about}";
    }

    // The commits of a space that signs off carry the line of its author: Git adds it only when asked, at each commit.
    internal static string? SignOffLine(SpaceGitIdentity? git)
    {
        if (git?.SignOff != true)
        {
            return null;
        }

        return git.Name is { } name && git.Email is { } email
            ? $"- Commit with `git commit --signoff`: Signed-off-by: {name} <{email}>"
            : "- Commit with `git commit --signoff`.";
    }

    private static string? ScratchpadFile(SystemPromptBuildRequest request)
    {
        // A session that was forked keeps the name of the session it comes from: the conversation it inherited names
        // that file, and the instructions of the two are then the same text, which a provider reads from its cache.
        var session = (request.Session.ForkedFrom?.RootSessionId ?? request.Session.SessionId)?.Trim();
        if (string.IsNullOrEmpty(session))
        {
            return null;
        }

        // Instance-owned scratchpads are separate from shared prompt/skill resource discovery.
        // Older callers without a state root retain the normal-profile fallback.
        var root = NormalizeOptionalRoot(request.InstanceStateRoot) ?? NormalizeOptionalRoot(request.UserCodeAltaRoot);
        if (root is null)
        {
            var profile = NormalizeOptionalRoot(request.DiscoveryScope?.UserProfileRoot ?? request.UserProfileRoot)
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            root = string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, ".alta");
        }

        // A sandboxed session reaches its own folder of the scratchpad, and not the folder of every session.
        var folder = NormalizeOptionalRoot(request.SessionScratchpad)
            ?? NormalizeOptionalRoot(request.ScratchpadRoot) ?? (root is null ? null : Path.Combine(root, "scratchpad"));
        return folder is null ? null : Path.Combine(folder, $"<yyyy-mm-dd>-<short-name>-{ScratchpadMark(session)}.md");
    }

    /// <summary>
    /// Gets what ends the name of the scratchpad files of a session, before their extension: six characters of a hash
    /// of its id, the same for every prompt of the session, and a name of a file whatever the id is.
    /// </summary>
    /// <param name="sessionId">The session, or the one a fork comes from first.</param>
    /// <returns>The mark.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sessionId"/> is null.</exception>
    internal static string ScratchpadMark(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId.Trim())), 0, 3);
    }

    private static string BuildToolGuidance(SystemPromptBuildRequest request)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Tool schemas and handlers are supplied separately by the host. Use only tools that are actually available in the current runtime.");
        builder.AppendLine("Treat tool results as evidence, do not fabricate tool output, and respect host permission or approval prompts before acting.");
        // What the agent writes elsewhere for the user says that it comes from CodeAlta, as the user words it, unless
        // the user turned it off.
        if (!string.IsNullOrWhiteSpace(request.ExternalWritingInstruction))
        {
            builder.AppendLine(request.ExternalWritingInstruction.Trim());
        }

        if (request.Tools.Count > 0)
        {
            builder.Append("Available host tool count: ").Append(request.Tools.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(".");
        }

        if (request.Tools.Any(static tool => string.Equals(tool.Spec.Name, "alta", StringComparison.OrdinalIgnoreCase)))
        {
            builder.AppendLine("Use the `alta` live tool for finite CodeAlta host/session/catalog operations. Call the commands these instructions give as they give them; read help ([\"--help\"], then narrower help such as [\"session\",\"--help\"]) only for a command or an option they do not give.");
        }

        return builder.ToString().Trim();
    }

    /// <summary>What a session that has <c>exec</c> is told about using it; the same text for every session of a mode, so that prompt caches hold.</summary>
    internal const string CodeModeGuidance = """
        `exec` runs a JavaScript program that calls your tools and `alta`, and gives you back only what the program returns. Use it to do in one step what would otherwise take several turns.

        - **Several independent reads or searches: one `exec`.** When you need two or more files, ranges, searches or listings whose results do not depend on each other, get them in one script with `await Promise.allSettled([...])` and look at every result: a wrong path must not lose the other reads.
        - **Several edits you have decided: one `exec`.** When you know two or more changes, in one file or in several, make them in one script, one after the other, and return what each call answered.
        - **Keep sequential what depends on a result:** an edit that depends on what you are reading, the test run after a change, the next step of a diagnosis. For a single call, call the tool directly when it is in your tool list.
        - **Several `alta` commands: one `exec`.** Two or more commands of `alta` (several tasks or sessions to create, several sessions to read, one command per item of a list) go in one script, as functions: `alta <group> <command> ...` of your instructions is `alta.<group>.<command>({ ... })`, its arguments and options by name in camelCase and `stdin` for what `--stdin` reads. `codemode.describe({ path: "alta.<group>" })` gives every command of a group with its arguments and its result in one call, and `alta.<group>.<command>.help()` the help of one, where your instructions say `alta <group> <command> --help`. For a single command, call `alta` directly when it is in your tool list.
        - **MCP tools:** Prefer a matching server (see `MCP servers`) over text search. In `exec`, find tools with `codemode.search` or `codemode.help({ path: "mcp.<server>" })`, inspect with `codemode.describe`, then call `mcp.<server>.<tool>(args)`.
        - **Return only what you will use:** the lines or matches you need, the exit code and the failing part of a test run; not whole tool objects or long logs. A result past `max_output_tokens` is kept in a file and you see only its start and end.
        - **A script still running** goes on in the background, and its result comes back to you as a prompt when it ends, as the answer of a sub-agent does: go on with other work, or end your turn. Do not raise `yield_ms` to keep it in your turn, and do not sleep or poll for it: while a tool call waits, the user cannot reach you. `alta workflow cancel <run-id>` stops it.
        - **A long script the user waits on:** `present(markdown)` shows them its progress, its findings and its report on the card of the run as it goes; what the script returns stays yours. A quick script presents nothing: your answer does.
        - **Sub-agents:** `agent()` starts a sub-agent and follows the rules of "Sub-agents". When they call for several, start them in one `exec` with `parallel()`, and give that script a `meta` with its steps, each wrapped in `step()`: the user follows its progress.

        ```js
        // Read a module and its tests, and find the callers of a function, in one step.
        const [module, tests, callers] = await Promise.allSettled([
          tools.read_file({ path: "src/cache.ts" }),
          tools.read_file({ path: "test/cache.test.ts", limit: 200 }),
          tools.grep({ pattern: "evictExpired\\(", path: "src" }),
        ]);
        const show = (r) => (r.status === "fulfilled" ? r.value.content ?? r.value : `failed: ${r.reason}`);
        return [module, tests, callers].map(show).join("\n\n---\n\n");
        ```

        ```js
        // Two changes decided after reading, applied in order.
        const answers = [];
        answers.push(await tools.replace_in_file({ path: "src/cache.ts", old_string: "const ttl = 60;", new_string: "const ttl = options.ttl ?? 60;" }));
        answers.push(await tools.replace_in_file({ path: "test/cache.test.ts", old_string: "it.skip(\"expires\"", new_string: "it(\"expires\"" }));
        return answers;
        ```
        """;

    /// <summary>
    /// What a session that has <c>exec</c> but cannot start sessions of its own is told: <see cref="CodeModeGuidance"/>
    /// without its line about sub-agents.
    /// </summary>
    internal const string CodeModeGuidanceWithoutSubAgents = """
        `exec` runs a JavaScript program that calls your tools and `alta`, and gives you back only what the program returns. Use it to do in one step what would otherwise take several turns.

        - **Several independent reads or searches: one `exec`.** When you need two or more files, ranges, searches or listings whose results do not depend on each other, get them in one script with `await Promise.allSettled([...])` and look at every result: a wrong path must not lose the other reads.
        - **Several edits you have decided: one `exec`.** When you know two or more changes, in one file or in several, make them in one script, one after the other, and return what each call answered.
        - **Keep sequential what depends on a result:** an edit that depends on what you are reading, the test run after a change, the next step of a diagnosis. For a single call, call the tool directly when it is in your tool list.
        - **Several `alta` commands: one `exec`.** Two or more commands of `alta` (several tasks to create, several sessions to read, one command per item of a list) go in one script, as functions: `alta <group> <command> ...` of your instructions is `alta.<group>.<command>({ ... })`, its arguments and options by name in camelCase and `stdin` for what `--stdin` reads. `codemode.describe({ path: "alta.<group>" })` gives every command of a group with its arguments and its result in one call, and `alta.<group>.<command>.help()` the help of one, where your instructions say `alta <group> <command> --help`. For a single command, call `alta` directly when it is in your tool list.
        - **MCP tools:** Prefer a matching server (see `MCP servers`) over text search. In `exec`, find tools with `codemode.search` or `codemode.help({ path: "mcp.<server>" })`, inspect with `codemode.describe`, then call `mcp.<server>.<tool>(args)`.
        - **Return only what you will use:** the lines or matches you need, the exit code and the failing part of a test run; not whole tool objects or long logs. A result past `max_output_tokens` is kept in a file and you see only its start and end.
        - **A script still running** goes on in the background, and its result comes back to you as a prompt when it ends, as the answer of a sub-agent does: go on with other work, or end your turn. Do not raise `yield_ms` to keep it in your turn, and do not sleep or poll for it: while a tool call waits, the user cannot reach you. `alta workflow cancel <run-id>` stops it.
        - **A long script the user waits on:** `present(markdown)` shows them its progress, its findings and its report on the card of the run as it goes; what the script returns stays yours. A quick script presents nothing: your answer does.

        ```js
        // Read a module and its tests, and find the callers of a function, in one step.
        const [module, tests, callers] = await Promise.allSettled([
          tools.read_file({ path: "src/cache.ts" }),
          tools.read_file({ path: "test/cache.test.ts", limit: 200 }),
          tools.grep({ pattern: "evictExpired\\(", path: "src" }),
        ]);
        const show = (r) => (r.status === "fulfilled" ? r.value.content ?? r.value : `failed: ${r.reason}`);
        return [module, tests, callers].map(show).join("\n\n---\n\n");
        ```

        ```js
        // Two changes decided after reading, applied in order.
        const answers = [];
        answers.push(await tools.replace_in_file({ path: "src/cache.ts", old_string: "const ttl = 60;", new_string: "const ttl = options.ttl ?? 60;" }));
        answers.push(await tools.replace_in_file({ path: "test/cache.test.ts", old_string: "it.skip(\"expires\"", new_string: "it(\"expires\"" }));
        return answers;
        ```
        """;

    /// <summary>The line added for a session where <c>exec</c> takes over the other tools.</summary>
    internal const string CodeModeOnlyGuidance = "The tools of CodeAlta that are not in your tool list are called from scripts in `exec`, as `tools.<name>(args)`, the commands of `alta` as `alta.<group>.<command>(args)` and the tools of MCP servers as `mcp.<server>.<tool>(args)`: batch them in one script instead of one `exec` per call.";

    /// <summary>The line added for a session a script started: each level of sub-agents is a whole session more.</summary>
    internal const string CodeModeSubAgentGuidance = "As a sub-agent, do your part yourself, with direct calls or a script of tool calls; start sub-agents only when your part is itself large and splits.";

    // The section of a session that has exec, or null for one that has not.
    private static string? BuildCodeModeGuidance(SystemPromptBuildRequest request, IReadOnlySet<string> disabledTools)
    {
        if (request.CodeMode is not ("on" or "only") || disabledTools.Contains(PromptToolConditions.Exec))
        {
            return null;
        }

        // A session that cannot start sessions of its own is told how scripts batch its calls, and nothing of sub-agents.
        if (IsOff(request.DisabledFeatures, PromptFeatures.SubAgents))
        {
            return request.CodeMode == "only" ? CodeModeGuidanceWithoutSubAgents + "\n\n" + CodeModeOnlyGuidance : CodeModeGuidanceWithoutSubAgents;
        }

        var text = request.CodeMode == "only" ? CodeModeGuidance + "\n\n" + CodeModeOnlyGuidance : CodeModeGuidance;
        return request.Session.CreatedBy?.Kind == AltaActorProvenance.WorkflowKind ? text + "\n\n" + CodeModeSubAgentGuidance : text;
    }

    internal IReadOnlyList<AgentPromptDescriptor> ListPrompts(string? projectRoot, ProjectDescriptor? project, string? home, string? globalRoot, IReadOnlyList<string> pluginRoots, OtherToolFolders? otherTools)
        => new AgentPromptCatalog(_contentLocator).ListEffectivePrompts(new AgentPromptCatalogQuery
        {
            UserProfileRoot = home,
            OtherTools = otherTools,
            UserCodeAltaRoot = globalRoot,
            ProjectRoot = projectRoot,
            InheritedProjectRoots = ProjectResourceRoots.Inherited(project),
            ProjectPromptResourcesTrusted = projectRoot is not null,
            PluginPromptRoots = pluginRoots,
        });

    /// <summary>Selects the default fallback agent prompt for <paramref name="sessionKind"/> within <paramref name="space"/>.</summary>
    public static AgentPromptDescriptor? SelectFallback(IReadOnlyList<AgentPromptDescriptor> prompts, string? sessionKind, SpaceFilter? space)
    {
        var kind = PromptTargets.Normalize(sessionKind);
        var selectable = prompts.Where(p => p.IsSelectable(kind) && space?.Allows(SpaceResourceKind.Prompt, p.PromptName) != false).ToArray();
        return selectable.FirstOrDefault(p => p.PromptName == DefaultName)
            ?? selectable.OrderByDescending(p => p.Targets.Contains(kind, StringComparer.OrdinalIgnoreCase)).FirstOrDefault();
    }

    private static string? BuildAgentPromptGuidance(SystemPromptBuildRequest request, IReadOnlyList<AgentPromptDescriptor> effective, string currentPromptName)
    {
        var prompts = AgentPromptCatalog.InSpace(effective, request.SpaceResources)
            .Where(p => p.IsSelectable(request.SessionKind ?? request.Session.SessionKind)).ToArray();
        if (prompts.Length <= 1)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.AppendLine("Agent prompt profiles available for this session:");
        foreach (var prompt in prompts)
        {
            var currentPrefix = string.Equals(prompt.PromptName, currentPromptName, StringComparison.OrdinalIgnoreCase)
                ? "- current: "
                : "- ";
            builder.Append(currentPrefix)
                .Append('`')
                .Append(EscapeBackticks(prompt.PromptName))
                .Append("` — ")
                .Append(CompactSingleLine(prompt.DisplayName))
                .AppendLine();
            builder.Append("  - Source: ")
                .Append(ToPromptSourceLabel(prompt.SourceKind))
                .Append("; system: `")
                .Append(EscapeBackticks(prompt.SystemPromptName))
                .AppendLine("`");
            var description = CompactSingleLine(prompt.Description);
            if (!string.IsNullOrWhiteSpace(description))
            {
                builder.Append("  - Description: ").AppendLine(description);
            }
        }

        builder.AppendLine("Switch current session: `alta session set_agent --prompt-id <id>`.");
        builder.Append("One-shot/child send: `alta session send <session-id> --prompt-id <id> --stdin`.");
        return builder.ToString();
    }

    private static void ValidateDiscoveryPaths(SystemPromptBuildRequest request)
    {
        if (request.DiscoveryScope is not { } scope)
        {
            return;
        }

        if (request.Session.WorkingDirectory is not null)
        {
            scope.ValidateProjectPath(request.Session.WorkingDirectory, nameof(request.Session.WorkingDirectory));
        }

        if (request.WorkingDirectory is not null)
        {
            scope.ValidateProjectPath(request.WorkingDirectory, nameof(request.WorkingDirectory));
        }

        if (request.Project?.ProjectPath is not null)
        {
            scope.ValidateProjectPath(request.Project.ProjectPath, nameof(request.Project.ProjectPath));
        }

        foreach (var root in request.ProjectRoots)
        {
            scope.ValidateProjectPath(root, nameof(request.ProjectRoots));
        }
    }

    private sealed record SelectedInstructionEntry(string Path, string Kind, bool IsUserFile, string? ClaudeSource = null);

    private static string? BuildProjectContext(
        SystemPromptBuildRequest request,
        string? projectRoot,
        List<SystemPromptDiagnostic> diagnostics,
        AgentInstructionFileReader instructionFiles,
        out IReadOnlyList<string> files,
        out IReadOnlyList<InstructionSourceReceipt> receipts)
    {
        var settings = request.InstructionSettings ?? InstructionSettings.Default;
        var excludeClaude = request.ExcludeClaudeProjectInstructions;
        var tools = SourcesOf(request);
        var claudeFolders = ClaudeUserFolders(request, tools.Claude);
        var projectRoots = request.ProjectRoots.Count > 0 ? request.ProjectRoots : projectRoot is null ? [] : [projectRoot];
        var activeWorktree = ExistingWorktree(request.Session);
        var effectiveRoots = activeWorktree is not null ? new[] { activeWorktree } : projectRoots;
        var root = activeWorktree ?? projectRoot ?? NormalizeOptionalRoot(request.Session.WorkingDirectory ?? request.WorkingDirectory);
        string FormatPath(string path) => FromRoot(path, root);

        var receiptList = new List<InstructionSourceReceipt>();
        receipts = receiptList;

        var entries = new List<SelectedInstructionEntry>();
        var seenPaths = new HashSet<string>(PathComparer);

        // 1. User-global instruction files (most-shared first).
        void AddUserFile(string path, ClaudeUserInstructionFolder? source = null)
        {
            if (instructionFiles.GetLength(path) is null || !seenPaths.Add(path)) return;
            if (source is { Inject: false })
            {
                receiptList.Add(new(FormatPath(path), "user", source.Status, source.Reason));
                return;
            }

            entries.Add(new(path, "user", IsUserFile: true, source?.Name));
        }

        if (NormalizeOptionalRoot(request.UserCodeAltaRoot) is { } altaRoot)
            AddUserFile(Path.Combine(altaRoot, "AGENTS.local.md"));
        if (tools.Copilot.InstructionsRoot is { } copilot)
            AddUserFile(Path.Combine(copilot, "copilot-instructions.md"));
        foreach (var source in claudeFolders)
            AddUserFile(Path.Combine(source.Path, "CLAUDE.md"), source);

        // 2. Project & ancestor instruction files (worktree-first, shared + local override per directory).
        foreach (var entry in EnumerateProjectInstructionEntries(
            request.Session.WorkingDirectory ?? request.WorkingDirectory,
            projectRoots,
            request.Session,
            request.DiscoveryScope,
            excludeClaude,
            instructionFiles,
            FormatPath,
            receiptList))
        {
            if (seenPaths.Add(entry.Path))
            {
                entries.Add(entry);
            }
        }

        // 3. Unified recursive rules (.alta/rules, .claude/rules, .github/instructions).
        var rules = InstructionDocumentLoader.DiscoverRules(
            effectiveRoots,
            excludeClaude,
            PromptFileFormat.SplitFrontmatter,
            instructionFiles,
            FormatPath,
            receiptList,
            request.UserCodeAltaRoot,
            claudeFolders);

        var includedFiles = new List<string>();
        files = includedFiles;
        if (entries.Count == 0 && rules.EagerRules.Count == 0 && rules.ScopedRules.Count == 0)
        {
            return null;
        }

        var allowedRepoRoots = new List<string>();
        if (activeWorktree is not null) allowedRepoRoots.Add(activeWorktree);
        if (projectRoot is not null) allowedRepoRoots.Add(projectRoot);
        foreach (var r in projectRoots)
        {
            if (!string.IsNullOrWhiteSpace(r)) allowedRepoRoots.Add(r);
        }

        // Include the verified checkout root for subproject worktrees (and git repo root when a project is a subproject)
        // so ancestor instructions discovered within the checkout can import sibling docs inside the same repository.
        if (WorktreeDirectoryMap(request.Session) is { } worktreeMap)
        {
            allowedRepoRoots.Add(worktreeMap.ToRoot);
            allowedRepoRoots.Add(worktreeMap.FromPrefix);
        }

        foreach (var candidateRoot in effectiveRoots)
        {
            if (string.IsNullOrWhiteSpace(candidateRoot)) continue;
            var checkoutRoot = CodeAlta.Catalog.Worktrees.GitWorktreeService.FindCheckoutRoot(candidateRoot);
            if (!string.IsNullOrWhiteSpace(checkoutRoot))
            {
                allowedRepoRoots.Add(checkoutRoot);
            }
        }

        // Any directory from which a repo entry was legitimately discovered (bounded by git root / DiscoveryScope) is allowed
        // only when it is inside an existing repo root or checkout root — never widening to arbitrary parent folders.
        var resolvedAllowedRepoRoots = InstructionDocumentLoader.ResolveRoots(allowedRepoRoots);
        var resolvedApprovedExternal = InstructionDocumentLoader.ResolveRoots(request.ApprovedExternalInstructionImports ?? []);

        var importPolicy = new InstructionImportPolicy
        {
            Enabled = settings.EnableImports,
            StripHtmlComments = settings.StripHtmlComments,
            ReadsUserHome = request.ReadsUserHome,
            UserProfileRoot = UserHomeOf(request),
            OtherTools = tools,
            ClaudeAccountFolder = request.ExcludeClaudeAccountInstructions ? null : request.ClaudeAccountFolder,
            UserCodeAltaRoot = request.UserCodeAltaRoot,
            AllowedRepoRoots = allowedRepoRoots,
            ApprovedExternalImports = request.ApprovedExternalInstructionImports ?? [],
        };

        var loaderDiagnostics = new List<InstructionDocumentDiagnostic>();
        var importState = new InstructionImportState();
        var renderedBlocks = new List<(string Path, string Kind, string DisplayPath, string Body, string Rendered, int Bytes, bool IsHighPriority)>();

        foreach (var entry in entries)
        {
            string? content;
            long rawBytes;
            string? originPhysicalPath = null;
            if (instructionFiles.IsDefaultDiskReader)
            {
                // Single-open handle-verified read: enforces physical containment for repo entries (within the
                // verified project/checkout roots or the entry's own bounded discovery directory so symlinks
                // escaping to external or protected files are always blocked), protected-file denylist,
                // binary rejection, and bounded byte read without pathname TOCTOU.
                IReadOnlyList<string>? entryAllowedRoots = null;
                if (!entry.IsUserFile)
                {
                    var entryDir = Path.GetDirectoryName(entry.Path);
                    if (!string.IsNullOrWhiteSpace(entryDir)
                        && Directory.Exists(entryDir)
                        && new DirectoryInfo(entryDir) is { LinkTarget: null } entryDirInfo
                        && !entryDirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)
                        && InstructionDocumentLoader.TryResolvePhysical(entryDir, out var physEntryDir))
                    {
                        entryAllowedRoots = [.. resolvedAllowedRepoRoots, physEntryDir];
                    }
                    else
                    {
                        entryAllowedRoots = resolvedAllowedRepoRoots;
                    }
                }

                var readResult = InstructionDocumentLoader.TryReadSafeTextFile(
                    entry.Path,
                    resolvedAllowedRoots: entryAllowedRoots,
                    resolvedApprovedRoots: entry.IsUserFile ? null : resolvedApprovedExternal,
                    requireContainment: !entry.IsUserFile,
                    maxBytes: InstructionDocumentLoader.MaximumTopLevelInstructionBytes,
                    userCodeAltaRoot: request.UserCodeAltaRoot,
                    checkProtectedPolicy: true);
                originPhysicalPath = readResult.PhysicalPath;

                switch (readResult.Status)
                {
                    case SafeFileReadStatus.Ok:
                        content = readResult.Text?.Trim();
                        rawBytes = readResult.RawBytes;
                        break;
                    case SafeFileReadStatus.NotFound:
                        continue;
                    case SafeFileReadStatus.OutsideRoot:
                        diagnostics.Add(SystemPromptDiagnostic.Warning("instruction_file_blocked",
                            $"Blocked instruction file '{FormatPath(entry.Path)}': symlink or physical path escapes the project root.",
                            entry.Path));
                        receiptList.Add(new(FormatPath(entry.Path), entry.Kind, "blocked", "outside project root"));
                        continue;
                    case SafeFileReadStatus.ProtectedFile:
                        diagnostics.Add(SystemPromptDiagnostic.Warning("instruction_file_blocked",
                            $"Blocked instruction file '{FormatPath(entry.Path)}': resolves to a protected sensitive file.",
                            entry.Path));
                        receiptList.Add(new(FormatPath(entry.Path), entry.Kind, "blocked", "protected sensitive file"));
                        continue;
                    case SafeFileReadStatus.NetworkOrDevice:
                        diagnostics.Add(SystemPromptDiagnostic.Warning("instruction_file_blocked",
                            $"Blocked instruction file '{FormatPath(entry.Path)}': network or device paths are not permitted.",
                            entry.Path));
                        receiptList.Add(new(FormatPath(entry.Path), entry.Kind, "blocked", "network or device path"));
                        continue;
                    case SafeFileReadStatus.Binary:
                        diagnostics.Add(SystemPromptDiagnostic.Warning("instruction_file_blocked",
                            $"Blocked instruction file '{FormatPath(entry.Path)}': binary files cannot be loaded as instructions.",
                            entry.Path));
                        receiptList.Add(new(FormatPath(entry.Path), entry.Kind, "blocked", "binary file"));
                        continue;
                    case SafeFileReadStatus.TooLarge:
                        diagnostics.Add(SystemPromptDiagnostic.Warning("instruction_file_blocked",
                            $"Blocked instruction file '{FormatPath(entry.Path)}': exceeds {InstructionDocumentLoader.MaximumTopLevelInstructionBytes} byte limit.",
                            entry.Path));
                        receiptList.Add(new(FormatPath(entry.Path), entry.Kind, "blocked", $"exceeds {InstructionDocumentLoader.MaximumTopLevelInstructionBytes} bytes"));
                        continue;
                    case SafeFileReadStatus.IoError:
                        if (readResult.Error is not null) instructionFiles.ReportFailure(entry.Path, "read", readResult.Error);
                        continue;
                    default:
                        diagnostics.Add(SystemPromptDiagnostic.Warning("instruction_file_blocked",
                            $"Blocked instruction file '{FormatPath(entry.Path)}': physical path could not be verified safely.",
                            entry.Path));
                        receiptList.Add(new(FormatPath(entry.Path), entry.Kind, "blocked", "unresolvable physical path"));
                        continue;
                }
            }
            else
            {
                var length = instructionFiles.GetLength(entry.Path, required: true);
                if (length is null)
                {
                    continue;
                }

                content = instructionFiles.ReadAllText(entry.Path);
                rawBytes = length.Value;
            }

            if (content is null)
            {
                continue;
            }

            includedFiles.Add(entry.Path);
            if (rawBytes > 64 * 1024)
            {
                diagnostics.Add(SystemPromptDiagnostic.Warning("large_project_context_file", $"Project instruction/context file '{entry.Path}' is unusually large.", entry.Path));
            }

            if (settings.StripHtmlComments)
            {
                content = InstructionDocumentLoader.StripHtmlComments(content);
            }

            if (settings.EnableImports && content.Length > 0)
            {
                content = InstructionDocumentLoader.ExpandImports(
                    entry.Path,
                    content,
                    entry.IsUserFile,
                    importPolicy,
                    instructionFiles,
                    FormatPath,
                    loaderDiagnostics,
                    receiptList,
                    importState,
                    verifiedPhysicalPath: originPhysicalPath);
            }

            content = content.Trim();
            if (content.Length == 0)
            {
                continue;
            }

            var displayPath = FormatPath(entry.Path);
            var rendered = RenderInstructionBlock(displayPath, content);
            var byteCount = Encoding.UTF8.GetByteCount(rendered);
            receiptList.Add(new(displayPath, entry.Kind, entry.ClaudeSource is null ? "loaded" : "injected", entry.ClaudeSource,
                byteCount, InstructionDocumentLoader.ComputeSha256(content)));
            renderedBlocks.Add((entry.Path, entry.Kind, displayPath, content, rendered, byteCount, IsHighPriority: entry.Kind is "local" or "rule"));
        }

        foreach (var eagerRule in rules.EagerRules)
        {
            var content = eagerRule.Body;
            if (settings.StripHtmlComments)
            {
                content = InstructionDocumentLoader.StripHtmlComments(content);
            }

            if (settings.EnableImports && content.Length > 0)
            {
                content = InstructionDocumentLoader.ExpandImports(
                    eagerRule.Path,
                    content,
                    originIsUserFile: eagerRule.UserPhysicalPath is not null,
                    importPolicy,
                    instructionFiles,
                    FormatPath,
                    loaderDiagnostics,
                    receiptList,
                    importState,
                    verifiedPhysicalPath: eagerRule.UserPhysicalPath);
            }

            content = content.Trim();
            if (content.Length == 0) continue;

            includedFiles.Add(eagerRule.Path);
            var displayPath = FormatPath(eagerRule.Path);
            var rendered = RenderInstructionBlock(displayPath, content);
            var byteCount = Encoding.UTF8.GetByteCount(rendered);
            receiptList.Add(new(displayPath, "rule", eagerRule.ClaudeSource is null ? "loaded" : "injected", eagerRule.ClaudeSource,
                byteCount, InstructionDocumentLoader.ComputeSha256(content)));
            renderedBlocks.Add((eagerRule.Path, "rule", displayPath, content, rendered, byteCount, IsHighPriority: true));
        }

        foreach (var diag in loaderDiagnostics)
        {
            diagnostics.Add(SystemPromptDiagnostic.Warning(diag.Code, diag.Message, diag.Path));
        }

        string? scopedHeader = null;
        var scopedRows = new List<(string Path, string Line)>();
        if (rules.ScopedRules.Count > 0)
        {
            includedFiles.AddRange(rules.ScopedRules.Select(static item => item.Path));
            var folders = string.Join(", ", rules.ScopedRules.Select(static r => $"`{r.SourceFolder}`").Distinct(StringComparer.Ordinal));
            // They are named, not included: an agent reads the ones of the files it is about to change.
            scopedHeader = $"Instructions for some files only ({folders}). Before you change a file that matches a pattern, read the file of instructions and follow it:";
            foreach (var rule in rules.ScopedRules)
            {
                scopedRows.Add((rule.Path, $"- {MarkdownCode(FormatPath(rule.Path))} applies to {MarkdownCode(rule.Patterns)}"));
            }
        }

        string? scopedBlock = scopedHeader is null
            ? null
            : scopedHeader + Environment.NewLine + string.Join(Environment.NewLine, scopedRows.Select(static r => r.Line));

        if (renderedBlocks.Count == 0 && scopedBlock is null)
        {
            return null;
        }

        var separator = Environment.NewLine + Environment.NewLine;
        var separatorBytes = Encoding.UTF8.GetByteCount(separator);
        var scopedBytes = scopedBlock is null ? 0 : Encoding.UTF8.GetByteCount(scopedBlock) + (renderedBlocks.Count > 0 ? separatorBytes : 0);
        var totalBytes = renderedBlocks.Sum(static b => b.Bytes) + Math.Max(0, renderedBlocks.Count - 1) * separatorBytes + scopedBytes;

        if (settings.MaxBytes > 0 && totalBytes > settings.MaxBytes)
        {
            var truncationNotice = $"[... truncated to fit [instructions] max_bytes ({settings.MaxBytes} bytes) ...]";
            var anyTruncated = false;

            // 1. Fit the scoped manifest first within settings.MaxBytes, trimming rows if the manifest alone exceeds the cap.
            string? fittedScoped = null;
            var fittedScopedBytes = 0;
            if (scopedHeader is not null)
            {
                var fullScopedBytes = Encoding.UTF8.GetByteCount(scopedBlock!);
                if (fullScopedBytes <= settings.MaxBytes)
                {
                    fittedScoped = scopedBlock;
                    fittedScopedBytes = fullScopedBytes;
                }
                else
                {
                    anyTruncated = true;
                    var newlineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);
                    var noticeCost = newlineBytes + Encoding.UTF8.GetByteCount(truncationNotice);
                    var headerBytes = Encoding.UTF8.GetByteCount(scopedHeader);
                    if (headerBytes + noticeCost <= settings.MaxBytes)
                    {
                        var sb = new StringBuilder(scopedHeader);
                        var used = headerBytes;
                        var omitted = 0;
                        foreach (var row in scopedRows)
                        {
                            var rowCost = newlineBytes + Encoding.UTF8.GetByteCount(row.Line);
                            if (used + rowCost + noticeCost <= settings.MaxBytes)
                            {
                                sb.Append(Environment.NewLine).Append(row.Line);
                                used += rowCost;
                            }
                            else
                            {
                                omitted++;
                                receiptList.Add(new(FormatPath(row.Path), "scoped_rule", "truncated", $"omitted to fit {settings.MaxBytes} bytes", 0));
                            }
                        }

                        if (omitted > 0)
                        {
                            sb.Append(Environment.NewLine).Append(truncationNotice);
                        }

                        fittedScoped = sb.ToString();
                        fittedScopedBytes = Encoding.UTF8.GetByteCount(fittedScoped);
                    }
                    else
                    {
                        foreach (var row in scopedRows)
                        {
                            receiptList.Add(new(FormatPath(row.Path), "scoped_rule", "truncated", $"omitted to fit {settings.MaxBytes} bytes", 0));
                        }

                        var cutNotice = InstructionDocumentLoader.TruncateUtf8OnLineBoundary(truncationNotice, settings.MaxBytes, out _);
                        if (cutNotice.Length > 0)
                        {
                            fittedScoped = cutNotice;
                            fittedScopedBytes = Encoding.UTF8.GetByteCount(fittedScoped);
                        }
                    }
                }
            }

            // 2. Fit instruction blocks from most-specific (latest, local overrides, rules) backwards within the remaining budget.
            var remaining = Math.Max(0, settings.MaxBytes - fittedScopedBytes);
            var kept = new string?[renderedBlocks.Count];
            var keptAnyBlock = false;

            for (var index = renderedBlocks.Count - 1; index >= 0; index--)
            {
                var block = renderedBlocks[index];
                var sepCost = (keptAnyBlock || fittedScoped is not null) ? separatorBytes : 0;
                if (block.Bytes + sepCost <= remaining)
                {
                    kept[index] = block.Rendered;
                    remaining -= block.Bytes + sepCost;
                    keptAnyBlock = true;
                }
                else
                {
                    // Try to emit a balanced <INSTRUCTIONS>...</INSTRUCTIONS> block with truncated body + notice.
                    var wrapperOverhead = Encoding.UTF8.GetByteCount(RenderInstructionBlock(block.DisplayPath, Environment.NewLine + truncationNotice));
                    var availableForBody = remaining - sepCost - wrapperOverhead;
                    if (availableForBody >= 32)
                    {
                        var cutBody = InstructionDocumentLoader.TruncateUtf8OnLineBoundary(block.Body, availableForBody, out _);
                        var truncatedBlock = RenderInstructionBlock(block.DisplayPath, cutBody + Environment.NewLine + truncationNotice);
                        var truncatedBytes = Encoding.UTF8.GetByteCount(truncatedBlock);
                        if (truncatedBytes + sepCost <= remaining)
                        {
                            kept[index] = truncatedBlock;
                            remaining -= truncatedBytes + sepCost;
                            keptAnyBlock = true;
                            anyTruncated = true;
                            receiptList.Add(new(block.DisplayPath, block.Kind, "truncated", $"capped to {settings.MaxBytes} bytes", truncatedBytes));
                            continue;
                        }
                    }

                    anyTruncated = true;
                    receiptList.Add(new(block.DisplayPath, block.Kind, "truncated", $"omitted to fit {settings.MaxBytes} bytes", 0));
                }
            }

            if (anyTruncated)
            {
                diagnostics.Add(SystemPromptDiagnostic.Warning("instruction_budget_exceeded",
                    $"Project instructions exceeded [instructions] max_bytes ({totalBytes} > {settings.MaxBytes} bytes) and were truncated.",
                    root));
            }

            var finalParts = kept.Where(static k => k is not null).Cast<string>().ToList();
            if (fittedScoped is not null) finalParts.Add(fittedScoped);
            if (finalParts.Count == 0)
            {
                var fallback = InstructionDocumentLoader.TruncateUtf8OnLineBoundary(truncationNotice, settings.MaxBytes, out _);
                return fallback.Length == 0 ? null : fallback;
            }

            var combined = string.Join(separator, finalParts);
            // Final hard guarantee: emitted UTF-8 bytes never exceed settings.MaxBytes.
            if (Encoding.UTF8.GetByteCount(combined) > settings.MaxBytes)
            {
                combined = InstructionDocumentLoader.TruncateUtf8OnLineBoundary(combined, settings.MaxBytes, out _);
            }

            return combined.Length == 0 ? null : combined;
        }

        if (settings.MaxBytes == 0 && totalBytes > InstructionDocumentLoader.AggregateWarningBytes)
        {
            diagnostics.Add(SystemPromptDiagnostic.Warning("large_project_context_aggregate",
                $"Combined project instructions total {totalBytes} bytes (over {InstructionDocumentLoader.AggregateWarningBytes} bytes). Consider moving specialized guidance into path-scoped rules under `.alta/rules/`.",
                root));
        }

        var builder = new StringBuilder();
        foreach (var block in renderedBlocks)
        {
            if (builder.Length > 0) builder.Append(separator);
            builder.Append(block.Rendered);
        }

        if (scopedBlock is not null)
        {
            if (builder.Length > 0) builder.Append(separator);
            builder.Append(scopedBlock);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static string RenderInstructionBlock(string displayPath, string content)
    {
        var sb = new StringBuilder(content.Length + displayPath.Length + 64);
        sb.AppendLine($"File: {MarkdownCode(displayPath)}");
        sb.AppendLine();
        sb.AppendLine("<INSTRUCTIONS>");
        sb.AppendLine();
        sb.AppendLine(content);
        sb.AppendLine();
        sb.Append("</INSTRUCTIONS>");
        return sb.ToString();
    }

    // A path inside a root as a path from that root, with forward slashes (`AGENTS.md`, `src/AGENTS.md`); any other path whole.
    private static string FromRoot(string path, string? root)
    {
        if (root is null) return path;
        var relative = Path.GetRelativePath(root, path);
        return relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? path
            : relative.Replace('\\', '/');
    }

    // The home folder whose files of other tools the prompt reads; null for none.
    private static OtherToolFolders SourcesOf(SystemPromptBuildRequest request)
        => UserHomeOf(request) is { } home
            ? request.OtherTools ?? OtherToolFolders.Resolve(home, claudeInstructions: request.InstructionSettings?.IncludeClaudeUserFile != false)
            : OtherToolFolders.Resolve(null);

    private static string? UserHomeOf(SystemPromptBuildRequest request)
        => request.ReadsUserHome ? request.DiscoveryScope?.UserProfileRoot ?? request.UserProfileRoot : null;

    private static IReadOnlyList<ClaudeUserInstructionFolder> ClaudeUserFolders(SystemPromptBuildRequest request, OtherToolFolder claude)
    {
        if (UserHomeOf(request) is null) return [];
        var account = request.ClaudeAccountFolder;
        var folder = claude.Error is null ? claude.Folder : null;
        var same = account is not null && folder is not null &&
            (PathComparer.Equals(account, folder) ||
             InstructionDocumentLoader.TryResolvePhysical(account, out var physicalAccount) &&
             InstructionDocumentLoader.TryResolvePhysical(folder, out var physicalFolder) && PathComparer.Equals(physicalAccount, physicalFolder));

        var sources = new List<ClaudeUserInstructionFolder>(2);
        if (folder is not null)
            sources.Add(new(folder, "Claude folder", same && request.ExcludeClaudeAccountInstructions, claude.Instructions));
        if (account is not null && !same)
            sources.Add(new(account, "account folder", request.ExcludeClaudeAccountInstructions, Enabled: true));
        return sources;
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static StringComparer PathComparer
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // The worktree a session works in: the one it records, while its folder is there.
    private static string? ExistingWorktree(SessionViewDescriptor session)
        => NormalizeOptionalRoot(session.WorktreeDirectory) is { } worktree && Directory.Exists(worktree) ? worktree : null;

    private static (string FromPrefix, string ToRoot)? WorktreeDirectoryMap(SessionViewDescriptor session)
    {
        var worktree = ExistingWorktree(session);
        var project = NormalizeOptionalRoot(session.WorkingDirectory);
        if (worktree is null || project is null) return null;

        var (from, to) = (project, worktree);
        var checkout = CodeAlta.Catalog.Worktrees.GitWorktreeService.FindCheckoutRoot(worktree);
        var below = checkout is null ? "." : Path.GetRelativePath(checkout, worktree);
        if (checkout is not null && below != "." && project.EndsWith(Path.DirectorySeparatorChar + below, PathComparison))
        {
            (from, to) = (project[..^(below.Length + 1)], checkout);
        }

        return (from, to);
    }

    private static string? MapDirectoryToWorktree(string directory, (string FromRoot, string ToRoot)? map)
    {
        if (map is not { } m) return null;
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(normalized, m.FromRoot, PathComparison)) return m.ToRoot;
        var prefix = m.FromRoot + Path.DirectorySeparatorChar;
        return normalized.StartsWith(prefix, PathComparison) ? Path.Combine(m.ToRoot, normalized[prefix.Length..]) : null;
    }

    private static IReadOnlyList<SelectedInstructionEntry> EnumerateProjectInstructionEntries(
        string? workingDirectory,
        IReadOnlyList<string> projectRoots,
        SessionViewDescriptor session,
        SessionDiscoveryScope? discoveryScope,
        bool excludeClaude,
        AgentInstructionFileReader instructionFiles,
        Func<string, string> formatPath,
        List<InstructionSourceReceipt> receipts)
    {
        if (discoveryScope is not null)
        {
            if (workingDirectory is not null)
            {
                discoveryScope.ValidateProjectPath(workingDirectory, nameof(workingDirectory));
            }

            foreach (var root in projectRoots)
            {
                discoveryScope.ValidateProjectPath(root, nameof(projectRoots));
            }
        }

        var entries = new List<SelectedInstructionEntry>();
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var worktreeMap = WorktreeDirectoryMap(session);

        void AddWalk(string? root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return;
            }

            foreach (var directory in SessionDiscoveryScope.GetInstructionAncestors(root, discoveryScope))
            {
                if (!seenDirectories.Add(directory)) continue;
                var mappedDir = MapDirectoryToWorktree(directory, worktreeMap);
                var searchDir = mappedDir is not null && Directory.Exists(mappedDir) ? mappedDir : directory;

                if (excludeClaude)
                {
                    foreach (var claudeFile in instructionFiles.FindExistingClaudeInstructionFiles(searchDir))
                    {
                        receipts.Add(new(formatPath(claudeFile), "shared", "delegated", "native Claude Code loader"));
                    }
                }

                // Worktree-first selection: rank candidates in the worktree directory first; fall back to main checkout
                // only when the worktree directory has no shared file (for example an untracked project-root AGENTS.md).
                var selectedShared = instructionFiles.SelectSharedFile(searchDir, excludeClaude);
                if (selectedShared is null && !string.Equals(searchDir, directory, PathComparison))
                {
                    selectedShared = instructionFiles.SelectSharedFile(directory, excludeClaude);
                }

                if (selectedShared is not null)
                {
                    entries.Add(new(selectedShared, "shared", IsUserFile: false, Path.GetFileName(selectedShared) == "CLAUDE.md" ? "project folder" : null));
                }

                // Personal local override (`AGENTS.local.md`, `CLAUDE.local.md`) appended after the directory's shared file.
                var selectedLocal = instructionFiles.SelectLocalOverrideFile(searchDir, excludeClaude);
                if (selectedLocal is null && !string.Equals(searchDir, directory, PathComparison))
                {
                    selectedLocal = instructionFiles.SelectLocalOverrideFile(directory, excludeClaude);
                }

                if (selectedLocal is not null)
                {
                    entries.Add(new(selectedLocal, "local", IsUserFile: false, Path.GetFileName(selectedLocal) == "CLAUDE.local.md" ? "project folder" : null));
                }
            }
        }

        AddWalk(workingDirectory);
        foreach (var projectRoot in projectRoots)
        {
            AddWalk(projectRoot);
        }

        return entries;
    }

    private static IEnumerable<PromptRoot> EnumerateExistingRoots(SystemPromptContentRoots roots, IReadOnlyList<string>? pluginPromptRoots = null)
    {
        if (roots.PrivatePlugins.Allows(roots.ShippedPromptRoot) && Directory.Exists(roots.ShippedPromptRoot))
        {
            yield return new PromptRoot("built-in", 0, roots.ShippedPromptRoot);
        }

        if (pluginPromptRoots is { Count: > 0 })
        {
            foreach (var pluginRoot in pluginPromptRoots)
            {
                if (!string.IsNullOrWhiteSpace(pluginRoot) && roots.PrivatePlugins.Allows(pluginRoot) && Directory.Exists(pluginRoot))
                {
                    yield return new PromptRoot("built-in", 0, pluginRoot);
                }
            }
        }

        if (roots.PrivatePlugins.Allows(roots.GlobalPromptRoot) && Directory.Exists(roots.GlobalPromptRoot))
        {
            yield return new PromptRoot("user-global", 1, roots.GlobalPromptRoot);
        }

        foreach (var (precedence, root) in roots.ProjectPromptRoots(2))
        {
            if (roots.PrivatePlugins.Allows(root) && Directory.Exists(root)) yield return new PromptRoot("project", precedence, root);
        }
    }

    private static int FindCompositionChainStart(IReadOnlyList<PromptResource> resources)
    {
        for (var index = resources.Count - 1; index >= 0; index--)
        {
            if (resources[index].Mode == PromptCompositionMode.Replace)
            {
                return index;
            }
        }

        return 0;
    }

    private static string JoinPromptBodies(IEnumerable<string> bodies)
    {
        var builder = new StringBuilder();
        foreach (var body in bodies)
        {
            var trimmed = body.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.AppendLine().AppendLine();
            }

            builder.Append(trimmed);
        }

        return builder.ToString();
    }

    private static string RenderSection(string title, string body)
        => $"# {title}{Environment.NewLine}{Environment.NewLine}{body.Trim()}";

    private static string HashText(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return "sha256:" + Convert.ToHexString(bytes);
    }

    private static string ComputeHash(string? systemMessage, string? developerInstructions, string providerKey, string? providerType, string? protocolFamily, string? model, string channelMapping)
        => HashText(string.Join("\n---\n", systemMessage ?? string.Empty, developerInstructions ?? string.Empty, providerKey, providerType ?? string.Empty, protocolFamily ?? string.Empty, model ?? string.Empty, channelMapping));

    private static string CreatePromptId(string hash)
        => "sp_" + hash.Replace("sha256:", string.Empty, StringComparison.Ordinal).ToLowerInvariant()[..16];

    private static int EstimateTokens(string? text)
        => checked((int)TokenEstimator.Estimate(text));

    private static string? NormalizeOptionalRoot(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? null
            : Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string? NormalizeName(string? name)
        => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    private static string? LastNonBlank(IEnumerable<string?> values)
        => values.LastOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? FirstNonBlank(IEnumerable<string> values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private static string ToPromptSourceLabel(AgentPromptSourceKind sourceKind)
        => sourceKind switch
        {
            AgentPromptSourceKind.BuiltIn => "built-in",
            AgentPromptSourceKind.UserGlobal => "user-global",
            AgentPromptSourceKind.Project => "project",
            AgentPromptSourceKind.CopilotUser => "copilot-user",
            AgentPromptSourceKind.CopilotProject => "copilot-project",
            AgentPromptSourceKind.ClaudeUser => "claude-user",
            AgentPromptSourceKind.ClaudeProject => "claude-project",
            _ => sourceKind.ToString(),
        };

    private static string CompactSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var previousWasWhiteSpace = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasWhiteSpace)
                {
                    builder.Append(' ');
                    previousWasWhiteSpace = true;
                }

                continue;
            }

            builder.Append(ch);
            previousWasWhiteSpace = false;
        }

        return builder.ToString().Trim();
    }

    private static string EscapeBackticks(string value)
        => value.Replace("`", "'", StringComparison.Ordinal);

    private static string MarkdownCode(string value)
    {
        var maxBacktickRun = 0;
        var currentRun = 0;
        foreach (var ch in value)
        {
            if (ch == '`')
            {
                currentRun++;
                maxBacktickRun = Math.Max(maxBacktickRun, currentRun);
            }
            else
            {
                currentRun = 0;
            }
        }

        var delimiter = new string('`', maxBacktickRun + 1);
        return value.StartsWith('`') || value.EndsWith('`')
            ? $"{delimiter} {value} {delimiter}"
            : $"{delimiter}{value}{delimiter}";
    }

    private static string GetPlatformLabel()
    {
        if (OperatingSystem.IsWindows())
        {
            return "Windows";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "macOS";
        }

        if (OperatingSystem.IsLinux())
        {
            return "Linux";
        }

        return RuntimeInformation.OSDescription.Trim();
    }

    private static string GetDefaultShellLabel()
    {
        if (OperatingSystem.IsWindows())
        {
            return AgentBuiltInToolFactory.GetWindowsShellFileNameForCurrentProcess();
        }

        var shell = Environment.GetEnvironmentVariable("SHELL");
        return string.IsNullOrWhiteSpace(shell) ? "/bin/sh" : shell.Trim();
    }

    private sealed record PromptRoot(string SourceKind, int Precedence, string Path);
    private sealed record PromptResource(string SourceKind, int Precedence, string Path, string Body, string? Description, string? DisplayName, string? SystemPromptName, PartialSystemPromptPartOptions PartOptions, string Hash, PromptCompositionMode Mode)
    {
        public IReadOnlyList<string> DisabledTools { get; init; } = [];
        public IReadOnlyList<string> Inherits { get; init; } = [];
    }
    private sealed record ResourceResolution(PromptResource? Selected, string? Body, IReadOnlyList<AppliedResource> Applied, IReadOnlyList<SkippedResource> Skipped);
    private sealed record AppliedResource(PromptResource Resource, string Status, string? Replaces);
    private sealed record SkippedResource(PromptResource Resource, string Status);
    private sealed record RenderedPromptPart(string Key, string Markdown);
    private enum SystemPromptResourceKind { SystemPrompt, AgentPrompt }

    private sealed record SystemPromptResolvedComposition(string SystemPromptName, string SystemPromptReason, string AgentPromptName, string AgentPromptReason, SystemPromptPartOptions PartOptions)
    {
        public SystemPromptCompositionManifest ToManifest()
            => new(SystemPromptName, SystemPromptReason, AgentPromptName, AgentPromptReason, PartOptions);
    }
}

/// <summary>
/// Inputs used to build a CodeAlta system prompt.
/// </summary>
public sealed class SystemPromptBuildRequest
{
    /// <summary>Gets the provider key used by the active session.</summary>
    public required string ProviderKey { get; init; }

    /// <summary>Gets the optional provider type.</summary>
    public string? ProviderType { get; init; }

    /// <summary>Gets the optional protocol family.</summary>
    public string? ProtocolFamily { get; init; }

    /// <summary>Gets the selected model id.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the active session view.</summary>
    public required SessionViewDescriptor Session { get; init; }

    /// <summary>Session kind for prompt selection; defaults to the descriptor's kind.</summary>
    public string? SessionKind { get; init; }

    internal IReadOnlyList<AgentPromptDescriptor>? EffectivePrompts { get; init; }

    /// <summary>Gets the owning project, if any.</summary>
    public ProjectDescriptor? Project { get; init; }

    /// <summary>Gets an optional selected base name override.</summary>
    public string? SelectedBaseName { get; init; }

    /// <summary>Gets an optional selected session instruction name override.</summary>
    public string? SelectedInstructionName { get; init; }

    /// <summary>Gets an optional selected agent prompt name override.</summary>
    public string? SelectedPromptName { get; init; }

    /// <summary>Gets optional plugin-contributed agent prompt root folders.</summary>
    public IReadOnlyList<string> PluginPromptRoots { get; init; } = [];

    /// <summary>Gets the optional user profile root used to resolve <c>~/.alta</c>.</summary>
    public string? UserProfileRoot { get; init; }

    /// <summary>Gets the other tools' sources selected by the user's global settings.</summary>
    public CodeAlta.Agent.OtherToolFolders? OtherTools { get; init; }

    /// <summary>
    /// Gets whether the prompt reads what other tools keep in the home folder (<see cref="DiscoveryScope"/>, else
    /// <see cref="UserProfileRoot"/>): the agents of <c>~/.copilot/agents</c> and <c>~/.copilot/copilot-instructions.md</c>.
    /// True, the default; false for a separate profile, which reads none of them.
    /// </summary>
    public bool ReadsUserHome { get; init; } = true;

    /// <summary>Gets optional explicit home and lexical instruction ancestry limits; not a filesystem sandbox.</summary>
    public SessionDiscoveryScope? DiscoveryScope { get; init; }

    /// <summary>Gets the optional CodeAlta user-global root used to resolve prompt overrides.</summary>
    public string? UserCodeAltaRoot { get; init; }

    /// <summary>Gets the owning instance's state root for scratchpads, independent of shared user resources.</summary>
    public string? InstanceStateRoot { get; init; }

    /// <summary>
    /// Gets the folder of the scratchpads, when the instance keeps them elsewhere than in the <c>scratchpad</c> folder of
    /// <see cref="InstanceStateRoot"/>; null for that folder.
    /// </summary>
    public string? ScratchpadRoot { get; init; }

    /// <summary>
    /// Gets the scratchpad folder of the session alone, when it has one: a sandboxed session writes that folder and no
    /// other folder of the scratchpad, so its scratchpad file is named there. Null for the folder of every session.
    /// </summary>
    public string? SessionScratchpad { get; init; }

    /// <summary>Gets optional prompt part overrides.</summary>
    public PartialSystemPromptPartOptions? PartOptionsOverride { get; init; }

    /// <summary>Gets the session working directory.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets configured project roots.</summary>
    public IReadOnlyList<string> ProjectRoots { get; init; } = [];

    /// <summary>Gets enabled tool definitions.</summary>
    public IReadOnlyList<AgentToolDefinition> Tools { get; init; } = [];

    /// <summary>Gets available-skills markdown produced by the skill catalog.</summary>
    public string? AvailableSkillsMarkdown { get; init; }

    /// <summary>
    /// Gets the tiers of models of the space of the session, described in one line for the agents, or null when the
    /// user set none.
    /// </summary>
    public string? ModelTiers { get; init; }

    /// <summary>Gets whether, in the space of the session, a session goes on with the next model of its tier when its provider fails.</summary>
    public bool ModelFallback { get; init; }

    /// <summary>
    /// Gets whether, in the space of the session, a session that stopped on a limit with no model of its tier to take over
    /// resumes by itself once a limit resets.
    /// </summary>
    public bool ModelResume { get; init; }

    /// <summary>
    /// Gets the mode of Code Mode the session has: <c>off</c> when the host gives none; <c>on</c> when it has <c>exec</c>; <c>only</c> when
    /// <c>exec</c> takes over its other tools. The instructions tell a session with <c>exec</c> when to use it.
    /// </summary>
    public string CodeMode { get; init; } = "off";

    /// <summary>
    /// Gets when the headless run the session belongs to ends, when it has a time limit: the Session Context tells it, so
    /// that the agent sizes its work and its commands to the time left. Null for no limit.
    /// </summary>
    public DateTimeOffset? RunDeadline { get; init; }

    /// <summary>Gets active-skills markdown restored from session state.</summary>
    public string? ActiveSkillsMarkdown { get; init; }

    /// <summary>
    /// Gets the configured plans folder relative to the project root, used to expand <c>{{plans_folder}}</c> in prompts;
    /// defaults to <see cref="CodeAlta.Catalog.WorkItems.WorkItemFiles.PlansFolder"/> when null or blank.
    /// </summary>
    public string? PlansFolder { get; init; }

    internal IReadOnlyList<string> BoundSkillNames { get; init; } = [];

    internal IReadOnlyList<string> BoundSkills { get; init; } = [];

    /// <summary>
    /// Gets the space the session belongs to, which the Runtime Context names; null where the catalog has no space
    /// but the default one.
    /// </summary>
    public SpaceDescriptor? Space { get; init; }

    /// <summary>
    /// Gets what the space of the session has, which narrows the agent prompts the instructions list; null to list
    /// every prompt.
    /// </summary>
    public SpaceFilter? SpaceResources { get; init; }

    /// <summary>
    /// Gets the Git identity of the space of the session, the default space included: when it signs off commits,
    /// the Runtime Context says so, since Git has no setting for it.
    /// </summary>
    public SpaceGitIdentity? GitIdentity { get; init; }

    /// <summary>
    /// Gets whether the agent ends the message of its commits with <see cref="SystemPromptBuilder.CoAuthorTrailer"/>, as the
    /// setting <c>[commits] co_author</c> of the user says; the Runtime Context then asks for it.
    /// </summary>
    public bool CommitCoAuthor { get; init; }

    /// <summary>
    /// Gets the trailer that ends the message of the commits of the agent while <see cref="CommitCoAuthor"/> is on, as
    /// the setting <c>[commits] co_author_trailer</c> of the user says; null or empty for <see cref="SystemPromptBuilder.CoAuthorTrailer"/>.
    /// </summary>
    public string? CommitCoAuthorTrailer { get; init; }

    /// <summary>
    /// Gets what the agent is told about the texts it writes in an external system on the user's behalf (a pull request
    /// comment, an issue, chat, email), as the <c>[external_writing]</c> settings of the user say; null or empty when the
    /// user turned it off, and the instruction of CodeAlta unless set.
    /// </summary>
    public string? ExternalWritingInstruction { get; init; } = AttributionSettings.DefaultExternalWritingInstruction;

    /// <summary>
    /// Gets the built-in tools the session does without, from the settings of the user and of its space; the agent
    /// prompt adds its own <c>disabled_tools</c>. The text that names a tool turned off is left out. Null for none.
    /// </summary>
    public IReadOnlySet<string>? DisabledTools { get; init; }

    /// <summary>
    /// Gets the parts of the workflow the host leaves out of the prompt (<see cref="PromptFeatures"/>): the text of the
    /// prompt files that depends on one of them (<see cref="PromptFeatureConditions"/>) and the generated lines about it.
    /// Null for none, as in CodeAlta Desktop and TUI.
    /// </summary>
    public IReadOnlySet<string>? DisabledFeatures { get; init; }

    /// <summary>Gets instruction processing settings (<c>[instructions]</c>); defaults apply when null.</summary>
    public InstructionSettings? InstructionSettings { get; init; }

    /// <summary>Gets whether the CLI loads the project's Claude instructions and rules.</summary>
    public bool ExcludeClaudeProjectInstructions { get; init; }

    /// <summary>Gets whether the CLI loads its account's user instructions and rules.</summary>
    public bool ExcludeClaudeAccountInstructions { get; init; }

    /// <summary>Gets the folder of the active Claude Code account, if any.</summary>
    public string? ClaudeAccountFolder { get; init; }

    /// <summary>Gets user-level approved external <c>@import</c> targets for the active project.</summary>
    public IReadOnlyList<string>? ApprovedExternalInstructionImports { get; init; }

    /// <summary>
    /// Gets the persisted per-session memory index markdown (built by <c>MemoryPromptHelper</c>) placed in the
    /// session-specific suffix (order 950); null when memory is off or confidential.
    /// </summary>
    public string? MemoryIndexMarkdown { get; init; }
}

/// <summary>
/// Boolean controls for generated system prompt parts.
/// </summary>
/// <param name="Skills">Whether skills parts are included.</param>
/// <param name="ProjectContext">Whether project instruction/context files are included.</param>
/// <param name="RuntimeContext">Whether runtime facts are included.</param>
/// <param name="ToolGuidance">Whether generated tool-use guidance is included.</param>
public sealed record SystemPromptPartOptions(bool Skills, bool ProjectContext, bool RuntimeContext, bool ToolGuidance)
{
    /// <summary>Gets default prompt part options.</summary>
    public static SystemPromptPartOptions Default { get; } = new(true, true, true, true);
}

/// <summary>
/// Partial prompt part option override set.
/// </summary>
/// <param name="Skills">Optional skills toggle.</param>
/// <param name="ProjectContext">Optional project context toggle.</param>
/// <param name="RuntimeContext">Optional runtime context toggle.</param>
/// <param name="ToolGuidance">Optional tool guidance toggle.</param>
public sealed record PartialSystemPromptPartOptions(bool? Skills, bool? ProjectContext, bool? RuntimeContext, bool? ToolGuidance)
{
    /// <summary>Gets an empty partial option set.</summary>
    public static PartialSystemPromptPartOptions Empty { get; } = new(null, null, null, null);

    /// <summary>Merges this partial override over lower-precedence options.</summary>
    /// <param name="lower">Lower-precedence options.</param>
    /// <returns>The merged options.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="lower"/> is <see langword="null"/>.</exception>
    public SystemPromptPartOptions MergeOver(SystemPromptPartOptions lower)
    {
        ArgumentNullException.ThrowIfNull(lower);
        return new SystemPromptPartOptions(
            Skills ?? lower.Skills,
            ProjectContext ?? lower.ProjectContext,
            RuntimeContext ?? lower.RuntimeContext,
            ToolGuidance ?? lower.ToolGuidance);
    }
}

/// <summary>
/// Composed prompt bundle and build receipt.
/// </summary>
public sealed class SystemPromptBundle
{
    /// <summary>Gets the logical system message.</summary>
    public string? SystemMessage { get; init; }

    /// <summary>Gets the logical developer instructions.</summary>
    public string? DeveloperInstructions { get; init; }

    /// <summary>
    /// Gets what the instructions say of this session alone (the Session Context: where it works, its parent, its
    /// scratchpad), sent after <see cref="SystemMessage"/> and <see cref="DeveloperInstructions"/>, which are then the same
    /// text for the sessions of a prompt in other folders; null for none.
    /// </summary>
    public string? SessionInstructions { get; init; }

    /// <summary>Gets the stable effective prompt hash.</summary>
    public required string EffectivePromptHash { get; init; }

    /// <summary>Gets the prompt manifest.</summary>
    public required SystemPromptManifest Manifest { get; init; }

    /// <summary>Gets prompt statistics.</summary>
    public required SystemPromptStatistics Statistics { get; init; }

    /// <summary>Gets build diagnostics.</summary>
    public IReadOnlyList<SystemPromptDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>
    /// Gets the built-in tools the session does without: those of the request and the <c>disabled_tools</c> of the
    /// agent prompt. The session leaves them out of its tools.
    /// </summary>
    public IReadOnlySet<string> DisabledTools { get; init; } = FrozenSet<string>.Empty;

    internal IReadOnlyList<string> BoundSkillNames { get; init; } = [];

    internal IReadOnlyList<string> BoundSkills { get; init; } = [];
}

/// <summary>
/// Structured manifest describing a composed prompt.
/// </summary>
public sealed record SystemPromptManifest(
    int Version,
    string PromptId,
    string EffectivePromptHash,
    SystemPromptCompositionManifest Composition,
    SystemPromptProviderMapping Provider,
    IReadOnlyList<SystemPromptManifestPart> Parts,
    SystemPromptStatistics Statistics,
    IReadOnlyList<SystemPromptDiagnostic> Diagnostics);

/// <summary>
/// Prompt composition metadata.
/// </summary>
/// <param name="SystemPromptName">The selected system prompt id.</param>
/// <param name="SystemPromptReason">The reason/source for the selected system prompt id.</param>
/// <param name="AgentPromptName">The selected agent prompt id.</param>
/// <param name="AgentPromptReason">The reason/source for the selected agent prompt id.</param>
/// <param name="PartOptions">The effective generated prompt-part options.</param>
public sealed record SystemPromptCompositionManifest(
    string SystemPromptName,
    string SystemPromptReason,
    string AgentPromptName,
    string AgentPromptReason,
    SystemPromptPartOptions PartOptions);

/// <summary>
/// Provider mapping metadata for prompt audit.
/// </summary>
public sealed record SystemPromptProviderMapping(
    string ProviderKey,
    string? ProviderType,
    string? ProtocolFamily,
    string? Model,
    string ChannelMapping,
    bool AppliedToProvider,
    bool Lossy,
    IReadOnlyList<string> Notes);

/// <summary>
/// Manifest entry for one prompt part.
/// </summary>
public sealed record SystemPromptManifestPart(
    string Key,
    string Kind,
    string? Name,
    string Target,
    int Order,
    string SourceKind,
    string? Path,
    string Hash,
    int ApproxTokens,
    string Status,
    string? Replaces,
    IReadOnlyList<string> SourcePaths)
{
    /// <summary>Compact audit receipts describing instruction sources considered for this part.</summary>
    public IReadOnlyList<InstructionSourceReceipt> Receipts { get; init; } = [];
}

/// <summary>
/// Approximate prompt size statistics.
/// </summary>
public sealed record SystemPromptStatistics(int SystemApproxTokens, int DeveloperApproxTokens, int TotalApproxTokens, int SystemChars, int DeveloperChars, int PartCount)
{
    /// <summary>Creates statistics from logical messages and manifest parts.</summary>
    /// <param name="systemMessage">System message.</param>
    /// <param name="developerInstructions">Developer instructions.</param>
    /// <param name="parts">Manifest parts.</param>
    /// <returns>Prompt statistics.</returns>
    public static SystemPromptStatistics FromMessages(string? systemMessage, string? developerInstructions, IReadOnlyList<SystemPromptManifestPart> parts)
    {
        var systemChars = systemMessage?.Length ?? 0;
        var developerChars = developerInstructions?.Length ?? 0;
        var systemTokens = string.IsNullOrEmpty(systemMessage) ? 0 : Math.Max(1, (int)Math.Ceiling(systemChars / 4.0));
        var developerTokens = string.IsNullOrEmpty(developerInstructions) ? 0 : Math.Max(1, (int)Math.Ceiling(developerChars / 4.0));
        return new SystemPromptStatistics(systemTokens, developerTokens, systemTokens + developerTokens, systemChars, developerChars, parts.Count);
    }
}

/// <summary>
/// Prompt diagnostic severity.
/// </summary>
public enum SystemPromptDiagnosticSeverity
{
    /// <summary>An informational diagnostic.</summary>
    Info,

    /// <summary>A warning diagnostic.</summary>
    Warning,

    /// <summary>An error diagnostic.</summary>
    Error,
}

/// <summary>
/// Prompt build diagnostic.
/// </summary>
public sealed record SystemPromptDiagnostic(SystemPromptDiagnosticSeverity Severity, string Code, string Message, string? Path)
{
    /// <summary>Creates a warning diagnostic.</summary>
    public static SystemPromptDiagnostic Warning(string code, string message, string? path)
        => new(SystemPromptDiagnosticSeverity.Warning, code, message, path);

    /// <summary>Creates an error diagnostic.</summary>
    public static SystemPromptDiagnostic Error(string code, string message, string? path)
        => new(SystemPromptDiagnosticSeverity.Error, code, message, path);
}
