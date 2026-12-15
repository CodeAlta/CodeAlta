using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Tui.App.State;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;
using CodeAlta.Tui.Models;
using CodeAlta.Tui.Presentation.Prompting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Plugins;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.Plugins.Tui;
using XenoAtom.Terminal.UI;

namespace CodeAlta.Tui.App;

internal sealed class PluginHostBridge
{
    private readonly PluginRuntimeManager _runtime;
    private readonly Func<ProjectDescriptor?> _getCurrentProject;
    private readonly PluginFrontendBridge _frontend;
    private readonly PluginOrchestrationBridge _bridge;
    private readonly PluginAltaServiceBridge? _alta;
    private readonly CodeAlta.Tui.Plugins.TerminalPluginUi? _ui;
    private readonly PluginPromptContributionScope _promptContributionScope = new();

    public PluginHostBridge(PluginRuntimeManager runtime, Func<ProjectDescriptor?> getCurrentProject, PluginAltaServiceBridge? alta = null,
        CodeAlta.Tui.Plugins.TerminalPluginUi? ui = null, PluginOrchestrationBridge? bridge = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(getCurrentProject);
        _runtime = runtime;
        _bridge = bridge ?? new PluginOrchestrationBridge(runtime.Adapter, () => runtime.ActivePlugins);
        _getCurrentProject = getCurrentProject;
        _alta = alta;
        _ui = ui;
        _frontend = new PluginFrontendBridge(runtime, getCurrentProject);
    }

    public PluginFrontendBridge Frontend => _frontend;

    public PluginRuntimeManager Runtime => _runtime;

    public PluginAltaServiceBridge? Alta => _alta;

    /// <summary>Gets or initializes what reads the MCP servers a sandboxed session may use; null for a session that is not sandboxed.</summary>
    public Func<string, CancellationToken, ValueTask<IReadOnlyList<string>?>>? SandboxMcpServersOf { get => _bridge.SandboxMcpServersOf; init => _bridge.SandboxMcpServersOf = value; }

    /// <summary>Gets the window service of the plugins, which the application attaches itself to.</summary>
    public CodeAlta.Tui.Plugins.TerminalPluginUi? Ui => _ui;

    public IReadOnlyList<PluginResolvedResourceContribution> GetResources()
        => _frontend.GetResources();

    public IReadOnlyList<PluginCommandContribution> GetCommandContributions()
        => _frontend.GetCommandContributions();

    public IReadOnlyList<PluginPromptEditorContribution> GetPromptEditorContributions()
        => _frontend.GetPromptEditorContributions();

    public IReadOnlyList<string> GetPromptPlaceholderContributions()
        => _frontend.GetPromptPlaceholderContributions();

    public IReadOnlyList<PluginStatusItem> GetStatusItems(PluginUiRegion region, string? sessionId = null)
        => _frontend.GetStatusItems(region, sessionId);

    public IReadOnlyList<Visual> CreateVisuals(PluginUiRegion region, string? sessionId = null)
        => _frontend.CreateVisuals(region, sessionId);

    public Task<(IReadOnlyList<PluginTerminalRenderResult> Results, IReadOnlyList<PluginRuntimeDiagnostic> Diagnostics)> RenderAsync(
        PluginUiRegion region,
        string? target,
        object? payload,
        CancellationToken cancellationToken = default)
        => _frontend.RenderAsync(region, target, payload, cancellationToken);

    public async Task<PromptSubmission?> ProcessPromptSubmittingAsync(
        SessionViewDescriptor session,
        OpenSessionState tab,
        PromptSubmission prompt,
        bool isCodeAltaManagedProvider,
        CancellationToken cancellationToken)
    {
        var result = await _bridge.ProcessPromptAsync(
                prompt.Text,
                prompt.Images.Select(static image => new PluginPromptAttachment
                {
                    Kind = PluginPromptAttachmentKind.Image,
                    Path = image.Id,
                    DisplayName = image.Title,
                    MediaType = image.MediaType,
                }).ToArray(),
                CreateOptions(session, tab, isCodeAltaManagedProvider),
                cancellationToken);

        _promptContributionScope.Add(CreatePromptContributionScopeKey(session, tab), result.Result.TemporaryPromptContributions);

        if (result.Result.Disposition is PluginPromptDisposition.Cancel or PluginPromptDisposition.Handled)
        {
            return null;
        }

        return ApplyPromptProcessingResult(prompt, result.Result);
    }

