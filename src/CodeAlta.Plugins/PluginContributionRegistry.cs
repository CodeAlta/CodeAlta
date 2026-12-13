using System.Globalization;
using System.Text;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

/// <summary>
/// Describes a runtime-owned contribution registration.
/// </summary>
public sealed record PluginContributionRegistration
{
    /// <summary>Opaque identity of this registration for host tool caches. Never reused after reload.</summary>
    public Guid OwnerToken { get; } = Guid.NewGuid();

    /// <summary>Gets the host's provenance for the activation that owns this contribution.</summary>
    public PluginOrigin Origin { get; internal init; } = new(PluginOriginKind.Local);

    /// <summary>Gets the contribution handle.</summary>
    public required PluginContributionHandle Handle { get; init; }

    /// <summary>Gets the contribution instance.</summary>
    public required object Contribution { get; init; }

    /// <summary>Gets the source plugin scope.</summary>
    public required PluginScope Scope { get; init; }

    /// <summary>Gets the project id for project-scoped contributions, when known.</summary>
    public string? ScopeProjectId { get; init; }

    /// <summary>Gets the project path for project-scoped contributions, when known.</summary>
    public string? ScopeProjectPath { get; init; }

    /// <summary>Gets the load unit kind that supplied the contribution.</summary>
    public PluginLoadUnitKind LoadUnitKind { get; init; } = PluginLoadUnitKind.Source;

    /// <summary>
    /// Gets the id the configuration names the plugin by (<c>[plugins.&lt;id&gt;]</c>): the folder of a source package,
    /// the name of a plugin of the application; <see langword="null"/> when not known, where no space applies.
    /// </summary>
    public string? PluginId { get; init; }
}

/// <summary>An automation trigger a running plugin gives, with that plugin.</summary>
/// <param name="Contribution">The trigger.</param>
/// <param name="PluginId">The id the configuration names the plugin by.</param>
/// <param name="Scope">The scope of the plugin.</param>
/// <param name="ScopeProjectId">The project of a plugin of a project: only the automations of that project use its triggers.</param>
public sealed record PluginAutomationTriggerRegistration(PluginAutomationTriggerContribution Contribution, string PluginId, PluginScope Scope, string? ScopeProjectId);

/// <summary>What a running plugin brings to artifacts (a type, a store, an exporter), with the plugin that brings it.</summary>
/// <typeparam name="T">The kind of contribution.</typeparam>
/// <param name="Contribution">The contribution.</param>
/// <param name="PluginId">The id the configuration names the plugin by.</param>
/// <param name="Scope">The scope of the plugin.</param>
/// <param name="ScopeProjectId">The project of a plugin of a project: only the artifacts of that project use what it brings.</param>
/// <param name="ScopeProjectPath">The folder of that project, for a host that knows a project by its folder.</param>
public sealed record PluginArtifactRegistration<T>(T Contribution, string PluginId, PluginScope Scope, string? ScopeProjectId, string? ScopeProjectPath)
    where T : class
{
    /// <summary>Gets the key of the running plugin that brings it: two packages may share an id, one of every project and one of a project.</summary>
    public string? RuntimeKey { get; init; }
}

/// <summary>
/// Describes a contribution summary for diagnostics and management UI display.
/// </summary>
public sealed record PluginContributionSummary
{
    /// <summary>Gets the contribution handle.</summary>
    public required PluginContributionHandle Handle { get; init; }

    /// <summary>Gets the plugin load unit kind.</summary>
    public required PluginLoadUnitKind LoadUnitKind { get; init; }

    /// <summary>Gets the plugin scope.</summary>
    public required PluginScope Scope { get; init; }

    /// <summary>Gets the project id for project-scoped contributions, when known.</summary>
    public string? ScopeProjectId { get; init; }

    /// <summary>Gets the project path for project-scoped contributions, when known.</summary>
    public string? ScopeProjectPath { get; init; }

    /// <summary>Gets the contribution implementation type name.</summary>
    public required string ContributionTypeName { get; init; }

