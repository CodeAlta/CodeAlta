using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.CommandLine;

namespace CodeAlta.LiveTool;

internal sealed partial class BuiltInAltaCommandContributor
{
    private static Command CreateModelTiersCommand(AltaCommandContext context)
    {
        string? reference = null;
        var command = Leaf("tiers", "List the tiers and their current model choices in a space.");
        command.Add("space=", "Space of the new session.", value => reference = value);
        command.Add(async (_, _) => await HandleModelTiersAsync(context, reference).ConfigureAwait(false));
        return command;
    }

    private static async ValueTask<int> HandleModelTiersAsync(AltaCommandContext context, string? reference)
    {
        const string path = "alta model tiers";
        var (spaceId, exitCode) = await ResolveNewSessionSpaceAsync(context, reference, path).ConfigureAwait(false);
        if (exitCode != AltaExitCodes.Success) return exitCode;

        var scope = TierConfigStore(context) is { } store
            ? await ModelTierScope.LoadAsync(store, context.Services.Get<SpaceCatalog>(), spaceId, null, context.CancellationToken).ConfigureAwait(false)
            : ModelTierScope.None;
        var states = context.Services.Get<IModelProviderInitializationService>()?.CurrentStates ?? [];
        foreach (var definition in scope.Tiers.Definitions)
        {
            var choice = ModelTierSelection.SelectForNewSession(scope, definition.Tier, states, key => FindProviderDescriptor(context, key), null);
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.model.tier",
                tier = definition.Tier.Name,
                label = definition.Label,
                description = definition.Description,
                providerKey = choice?.ProviderKey,
                modelId = choice?.ModelId,
                reasoningEffort = choice?.Reasoning is { } effort ? effort.ToString().ToLowerInvariant() : null,
            });
        }

        return AltaExitCodes.Success;
    }
}
