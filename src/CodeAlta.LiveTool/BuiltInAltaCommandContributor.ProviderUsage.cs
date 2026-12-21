using XenoAtom.CommandLine;
using IPluginProviderService = CodeAlta.Plugins.Abstractions.IPluginProviderService;
using ProviderUsageResponse = CodeAlta.Plugins.Abstractions.ProviderUsageResponse;

namespace CodeAlta.LiveTool;

internal sealed partial class BuiltInAltaCommandContributor
{
    private static Command CreateProviderUsageCommand(AltaCommandContext context, IPluginProviderService providers)
    {
        string? provider = null;
        var favorites = false;
        var refresh = false;
        var command = Leaf("usage", "Read subscription limits and reset times for enabled providers in CodeAlta Desktop.");
        command.Add("<provider-id>?", "Only read this provider.", value => provider = value ?? provider);
        command.Add("provider=", "Only read this provider.", value => provider = value);
        command.Add("favorites", "Only read the favorite providers of Settings.", value => favorites = value is not null);
        command.Add("refresh", "Ask again even if the last reading is under a minute old (minimum interval five seconds).", value => refresh = value is not null);
        command.Add(async (_, _) => await HandleProviderUsageAsync(context, providers, provider, favorites, refresh).ConfigureAwait(false));
        AddHelpText(command,
            "Writes one alta.provider.usage per provider with favorite, status, supported, plan, observedAt and limits when known. Reading may start a provider CLI.",
            "Examples: `alta provider usage --favorites` and `alta provider usage --provider codex --refresh`.");
        return command;
    }

    private static async ValueTask<int> HandleProviderUsageAsync(AltaCommandContext context, IPluginProviderService providers,
        string? provider, bool favorites, bool refresh)
    {
        if (provider is not null && (favorites || string.IsNullOrWhiteSpace(provider)))
            return UsageError(context, "usage.invalidProvider", "Choose one provider or --favorites.", "alta provider usage");
        if (await ShellTurnedOffAsync(context).ConfigureAwait(false))
            return ShellTurnedOffDenied(context, "provider.shellDisabled", "run provider programs to read subscription usage");

        var all = providers.List();
        if (favorites && all.Any(static item => item.Favorite is null))
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "provider.favoritesUnavailable", AltaExitCodes.ServiceUnavailable,
                "The desktop window has not reported its favorite providers yet.");
            return AltaExitCodes.ServiceUnavailable;
        }

        var selected = all.Where(item => !favorites || item.Favorite == true)
            .Where(item => provider is null || string.Equals(item.ProviderKey, provider.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(static item => item.ProviderKey, StringComparer.OrdinalIgnoreCase).ToArray();
        if (provider is not null && selected.Length == 0)
            return NotFound(context, "provider.notFound", $"Enabled provider '{provider}' was not found.");

        // Bound concurrent CLI launches. Write only from the caller, in the same order on every run.
        var results = new ProviderUsageResponse[selected.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = ProviderRefreshConcurrency, CancellationToken = context.CancellationToken };
        await Parallel.ForAsync(0, selected.Length, options, async (index, token) =>
        {
            results[index] = await providers.ReadUsageAsync(selected[index].ProviderKey, refresh, token).ConfigureAwait(false);
        }).ConfigureAwait(false);

        for (var index = 0; index < selected.Length; index++)
        {
            var item = selected[index];
            var usage = results[index];
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.provider.usage",
                version = 1,
                correlationId = context.CorrelationId,
                item.ProviderKey, item.DisplayName, item.Favorite,
                usage.Status, usage.Supported, usage.Plan, usage.ObservedAt, usage.Limits, usage.Tool, usage.SourceProviderKey,
            });
        }
        WriteSummary(context, "alta.provider.summary", selected.Length, truncated: false);
        return AltaExitCodes.Success;
    }
}
