using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using XenoAtom.CommandLine;
// The contracts of plugins have a `Command` of their own: only the types of stores used here are named.
using ArtifactStoreItem = CodeAlta.Plugins.Abstractions.ArtifactStoreItem;
using ArtifactStoreStatus = CodeAlta.Plugins.Abstractions.ArtifactStoreStatus;

namespace CodeAlta.LiveTool;

// The commands of `alta artifact` that use a store: a place where people keep their files and where an artifact is kept
// as one zip, such as a folder a drive keeps in sync, or a drive itself. CodeAlta has no place of its own.
internal sealed partial class BuiltInAltaCommandContributor
{
    private const int DefaultArtifactRevisions = 20;

    private static Command CreateArtifactStoresCommand(AltaCommandContext context)
    {
        var command = Leaf("stores", "List the stores an artifact can be kept in, with the account and the places the user connected.");
        command.Add(async (_, _) => await HandleArtifactStoresAsync(context).ConfigureAwait(false));
        AddHelpText(command,
            "A store keeps an artifact as one zip, where people keep their files: `zip` is a folder of this computer (one a drive keeps in sync is a way to share), and a plugin brings a drive.",
            "`ready` says whether the store can be read and written now, and `message` what the user has to do when it cannot.",
            "Example: `alta artifact stores`.");
        return command;
    }

    private static Command CreateArtifactStoreCommand(AltaCommandContext context)
    {
        var group = Group("store", "Connect the places of a store of artifacts, and list what a store keeps.");
        var connect = Leaf("connect", "Connect a place of a store: a folder of this computer, or what the user chooses in the store's own way. Only the user does.");
        string? connectStore = null, connectLocation = null;
        connect.Add("<store>", "Id of the store, as `alta artifact stores` lists them.", value => connectStore = value);
        connect.Add("location=", "The place to connect: a folder for a store of this computer. Without it, a store of a drive signs the user in and lets the user choose.", value => connectLocation = value);
        connect.Add(async (_, _) => await HandleArtifactStoreConnectAsync(context, connectStore, connectLocation).ConfigureAwait(false));
        AddHelpText(connect,
            "A store reaches only what the user gave it: the artifacts CodeAlta put there, and the places the user connected.",
            "Example: `alta artifact store connect zip --location ~/Drive/Artifacts`.");
        group.Add(connect);

        var disconnect = Leaf("disconnect", "Forget a connected place of a store. Nothing in the store is removed. Only the user does.");
        string? disconnectStore = null, disconnectLocation = null;
        disconnect.Add("<store>", "Id of the store.", value => disconnectStore = value);
        disconnect.Add("location=", "Id of the place, as `alta artifact stores` gives it.", value => disconnectLocation = value);
        disconnect.Add(async (_, _) => await HandleArtifactStoreDisconnectAsync(context, disconnectStore, disconnectLocation).ConfigureAwait(false));
        AddHelpText(disconnect, "Example: `alta artifact store disconnect zip --location ~/Drive/Artifacts`.");
        group.Add(disconnect);

        var list = Leaf("list", "List the artifacts a store keeps in the places the user connected.");
        string? listStore = null, listLocation = null;
        list.Add("<store>", "Id of the store.", value => listStore = value);
        list.Add("location=", "List one place only: its id, as `alta artifact stores` gives it.", value => listLocation = value);
        list.Add(async (_, _) => await HandleArtifactStoreListAsync(context, listStore, listLocation).ConfigureAwait(false));
        AddHelpText(list,
            "`ref` of an answer is what `alta artifact pull` takes.",
            "Example: `alta artifact store list zip`.");
        group.Add(list);
        return group;
    }

