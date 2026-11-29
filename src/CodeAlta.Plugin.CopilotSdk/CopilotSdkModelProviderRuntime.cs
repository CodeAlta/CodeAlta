using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;
using Microsoft.Copilot;

namespace CodeAlta.Plugin.CopilotSdk;

/// <summary>A model provider that runs CodeAlta sessions through the Copilot runtime.</summary>
internal sealed class CopilotSdkModelProviderRuntime : IAgentModelProviderRuntime, IModelProviderModelCatalog, IModelProviderModelOptions, IModelProviderProbeTimeout
{
    /// <summary>The protocol family recorded in the journals of the sessions of this provider.</summary>
    public const string ProtocolFamily = CopilotSdkPlugin.PluginId;

    private readonly CopilotSdkRuntimeOptions _options;
    private readonly CopilotSdkTurnExecutor _turnExecutor;
    private readonly SemaphoreSlim _probeGate = new(1, 1);

    public CopilotSdkModelProviderRuntime(ModelProviderDescriptor descriptor, CopilotSdkRuntimeOptions options)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        RuntimeDescriptor = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = ProtocolFamily,
            ProviderKey = descriptor.ProviderId.Value,
            DisplayName = descriptor.DisplayName,
            TransportKind = AgentTransportKind.AgentClientProtocol,
            IsDefault = descriptor.IsDefault,
            Profile = new AgentProviderProfile
            {
                SupportsReasoningEffort = true,
                SupportsToolResultImages = true,
                PermissionModes = CopilotSdkSession.PermissionModes,
            },
            // Copilot keeps the context of a thread and compacts it itself.
            Compaction = AgentCompactionSettings.Default with { Enabled = false },
        };
        _turnExecutor = new CopilotSdkTurnExecutor(options);
    }

    public ModelProviderDescriptor Descriptor { get; }

    public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; }

    public IModelProviderModelCatalog? ModelCatalog => this;

    public TimeSpan ProbeTimeout => TimeSpan.FromMinutes(3);

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Starts the runtime in a folder of its own, and reads its account and its models. No model is called, and
    /// nothing of a session.
    /// </summary>
    public async Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!Descriptor.IsEnabled)
        {
            return new ModelProviderProbeResult { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Disabled };
        }

        var inspection = await InspectAsync(cancellationToken).ConfigureAwait(false);
        return new ModelProviderProbeResult
        {
            ProviderId = Descriptor.ProviderId,
            Availability = inspection.Error is null ? ModelProviderAvailability.Ready : ModelProviderAvailability.Failed,
            Models = inspection.Models,
            SelectedModelId = Descriptor.DefaultModelId ?? inspection.Models.FirstOrDefault()?.Id,
            SelectedReasoningEffort = Descriptor.DefaultReasoningEffort,
            StatusMessage = inspection.Error ?? "Signed in to GitHub Copilot.",
            ErrorCategory = inspection.ErrorCategory,
            Capabilities =
            [
                new("system-prompt", "System prompt", true, "The instructions of CodeAlta are added to the developer instructions of Copilot."),
                new("codealta-tools", "CodeAlta tools", true, "Copilot calls the tools of CodeAlta through its SDK."),
                new("images", "Images", true, "Pictures of a prompt are given to Copilot."),
                new("sandbox", "Sandbox", true, "Copilot applies the session's sandbox to its native tools."),
                new("resume", "Resume", true, "A session goes on in the same Copilot thread after a restart."),
                new("copilot-fusion", "Copilot Fusion", inspection.Models.Any(m => CopilotSdkModels.IsFusion(m.Id)), "Copilot can route a turn through multiple models."),
            ],
        };
    }

    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor provider, CancellationToken cancellationToken = default)
    {
        if (_options.ModelOptions.Models is { } known)
        {
            return known;
        }

        return (await InspectAsync(cancellationToken).ConfigureAwait(false)).Models;
    }

    /// <inheritdoc />
    public async Task<AgentModelInfo?> SetModelOptionAsync(string modelId, string optionId, string value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(optionId);
        ArgumentNullException.ThrowIfNull(value);
        var store = _options.ModelOptions;
        if (store.Models is null) await InspectAsync(cancellationToken).ConfigureAwait(false);
        await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (store.Models is not { } models || models.FirstOrDefault(m => m.Id == modelId) is not { } model) return null;
            var option = model.Options?.FirstOrDefault(o => o.Id == optionId)
                ?? throw new ArgumentException($"The model {modelId} has no option {optionId}.", nameof(optionId));
            if (!option.Values.Any(v => v.Value == value))
                throw new ArgumentException($"The option {optionId} of the model {modelId} has no value {value}.", nameof(value));

            await store.ChooseAsync(optionId, value, cancellationToken).ConfigureAwait(false);
            var updated = model with { Options = [.. model.Options!.Select(o => o == option ? o with { Value = value } : o)] };
            store.Models = [.. models.Select(m => m == model ? updated : m)];
            return updated;
        }
        finally { _probeGate.Release(); }
    }

    public IModelProviderTurnExecutor CreateTurnExecutor() => _turnExecutor;

    public AgentRuntimeProviderRegistration CreateProviderRegistration()
        => new()
        {
            Provider = RuntimeDescriptor,
            TurnExecutor = _turnExecutor,
            ModelCatalog = this,
        };

    public async ValueTask DisposeAsync()
    {
        await _turnExecutor.DisposeAsync().ConfigureAwait(false);
        _probeGate.Dispose();
    }

    private async Task<(IReadOnlyList<AgentModelInfo> Models, string? Error, string? ErrorCategory)> InspectAsync(CancellationToken ct)
    {
        await _probeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                Directory.CreateDirectory(_options.ProbeDirectory);
                await using var client = await _options.StartAsync(_options.ProbeDirectory, timeout.Token).ConfigureAwait(false);
                if (_options.Settings.AuthSource == CopilotSdkSettings.LocalCli && !(await client.AuthAsync(timeout.Token).ConfigureAwait(false)).IsAuthenticated) throw new CopilotSdkSignedOutException();
                var store = _options.ModelOptions;
                var models = CopilotSdkModels.Present(await client.ModelsAsync(timeout.Token).ConfigureAwait(false), _options.Catalog, store.Read());
                store.Models = models;
                return (models, null, null);
            }
            catch (CopilotSdkSignedOutException ex) { return ([], ex.Message, "copilot-sdk-signed-out"); }
            catch (Exception ex) when (ex is CopilotRuntimeInstallException or FileNotFoundException) { return ([], ex.Message, "copilot-sdk-not-found"); }
            catch (RemoteRpcException ex) { return ([], $"Copilot model discovery failed (RPC {ex.ErrorCode}).", "copilot-sdk-unavailable"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ([], "Copilot model discovery timed out.", "copilot-sdk-unavailable"); }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { return ([], $"Could not start or query Copilot ({ex.GetType().Name}). Check the executable and authentication settings.", "copilot-sdk-unavailable"); }
        }
        finally
        {
            _probeGate.Release();
        }
    }
}