    /// <summary>Gets what else a person reading the list needs to know of the contribution (the place of a button, for example), or <see langword="null"/>.</summary>
    public string? Detail { get; init; }
}

/// <summary>
/// Stores plugin-owned contributions and removes them by plugin owner during deactivation.
/// </summary>
public sealed class PluginContributionRegistry
{
    private readonly object _gate = new();
    private readonly List<PluginContributionRegistration> _registrations = [];
    private readonly List<PluginRuntimeDiagnostic> _diagnostics = [];

    /// <summary>
    /// Registers contribution instances for a plugin.
    /// </summary>
    /// <param name="descriptor">The plugin descriptor.</param>
    /// <param name="scope">The plugin scope.</param>
    /// <param name="scopeProjectId">The scoped project id, when known.</param>
    /// <param name="scopeProjectPath">The scoped project path, when known.</param>
    /// <param name="point">The contribution point.</param>
    /// <param name="contributions">The contribution instances.</param>
    /// <param name="activationGeneration">The activation generation.</param>
    /// <returns>The created contribution registrations.</returns>
    public IReadOnlyList<PluginContributionRegistration> Register(
        PluginDescriptor descriptor,
        PluginScope scope,
        string? scopeProjectId,
        string? scopeProjectPath,
        PluginPoint point,
        IEnumerable<object> contributions,
        int activationGeneration)
        => Register(descriptor, scope, scopeProjectId, scopeProjectPath, point, contributions, activationGeneration, pluginId: null);

    /// <summary>
    /// Registers contribution instances for a plugin that the configuration names by <paramref name="pluginId"/>.
    /// </summary>
    /// <param name="descriptor">The plugin descriptor.</param>
    /// <param name="scope">The plugin scope.</param>
    /// <param name="scopeProjectId">The scoped project id, when known.</param>
    /// <param name="scopeProjectPath">The scoped project path, when known.</param>
    /// <param name="point">The contribution point.</param>
    /// <param name="contributions">The contribution instances.</param>
    /// <param name="activationGeneration">The activation generation.</param>
    /// <param name="pluginId">The id of the plugin in the configuration, which its spaces are assigned to; <see langword="null"/> when not known.</param>
    /// <returns>The created contribution registrations.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="descriptor"/> or <paramref name="contributions"/> is <see langword="null"/>.</exception>
    public IReadOnlyList<PluginContributionRegistration> Register(
        PluginDescriptor descriptor,
        PluginScope scope,
        string? scopeProjectId,
        string? scopeProjectPath,
        PluginPoint point,
        IEnumerable<object> contributions,
        int activationGeneration,
        string? pluginId)
        => Register(descriptor, scope, scopeProjectId, scopeProjectPath, point, contributions, activationGeneration, pluginId, origin: null);

    internal IReadOnlyList<PluginContributionRegistration> Register(
        PluginDescriptor descriptor,
        PluginScope scope,
        string? scopeProjectId,
        string? scopeProjectPath,
        PluginPoint point,
        IEnumerable<object> contributions,
        int activationGeneration,
        string? pluginId,
        PluginOrigin? origin)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(contributions);
        // Only the standalone registry API has no activation. Runtime ownership never comes from metadata.
        var loadUnitKind = origin is null ? GetLoadUnitKind(descriptor)
            : origin.Kind == PluginOriginKind.BuiltIn ? PluginLoadUnitKind.BuiltIn : PluginLoadUnitKind.Source;
        var created = contributions
            .Select((contribution, ordinal) => new PluginContributionRegistration
            {
                Handle = PluginContributionHandle.Create(
                    descriptor.RuntimeKey,
                    descriptor.TypeName,
                    point,
                    GetNaturalName(contribution),
                    ordinal,
                    activationGeneration),
                Contribution = contribution,
                Scope = scope,
                ScopeProjectId = scopeProjectId,
                ScopeProjectPath = scopeProjectPath,
                LoadUnitKind = loadUnitKind,
                Origin = origin ?? new PluginOrigin(PluginOriginKind.Local, scopeProjectPath),
                PluginId = pluginId,
            })
            .ToArray();