    private static Command CreateArtifactPushCommand(AltaCommandContext context)
    {
        string? reference = null, store = null, location = null, baseRevision = null;
        var includeReview = false;
        var command = Leaf("push", "Write an artifact in a store, after looking for secrets in it: a new artifact there, or a new revision of the one the store keeps.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("store=", "Id of the store. Not needed for an artifact that is in a store already.", value => store = value);
        command.Add("location=", "The place of the store a new artifact goes to: its id, as `alta artifact stores` gives it.", value => location = value);
        command.Add("base-revision=", "The revision you last read in the store. By default the one this computer last wrote or read there.", value => baseRevision = value);
        command.Add("include-review", "Write its review, the comments on it, with it.", value => includeReview = value is not null);
        command.Add(async (_, _) => await HandleArtifactPushAsync(context, reference, store, location, baseRevision, includeReview).ConfigureAwait(false));
        AddHelpText(command,
            "The zip is scanned before it leaves, as `alta artifact pack` scans it: a secret that is found keeps it from being written (`artifact.secretsDetected`).",
            "What someone else saved meanwhile is never written over: the store refuses (`artifact.conflict`, with the revision it has). Then pull that revision, bring the changes together, and push again with `--base-revision`.",
            "Example: `alta artifact push q4-metrics --store zip --location ~/Drive/Artifacts`, then `alta artifact push q4-metrics`.");
        return command;
    }

    private static Command CreateArtifactPullCommand(AltaCommandContext context)
    {
        string? reference = null, project = null, name = null, revision = null;
        var global = false;
        var command = Leaf("pull", "Read an artifact from a store and install it, as a copy that came from outside: in a project, or for the user.");
        command.Add("<store-ref>", "The artifact in its store, `<store>:<reference>`, as `alta artifact store list` gives it (`ref`).", value => reference = value);
        command.Add("project=", "The project it is installed in: id, slug or path. By default the repository of the calling session.", value => project = value);
        command.Add("name=", "The name it is installed under; the name the store gives it by default.", value => name = value);
        command.Add("revision=", "The revision to read; the current one by default.", value => revision = value);
        command.Add("global", "Install it for the user, outside any project. Only the user does.", value => global = value is not null);
        command.Add(async (_, _) => await HandleArtifactPullAsync(context, reference, project, name, revision, global).ConfigureAwait(false));
        AddHelpText(command,
            "It is installed as `alta artifact unpack` installs a zip: under `.alta/artifacts/<name>/`, its page shown at once, its code run only once the user trusted it.",
            "The copy remembers its store and its revision: `alta artifact push <name>` writes it back there, and is refused when the store has a newer revision.",
            $"Example: `alta artifact pull zip:~/Drive/Artifacts/q4-metrics{ArtifactArchive.FileSuffix}`.");
        return command;
    }

    private static Command CreateArtifactRevisionsCommand(AltaCommandContext context)
    {
        string? reference = null;
        int? limit = null;
        var command = Leaf("revisions", "List the revisions the store of an artifact keeps of it, the latest first.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("limit=", $"The most revisions to list; {DefaultArtifactRevisions} by default.", (int value) => limit = value);
        command.Add(async (_, _) => await HandleArtifactRevisionsAsync(context, reference, limit).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta artifact revisions q4-metrics --limit 5`.");
        return command;
    }

    private static Command CreateArtifactLinkCommand(AltaCommandContext context)
    {
        string? reference = null, revision = null;
        var command = Leaf("link", "Give the address at which a person who has access to an artifact in its store opens it there. It changes no access.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("revision=", "The revision the address leads to; the artifact as it is by default.", value => revision = value);
        command.Add(async (_, _) => await HandleArtifactLinkAsync(context, reference, revision).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta artifact link q4-metrics`.");
        return command;
    }

    private static async ValueTask<int> HandleArtifactStoresAsync(AltaCommandContext context)
    {
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var stores = artifacts.GetStores();
        foreach (var store in stores)
        {
            ArtifactStoreStatus status;
            try
            {
                status = await store.Contribution.Handler.GetStatusAsync(context.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // A store that cannot say how it is cannot be used now: the others are still listed.
                status = new(false, exception.Message);
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.store",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["id"] = store.Id,
                ["name"] = store.Contribution.DisplayName,
                ["description"] = store.Contribution.Description,
                ["plugin"] = store.PluginId == ArtifactService.BuiltInStorePlugin ? null : store.PluginId,
                ["ready"] = status.Ready,
                ["message"] = status.Message,
                ["account"] = status.Account,
                ["locations"] = status.Locations.Select(static location => new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = location.Id, ["name"] = location.DisplayName }).ToArray(),
            });
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.stores.summary",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["count"] = stores.Count,
        });
        return AltaExitCodes.Success;
    }

    // The place of a store a command names: a folder for a store of this computer, read from where the command runs; for
    // any other store, what the store takes, as it is written.
    private static string? ArtifactStoreLocationOf(AltaCommandContext context, ArtifactStoreRegistration store, string? location)
    {
        if (NormalizeOptionalText(location) is not { } given) return null;
        return store.PluginId == ArtifactService.BuiltInStorePlugin ? ResolvePath(context, given) : given;
    }

    private static async ValueTask<int> HandleArtifactStoreConnectAsync(AltaCommandContext context, string? storeRef, string? locationRef)
    {
        const string CommandPath = "alta artifact store connect";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(storeRef) is not { } storeId) return UsageError(context, "usage.missingStore", "The id of a store is required: `alta artifact stores` lists them.", CommandPath);
        // What a store reaches is what a person gave it: a session gives it nothing.
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not null)
        {
            return PermissionDenied(context, "artifact.userOnly", "Only the user connects a place of a store of artifacts: it decides what CodeAlta reaches there. Ask the user.");
        }