    internal static PromptSubmission ApplyPromptProcessingResult(PromptSubmission prompt, PluginPromptResult result)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Disposition == PluginPromptDisposition.Continue)
        {
            return prompt;
        }

        var replacementText = result.ReplacementText ?? prompt.Text;
        var replacementImages = ResolveReplacementPromptImages(prompt.Images, result.ReplacementAttachments, out var imagesChanged);
        if (!imagesChanged && string.Equals(replacementText, prompt.Text, StringComparison.Ordinal))
        {
            return prompt;
        }

        return PromptSubmission.Create(replacementText, replacementImages, prompt.AskId);
    }

    private static IReadOnlyList<PromptImageAttachment> ResolveReplacementPromptImages(
        IReadOnlyList<PromptImageAttachment> currentImages,
        IReadOnlyList<PluginPromptAttachment> replacementAttachments,
        out bool imagesChanged)
    {
        imagesChanged = false;
        if (currentImages.Count == 0 || replacementAttachments.Count == 0)
        {
            return currentImages;
        }

        var imagesById = currentImages.ToDictionary(static image => image.Id, StringComparer.Ordinal);
        var mappedImages = new List<PromptImageAttachment>(replacementAttachments.Count);
        foreach (var attachment in replacementAttachments)
        {
            if (attachment.Kind != PluginPromptAttachmentKind.Image ||
                string.IsNullOrWhiteSpace(attachment.Path) ||
                !imagesById.TryGetValue(attachment.Path, out var image))
            {
                // Prompt submissions currently only carry pasted image bytes. If a plugin returns
                // another attachment shape, keep the pasted images instead of silently dropping them.
                imagesChanged = false;
                return currentImages;
            }

            if (!string.IsNullOrWhiteSpace(attachment.DisplayName))
            {
                image = image.WithTitle(attachment.DisplayName);
            }

            if (!string.IsNullOrWhiteSpace(attachment.MediaType))
            {
                image = image with { MediaType = attachment.MediaType.Trim() };
            }

            mappedImages.Add(image);
        }

        imagesChanged = mappedImages.Count != currentImages.Count;
        if (!imagesChanged)
        {
            for (var index = 0; index < currentImages.Count; index++)
            {
                if (!string.Equals(mappedImages[index].Id, currentImages[index].Id, StringComparison.Ordinal) ||
                    !string.Equals(mappedImages[index].Title, currentImages[index].Title, StringComparison.Ordinal) ||
                    !string.Equals(mappedImages[index].MediaType, currentImages[index].MediaType, StringComparison.Ordinal))
                {
                    imagesChanged = true;
                    break;
                }
            }
        }

        return mappedImages;
    }

    public Task<PluginAgentRunAugmentation> BuildAgentRunAugmentationAsync(
        SessionViewDescriptor session,
        OpenSessionState tab,
        SessionExecutionOptions executionOptions,
        AgentInput input,
        CancellationToken cancellationToken)
        => _bridge.BuildInteractiveRunAsync(executionOptions, input,
            CreateOptions(session, tab, IsCodeAltaManagedProvider(executionOptions.ProviderId)),
            _promptContributionScope.Take(CreatePromptContributionScopeKey(session, tab)), cancellationToken);

    public async Task<PluginCommandResult> ExecuteCommandAsync(PluginCommandContribution contribution, CancellationToken cancellationToken = default)
    {
        return await _frontend.ExecuteCommandAsync(contribution, cancellationToken);
    }

    public async Task ObserveAgentEventAsync(SessionViewDescriptor session, AgentEvent @event, CancellationToken cancellationToken = default)
    {
        var options = new PluginAdapterOperationOptions
        {
            ProjectId = session.ProjectRef,
            ProjectPath = ResolveProjectPath(session),
            SessionId = session.SessionId,
            RunId = @event.RunId?.Value,
            ProviderId = @event.ProviderId.Value,
            IsCodeAltaManagedProvider = IsCodeAltaManagedProvider(new ModelProviderId(@event.ProviderId.Value)),
        };
        var activePlugins = _runtime.ActivePlugins;
        if (activePlugins.Count == 0)
        {
            return;
        }

        var seed = activePlugins[0];
        await _runtime.Adapter.ObserveAgentEventAsync(activePlugins, new PluginAgentEventContext { Plugin = seed.Descriptor, Services = seed.RuntimeContext.Services, Event = @event }, options, cancellationToken);
    }

    public async Task<SessionViewPluginDerivedEventProjectionResult> ProjectSessionEventsAsync(
        SessionViewDescriptor session,
        OpenSessionState tab,
        IReadOnlyList<AgentEvent> events,
        bool isReplay,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(events);

        if (_runtime.ActivePlugins.Count == 0 || events.Count == 0)
        {
            return new SessionViewPluginDerivedEventProjectionResult([], []);
        }

        var projectPath = ResolveProjectPath(session) ?? _getCurrentProject()?.ProjectPath ?? Environment.CurrentDirectory;
        var unrestricted = SandboxMcpServersOf is { } lookup && !string.IsNullOrWhiteSpace(session.SessionId)
            && await lookup(session.SessionId, cancellationToken).ConfigureAwait(false) is null;
        var projector = new SessionPluginDerivedEventProjector(
            options => _runtime.Adapter.GetContributions<PluginSessionEventProjectionContribution>(PluginPoint.SessionEventProjection, options));
        return await projector.ProjectInteractiveAsync(
            new SessionCommandContext
            {
                ProjectId = session.ProjectRef ?? _getCurrentProject()?.Id ?? "current",
                ProjectPath = projectPath,
                PromptSessionId = tab.ActiveRunId?.Value ?? session.SessionId,
                ModelProviderId = tab.ProviderId.Value,
                ModelId = tab.ModelId,
                SessionId = session.SessionId,
            },
            events,
            isReplay,
            unrestricted,
            session.SpaceId,
            cancellationToken);
    }

    public async Task<PluginCompactionAugmentation> BeforeCompactionAsync(
        SessionViewDescriptor session,
        OpenSessionState tab,
        CancellationToken cancellationToken = default)
    {
        var activePlugins = _runtime.ActivePlugins;
        if (activePlugins.Count == 0)
        {
            return new PluginCompactionAugmentation();
        }

        var options = CreateOptions(session, tab, IsCodeAltaManagedProvider(new ModelProviderId(session.ResolvedProviderKey)));
        var seed = activePlugins[0];
        var metadata = new Dictionary<string, string>
        {
            ["SessionTitle"] = session.Title,
            ["ProviderId"] = session.ResolvedProviderKey,
        };
        var before = new PluginBeforeCompactionContext
        {
            Plugin = seed.Descriptor,
            Services = seed.RuntimeContext.Services,
            Scope = seed.RuntimeContext.Scope,
            ScopeProjectId = seed.RuntimeContext.ScopeProjectId,
            ScopeProjectPath = seed.RuntimeContext.ScopeProjectPath,
            ProjectId = options.ProjectId,
            ProjectPath = options.ProjectPath,
            SessionId = options.SessionId,
            RunId = options.RunId,
            ProviderId = options.ProviderId,
            Model = options.Model,
            CancellationToken = cancellationToken,
            CompactionId = tab.ActiveRunId?.Value,
            Metadata = metadata,
            PlanSummary = $"Manual compaction requested for '{session.Title}'.",
        };
        var instructions = new PluginCompactionInstructionContext
        {
            Plugin = seed.Descriptor,
            Services = seed.RuntimeContext.Services,
            Scope = seed.RuntimeContext.Scope,
            ScopeProjectId = seed.RuntimeContext.ScopeProjectId,
            ScopeProjectPath = seed.RuntimeContext.ScopeProjectPath,
            ProjectId = options.ProjectId,
            ProjectPath = options.ProjectPath,
            SessionId = options.SessionId,
            RunId = options.RunId,
            ProviderId = options.ProviderId,
            Model = options.Model,
            CancellationToken = cancellationToken,
            CompactionId = tab.ActiveRunId?.Value,
            Metadata = metadata,
            PreferredMaximumCharacters = 4_000,
        };
        var reducer = new PluginCompactionReducerContext
        {
            Plugin = seed.Descriptor,
            Services = seed.RuntimeContext.Services,
            Scope = seed.RuntimeContext.Scope,
            ScopeProjectId = seed.RuntimeContext.ScopeProjectId,
            ScopeProjectPath = seed.RuntimeContext.ScopeProjectPath,
            ProjectId = options.ProjectId,
            ProjectPath = options.ProjectPath,
            SessionId = options.SessionId,
            RunId = options.RunId,
            ProviderId = options.ProviderId,
            Model = options.Model,
            CancellationToken = cancellationToken,
            CompactionId = tab.ActiveRunId?.Value,
            Metadata = metadata,
            PayloadKind = "manual-compaction-plan",
            Payload = before.PlanSummary,
        };
        var result = await _runtime.Adapter.RunCompactionAsync(before, instructions, reducer, options: options, cancellationToken: cancellationToken);
        if (result.BeforeResults.FirstOrDefault(static item => item.Cancel)?.Reason is { } reason)
        {
            return new PluginCompactionAugmentation { CancelReason = reason };
        }

        var instructionText = string.Join(
            "\n\n",
            result.InstructionResults
                .Select(static item => item.Instructions)
                .Where(static item => !string.IsNullOrWhiteSpace(item))!);
        return new PluginCompactionAugmentation
        {
            Instructions = string.IsNullOrWhiteSpace(instructionText) ? null : instructionText,
        };
    }

    public async Task AfterCompactionAsync(
        SessionViewDescriptor session,
        OpenSessionState tab,
        bool succeeded,
        string? summary,
        CancellationToken cancellationToken = default)
    {
        var activePlugins = _runtime.ActivePlugins;
        if (activePlugins.Count == 0)
        {
            return;
        }

        var options = CreateOptions(session, tab, IsCodeAltaManagedProvider(new ModelProviderId(session.ResolvedProviderKey)));
        var seed = activePlugins[0];
        var after = new PluginAfterCompactionContext
        {
            Plugin = seed.Descriptor,
            Services = seed.RuntimeContext.Services,
            Scope = seed.RuntimeContext.Scope,
            ScopeProjectId = seed.RuntimeContext.ScopeProjectId,
            ScopeProjectPath = seed.RuntimeContext.ScopeProjectPath,
            ProjectId = options.ProjectId,
            ProjectPath = options.ProjectPath,
            SessionId = options.SessionId,
            RunId = options.RunId,
            ProviderId = options.ProviderId,
            Model = options.Model,
            CancellationToken = cancellationToken,
            CompactionId = tab.ActiveRunId?.Value,
            Metadata = new Dictionary<string, string>
            {
                ["SessionTitle"] = session.Title,
                ["ProviderId"] = session.ResolvedProviderKey,
            },
            Succeeded = succeeded,
            Summary = summary,
        };
        await _runtime.Adapter.RunCompactionAsync(after: after, options: options, cancellationToken: cancellationToken);
    }

    private PluginAdapterOperationOptions CreateOptions(SessionViewDescriptor? session, OpenSessionState? tab, bool isCodeAltaManagedProvider = false)
        => new()
        {
            ProjectId = session?.ProjectRef ?? _getCurrentProject()?.Id,
            ProjectPath = ResolveProjectPath(session) ?? _getCurrentProject()?.ProjectPath,
            SessionId = session?.SessionId,
            SpaceId = session?.SpaceId,
            RunId = tab?.ActiveRunId?.Value,
            ProviderId = tab?.ProviderId.Value ?? session?.ResolvedProviderKey,
            Model = tab?.ModelId,
            IsCodeAltaManagedProvider = isCodeAltaManagedProvider,
            HasInteractiveUi = true,
        };

    private string? ResolveProjectPath(SessionViewDescriptor? session)
    {
        if (session is null)
        {
            return null;
        }

        var project = _getCurrentProject();
        if (project is not null && string.Equals(project.Id, session.ProjectRef, StringComparison.OrdinalIgnoreCase))
        {
            return project.ProjectPath;
        }

        return session.WorkingDirectory;
    }

    private static bool IsCodeAltaManagedProvider(ModelProviderId providerId)
        => !string.Equals(providerId.Value, ModelProviderIds.Codex.Value, StringComparison.OrdinalIgnoreCase) &&
           !string.Equals(providerId.Value, ModelProviderIds.Copilot.Value, StringComparison.OrdinalIgnoreCase);



    private static PluginPromptContributionScopeKey CreatePromptContributionScopeKey(SessionViewDescriptor session, OpenSessionState tab)
        => new(session.SessionId, tab.ActiveRunId?.Value);

}

internal sealed record PluginCompactionAugmentation
{
    public string? CancelReason { get; init; }

    // Goes with the compaction (AgentCompactionOptions), never into the instructions of the session.
    public string? Instructions { get; init; }
}