        lock (_gate)
        {
            AddConflictDiagnostics(descriptor, created);
            _registrations.AddRange(created);
            SortRegistrations(_registrations);
        }

        return created;
    }

    /// <summary>
    /// Gets a snapshot of registered contributions.
    /// </summary>
    /// <returns>Contribution registrations in deterministic runtime order.</returns>
    public IReadOnlyList<PluginContributionRegistration> GetSnapshot()
    {
        lock (_gate)
        {
            return _registrations.ToArray();
        }
    }

    /// <summary>
    /// Gets a contribution summary snapshot for diagnostics and management UI display.
    /// </summary>
    /// <returns>Contribution summaries in deterministic runtime order.</returns>
    public IReadOnlyList<PluginContributionSummary> GetContributionSummaries()
    {
        lock (_gate)
        {
            return _registrations.Select(static registration => new PluginContributionSummary
            {
                Handle = registration.Handle,
                LoadUnitKind = registration.LoadUnitKind,
                Scope = registration.Scope,
                ScopeProjectId = registration.ScopeProjectId,
                ScopeProjectPath = registration.ScopeProjectPath,
                ContributionTypeName = registration.Contribution.GetType().FullName ?? registration.Contribution.GetType().Name,
                Detail = registration.Contribution is PluginButtonContribution button ? $"{button.Place} button" : null,
            }).ToArray();
        }
    }

    /// <summary>
    /// Gets contribution conflict/override diagnostics recorded during registration.
    /// </summary>
    /// <returns>Diagnostic snapshot.</returns>
    public IReadOnlyList<PluginRuntimeDiagnostic> GetDiagnostics()
    {
        lock (_gate)
        {
            return _diagnostics.ToArray();
        }
    }

    /// <summary>
    /// Removes all contributions owned by a plugin runtime key.
    /// </summary>
    /// <param name="pluginRuntimeKey">The plugin runtime key.</param>
    /// <returns>The removed contributions.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="pluginRuntimeKey"/> is empty.</exception>
    public IReadOnlyList<PluginContributionRegistration> RemoveByPlugin(string pluginRuntimeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginRuntimeKey);
        lock (_gate)
        {
            var removed = _registrations
                .Where(registration => string.Equals(registration.Handle.PluginRuntimeKey, pluginRuntimeKey, StringComparison.Ordinal))
                .ToArray();
            _registrations.RemoveAll(registration => string.Equals(registration.Handle.PluginRuntimeKey, pluginRuntimeKey, StringComparison.Ordinal));
            return removed;
        }
    }

    /// <summary>
    /// Determines whether a registration applies to a project.
    /// </summary>
    /// <param name="registration">The registration.</param>
    /// <param name="projectId">The project id, when known.</param>
    /// <param name="projectPath">The project path, when known.</param>
    /// <returns><see langword="true"/> when the registration applies to the supplied project.</returns>
    public static bool AppliesToProject(PluginContributionRegistration registration, string? projectId, string? projectPath)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.Scope == PluginScope.Global)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(registration.ScopeProjectId) &&
            !string.IsNullOrWhiteSpace(projectId) &&
            string.Equals(registration.ScopeProjectId, projectId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(registration.ScopeProjectPath) &&
            !string.IsNullOrWhiteSpace(projectPath))
        {
            return string.Equals(
                Path.GetFullPath(registration.ScopeProjectPath),
                Path.GetFullPath(projectPath),
                StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Determines whether a contribution applies to a project, as <see cref="AppliesToProject(PluginContributionRegistration, string?, string?)"/>
    /// does, a sub-project of a monorepo included: a contribution of a plugin of the folder of a project the sub-project
    /// inherits its setup from (its repository) applies to it.
    /// </summary>
    /// <param name="registration">The contribution.</param>
    /// <param name="projectId">The project identifier to test.</param>
    /// <param name="projectPath">The project path to test.</param>
    /// <param name="inheritedRoots">The folders the project inherits its setup from, the nearest first; empty for a project that is no sub-project.</param>
    /// <returns><see langword="true"/> when the contribution applies to the project or to a folder it inherits from.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="registration"/> or <paramref name="inheritedRoots"/> is <see langword="null"/>.</exception>
    public static bool AppliesToProject(PluginContributionRegistration registration, string? projectId, string? projectPath, IReadOnlyList<string> inheritedRoots)
    {
        ArgumentNullException.ThrowIfNull(inheritedRoots);
        return AppliesToProject(registration, projectId, projectPath)
            || inheritedRoots.Any(root => AppliesToProject(registration, projectId: null, root));
    }

    /// <summary>
    /// Gets the id the configuration names a plugin by: the folder of its source package, else the name after
    /// <c>builtin:</c> of a plugin of the application, else its runtime key.
    /// </summary>
    /// <param name="runtimeKey">The runtime key of the plugin.</param>
    /// <param name="packageId">The id of its source package, when it has one.</param>
    /// <returns>The id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="runtimeKey"/> is <see langword="null"/>.</exception>
    public static string PluginIdOf(string runtimeKey, string? packageId)
    {
        ArgumentNullException.ThrowIfNull(runtimeKey);
        return packageId ?? (runtimeKey.StartsWith("builtin:", StringComparison.Ordinal) ? runtimeKey["builtin:".Length..] : runtimeKey);
    }

    private static void SortRegistrations(List<PluginContributionRegistration> registrations)
    {
        registrations.Sort(static (left, right) =>
        {
            var kind = GetLoadUnitKindOrder(left.LoadUnitKind).CompareTo(GetLoadUnitKindOrder(right.LoadUnitKind));
            if (kind != 0)
            {
                return kind;
            }

            var scope = GetScopeOrder(left.Scope).CompareTo(GetScopeOrder(right.Scope));
            if (scope != 0)
            {
                return scope;
            }

            var point = left.Handle.Point.CompareTo(right.Handle.Point);
            if (point != 0)
            {
                return point;
            }

            var order = GetContributionOrder(left.Contribution).CompareTo(GetContributionOrder(right.Contribution));
            if (order != 0)
            {
                return order;
            }

            var plugin = string.Compare(left.Handle.PluginRuntimeKey, right.Handle.PluginRuntimeKey, StringComparison.Ordinal);
            if (plugin != 0)
            {
                return plugin;
            }

            return left.Handle.Ordinal.CompareTo(right.Handle.Ordinal);
        });
    }

    private void AddConflictDiagnostics(PluginDescriptor descriptor, IReadOnlyList<PluginContributionRegistration> created)
    {
        foreach (var registration in created)
        {
            foreach (var key in GetConflictKeys(registration).DistinctBy(static key => key.Value, StringComparer.OrdinalIgnoreCase))
            {
                var conflict = _registrations.FirstOrDefault(existing =>
                    existing.Handle.Point == registration.Handle.Point &&
                    GetConflictKeys(existing).Any(existingKey => string.Equals(existingKey.Value, key.Value, StringComparison.OrdinalIgnoreCase)));
                if (conflict is null)
                {
                    continue;
                }

                _diagnostics.Add(new PluginRuntimeDiagnostic
                {
                    Severity = PluginDiagnosticSeverity.Warning,
                    Source = PluginRuntimeDiagnosticSource.Contribution,
                    Message = $"Contribution '{key.DisplayName}' for point '{registration.Handle.Point}' from plugin '{registration.Handle.PluginRuntimeKey}' shadows contribution from plugin '{conflict.Handle.PluginRuntimeKey}'.",
                    RuntimeKey = descriptor.RuntimeKey,
                    Metadata = new Dictionary<string, string>
                    {
                        ["Point"] = registration.Handle.Point.ToString(),
                        ["NaturalName"] = registration.Handle.NaturalName ?? string.Empty,
                        ["ConflictKind"] = key.Kind,
                        ["ConflictKey"] = key.Value,
                        ["ShadowedPluginRuntimeKey"] = conflict.Handle.PluginRuntimeKey,
                        ["ShadowingPluginRuntimeKey"] = registration.Handle.PluginRuntimeKey,
                    },
                });
            }
        }
    }

    internal static IEnumerable<ContributionConflictKey> GetConflictKeys(PluginContributionRegistration registration)
    {
        switch (registration.Contribution)
        {
            case PluginCommandContribution command:
                yield return new ContributionConflictKey("command", $"command:{command.Name}", command.Name);
                if (command.KeyBinding is { } binding)
                {
                    yield return new ContributionConflictKey("keybinding", GetBindingConflictKey(binding), binding.ToString());
                }

                yield break;
            case PluginAgentToolContribution tool:
                yield return new ContributionConflictKey("tool", $"tool:{tool.Definition.Spec.Name}", tool.Definition.Spec.Name);
                yield break;
            case PluginAltaCommandContribution alta:
                yield return new ContributionConflictKey("alta-command", $"alta:{alta.Path}", alta.Path);
                yield break;
            case PluginSystemPromptContribution prompt when !string.IsNullOrWhiteSpace(prompt.Title):
                yield return new ContributionConflictKey("prompt-part", $"prompt:{prompt.Channel}:{prompt.Title}", prompt.Title!);
                yield break;
            case PluginInstructionProcessorContribution processor when !string.IsNullOrWhiteSpace(processor.Name):
                yield return new ContributionConflictKey("instruction-processor", $"instruction-processor:{processor.Name}", processor.Name!);
                yield break;
            case PluginPromptEditorContribution promptEditor:
                yield return new ContributionConflictKey("prompt-editor", $"prompt-editor:{promptEditor.Name}", promptEditor.Name);
                yield break;
            case PluginPromptPickerContribution picker:
                // Two pickers cannot open on the same character.
                yield return new ContributionConflictKey("prompt-picker", $"prompt-picker:{picker.Trigger}", picker.Trigger.ToString());
                yield break;
            case PluginResourceContribution resource:
                yield return new ContributionConflictKey("resource", $"resource:{resource.Kind}:{resource.Path}", $"{resource.Kind}:{resource.Path}");
                yield break;
            case PluginRendererContribution renderer:
                yield return new ContributionConflictKey("ui-renderer", $"ui:{renderer.Region}:renderer:{renderer.Target}", $"{renderer.Region}:{renderer.Target}");
                yield break;
            case PluginButtonContribution button:
                // A button belongs to the plugin that puts it: two plugins with the same identifier do not shadow each other.
                yield return new ContributionConflictKey("ui-button", $"button:{registration.Handle.PluginRuntimeKey}:{button.Id}", button.Id);
                yield break;
            case PluginModelProviderContribution provider:
                // One plugin runs the providers of a type: a second one with the same type shadows the first.
                yield return new ContributionConflictKey("model-provider", $"model-provider:{provider.ProviderType}", provider.ProviderType);
                yield break;
            case PluginSettingContribution setting:
                // A setting belongs to its plugin: two plugins with the same key do not shadow each other.
                yield return new ContributionConflictKey("setting", $"setting:{registration.Handle.PluginRuntimeKey}:{setting.Key}", setting.Key);
                yield break;
            case PluginLandingCardContribution card:
                // A card belongs to the plugin that pins it: two plugins with the same identifier do not shadow each other.
                yield return new ContributionConflictKey("landing-card", $"landing-card:{registration.Handle.PluginRuntimeKey}:{card.Id}", card.Id);
                yield break;
            case PluginAutomationTriggerContribution trigger:
                // A configuration file names a trigger by its type: a second plugin with the same type shadows the first.
                yield return new ContributionConflictKey("automation-trigger", $"automation-trigger:{trigger.Type}", trigger.Type);
                yield break;
            case PluginScriptContribution script:
                // A script is run by its name: a second plugin with the same name shadows the first.
                yield return new ContributionConflictKey("script", $"script:{script.Name}", script.Name);
                yield break;
            case PluginCredentialProviderContribution credential:
                // The configuration names a credential provider by its type: a second plugin with the same type shadows the first.
                yield return new ContributionConflictKey("credential-provider", $"credential-provider:{credential.Type}", credential.Type);
                yield break;
            case PluginUiContribution ui:
                yield return new ContributionConflictKey("ui-region", $"ui:{ui.Region}:{ui.Name ?? ui.GetType().Name}", $"{ui.Region}:{ui.Name ?? ui.GetType().Name}");
                yield break;
        }

        if (registration.Handle.NaturalName is not null)
        {
            yield return new ContributionConflictKey("natural-name", $"{registration.Handle.Point}:{registration.Handle.NaturalName}", registration.Handle.NaturalName);
        }
    }

    private static string GetBindingConflictKey(PluginKeyBinding binding)
    {
        var builder = new StringBuilder("keybinding:");
        builder.Append(binding.Count.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var stroke in binding.Gestures)
        {
            builder.Append(stroke.Character is null ? 'N' : 'U');
            var identity = stroke.Character is { } character ? character.Value : (int)stroke.Key;
            builder.Append(identity.ToString("X6", CultureInfo.InvariantCulture)).Append('/');
            builder.Append(((int)stroke.Modifiers).ToString("X2", CultureInfo.InvariantCulture)).Append(';');
        }
        return builder.ToString();
    }

    private static PluginLoadUnitKind GetLoadUnitKind(PluginDescriptor descriptor)
    {
        if (descriptor.Metadata.TryGetValue("PluginKind", out var value) &&
            Enum.TryParse<PluginLoadUnitKind>(value, ignoreCase: true, out var kind))
        {
            return kind;
        }

        return PluginLoadUnitKind.Source;
    }

    private static int GetLoadUnitKindOrder(PluginLoadUnitKind kind)
        => kind == PluginLoadUnitKind.BuiltIn ? 0 : 1;

    private static int GetScopeOrder(PluginScope scope)
        => scope == PluginScope.Global ? 1 : 2;

    private static int GetContributionOrder(object contribution)
        => contribution switch
        {
            PluginStartupContribution startup => startup.Order,
            PluginCommandContribution command => command.Order,
            PluginSystemPromptContribution prompt => prompt.Order,
            PluginPromptProcessorContribution processor => processor.Order,
            PluginInstructionProcessorContribution processor => processor.Order,
            PluginPromptEditorContribution promptEditor => promptEditor.Order,
            PluginPromptPickerContribution picker => picker.Order,
            PluginUiContribution ui => ui.Order,
            PluginResourceContribution resource => resource.Precedence,
            PluginAltaCommandContribution alta => alta.Order,
            PluginCompactionContribution compaction => compaction.Order,
            PluginCanvasContribution canvas => canvas.Order,
            PluginLandingCardContribution card => card.Order,
            PluginSettingContribution setting => setting.Order,
            PluginAutomationTriggerContribution trigger => trigger.Order,
            _ => 0,
        };

    private static string? GetNaturalName(object contribution)
        => contribution switch
        {
            PluginStartupContribution startup => startup.Name,
            PluginCommandContribution command => command.Name,
            PluginAgentToolContribution tool => tool.Definition.Spec.Name,
            PluginAltaCommandContribution alta => alta.Path,
            PluginSystemPromptContribution prompt => prompt.Title,
            PluginPromptProcessorContribution _ => null,
            PluginInstructionProcessorContribution processor => processor.Name,
            PluginPromptEditorContribution promptEditor => promptEditor.Name,
            PluginPromptPickerContribution picker => picker.Name,
            PluginButtonContribution button => button.Id,
            PluginUiContribution ui => ui.Name,
            PluginResourceContribution resource => resource.Path,
            PluginCompactionContribution _ => null,
            PluginCanvasContribution canvas => canvas.Id,
            PluginLandingCardContribution card => card.Id,
            PluginModelProviderContribution provider => provider.ProviderType,
            PluginSettingContribution setting => setting.Key,
            PluginAutomationTriggerContribution trigger => trigger.Type,
            PluginScriptContribution script => script.Name,
            PluginCredentialProviderContribution credential => credential.Type,
            ArtifactTypeContribution type => type.Id,
            ArtifactStoreContribution store => store.Id,
            ArtifactExporterContribution exporter => exporter.Id,
            _ => null,
        };

    internal sealed record ContributionConflictKey(string Kind, string Value, string DisplayName);
}