        try
        {
            var store = artifacts.GetStore(storeId);
            var location = ArtifactStoreLocationOf(context, store, locationRef);
            if (location is null && store.PluginId == ArtifactService.BuiltInStorePlugin)
            {
                return UsageError(context, "usage.missingLocation", "The folder to connect is required: `--location <folder>`.", CommandPath);
            }

            var connected = await artifacts.ConnectStoreAsync(store.Id, location, context.CancellationToken).ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.store.connected",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["store"] = store.Id,
                ["connected"] = connected is not null,
                ["location"] = connected?.Id,
                ["name"] = connected?.DisplayName,
                ["message"] = connected is null ? "No place was chosen: nothing changed." : null,
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception) || exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactStoreDisconnectAsync(AltaCommandContext context, string? storeRef, string? locationRef)
    {
        const string CommandPath = "alta artifact store disconnect";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(storeRef) is not { } storeId) return UsageError(context, "usage.missingStore", "The id of a store is required: `alta artifact stores` lists them.", CommandPath);
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not null)
        {
            return PermissionDenied(context, "artifact.userOnly", "Only the user forgets a place of a store of artifacts. Ask the user.");
        }

        try
        {
            var store = artifacts.GetStore(storeId);
            if (ArtifactStoreLocationOf(context, store, locationRef) is not { } location)
            {
                return UsageError(context, "usage.missingLocation", "The place to forget is required: `--location <id>`, as `alta artifact stores` gives it.", CommandPath);
            }

            await artifacts.DisconnectStoreAsync(store.Id, location, context.CancellationToken).ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.store.disconnected",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["store"] = store.Id,
                ["location"] = location,
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception) || exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    // An artifact in a store, as a command gives it: `ref` is what `alta artifact pull` takes.
    private static Dictionary<string, object?> ArtifactStoreItemRecord(AltaCommandContext context, string type, string store, ArtifactStoreItem item) => new(StringComparer.Ordinal)
    {
        ["type"] = type,
        ["version"] = 1,
        ["correlationId"] = context.CorrelationId,
        ["store"] = store,
        ["ref"] = $"{store}:{item.Reference}",
        ["reference"] = item.Reference,
        ["name"] = item.Name,
        ["revision"] = item.Revision,
        ["location"] = item.LocationId,
        ["modifiedAt"] = item.ModifiedAt,
        ["size"] = item.Size,
        ["id"] = item.ArtifactId,
        ["artifactType"] = item.Type,
        ["title"] = item.Title,
    };

    private static async ValueTask<int> HandleArtifactStoreListAsync(AltaCommandContext context, string? storeRef, string? locationRef)
    {
        const string CommandPath = "alta artifact store list";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(storeRef) is not { } storeId) return UsageError(context, "usage.missingStore", "The id of a store is required: `alta artifact stores` lists them.", CommandPath);
        try
        {
            var store = artifacts.GetStore(storeId);
            var items = await store.Contribution.Handler.ListAsync(ArtifactStoreLocationOf(context, store, locationRef), context.CancellationToken).ConfigureAwait(false);
            foreach (var item in items) AltaJsonlWriter.WriteRecord(context.Stdout, ArtifactStoreItemRecord(context, "alta.artifact.store.item", store.Id, item));
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.store.list.summary",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["store"] = store.Id,
                ["count"] = items.Count,
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception) || exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactPushAsync(AltaCommandContext context, string? reference, string? storeRef, string? locationRef, string? baseRevision, bool includeReview)
    {
        const string CommandPath = "alta artifact push";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var storeId = NormalizeOptionalText(storeRef);
            var location = storeId is null ? NormalizeOptionalText(locationRef) : ArtifactStoreLocationOf(context, artifacts.GetStore(storeId), locationRef);
            // No person answers a command: a secret that is found keeps the artifact from leaving.
            var pushed = await artifacts.PushAsync(new ArtifactPushRequest
            {
                Folder = target.Folder, Store = storeId, LocationId = location, BaseRevision = NormalizeOptionalText(baseRevision), IncludeReview = includeReview,
            }, consent: null, context.CancellationToken).ConfigureAwait(false);
            if (pushed.Item is not { } item)
            {
                if (!pushed.Conflict) return SecretsDetected(context, target, pushed.Findings);
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.conflict", AltaExitCodes.Failure,
                    $"The store `{pushed.Store.Id}` has another revision of the artifact than the one this copy came from: nothing was written. Its revision is `{pushed.CurrentRevision}`. "
                    + "Pull that revision, bring the changes together, and push again with `--base-revision`.", CommandPath);
                return AltaExitCodes.Failure;
            }

            var record = ArtifactStoreItemRecord(context, "alta.artifact.pushed", pushed.Store.Id, item);
            record["id"] = ManifestOf(target.Folder).Manifest?.Id;
            record["path"] = target.Folder;
            record["files"] = pushed.Files;
            record["bytes"] = pushed.Bytes;
            record["includeReview"] = includeReview;
            if (pushed.Conflict)
            {
                // The store could not refuse and write in one step: someone else wrote too, and both revisions are kept.
                record["conflict"] = true;
                record["currentRevision"] = pushed.CurrentRevision;
                record["next"] = "Someone else wrote the artifact at the same time: the store keeps both revisions. Tell the user, who chooses between them (`alta artifact revisions`).";
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception) || exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactPullAsync(AltaCommandContext context, string? storeRef, string? projectRef, string? nameRef, string? revisionRef, bool global)
    {
        const string CommandPath = "alta artifact pull";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        // `<store>:<reference>`: the id of a store holds no colon, a reference may.
        if (NormalizeOptionalText(storeRef) is not { } given || given.IndexOf(':') is not (> 0 and var colon) || colon == given.Length - 1)
        {
            return UsageError(context, "usage.missingStoreRef", "The artifact to read is required, as `<store>:<reference>`: `alta artifact store list <store>` gives it (`ref`).", CommandPath);
        }

        try
        {
            var store = artifacts.GetStore(given[..colon]);
            var reference = given[(colon + 1)..];
            if (store.PluginId == ArtifactService.BuiltInStorePlugin) reference = ResolvePath(context, reference);
            var revision = NormalizeOptionalText(revisionRef);
            // The name it is installed under: the one its caller gives, the one its file has, or the one the store lists it under.
            var name = NormalizeOptionalText(nameRef);
            if (name is null && !ArtifactName.TryFromZipFileName(Path.GetFileName(reference), out name!))
            {
                name = ArtifactName.IsValid(Path.GetFileName(reference))
                    ? Path.GetFileName(reference)
                    : (await store.Contribution.Handler.ListAsync(null, context.CancellationToken).ConfigureAwait(false)).FirstOrDefault(item => string.Equals(item.Reference, reference, StringComparison.Ordinal))?.Name;
            }

            var (place, placeExit) = await ResolveArtifactInstallPlaceAsync(context, projectRef, name, global, CommandPath).ConfigureAwait(false);
            if (place is null) return placeExit;
            var artifact = await artifacts.PullAsync(store.Id, reference, revision, place.Folder, context.CancellationToken).ConfigureAwait(false);
            var record = await ArtifactInstalledRecordAsync(context, "alta.artifact.pulled", artifacts, place, artifact).ConfigureAwait(false);
            var binding = artifacts.GetStoreBinding(place.Folder);
            record["store"] = store.Id;
            record["reference"] = binding?.Reference ?? reference;
            record["storeRevision"] = binding?.Revision;
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception) || exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactRevisionsAsync(AltaCommandContext context, string? reference, int? limitRef)
    {
        const string CommandPath = "alta artifact revisions";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (limitRef is <= 0 or > 200) return UsageError(context, "usage.invalidLimit", "--limit is a number from 1 to 200.", CommandPath);
        try
        {
            var (store, binding, revisions) = await artifacts.ListRevisionsAsync(target.Folder, limitRef ?? DefaultArtifactRevisions, context.CancellationToken).ConfigureAwait(false);
            if (store is null || binding is null) return ArtifactInNoStore(context);
            foreach (var revision in revisions)
            {
                AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "alta.artifact.revision",
                    ["version"] = 1,
                    ["correlationId"] = context.CorrelationId,
                    ["revision"] = revision.Id,
                    ["modifiedAt"] = revision.ModifiedAt,
                    ["author"] = revision.Author,
                    ["summary"] = revision.Summary,
                    ["pinned"] = revision.Pinned,
                    ["current"] = string.Equals(revision.Id, binding.Revision, StringComparison.Ordinal),
                });
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.revisions.summary",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["path"] = target.Folder,
                ["store"] = store.Id,
                ["reference"] = binding.Reference,
                ["revision"] = binding.Revision,
                ["count"] = revisions.Count,
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactLinkAsync(AltaCommandContext context, string? reference, string? revisionRef)
    {
        const string CommandPath = "alta artifact link";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var revision = NormalizeOptionalText(revisionRef);
            var (store, binding, link) = await artifacts.GetLinkAsync(target.Folder, revision, context.CancellationToken).ConfigureAwait(false);
            if (store is null || binding is null) return ArtifactInNoStore(context);
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.link",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["path"] = target.Folder,
                ["store"] = store.Id,
                ["reference"] = binding.Reference,
                ["revision"] = revision ?? binding.Revision,
                ["link"] = link?.ToString(),
                ["message"] = link is null ? $"The store `{store.Id}` gives no address for an artifact." : "The address opens for the people who have access to the artifact in the store: giving it changes no access.",
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static int ArtifactInNoStore(AltaCommandContext context)
        => NotFound(context, "artifact.noStore", "The artifact is in no store: `alta artifact push <ref> --store <id>` writes it in one.");
}
