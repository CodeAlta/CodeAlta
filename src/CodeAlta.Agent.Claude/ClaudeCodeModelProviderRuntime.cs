using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;

namespace CodeAlta.Agent.Claude;

/// <summary>
/// Model provider that runs CodeAlta sessions through the Claude Code CLI the user installed and signed in to.
/// </summary>
public sealed class ClaudeCodeModelProviderRuntime : IAgentModelProviderRuntime, IAgentSessionRelocationProvider, IAgentSessionTransferProvider, IAgentSideForkStorage
{
    /// <inheritdoc/>
    public void DeleteSideFork(Guid conversation, string workingDirectory)
    {
        var folder = Path.Combine(ClaudeCodeProjectFolders.GetProjectsFolder(_options.ResolveConfigRoot()), ClaudeCodeProjectFolders.GetFolderName(workingDirectory));
        if (!Directory.Exists(folder) || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) return;
        File.Delete(Path.Combine(folder, $"{conversation:D}.jsonl"));
    }

    /// <summary>The provider type of the configuration (<c>type = "claude-code"</c>).</summary>
    public const string ProviderType = "claude-code";

    /// <summary>The protocol family recorded in the journals of the sessions of this provider.</summary>
    public const string ProtocolFamily = "claude-code";

    private readonly ClaudeCodeModelProviderRuntimeOptions _options;
    private readonly ClaudeCodeModelCatalog _modelCatalog;
    private readonly ClaudeCodeTurnExecutor _turnExecutor;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClaudeCodeModelProviderRuntime"/> class.
    /// </summary>
    /// <param name="options">The provider runtime options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The provider key of <paramref name="options"/> is empty.</exception>
    public ClaudeCodeModelProviderRuntime(ClaudeCodeModelProviderRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ProviderKey);

