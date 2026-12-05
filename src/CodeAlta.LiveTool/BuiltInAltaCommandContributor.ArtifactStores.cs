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
            "A place that is `permanent` is one the store has of itself: it is not disconnected.",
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
            "Example: `alta artifact store connect zip --location /Users/me/Drive/Artifacts`.");
        group.Add(connect);

        var disconnect = Leaf("disconnect", "Forget a connected place of a store. Nothing in the store is removed. Only the user does.");
        string? disconnectStore = null, disconnectLocation = null;
        disconnect.Add("<store>", "Id of the store.", value => disconnectStore = value);
        disconnect.Add("location=", "Id of the place, as `alta artifact stores` gives it.", value => disconnectLocation = value);
        disconnect.Add(async (_, _) => await HandleArtifactStoreDisconnectAsync(context, disconnectStore, disconnectLocation).ConfigureAwait(false));
        AddHelpText(disconnect, "Example: `alta artifact store disconnect zip --location /Users/me/Drive/Artifacts`.");
        group.Add(disconnect);

        var pick = Leaf("pick", "Let the user give a store one artifact that is already there, such as one somebody shared: what the store cannot list. Only the user does.");
        string? pickStore = null;
        pick.Add("<store>", "Id of the store.", value => pickStore = value);
        pick.Add(async (_, _) => await HandleArtifactStoreUserActionAsync(context, pickStore, pick: true).ConfigureAwait(false));
        AddHelpText(pick,
            "The user chooses in the store's own way (the Picker of Google, in the browser). `ref` of the answer is what `alta artifact pull` takes.",
            "Example: `alta artifact store pick google-drive`.");
        group.Add(pick);

        var signOut = Leaf("signout", "Sign the user out of a store on this computer, and forget its connected places. Nothing in the store is removed. Only the user does.");
        string? signOutStore = null;
        signOut.Add("<store>", "Id of the store.", value => signOutStore = value);
        signOut.Add(async (_, _) => await HandleArtifactStoreUserActionAsync(context, signOutStore, pick: false).ConfigureAwait(false));
        AddHelpText(signOut, "Example: `alta artifact store signout google-drive`.");
        group.Add(signOut);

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
        command.Add("location=", "A place of the store, by its id as `alta artifact stores` gives it: the place the artifact is in, or another place, where it becomes a new artifact.", value => location = value);
        command.Add("base-revision=", "The revision you last read in the store, for an artifact the store keeps already. By default the one this computer last wrote or read there.", value => baseRevision = value);
        command.Add("include-review", "Write its review, the comments on it, with it.", value => includeReview = value is not null);
        command.Add(async (_, _) => await HandleArtifactPushAsync(context, reference, store, location, baseRevision, includeReview).ConfigureAwait(false));
        AddHelpText(command,
            "The zip is scanned before it leaves, as `alta artifact pack` scans it: a secret that is found keeps it from being written (`artifact.secretsDetected`).",
            "What someone else saved meanwhile is not written over: the store refuses (`artifact.conflict`, with the revision it has). Then pull that revision, bring the changes together, and push again with `--base-revision`.",
            "A folder of this computer checks, then replaces the file: two programs that write it at the same instant are not told apart. A drive that keeps revisions loses none.",
            "Example: `alta artifact push q4-metrics --store zip --location /Users/me/Drive/Artifacts`, then `alta artifact push q4-metrics`.");
        return command;
    }

    private static Command CreateArtifactPullCommand(AltaCommandContext context)
    {
        string? reference = null, project = null, name = null, revision = null;
        var global = false;
        var command = Leaf("pull", "Read an artifact from a store and install it, as a copy that came from outside: in a project, or for the user.");
        command.Add("<store-ref>", "The artifact in its store, `<store>:<reference>`, as `alta artifact store list` gives it (`ref`).", value => reference = value);
        command.Add("project=", "The project it is installed in: id, slug or path. By default the repository of the calling session.", value => project = value);
        command.Add("name=", "The name it is installed under; by default the name of its file, or the one the store gives it.", value => name = value);
        command.Add("revision=", "The revision to read; the current one by default.", value => revision = value);
        command.Add("global", "Install it for the user, outside any project. Only the user does.", value => global = value is not null);
        command.Add(async (_, _) => await HandleArtifactPullAsync(context, reference, project, name, revision, global).ConfigureAwait(false));
        AddHelpText(command,
            "It is installed as `alta artifact unpack` installs a zip: under `.alta/artifacts/<name>/`, its page shown at once, its code run only once the user trusted it.",
            "CodeAlta remembers its store and its revision: `alta artifact push <name>` writes it back there, and is refused when the store has a newer revision.",
            $"Example: `alta artifact pull zip:/Users/me/Drive/Artifacts/q4-metrics{ArtifactArchive.FileSuffix}`.");
        return command;
    }

    private static Command CreateArtifactRevisionsCommand(AltaCommandContext context)
    {
        string? reference = null;
        int? limit = null;
        var command = Leaf("revisions", "List the revisions the store of an artifact keeps of it, the latest first; for an artifact of a project that is in no store, the commits of git that changed its folder.");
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
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var stores = artifacts.GetStores(await ArtifactStoreScopeAsync(context).ConfigureAwait(false));
        foreach (var store in stores)
        {
            ArtifactStoreStatus status;
            try
            {
                status = await store.Contribution.Handler.GetStatusAsync(context.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException or TimeoutException)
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
                // Whether a sign-in is kept that the user can end, also one without a name or one that cannot be read now.
                // (A store that names an account and says no more keeps one.)
                ["signedIn"] = status.SignedIn || status.Account is { Length: > 0 },
                // Whether `store connect` does something now: a sign-in, or one more place.
                ["canConnect"] = status.CanConnect,
                ["locations"] = status.Locations.Select(static location => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = location.Id,
                    ["name"] = location.DisplayName,
                    // A place the store has of itself is not one `store disconnect` forgets.
                    ["permanent"] = location.Permanent,
                }).ToArray(),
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

    // The project whose plugins bring stores for whoever calls: the repository the caller works in.
    private static async Task<string?> ArtifactStoreScopeAsync(AltaCommandContext context) => (await ArtifactCallerAsync(context).ConfigureAwait(false)).MainRoot;

    // What a command answers to a path that is none.
    private static int ArtifactStorePathError(AltaCommandContext context, string commandPath)
        => UsageError(context, "artifact.invalidPath", "A place or a reference of a store of this computer is the path of a folder or of a file: this is none.", commandPath);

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
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(storeRef) is not { } storeId) return UsageError(context, "usage.missingStore", "The id of a store is required: `alta artifact stores` lists them.", CommandPath);
        // What a store reaches is what a person gave it: a session gives it nothing.
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not null)
        {
            return PermissionDenied(context, "artifact.userOnly", "Only the user connects a place of a store of artifacts: it decides what CodeAlta reaches there. Ask the user.");
        }

        try
        {
            var scope = await ArtifactStoreScopeAsync(context).ConfigureAwait(false);
            var store = artifacts.GetStore(storeId, scope);
            var location = ArtifactStoreLocationOf(context, store, locationRef);
            if (location is null && store.PluginId == ArtifactService.BuiltInStorePlugin)
            {
                return UsageError(context, "usage.missingLocation", "The folder to connect is required: `--location <folder>`.", CommandPath);
            }

            var connected = await artifacts.ConnectStoreAsync(store.Id, location, scope, context.CancellationToken).ConfigureAwait(false);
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
        catch (Exception exception) when (exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactStorePathError(context, CommandPath);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactStoreDisconnectAsync(AltaCommandContext context, string? storeRef, string? locationRef)
    {
        const string CommandPath = "alta artifact store disconnect";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(storeRef) is not { } storeId) return UsageError(context, "usage.missingStore", "The id of a store is required: `alta artifact stores` lists them.", CommandPath);
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not null)
        {
            return PermissionDenied(context, "artifact.userOnly", "Only the user forgets a place of a store of artifacts. Ask the user.");
        }

        try
        {
            var scope = await ArtifactStoreScopeAsync(context).ConfigureAwait(false);
            var store = artifacts.GetStore(storeId, scope);
            if (ArtifactStoreLocationOf(context, store, locationRef) is not { } location)
            {
                return UsageError(context, "usage.missingLocation", "The place to forget is required: `--location <id>`, as `alta artifact stores` gives it.", CommandPath);
            }

            await artifacts.DisconnectStoreAsync(store.Id, location, scope, context.CancellationToken).ConfigureAwait(false);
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
        catch (Exception exception) when (exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactStorePathError(context, CommandPath);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    // What only the user does with a store beside connecting it: giving it one artifact, or signing out of it.
    private static async ValueTask<int> HandleArtifactStoreUserActionAsync(AltaCommandContext context, string? storeRef, bool pick)
    {
        var commandPath = pick ? "alta artifact store pick" : "alta artifact store signout";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(storeRef) is not { } storeId) return UsageError(context, "usage.missingStore", "The id of a store is required: `alta artifact stores` lists them.", commandPath);
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not null)
        {
            return PermissionDenied(context, "artifact.userOnly", pick
                ? "Only the user gives a store of artifacts a file: it decides what CodeAlta reaches there. Ask the user."
                : "Only the user signs out of a store of artifacts. Ask the user.");
        }

        try
        {
            var scope = await ArtifactStoreScopeAsync(context).ConfigureAwait(false);
            if (!pick)
            {
                await artifacts.SignOutStoreAsync(storeId, scope, context.CancellationToken).ConfigureAwait(false);
                AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "alta.artifact.store.signedOut",
                    ["version"] = 1,
                    ["correlationId"] = context.CorrelationId,
                    ["store"] = storeId,
                });
                return AltaExitCodes.Success;
            }

            var (store, item) = await artifacts.PickFromStoreAsync(storeId, scope, context.CancellationToken).ConfigureAwait(false);
            if (item is not null)
            {
                AltaJsonlWriter.WriteRecord(context.Stdout, ArtifactStoreItemRecord(context, "alta.artifact.store.item", store.Id, item));
                return AltaExitCodes.Success;
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.store.picked",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["store"] = store.Id,
                ["picked"] = false,
                ["message"] = "Nothing was chosen: the store lists what it holds (`alta artifact store list`), or the user chose nothing.",
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, commandPath);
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
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(storeRef) is not { } storeId) return UsageError(context, "usage.missingStore", "The id of a store is required: `alta artifact stores` lists them.", CommandPath);
        try
        {
            var store = artifacts.GetStore(storeId, await ArtifactStoreScopeAsync(context).ConfigureAwait(false));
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
        catch (Exception exception) when (exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactStorePathError(context, CommandPath);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactPushAsync(AltaCommandContext context, string? reference, string? storeRef, string? locationRef, string? baseRevision, bool includeReview)
    {
        const string CommandPath = "alta artifact push";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        // A session publishes what it may change, and nothing else it can read: a push also says where the artifact is kept from now on.
        if (RefuseArtifactChange(context, caller, target.Folder, "write an artifact in a store") is { } refused) return refused;
        try
        {
            // A store that is not named is the one the artifact is kept in, which the engine reads once it holds the
            // artifact. Only a place that is named needs the store here, since the store says how a place is read:
            // that store is then the one the push names, so that the place is never read for one store and written
            // in another.
            var storeId = NormalizeOptionalText(storeRef);
            string? location = null;
            if (NormalizeOptionalText(locationRef) is { } place)
            {
                storeId ??= artifacts.GetStoreBinding(target.Folder)?.Store;
                location = storeId is null ? place : ArtifactStoreLocationOf(context, artifacts.GetStore(storeId, target.Scope), locationRef);
            }

            // No person answers a command: a secret that is found keeps the artifact from leaving.
            var pushed = await artifacts.PushAsync(new ArtifactPushRequest
            {
                Folder = target.Folder, Store = storeId, LocationId = location, BaseRevision = NormalizeOptionalText(baseRevision), IncludeReview = includeReview,
                ProjectPath = target.Scope,
            }, consent: null, context.CancellationToken).ConfigureAwait(false);
            if (pushed.Item is not { } item)
            {
                if (pushed.Findings.Count > 0) return SecretsDetected(context, target, pushed.Findings, artifacts.GetKnownSecrets());
                var message = !pushed.Conflict ? $"The store `{pushed.Store.Id}` wrote nothing, and did not say why."
                    : pushed.CurrentRevision is { } current
                        ? $"The store `{pushed.Store.Id}` has another revision of the artifact than the one this copy came from: nothing was written. Its revision is `{current}`. "
                          + "Pull that revision, bring the changes together, and push again with `--base-revision`."
                        : $"The store `{pushed.Store.Id}` already has something of that name in that place: nothing was written. Push to another place, or rename the folder of the artifact.";
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, pushed.Conflict ? "artifact.conflict" : "artifact.io", AltaExitCodes.Failure, message, CommandPath);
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

            if (pushed.BindingProblem is { } problem)
            {
                // The store wrote it, and this computer could not remember where: said, so that it is not written a second time.
                record["bindingSaved"] = false;
                record["next"] = $"The store wrote the artifact, but CodeAlta could not record where ({problem}). Do not push it again before the user has looked: a push that names the store would make a second artifact there.";
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactStorePathError(context, CommandPath);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactPullAsync(AltaCommandContext context, string? storeRef, string? projectRef, string? nameRef, string? revisionRef, bool global)
    {
        const string CommandPath = "alta artifact pull";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        // `<store>:<reference>`: the id of a store holds no colon, a reference may.
        if (NormalizeOptionalText(storeRef) is not { } given || given.IndexOf(':') is not (> 0 and var colon) || colon == given.Length - 1)
        {
            return UsageError(context, "usage.missingStoreRef", "The artifact to read is required, as `<store>:<reference>`: `alta artifact store list <store>` gives it (`ref`).", CommandPath);
        }

        // Where it may be installed is decided before anything is read from the store.
        var (root, rootExit) = await ResolveArtifactInstallRootAsync(context, projectRef, global, CommandPath).ConfigureAwait(false);
        if (root is null) return rootExit;
        try
        {
            var scope = root.Repository?.ProjectPath;
            var store = artifacts.GetStore(given[..colon], scope);
            var reference = given[(colon + 1)..];
            var disk = store.PluginId == ArtifactService.BuiltInStorePlugin;
            if (disk) reference = ResolvePath(context, reference);
            // The name it is installed under: the one its caller gives, the one of its file or of its folder in a store of
            // this computer, else the one the store gives with the artifact. What a drive names an artifact by is no name.
            var name = NormalizeOptionalText(nameRef);
            if (name is null && disk && !ArtifactName.TryFromZipFileName(Path.GetFileName(reference), out name!)) name = Path.GetFileName(reference);
            if (name is not null)
            {
                var (_, placeExit) = ArtifactInstallPlaceOf(context, root, name, CommandPath);
                if (placeExit != AltaExitCodes.Success) return placeExit;
            }

            var pulled = await artifacts.PullAsync(store.Id, reference, NormalizeOptionalText(revisionRef), root.Installed, name, scope, context.CancellationToken).ConfigureAwait(false);
            var place = new ArtifactInstallPlace(pulled.Artifact.Folder, Path.GetFileName(pulled.Artifact.Folder), root.Installed, root.Repository, root.Global);
            var record = await ArtifactInstalledRecordAsync(context, "alta.artifact.pulled", artifacts, place, pulled.Artifact).ConfigureAwait(false);
            record["store"] = store.Id;
            record["reference"] = pulled.Item.Reference;
            record["storeRevision"] = pulled.Item.Revision;
            if (pulled.BindingProblem is { } problem)
            {
                record["bindingSaved"] = false;
                record["next"] = $"{record["next"]} CodeAlta could not record where the store keeps it ({problem}): a push of this copy names the store again.";
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (exception is NotSupportedException or PathTooLongException)
        {
            return ArtifactStorePathError(context, CommandPath);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactRevisionsAsync(AltaCommandContext context, string? reference, int? limitRef)
    {
        const string CommandPath = "alta artifact revisions";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (limitRef is <= 0 or > 200) return UsageError(context, "usage.invalidLimit", "--limit is a number from 1 to 200.", CommandPath);
        try
        {
            var (store, binding, revisions) = await artifacts.ListRevisionsAsync(target.Folder, limitRef ?? DefaultArtifactRevisions, target.Scope, IsOfProject(target), context.CancellationToken).ConfigureAwait(false);
            // An artifact of a project that is in no store has the history of its project: the commits of git.
            if ((store is null || binding is null) && revisions.Count == 0) return ArtifactInNoStore(context);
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
                    ["current"] = binding is not null && string.Equals(revision.Id, binding.Revision, StringComparison.Ordinal),
                });
            }

            var summary = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.revisions.summary",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["path"] = target.Folder,
                ["store"] = store?.Id,
                ["reference"] = binding?.Reference,
                ["revision"] = binding?.Revision,
                ["count"] = revisions.Count,
            };
            if (store is null) summary["next"] = "The artifact is in no store: these are the commits of git that changed its folder. `git show <revision>:<path of a file>` reads a file as a commit has it.";
            AltaJsonlWriter.WriteRecord(context.Stdout, summary);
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
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var revision = NormalizeOptionalText(revisionRef);
            var (store, binding, link) = await artifacts.GetLinkAsync(target.Folder, revision, target.Scope, context.CancellationToken).ConfigureAwait(false);
            if (store is null || binding is null) return ArtifactInNoStore(context);
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.link",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["path"] = target.Folder,
                ["store"] = store.Id,
                ["reference"] = binding.Reference,
                // The revision the address leads to: none for the address of the artifact as the store has it now.
                ["revision"] = revision,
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
