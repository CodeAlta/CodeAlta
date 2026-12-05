using CodeAlta.Agent.Copilot;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.CopilotSdk;

/// <summary>
/// The entry of Copilot in the Add provider dialog: adding it downloads the pinned runtime, with its progress, and
/// writes a provider that runs it.
/// </summary>
internal sealed class CopilotSdkCatalog(Func<CopilotRuntimeInstaller> installer) : IPluginProviderCatalog
{
    /// <summary>The identifier of the entry.</summary>
    public const string EntryId = "copilot-sdk";

    public string Title => "Copilot SDK";

    public Task<PluginProviderCatalogSnapshot> ListAsync(bool refresh, CancellationToken cancellationToken)
    {
        var supported = installer().Package is not null;
        PluginProviderCatalogEntry entry = new(EntryId, "Copilot SDK", CopilotPinnedRuntime.Version)
        {
            Description = "GitHub's Copilot coding agent. CodeAlta downloads the version it is tested with.",
            Website = "https://github.com/github/copilot-sdk",
            Authors = "GitHub",
            InstallKind = PluginProviderCatalogInstallKind.Download,
            Distribution = "binary",
            Unavailable = supported ? null : "Copilot publishes no runtime for this platform.",
        };
        return Task.FromResult(new PluginProviderCatalogSnapshot([entry], DateTimeOffset.UtcNow));
    }

    public async Task<PluginProviderInstallResult> InstallAsync(string entryId, IProgress<PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!string.Equals(entryId, EntryId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The Copilot catalog has no entry '{entryId}'.");
        }

        try
        {
            await installer().EnsureInstalledAsync(new Progress<CopilotRuntimeInstallProgress>(value => progress.Report(new PluginProviderInstallProgress(value.Message, value.Received, value.Total))), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (CopilotRuntimeInstallException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }

        // No command: the provider runs the pinned runtime, the one just downloaded.
        return new PluginProviderInstallResult(EntryId, "Copilot SDK", new Dictionary<string, object?>(StringComparer.Ordinal));
    }

    public Task<string?> GetUpdateAsync(PluginProviderSettings settings, CancellationToken cancellationToken)
        // The pinned version comes with CodeAlta: a provider without a command runs it, and moves with each release.
        => Task.FromResult<string?>(null);

    public Task<IReadOnlyDictionary<string, object?>> UpdateAsync(PluginProviderSettings settings, IProgress<PluginProviderInstallProgress> progress, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>(StringComparer.Ordinal));
}