        _options = options;
        Descriptor = CreateDescriptor(options);
        RuntimeDescriptor = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = ProtocolFamily,
            ProviderKey = Descriptor.ProviderId.Value,
            DisplayName = Descriptor.DisplayName,
            TransportKind = AgentTransportKind.ClaudeCodeCli,
            IsDefault = options.IsDefault,
            Profile = new AgentProviderProfile
            {
                SupportsReasoningEffort = true,
                SupportsToolResultImages = true,
                SupportsToolDeferral = true,
                PermissionModes = ClaudeCodeModelProviderRuntimeOptions.PermissionModes,
            },
            // The CLI keeps the context of a session and compacts it itself.
            Compaction = AgentCompactionSettings.Default with { Enabled = false },
        };
        _modelCatalog = new ClaudeCodeModelCatalog(options);
        _turnExecutor = new ClaudeCodeTurnExecutor(options);
    }

    /// <inheritdoc />
    public ModelProviderDescriptor Descriptor { get; }

    /// <inheritdoc />
    public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; }

    /// <inheritdoc />
    public IModelProviderModelCatalog? ModelCatalog => _modelCatalog;

    /// <summary>
    /// Creates the descriptor of a provider with these options, without starting anything.
    /// </summary>
    /// <param name="options">The provider runtime options.</param>
    /// <returns>The provider descriptor.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public static ModelProviderDescriptor CreateDescriptor(ClaudeCodeModelProviderRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var providerKey = options.ProviderKey.Trim();
        var displayName = string.IsNullOrWhiteSpace(options.DisplayName) ? providerKey : options.DisplayName.Trim();
        return new ModelProviderDescriptor(new ModelProviderId(providerKey), displayName, ProviderType)
        {
            IsDefault = options.IsDefault,
            IsEnabled = options.IsEnabled,
            DefaultModelId = string.IsNullOrWhiteSpace(options.SingleModelId) ? options.DefaultModelId : options.SingleModelId,
            ModelOrder = options.ModelOrder,
            ModelVisibility = options.ModelVisibility,
            DefaultReasoningEffort = options.DefaultReasoningEffort,
            DefaultContextSize = options.DefaultContextSize,
            PermissionModes = ClaudeCodeModelProviderRuntimeOptions.PermissionModes,
            DefaultPermissionMode = string.IsNullOrWhiteSpace(options.PermissionMode) ? null : options.PermissionMode.Trim(),
            SupportsRemoteControl = true,
            SupportsCloudSessions = true,
            SharesConversations = true,
        };
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Asks the CLI for its models and whether it is signed in. No model is called.
    /// </summary>
    /// <inheritdoc />
    public async Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!Descriptor.IsEnabled)
        {
            return new ModelProviderProbeResult { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Disabled };
        }

        ClaudeCodeInspection inspection;
        try
        {
            inspection = await _modelCatalog.InspectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return new ModelProviderProbeResult
            {
                ProviderId = Descriptor.ProviderId,
                Availability = ModelProviderAvailability.Failed,
                StatusMessage = ex.Message,
                // A missing executable is installed; one that does not run or answer is looked at in a terminal.
                ErrorCategory = ex is ClaudeCodeNotFoundException ? "claude-code-not-found" : "claude-code-unavailable",
            };
        }

        if (!inspection.IsSignedIn)
        {
            return new ModelProviderProbeResult
            {
                ProviderId = Descriptor.ProviderId,
                Availability = ModelProviderAvailability.Failed,
                Models = inspection.Models,
                StatusMessage = _options.SignInHintOfHost is { Length: > 0 } host
                    ? $"Claude Code is not signed in on this machine. {host}."
                    : $"Claude Code is not signed in. {_options.SignInHint()}, then refresh the providers. CodeAlta does not handle the credentials of Claude Code.",
                ErrorCategory = "claude-code-signed-out",
            };
        }

        return new ModelProviderProbeResult
        {
            ProviderId = Descriptor.ProviderId,
            Availability = ModelProviderAvailability.Ready,
            Models = inspection.Models,
            SelectedModelId = Descriptor.DefaultModelId,
            SelectedReasoningEffort = Descriptor.DefaultReasoningEffort,
            StatusMessage = (inspection.AccountSummary is { Length: > 0 } account
                ? $"Claude Code at {inspection.ExecutablePath} ({account})."
                : $"Claude Code at {inspection.ExecutablePath}.") + (inspection.VersionWarning is { } warning ? " " + warning : ""),
            Capabilities = CloudCapability(inspection.AccountSummary) is { } cloud ? [cloud] : [],
        };
    }

    /// <summary>The identifier of the capability that says whether the account of the provider can run cloud sessions.</summary>
    public const string CloudSessionsCapability = "cloud-sessions";

    // Cloud sessions run on a claude.ai plan (Pro, Max, Team, Enterprise), not on an API key or a cloud platform. The
    // inspection names the plan, or how the CLI is signed in otherwise; nothing is said when it names nothing.
    internal static ModelProviderCapability? CloudCapability(string? accountSummary)
    {
        if (string.IsNullOrWhiteSpace(accountSummary)) return null;
        var plan = accountSummary.Trim().ToLowerInvariant();
        var subscription = plan is "pro" or "max" or "team" or "enterprise" || plan.StartsWith("claude_", StringComparison.Ordinal)
            || plan.Contains("max", StringComparison.Ordinal) || plan.Contains("pro", StringComparison.Ordinal);
        return subscription
            ? new ModelProviderCapability(CloudSessionsCapability, "Cloud sessions", true, "Sessions can run in the cloud, on the claude.ai plan of this account.")
            : new ModelProviderCapability(CloudSessionsCapability, "Cloud sessions", false,
                "Cloud sessions need Claude Code signed in with a claude.ai account (Pro, Max, Team or Enterprise), not an API key or a cloud platform.");
    }

    /// <inheritdoc />
    public IModelProviderTurnExecutor CreateTurnExecutor() => _turnExecutor;

    /// <inheritdoc />
    public AgentRuntimeProviderRegistration CreateProviderRegistration()
        => new()
        {
            Provider = RuntimeDescriptor,
            TurnExecutor = _turnExecutor,
            ModelCatalog = _modelCatalog,
        };

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _turnExecutor.DisposeAsync();

    /// <summary>
    /// Moves the transcript the CLI keeps of the conversation of a session to the folder of its new working directory,
    /// so that <c>--resume</c> started there finds it.
    /// </summary>
    /// <inheritdoc />
    public async Task<string?> RelocateSessionAsync(AgentSessionState state, string fromDirectory, string toDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(fromDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(toDirectory);
        if (ClaudeCodeTranscriptRelocation.ReadCliSessionId(state.ProviderState) is not { } cliSessionId) return null;
        // The folder of the provider's account, where its CLI keeps the transcripts.
        var root = _options.ResolveConfigRoot();
        ClaudeCodeTranscriptRelocationResult result;
        try
        {
            result = await ClaudeCodeTranscriptRelocation.RelocateAsync(root, cliSessionId, fromDirectory, toDirectory, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return $"The conversation of Claude Code could not be moved: {exception.Message}";
        }

        return result.IsAtTarget || result.Status == ClaudeCodeTranscriptRelocationStatus.NothingToMove
            ? result.Message
            : $"The conversation of Claude Code stayed with the old folder ({result.Status}): {result.Message}";
    }

    /// <summary>
    /// Copies the transcript the CLI keeps of the conversation of a session into a session bundle, for another machine.
    /// </summary>
    /// <inheritdoc />
    public async Task<(bool Copied, string? Warning)> ExportSessionAsync(AgentSessionState state, string workingDirectory, string destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (ClaudeCodeTranscriptRelocation.ReadCliSessionId(state.ProviderState) is not { } cliSessionId) return (false, null);
        var result = await ClaudeCodeTranscriptRelocation.ExportAsync(_options.ResolveConfigRoot(), cliSessionId, workingDirectory, destination, cancellationToken)
            .ConfigureAwait(false);
        return result.Status switch
        {
            ClaudeCodeTranscriptRelocationStatus.Moved => (true, null),
            ClaudeCodeTranscriptRelocationStatus.NothingToMove => (false, null),
            _ => (false, $"The conversation of Claude Code stays on this machine ({result.Status}): {result.Message}"),
        };
    }

    /// <summary>
    /// Places the transcript of the CLI a session bundle carries in the folder of the working directory of the session
    /// on this machine, so that <c>--resume</c> started there finds it.
    /// </summary>
    /// <inheritdoc />
    public async Task<string?> ImportSessionAsync(AgentSessionState state, string source, string workingDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        if (ClaudeCodeTranscriptRelocation.ReadCliSessionId(state.ProviderState) is not { } cliSessionId) return null;
        var result = await ClaudeCodeTranscriptRelocation.ImportAsync(_options.ResolveConfigRoot(), cliSessionId, source, workingDirectory, cancellationToken)
            .ConfigureAwait(false);
        return result.IsAtTarget || result.Status == ClaudeCodeTranscriptRelocationStatus.NothingToMove
            ? result.Message
            : $"The conversation of Claude Code could not be placed ({result.Status}): {result.Message}";
    }
}
