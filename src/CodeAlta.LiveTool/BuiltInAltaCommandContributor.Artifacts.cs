using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Core.IO;
using CodeAlta.Orchestration.Jobs;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.CommandLine;
// The contracts of plugins have a `Command` of their own: only the two types of artifacts used here are named.
using ArtifactOperationException = CodeAlta.Plugins.Abstractions.ArtifactOperationException;
using ArtifactViewAction = CodeAlta.Plugins.Abstractions.ArtifactViewAction;
using IArtifactType = CodeAlta.Plugins.Abstractions.IArtifactType;

namespace CodeAlta.LiveTool;

// The `alta artifact` commands: an artifact is a folder with a manifest `artifact.json`, of a type a plugin brings (a
// page, slides, a design), that a project declares in its map as it declares a sub-project.
internal sealed partial class BuiltInAltaCommandContributor
{
    private static readonly AltaCommandPolicy[] ArtifactPolicies =
    [
        Read("artifact types", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact list", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact show", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact create", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact remix", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact keep", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact pack", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact unpack", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact export", requiresRuntime: false, supportsCatalogOnlyContext: true),
        // An operation of a type that only reads changes nothing; the others do.
        Mutating("artifact op", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact update", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact banner", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact check", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact vendor", requiresRuntime: false, supportsCatalogOnlyContext: true),
        // It sends the files of an artifact to a model provider, and keeps what the model said.
        Mutating("artifact analyze", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact upgrade", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact comment list", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact comment add", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact comment reply", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact comment address", requiresRuntime: false, supportsCatalogOnlyContext: true),
        new() { Path = "artifact delete", IsMutating = true, IsDisruptive = true, SupportsCatalogOnlyContext = true },
        Read("artifact stores", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact store connect", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact store disconnect", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact store list", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact store pick", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact store signout", requiresRuntime: false, supportsCatalogOnlyContext: true),
        // It writes in a store, with the account of the user there.
        Mutating("artifact push", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact pull", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact revisions", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact link", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact inputs list", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact inputs preview", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact inputs bind", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact inputs update", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact inputs detach", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact font search", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact font list", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact font install", requiresRuntime: false, supportsCatalogOnlyContext: true),
    ];

    private static Command CreateArtifactCommand(AltaCommandContext context)
    {
        var group = Group("artifact", "Use the artifacts of CodeAlta: a page, slides or a design kept as a folder of a project, that the user opens, reviews and shares.");
        group.Add(CreateArtifactTypesCommand(context));
        group.Add(CreateArtifactListCommand(context));
        group.Add(CreateArtifactShowCommand(context));
        if (ShowsArtifacts(context.Services)) group.Add(CreateArtifactOpenCommand(context));
        if (context.Services.Get<IAltaArtifactLiveViews>() is not null) group.Add(CreateArtifactViewCommand(context));
        group.Add(CreateArtifactCreateCommand(context));
        group.Add(CreateArtifactRemixCommand(context));
        group.Add(CreateArtifactKeepCommand(context));
        group.Add(CreateArtifactPackCommand(context));
        group.Add(CreateArtifactUnpackCommand(context));
        group.Add(CreateArtifactExportCommand(context));
        group.Add(CreateArtifactOperationCommand(context));
        group.Add(CreateArtifactUpdateCommand(context));
        group.Add(CreateArtifactBannerCommand(context));
        group.Add(CreateArtifactCheckCommand(context));
        group.Add(CreateArtifactVendorCommand(context));
        group.Add(CreateArtifactAnalyzeCommand(context));
        group.Add(CreateArtifactUpgradeCommand(context));
        group.Add(CreateArtifactCommentCommand(context));
        group.Add(CreateArtifactDeleteCommand(context));
        group.Add(CreateArtifactStoresCommand(context));
        group.Add(CreateArtifactStoreCommand(context));
        group.Add(CreateArtifactPushCommand(context));
        group.Add(CreateArtifactPullCommand(context));
        group.Add(CreateArtifactRevisionsCommand(context));
        group.Add(CreateArtifactLinkCommand(context));
        group.Add(CreateArtifactInputsCommand(context));
        group.Add(CreateArtifactFontCommand(context));
        AddHelpText(
            group,
            "An artifact is a folder with a manifest `artifact.json` (its card: title, description, icon; its type; what it asks for) and the files of its type. Its project declares it in its map, `.alta/projects.toml`, so it is listed like a sub-project.",
            "<ref> is the id of an artifact (`id` of its record), its key in the map, its project id or slug, or the path of its folder.",
            "The files of an artifact are files of the project: read and edit them with the tools of the session, then run `alta artifact check <ref>`. The operations of its type (`alta artifact op`) do what the editor of the window does, with the same checks.",
            "A session changes the artifacts of the folders it writes: those of its project. The others are read.",
            "`alta artifact create --scratch` keeps an artifact apart, with the session that creates it and for as long as that session is kept: for a draft, or for what the user did not ask to add to the project. `alta artifact keep` moves it into a project.",
            "Examples: `alta artifact types`; `alta artifact create q4-metrics --type page --title \"Q4 metrics\"`; `alta artifact show q4-metrics --detailed`; `alta artifact check q4-metrics`.");
        return group;
    }

    private static Command CreateArtifactTypesCommand(AltaCommandContext context)
    {
        string? project = null;
        var command = Leaf("types", "List the types of artifact the running plugins bring: id, name, description, command, skill, versions, what a new one starts from, and operations.");
        command.Add("project=", "List also the types of the plugins of this project: id, slug or path. By default the project of the calling session.", value => project = value);
        command.Add(async (_, _) => await HandleArtifactTypesAsync(context, project).ConfigureAwait(false));
        AddHelpText(command,
            "`createInputSchema` is the JSON Schema of what `alta artifact create --stdin` gives the type; each operation has the schema of its input.",
            "When a type names a skill, activate it before writing an artifact of that type: `alta skill activate <skill>`.",
            "Example: `alta artifact types`.");
        return command;
    }

    private static Command CreateArtifactListCommand(AltaCommandContext context)
    {
        string? project = null;
        string? type = null;
        string? label = null;
        string? query = null;
        var all = false;
        var scratch = false;
        string? origin = null;
        string? store = null;
        string? space = null;
        var command = Leaf("list", "List the artifacts the project maps declare: id, key, title, description, type, state and folder.");
        command.Add("project=", "List the artifacts under this project: id, slug or path.", value => project = value);
        command.Add("type=", "List only the artifacts of this type.", value => type = value);
        command.Add("label=", "List only the artifacts that have this label.", value => label = value);
        command.Add("query=", "List the artifacts whose title, description, type, labels or project have these words, the best matches first.", value => query = value);
        command.Add("all", "List the artifacts of every project.", value => all = value is not null);
        command.Add("scratch", "List the artifacts the calling session keeps apart.", value => scratch = value is not null);
        command.Add("origin=", "List only the artifacts a project declares (`project`), or only the copies that came from outside (`outside`).", value => origin = value);
        command.Add("store=", "List only the artifacts kept in this store: an id `alta artifact stores` lists.", value => store = value);
        command.Add("space=", "List only the artifacts of the projects of this space: its id, the start of its id, or its name.", value => space = value);
        command.Add(async (_, _) => await HandleArtifactListAsync(context, project, type, label, query, all, scratch, new ArtifactListFilters(origin, store, space)).ConfigureAwait(false));
        AddHelpText(command,
            "Without --project or --all, the artifacts are those of the repository of the calling session, else of the project of the current folder, else all of them.",
            "`state` is `current`, `needsUpgrade` (written by an older version: `alta artifact upgrade`), `newer` (written by a newer CodeAlta: read-only here) or `invalid`.",
            "--query searches the index CodeAlta keeps of the artifacts of the folders of the projects: a session that works in a git worktree lists the artifacts of its own checkout without it.",
            "`store` of an item is the store that keeps it, when one does. --origin, --store and --space narrow what is listed, and go with --project, --all and --query.",
            "Examples: `alta artifact list`; `alta artifact list --type page`; `alta artifact list --all --query \"quarter metrics\"`.");
        return command;
    }

    private static Command CreateArtifactShowCommand(AltaCommandContext context)
    {
        string? reference = null;
        var detailed = false;
        var command = Leaf("show", "Show one artifact: its card, its type and versions, its state, its revision, its folder and the operations of its type.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("detailed", "Add its manifest, the schemas of the operations and what its type says it holds, in Markdown.", value => detailed = value is not null);
        command.Add(async (_, _) => await HandleArtifactShowAsync(context, reference, detailed).ConfigureAwait(false));
        AddHelpText(command,
            "`revision` names the artifact as it is now: give it to `alta artifact op --expected-revision` so that a change is refused when the artifact changed in between.",
            "`trust` says whether the code of the artifact runs: `notNeeded` (a page), `project` (a folder of a project, trusted as the project is), `trusted` or `untrusted` (a copy from outside, which only the user trusts, in the CodeAlta window), `refused` (code no trust can cover: `alta artifact check` says why).",
            "Examples: `alta artifact show q4-metrics`; `alta artifact show artifacts/q4-metrics --detailed`.");
        return command;
    }

    // Where a host can show an artifact: the policy of the command is added where the command is (see the policies of the root).
    private static readonly AltaCommandPolicy ArtifactOpenPolicy = Read("artifact open", requiresRuntime: false, supportsCatalogOnlyContext: true);

    // Whether the host shows an artifact: in its window, in the web browser of its computer, or to the people who follow
    // its sessions from another computer (the previews of its sessions).
    private static bool ShowsArtifacts(IServiceProvider services)
        => services.Get<IAltaArtifactView>() is not null || services.Get<ArtifactBrowserServer>() is not null || services.Get<SessionPreviews>() is not null;

    private static readonly AltaCommandPolicy[] ArtifactViewPolicies =
    [
        Read("artifact view list", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact view show", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact view do", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact view close", requiresRuntime: false, supportsCatalogOnlyContext: true),
    ];

    private static Command CreateArtifactOpenCommand(AltaCommandContext context)
    {
        string? reference = null;
        var browser = false;
        var wait = false;
        string? timeoutRaw = null;
        var window = context.Services.Get<IAltaArtifactView>() is not null;
        var liveViews = context.Services.Get<IAltaArtifactLiveViews>() is not null;
        var previews = context.Services.Get<SessionPreviews>() is not null;
        // A host with neither a window nor a browser of its own shows an artifact to who follows the session from elsewhere.
        var elsewhere = previews && !window && context.Services.Get<ArtifactBrowserServer>() is null;
        var command = Leaf("open", window ? "Show an artifact to the user, in a tab of the CodeAlta window."
            : elsewhere ? "Show an artifact to the user, who opens it from the computer they follow this session on."
            : "Show an artifact to the user, in the web browser of this computer.");
        command.Add("<ref>", (window || elsewhere ? "Artifact id, key, project id or slug, or folder path; or the path of a plain `.html` file of a project" : "Artifact id, key, project id or slug, or folder path")
            + (previews ? "; or the address of a web app a background job of this session serves." : "."), value => reference = value);
        if (window && context.Services.Get<ArtifactBrowserServer>() is not null)
            command.Add("browser", "Show it in the web browser of this computer instead of a tab of the window.", value => browser = value is not null);
        if (window && liveViews)
        {
            command.Add("wait", "Wait until the tab finishes opening and return its initial live view state.", value => wait = value is not null);
            command.Add("timeout=", "Seconds to wait with --wait (default 10, max 60).", value => timeoutRaw = value);
        }
        command.Add(async (_, _) => await HandleArtifactOpenAsync(context, reference, browser, wait, timeoutRaw).ConfigureAwait(false));
        AddHelpText(command, [
            "The page of the artifact is shown in a frame of its own, which reaches nothing of what shows it. Showing an artifact trusts nothing of it: the code of a copy that came from outside does not run, and its page reaches no network.",
            "In the browser, CodeAlta serves the page from this computer only (`url` of the answer), for as long as it runs; the page keeps nothing from one visit to the next. A copy that came from outside the projects is not given to a browser (`artifact.fromOutside`): it is shown in the window.",
            .. window ? new[] { "A plain `.html` file of a project is shown in a tab the same way, read only: it is no artifact, has no review, and nothing of it is exported; its page reaches no network." } : [],
            .. previews ? new[] { "What a session shows is also kept as a preview of the session (`preview` of the answer): a person who follows the session from another computer opens it there with **Open preview**, in the browser of that computer, served by this machine for as long as it runs. A copy that came from outside the projects is not kept." } : [],
            .. previews ? new[] { "A web app is shown by its address on the loopback of this computer (`alta artifact open http://localhost:5173/`), as a preview of the session too: its server must be one a background job of this session runs (`alta job start`), and a sandboxed session shows none." } : [],
            "Example: `alta artifact open q4-metrics`."]);
        return command;
    }

    private static async ValueTask<int> HandleArtifactOpenAsync(AltaCommandContext context, string? reference, bool browser, bool wait = false, string? timeoutRaw = null)
    {
        const string CommandPath = "alta artifact open";
        var view = context.Services.Get<IAltaArtifactView>();
        var server = context.Services.Get<ArtifactBrowserServer>();
        if (!ShowsArtifacts(context.Services))
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable, "Nothing of this host shows an artifact.");
            return AltaExitCodes.ServiceUnavailable;
        }

        // The address of a web app is no artifact: it is the server of a background job of the session.
        if (Uri.TryCreate(reference?.Trim(), UriKind.Absolute, out var webApp) && webApp.Scheme is "http" or "https")
            return await HandleWebAppOpenAsync(context, webApp, CommandPath).ConfigureAwait(false);

        // A sandboxed session shows what is in the checkout it works in, or what it keeps apart, and only as the preview
        // of the session: a tab of the window and a browser are driven outside its sandbox. What is elsewhere is to it
        // what a reference that names nothing is: this command does not say what is there.
        var sandbox = await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false);
        Func<string, bool>? canShow = null;
        Func<string, bool>? canPublish = null;
        if (sandbox is not null)
        {
            var reach = sandbox.Reach ?? (context.Services.Get<SessionRuntimeService>() is { } runtime
                ? await runtime.GetSandboxReachAsync(context.Caller.SourceSessionId!, context.CancellationToken).ConfigureAwait(false) : null);
            if (context.Services.Get<SessionPreviews>() is null || reach is null)
                return PermissionDenied(context, "sandbox.refused", AltaSandboxGate.Refusal(sandbox, "show an artifact in the window or in a browser of this computer"));
            // A preview serves a folder, not just its entry. Never publish a tree containing a denied file.
            var readable = reach.Read.Where(Path.IsPathFullyQualified).Select(PhysicalPath.Canonical).ToArray();
            var denied = reach.Denied.Select(PhysicalPath.Canonical).ToArray();
            var owner = await ArtifactCallerAsync(context).ConfigureAwait(false);
            var ownRoots = new[] { owner.CheckoutRoot, owner.ScratchRoot }.OfType<string>().Select(PhysicalPath.Canonical).ToArray();
            canPublish = physical => ownRoots.Any(root => ArtifactPlaces.IsInside(physical, root))
                && readable.Any(root => ArtifactPlaces.IsInside(physical, root))
                && !denied.Any(path => ArtifactPlaces.IsInside(physical, path) || ArtifactPlaces.IsInside(path, physical));
            canShow = folder => IsOwnFolder(owner, folder) && canPublish(PhysicalPath.Canonical(folder));
            (view, server, browser) = (null, null, false);
        }

        // A plain HTML file is no artifact: the window shows it as a page of its own, when it is a file of a project, and
        // a host without a window keeps it as a preview of the session. One that is not is what any reference that names
        // nothing is: this command does not say what files exist elsewhere.
        if ((view is not null || server is null) && !browser && PlainDocumentOf(context, reference) is { } document
            && (canShow is null || canShow(Path.GetDirectoryName(document)!))
            && await ProjectOfDocumentAsync(context, document).ConfigureAwait(false) is { } holder)
        {
            if (view is not null)
            {
                if (document.Length > IAltaArtifactView.MaximumFolderLength)
                {
                    return UsageError(context, "artifact.pathTooLong", $"The path of this file has more than {IAltaArtifactView.MaximumFolderLength} characters: a tab of the window cannot name it.", CommandPath);
                }

                if (!view.Show(document, Path.GetFileName(document), holder.Id, context.Caller.SourceSessionId))
                {
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "view.unavailable", AltaExitCodes.ServiceUnavailable,
                        "No window of CodeAlta is there to show the file.", CommandPath);
                    return AltaExitCodes.ServiceUnavailable;
                }
            }

            var kept = KeepPreview(context, Path.GetDirectoryName(document)!, Path.GetFileName(document),
                PlainPreviewTitle(await ArtifactCallerAsync(context).ConfigureAwait(false), document), canPublish);
            if (view is null && kept is null) return NoPreview(context, CommandPath);
            var opened = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.opened",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["document"] = document,
                ["shownIn"] = view is not null ? "window" : "preview",
            };
            if (kept is not null) opened["preview"] = kept.Id;
            AltaJsonlWriter.WriteRecord(context.Stdout, opened);
            return AltaExitCodes.Success;
        }

        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath, canShow).ConfigureAwait(false);
        if (target is null) return exitCode;
        var read = ManifestOf(target.Folder);
        var record = ArtifactRecord(context, "alta.artifact.opened", target, read);
        if (view is not null && !(browser && server is not null))
        {
            // A tab is named by the folder of its artifact, and a window keeps names of that length at most.
            if (target.Folder.Length > IAltaArtifactView.MaximumFolderLength)
            {
                return UsageError(context, "artifact.pathTooLong",
                    $"The path of this artifact has more than {IAltaArtifactView.MaximumFolderLength} characters: a tab of the window cannot name it. Open it with --browser, or move it.", CommandPath);
            }

            if (!view.Show(target.Folder, read.Manifest?.Card?.Title, target.Repository?.Id, context.Caller.SourceSessionId))
            {
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "view.unavailable", AltaExitCodes.ServiceUnavailable,
                    "No window of CodeAlta is there to show the artifact.", CommandPath);
                return AltaExitCodes.ServiceUnavailable;
            }

            record["shownIn"] = "window";
            if (wait && context.Services.Get<IAltaArtifactLiveViews>() is { } liveViews)
            {
                var timeout = ParseViewTimeout(timeoutRaw, out var timeoutError);
                if (timeoutError is not null) return UsageError(context, "usage.invalidTimeout", timeoutError, CommandPath);
                var live = await liveViews.WaitUntilOpenAsync(target.Folder, timeout, context.Caller.SourceSessionId, context.CancellationToken).ConfigureAwait(false);
                if (live is null)
                {
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "view.timeout", AltaExitCodes.TimeoutOrCancellation,
                        "The tab did not finish loading before the wait timeout elapsed.", CommandPath);
                    return AltaExitCodes.TimeoutOrCancellation;
                }
                record["window"] = live.WindowLabel;
                record["active"] = live.Active;
                record["presenting"] = live.Presenting;
                record["state"] = ParseOptionalJson(live.StateJson);
                record["registeredActions"] = live.RegisteredActions;
            }
        }
        else
        {
            if (read.Manifest is null || read.State == ArtifactManifestState.Invalid)
            {
                return ArtifactFailure(context, new InvalidDataException("The manifest of this artifact cannot be read: there is no page to show. Run `alta artifact check` on it."), CommandPath);
            }

            if (!ArtifactBrowserServer.Shows(IsOfProject(target), target.Scratch))
            {
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.fromOutside", AltaExitCodes.PolicyDenied, ArtifactBrowserServer.FromOutside, CommandPath);
                return AltaExitCodes.PolicyDenied;
            }

            if (context.Services.Get<ArtifactService>() is { } artifactsService)
            {
                try
                {
                    await artifactsService.EnsureGeneratedAsync(target.Folder, target.Repository?.ProjectPath, context.CancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Best-effort compile for missing generated outputs before opening in browser.
                }
            }

            if (server is null)
            {
                // Neither a window nor a browser here: the preview of the session is how the artifact is shown.
                record["shownIn"] = "preview";
            }
            else
            {
                Uri address;
                try
                {
                    address = server.Show(target.Folder);
                }
                catch (Exception exception) when (exception is System.Net.HttpListenerException or ObjectDisposedException)
                {
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "view.unavailable", AltaExitCodes.ServiceUnavailable, "The page could not be served on this computer.", CommandPath);
                    return AltaExitCodes.ServiceUnavailable;
                }

                record["shownIn"] = "browser";
                record["url"] = address.AbsoluteUri;
                // The address is given also when no browser opened: the user opens it.
                record["launched"] = server.Launcher(address);
            }
        }

        // A browser of another computer is given what a browser of this one is: an artifact whose manifest reads, and no
        // copy that came from outside the projects.
        var preview = read.Manifest is not null && read.State != ArtifactManifestState.Invalid && ArtifactBrowserServer.Shows(IsOfProject(target), target.Scratch)
            ? KeepPreview(context, target.Folder, null, read.Manifest.Card?.Title is { Length: > 0 } title ? title : Path.GetFileName(target.Folder), canPublish)
            : null;
        if (preview is not null) record["preview"] = preview.Id;
        else if (view is null && server is null) return NoPreview(context, CommandPath);
        AltaJsonlWriter.WriteRecord(context.Stdout, record);
        return AltaExitCodes.Success;
    }

    // Whether a folder is in the checkout the caller works in, or among what its session keeps apart: what a sandboxed
    // session reaches. Where the caller works comes from the host, never from the command (ArtifactCallerAsync).
    private static bool IsOwnFolder(ArtifactCaller caller, string folder)
        => (caller.CheckoutRoot is { } checkout && ArtifactPlaces.IsInside(folder, checkout) && ArtifactPlaces.LinkedFolderBelow(checkout, folder) is null)
            || (caller.ScratchRoot is { } scratch && ArtifactPlaces.IsInside(folder, scratch) && ArtifactPlaces.LinkedFolderBelow(scratch, folder) is null);

    private static int ArtifactNotFound(AltaCommandContext context, string reference)
        => NotFound(context, "artifact.notFound", $"No artifact has the id, the key or the folder '{reference}'. List them with `alta artifact list --all`.");

    // What a session showed is kept as its preview, for the people who follow it from another computer: a plain document
    // when it is one a page may load. Nothing is kept on a host that keeps none, nor for a command no session calls.
    private static SessionPreview? KeepPreview(AltaCommandContext context, string folder, string? document, string title, Func<string, bool>? canPublish)
    {
        if (context.Services.Get<SessionPreviews>() is not { } previews || context.Caller.SourceSessionId is not { Length: > 0 } session) return null;
        if (document is not null && ArtifactContent.Resolve(folder, document, plain: true) is not { IsDocument: true }) return null;
        try
        {
            return previews.Show(session, folder, document, title, canPublish);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A folder that cannot be followed to where it really is: there is nothing to keep.
            return null;
        }
    }

    // A web app is shown from the server a background job of the calling session runs on the loopback of this computer,
    // as a preview of the session: the port is tied to the job, so that a session shows what it started and nothing else
    // that listens here. Never from a sandbox: its programs are not reached the same way on every system, and a sandboxed
    // session stays as closed as it is.
    private static async ValueTask<int> HandleWebAppOpenAsync(AltaCommandContext context, Uri address, string commandPath)
    {
        // A host gives the jobs with its runtime; a host that has no runtime may give them alone.
        var jobs = context.Services.Get<SessionRuntimeService>()?.Jobs ?? context.Services.Get<SessionJobService>();
        if (context.Services.Get<SessionPreviews>() is not { } previews || context.Caller.SourceSessionId is not { Length: > 0 } session || jobs is null)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "view.unavailable", AltaExitCodes.ServiceUnavailable,
                "A web app is shown as the preview of a session, to who follows it from another computer: this host keeps none, or no session calls.", commandPath);
            return AltaExitCodes.ServiceUnavailable;
        }

        if (await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is { } sandbox)
        {
            return PermissionDenied(context, "sandbox.refused",
                $"This session is sandboxed (profile '{sandbox.Profile}'): the web app of a sandboxed session is not shown to another computer. A session without a sandbox shows it.");
        }

        var host = address.Host.Trim('[', ']');
        var entry = address.PathAndQuery;
        if (!address.IsLoopback || address.UserInfo.Length > 0 || address.Port is <= 0 or > 65535 || entry.Length > SessionWebApp.MaximumEntryLength)
        {
            return UsageError(context, "preview.notLoopback",
                "A web app is shown from the loopback of this computer, by its address there: `alta artifact open http://localhost:5173/`.", commandPath);
        }

        var port = address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (await SessionJobPorts.FindAsync(jobs, session, host, address.Port, context.CancellationToken).ConfigureAwait(false) is not { } job)
        {
            return NotFound(context, "preview.noJob",
                $"No background job of this session listens on {host}:{port}. Start the server with `alta job start` and show it once it listens: a server started another way is not shown.");
        }

        var app = new SessionWebApp(address.Scheme, host, address.Port, entry, job.Id);
        var title = app.Origin[(address.Scheme.Length + 3)..] + (entry == "/" ? "" : entry);
        var kept = previews.ShowWebApp(session, app, title.Length <= SessionPreviews.MaximumTitleLength ? title : title[..SessionPreviews.MaximumTitleLength]);
        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.opened",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["address"] = app.Origin + entry,
            ["shownIn"] = "preview",
            ["preview"] = kept.Id,
            ["job"] = job.Id,
        });
        return AltaExitCodes.Success;
    }

    // What a plain page is called among the previews of its session: its path in the checkout the caller works in, which
    // tells two `index.html` of different folders apart. Its file name when it is elsewhere, or when the path is longer
    // than the title another computer lists.
    private static string PlainPreviewTitle(ArtifactCaller caller, string document)
    {
        var name = Path.GetFileName(document);
        if (caller.CheckoutRoot is not { } checkout || !IsInsideFolder(Path.GetDirectoryName(document)!, checkout)) return name;
        var path = Path.GetRelativePath(NormalizePath(checkout), NormalizePath(document)).Replace(Path.DirectorySeparatorChar, '/');
        return path.Length <= SessionPreviews.MaximumTitleLength ? path : name;
    }

    private static int NoPreview(AltaCommandContext context, string commandPath)
    {
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "view.unavailable", AltaExitCodes.ServiceUnavailable,
            "This machine has no window and no browser: it shows an artifact as a preview of the session that asks, and no session asks, or this is not a page a browser may load.", commandPath);
        return AltaExitCodes.ServiceUnavailable;
    }

    // The project a plain document is a file of, as the window decides it too (ArtifactPlaces.IsProjectFolder): the
    // deepest project that holds its folder, when no folder of settings and no link is on the way down to it, and
    // the folder is not one of an artifact. Null when it is a file of no project.
    private static async Task<ProjectDescriptor?> ProjectOfDocumentAsync(AltaCommandContext context, string document)
    {
        if (context.Services.Get<ProjectCatalog>() is not { } catalog || Path.GetDirectoryName(document) is not { Length: > 0 } folder) return null;
        var caller = await ArtifactCallerAsync(context).ConfigureAwait(false);
        var inMain = caller.InMain(folder);
        var holder = (await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false))
            .Where(project => project.Kind == ProjectKind.Project && IsInsideFolder(inMain, project.ProjectPath))
            .MaxBy(static project => project.ProjectPath.Length);
        if (holder is null) return null;
        var root = caller.InWorktree && IsInsideFolder(folder, caller.CheckoutRoot!) ? caller.InCheckout(holder.ProjectPath) : holder.ProjectPath;
        if (!ArtifactPlaces.IsProjectFolder(root, folder) || (caller.InWorktree && IsInsideFolder(folder, caller.CheckoutRoot!)
            && ArtifactPlaces.LinkedFolderBelow(caller.CheckoutRoot!, folder) is not null)) return null;
        return ArtifactContent.Resolve(folder, Path.GetFileName(document), plain: true) is { IsDocument: true } ? holder : null;
    }

    // The protected path of an installed artifact that a path is, or is in (ProjectResourceRoots.ProtectedIn); null when it is none.
    private static string? ProtectedOfInstalledArtifact(string path)
    {
        for (var folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            foreach (var kept in ProjectResourceRoots.ProtectedIn(folder))
            {
                if (IsInsideFolder(path, kept)) return kept;
            }
        }

        return null;
    }

    // The full path of a plain HTML file a reference names, or null: a file that exists, named `.html` or `.htm`.
    private static string? PlainDocumentOf(AltaCommandContext context, string? reference)
    {
        if (NormalizeOptionalText(reference) is not { } text || Path.GetExtension(text) is not { } extension
            || !(extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        try
        {
            var path = LongPath(ResolvePath(context, text));
            return File.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Command CreateArtifactCreateCommand(AltaCommandContext context)
    {
        var options = new ArtifactCreateOptions();
        var command = Leaf("create", "Create an artifact in a project: its folder, the files its type starts with and its manifest, declared in the map of the project.");
        command.Add("<name>", "Name of the artifact, the name of its folder: 1 to 64 lower-case letters, digits and `-`.", value => options.Name = value);
        command.Add("type=", "Id of its type, as `alta artifact types` lists them.", value => options.Type = value);
        AddArtifactPlaceOptions(command, options);
        command.Add("title=", "Its title; its name by default.", value => options.Title = value);
        command.Add("description=", "What it is, in a sentence.", value => options.Description = value);
        command.Add("label=", "A label of the artifact, kept in its manifest. Repeat it for several.", value => { if (value is not null) options.Labels.Add(value); });
        command.Add("use=", "Bind a provider artifact to an input slot as `<slot>=<ref>` (or `<slot>:<key>=<ref>`). Repeat for multiple inputs.", value => { if (value is not null) options.Uses.Add(value); });
        command.Add("stdin", "Read from stdin what its type starts from, as JSON (`createInputSchema` of the type).", value => options.UseStdin = value is not null);
        command.Add("scratch", "Keep it apart, with the calling session, instead of adding it to a project.", value => options.Scratch = value is not null);
        command.Add(async (_, _) => await HandleArtifactCreateAsync(context, options).ConfigureAwait(false));
        AddHelpText(command,
            "Without --path, the folder is `artifacts/<name>` in the repository of the calling session, or of --project. A session that works in a git worktree creates it there.",
            "The map and the folder are files of the repository: tell the user to review them in Changes and commit them.",
            "Examples: `alta artifact create q4-metrics --type page --title \"Q4 metrics\"`; `alta artifact create notes --type page --stdin` with `{\"format\":\"markdown\",\"content\":\"# Notes\"}` on stdin.");
        return command;
    }

    private static Command CreateArtifactRemixCommand(AltaCommandContext context)
    {
        var options = new ArtifactCreateOptions();
        string? reference = null;
        var withReview = false;
        var command = Leaf("remix", "Copy an artifact as a new one that starts from what the other holds, and says where it comes from; with its review when asked.");
        command.Add("<ref>", "The artifact to copy: id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("name=", "Name of the new artifact, the name of its folder: 1 to 64 lower-case letters, digits and `-`.", value => options.Name = value);
        AddArtifactPlaceOptions(command, options);
        command.Add("title=", "Its title; the title of the other by default.", value => options.Title = value);
        command.Add("with-review", "Copy its review too: its comments with the revisions they were written on, its brief, its decisions and its pictures.", value => withReview = value is not null);
        command.Add(async (_, _) => await HandleArtifactRemixAsync(context, reference, options, withReview).ConfigureAwait(false));
        AddHelpText(command,
            "A copy that came from outside is for reading: its comments are answered in a copy of the project, made with --with-review.",
            "Examples: `alta artifact remix q4-metrics --name q1-metrics --title \"Q1 metrics\"`; `alta artifact remix vendor-deck --name our-deck --with-review`.");
        return command;
    }

    private static Command CreateArtifactKeepCommand(AltaCommandContext context)
    {
        var options = new ArtifactCreateOptions();
        string? reference = null;
        var command = Leaf("keep", "Move an artifact a session keeps apart into a project, and declare it in the map of the project.");
        command.Add("<ref>", "The artifact to keep: its name, its id, or the path of its folder.", value => reference = value);
        command.Add("name=", "Its name in the project, the name of its folder; the name it has by default.", value => options.Name = value);
        AddArtifactPlaceOptions(command, options);
        command.Add(async (_, _) => await HandleArtifactKeepAsync(context, reference, options).ConfigureAwait(false));
        AddHelpText(command,
            "It is the same artifact, with its id and its review, in a new folder: `artifacts/<name>` of the repository unless --path says another.",
            "Example: `alta artifact keep q4-draft --name q4-metrics`.");
        return command;
    }

    private static Command CreateArtifactPackCommand(AltaCommandContext context)
    {
        string? reference = null;
        string? output = null;
        var includeReview = false;
        var command = Leaf("pack", "Pack an artifact into one zip file to give to somebody else, after looking for secrets in it.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("out=", $"The zip to write, a new file named `<name>{ArtifactArchive.FileSuffix}`.", value => output = value);
        command.Add("include-review", "Pack its review, the comments on it, with it.", value => includeReview = value is not null);
        command.Add(async (_, _) => await HandleArtifactPackAsync(context, reference, output, includeReview).ConfigureAwait(false));
        AddHelpText(command,
            "The zip is scanned before it is written: the secrets this computer knows, and what has the shape of a key or of a token. When one is found, nothing is written, the answer lists where (`alta.artifact.secrets`), and the command ends with `artifact.secretsDetected`: remove it from the artifact. Only the user lets a secret leave.",
            $"Example: `alta artifact pack q4-metrics --out out/q4-metrics{ArtifactArchive.FileSuffix}`.");
        return command;
    }

    private static Command CreateArtifactExportCommand(AltaCommandContext context)
    {
        string? reference = null;
        string? format = null;
        string? output = null;
        var includeReview = false;
        var useStdin = false;
        var command = Leaf("export", "Export an artifact to a format for the people who do not have CodeAlta, after looking for secrets in it.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("format=", "Id of the format, as `alta artifact types` lists them for the type of the artifact (`exporters`).", value => format = value);
        command.Add("out=", "The file to write, a new file with the extension of the format.", value => output = value);
        command.Add("include-review", "Export its review, the comments on it, with it.", value => includeReview = value is not null);
        command.Add("stdin", "Read the options of the export from stdin, as JSON (`optionsSchema` of the format).", value => useStdin = value is not null);
        command.Add(async (_, _) => await HandleArtifactExportAsync(context, reference, format, output, includeReview, useStdin).ConfigureAwait(false));
        AddHelpText(command,
            "The artifact is scanned as it is exported, as `alta artifact pack` scans it: a secret that is found keeps the file from being written (`artifact.secretsDetected`).",
            "`losses` in the answer says what the format could not keep of the artifact: tell the user.",
            $"Example: `alta artifact export q4-metrics --format zip --out out/q4-metrics{ArtifactArchive.FileSuffix}`.");
        return command;
    }

    private static Command CreateArtifactUnpackCommand(AltaCommandContext context)
    {
        string? zip = null;
        string? project = null;
        string? name = null;
        var global = false;
        var command = Leaf("unpack", "Install an artifact from its zip, as a copy that came from outside: in a project, or for the user.");
        command.Add("<zip>", $"The zip of the artifact, `<name>{ArtifactArchive.FileSuffix}`.", value => zip = value);
        command.Add("project=", "The project it is installed in: id, slug or path. By default the repository of the calling session.", value => project = value);
        command.Add("name=", "The name it is installed under; the name of its zip by default.", value => name = value);
        command.Add("global", "Install it for the user, outside any project. Only the user does.", value => global = value is not null);
        command.Add(async (_, _) => await HandleArtifactUnpackAsync(context, zip, project, name, global).ConfigureAwait(false));
        AddHelpText(command,
            "It is unpacked under `.alta/artifacts/<name>/` of the project, which git ignores: it is no file of the repository. Its page is shown at once; its code, if it has any, runs only once the user trusted it in the CodeAlta window (`trust: untrusted`).",
            "To make it an artifact of the project, copy it: `alta artifact remix <name> --name <new name>` (a copy carries no code that was not trusted); add `--with-review` to answer there the comments it came with.",
            $"Example: `alta artifact unpack ~/Downloads/q4-metrics{ArtifactArchive.FileSuffix}`.");
        return command;
    }

    private static void AddArtifactPlaceOptions(Command command, ArtifactCreateOptions options)
    {
        command.Add("project=", "The repository project it is created in: id, slug or path. By default the repository of the calling session.", value => options.Project = value);
        command.Add("path=", "Its folder, relative to the root of the repository; `artifacts/<name>` by default.", value => options.Path = value);
        command.Add("key=", "Its key in the map; worked out from its folder by default.", value => options.Key = value);
    }

    private static Command CreateArtifactOperationCommand(AltaCommandContext context)
    {
        string? reference = null;
        string? operation = null;
        string? expectedRevision = null;
        var useStdin = false;
        var command = Leaf("op", "Run an operation of the type of an artifact: what the editor of the window does, with the same checks.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("<operation>", "Name of the operation, as `alta artifact show <ref>` lists them.", value => operation = value);
        command.Add("expected-revision=", "The revision read with `alta artifact show`: the operation is refused when the artifact changed since.", value => expectedRevision = value);
        command.Add("stdin", "Read the input of the operation from stdin, as JSON.", value => useStdin = value is not null);
        command.Add(async (_, _) => await HandleArtifactOperationAsync(context, reference, operation, expectedRevision, useStdin).ConfigureAwait(false));
        AddHelpText(command,
            "The answer has the new `revision`, the files `changed` and the `output` of the operation. `artifact.conflict` means the artifact is not at --expected-revision: read it again, and make the change again.",
            "A session runs the operations of the artifacts it may change, also those that only read: `alta artifact show <ref> --detailed` reads any artifact.",
            "An artifact that carries code (`plugin/`) may add operations of its own. They run for an artifact of a project, or one the user trusted (`trust` in `alta artifact show`); running one builds that code first.",
            "Example: `alta artifact op q4-metrics write-file --stdin` with `{\"path\":\"index.html\",\"content\":\"<h1>Q4</h1>\"}` on stdin.");
        return command;
    }

    private static Command CreateArtifactUpdateCommand(AltaCommandContext context)
    {
        var options = new ArtifactUpdateOptions();
        string? reference = null;
        var command = Leaf("update", "Change the card of an artifact (its title, its description, its icon, its color, its banner), its labels, and the libraries its page uses.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("title=", "New title.", value => options.Title = value);
        command.Add("description=", "What it is, in a sentence; empty removes it.", value => options.Description = value);
        command.Add("icon=", "Name of its icon, as the CodeAlta window lists them, or a file of its `card/` folder; empty removes it.", value => options.Icon = value);
        command.Add("color=", "Its color, `#rgb` or `#rrggbb`; empty removes it.", value => options.Color = value);
        command.Add("banner=", "An image of its `card/` folder; empty removes it.", value => options.Banner = value);
        command.Add("label=", "A label, which replaces the ones it has. Repeat it for several.", value => { if (value is not null) options.Labels.Add(value); });
        command.Add("no-labels", "Remove its labels.", value => options.NoLabels = value is not null);
        command.Add("library=", "A library of CodeAlta its page uses, with its major version (`echarts@6`), which replaces the ones it names. Repeat it for several.", value => { if (value is not null) options.Libraries.Add(value); });
        command.Add("no-libraries", "Its page uses no library of CodeAlta.", value => options.NoLibraries = value is not null);
        command.Add("expected-revision=", "The revision read with `alta artifact show`: the change is refused when the artifact changed since.", value => options.ExpectedRevision = value);
        command.Add(async (_, _) => await HandleArtifactUpdateAsync(context, reference, options).ConfigureAwait(false));
        AddHelpText(command,
            "What is not given stays as it is.",
            "A page loads a library CodeAlta gives it from `_codealta/lib/<name>@<major>/`, a path from the root of the artifact (`../_codealta/lib/...` from a page in a folder), once the artifact names it with `--library`. A library CodeAlta does not have is refused, and the answer lists those it has.",
            "Examples: `alta artifact update q4-metrics --title \"Q4 metrics (final)\"`; `alta artifact update q4-metrics --label finance --label 2026`; `alta artifact update q4-metrics --library echarts@6`.");
        return command;
    }

    private static Command CreateArtifactBannerCommand(AltaCommandContext context)
    {
        string? reference = null;
        string? target = null;
        int? width = null;
        int? height = null;
        string? expectedRevision = null;
        var command = Leaf("banner", "Render the artifact's first view (first slide, primary artboard, or entry page) into `card/banner.jpg` for its catalog card.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("target=", "Optional artboard/slide id or artifact-relative HTML/Markdown path to render instead of the default primary view.", value => target = value);
        command.Add("width=", "Optional capture viewport width in CSS pixels (320..3840).", (int value) => width = value);
        command.Add("height=", "Optional capture viewport height in CSS pixels (200..2160).", (int value) => height = value);
        command.Add("expected-revision=", "The revision read with `alta artifact show`: refused when the artifact changed since.", value => expectedRevision = value);
        command.Add(async (_, _) => await HandleArtifactBannerAsync(context, reference, target, width, height, expectedRevision).ConfigureAwait(false));
        AddHelpText(command,
            "Renders the artifact itself offline in a sealed headless Chromium browser (no AI image generation required), saves `card/banner.jpg`, and sets `card.banner` to `card/banner.jpg`.",
            "Run this after creating or visually updating an artifact so its card in the Artifacts gallery shows an accurate visual preview.",
            "Examples: `alta artifact banner q4-deck`; `alta artifact banner q4-deck --target intro`; `alta artifact banner acme-ds --target overview`.");
        return command;
    }

    private static Command CreateArtifactVendorCommand(AltaCommandContext context)
    {
        string? reference = null;
        var command = Leaf("vendor", "Copy the libraries an artifact names (`capabilities.libraries`) from the set of CodeAlta into its `vendor/` folder.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add(async (_, _) => await HandleArtifactVendorAsync(context, reference).ConfigureAwait(false));
        AddHelpText(command,
            "A page loads a library from `_codealta/lib/<name>@<major>/`, a path from the root of its artifact: from the `vendor/` of the artifact when it carries it, else from the set of CodeAlta. Run this for a folder that is archived, or read by a CodeAlta that does not have these libraries; a zip (`alta artifact pack`) always carries them.",
            "The answer says what was `copied`, what the artifact already `carried`, and what is `missing`: a library it names that CodeAlta does not have. The manifest records the exact version and SHA-256 of each (`capabilities.libraryLock`).",
            "Example: `alta artifact vendor q4-metrics`.");
        return command;
    }

    private static Command CreateArtifactCheckCommand(AltaCommandContext context)
    {
        string? reference = null;
        var command = Leaf("check", "Check an artifact as a whole without changing it: its manifest, its files, its review, what its type checks, and what a trust would cover.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add(async (_, _) => await HandleArtifactCheckAsync(context, reference).ConfigureAwait(false));
        AddHelpText(command,
            "The command succeeds when the check ran: `valid` says whether the artifact has no blocking errors, `errors` holds blocking failures, and `warnings` holds non-blocking static issues (layout overlaps, accessibility, broken links, drift) — each with a `code`, `severity`, `message`, `path`, and optional `hint`.",
            "Run it after editing the files of an artifact. Example: `alta artifact check q4-metrics`.");
        return command;
    }

    private static Command CreateArtifactAnalyzeCommand(AltaCommandContext context)
    {
        string? reference = null;
        string? model = null;
        var command = Leaf("analyze", "For the user: ask a model what an artifact does before trusting it. The text of its files is sent to the provider of that model.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("model=", "The model that reads the artifact, as <provider>:<model>[@<reasoning>]. Its provider receives the text of the files.", value => model = value);
        command.Add(async (_, _) => await HandleArtifactAnalyzeAsync(context, reference, model).ConfigureAwait(false));
        AddHelpText(command,
            "The model gets the text of the files and nothing else: it has no tool, no session, and nothing of the project around the artifact. The lines in which a secret is found are left out, and so are the files that are not text.",
            "It answers with a confidence (0 to 100), a risk level (`low`, `medium`, `high`), a summary and findings. They are kept for the content that was read, and shown by `alta artifact show` until that content changes.",
            "An analysis informs the person who decides: it trusts nothing, and a model can be wrong or be told what to answer by what it reads. No session runs this command.",
            "Example: `alta artifact analyze q4-metrics --model anthropic:claude-sonnet-5-5`.");
        return command;
    }

    private static Command CreateArtifactUpgradeCommand(AltaCommandContext context)
    {
        string? reference = null;
        var dryRun = false;
        var command = Leaf("upgrade", "Upgrade an artifact written by an older version to the versions this CodeAlta and the plugin of its type write.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("dry-run", "Say whether it needs an upgrade, and change nothing.", value => dryRun = value is not null);
        command.Add(async (_, _) => await HandleArtifactUpgradeAsync(context, reference, dryRun).ConfigureAwait(false));
        AddHelpText(command,
            "An artifact of an older version is read as it is and never rewritten by reading it: this command rewrites it, on a copy that takes its place when the upgrade ended.",
            "Example: `alta artifact upgrade q4-metrics --dry-run`.");
        return command;
    }

    private static Command CreateArtifactCommentCommand(AltaCommandContext context)
    {
        var group = Group("comment", "Read and answer the review of an artifact: the threads of comments people and agents leave on it.");
        var list = Leaf("list", "List the threads of the review of an artifact, each with its comments.");
        string? listRef = null, status = null;
        list.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => listRef = value);
        list.Add("status=", "List only the threads that are `open`, `addressed` or `resolved`.", value => status = value);
        list.Add(async (_, _) => await HandleArtifactCommentListAsync(context, listRef, status).ConfigureAwait(false));
        group.Add(list);

        var add = Leaf("add", "Open a thread on an artifact, or on an element of one of its pages.");
        string? addRef = null, page = null, selector = null, snippet = null;
        var addText = new ArtifactTextOptions();
        add.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => addRef = value);
        add.Add("page=", "The page the thread is about, as a path inside the artifact.", value => page = value);
        add.Add("selector=", "The CSS selector of the element the thread is about.", value => selector = value);
        add.Add("text=", "The text the thread is about, as it reads on the page.", value => snippet = value);
        AddArtifactTextOptions(add, addText);
        add.Add(async (_, _) => await HandleArtifactCommentAddAsync(context, addRef, page, selector, snippet, addText).ConfigureAwait(false));
        group.Add(add);

        var reply = Leaf("reply", "Add a comment to a thread.");
        string? replyRef = null, replyThread = null;
        var replyText = new ArtifactTextOptions();
        reply.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => replyRef = value);
        reply.Add("<thread>", "Thread id, or the start of it.", value => replyThread = value);
        AddArtifactTextOptions(reply, replyText);
        reply.Add(async (_, _) => await HandleArtifactCommentChangeAsync(context, replyRef, replyThread, replyText, "alta artifact comment reply").ConfigureAwait(false));
        group.Add(reply);

        var address = Leaf("address", "Say that what a thread asks was done.");
        string? addressRef = null, addressThread = null;
        address.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => addressRef = value);
        address.Add("<thread>", "Thread id, or the start of it.", value => addressThread = value);
        address.Add(async (_, _) => await HandleArtifactCommentChangeAsync(context, addressRef, addressThread, text: null, "alta artifact comment address").ConfigureAwait(false));
        group.Add(address);

        AddHelpText(group,
            "A thread is `open`, then `addressed` once an agent did what it asks, then `resolved`. Only the user resolves a thread, in the CodeAlta window.",
            "Answer a thread you worked on with `reply`, then mark it with `address`.",
            "Examples: `alta artifact comment list q4-metrics --status open`; `alta artifact comment reply q4-metrics 0c1f --body \"Fixed the legend.\"`; `alta artifact comment address q4-metrics 0c1f`.");
        return group;
    }

    private static void AddArtifactTextOptions(Command command, ArtifactTextOptions options)
    {
        command.Add("body=", "The text of the comment. Prefer --stdin for several lines.", value => options.Body = value);
        command.Add("stdin", "Read the text of the comment from stdin.", value => options.UseStdin = value is not null);
    }

    private static Command CreateArtifactDeleteCommand(AltaCommandContext context)
    {
        string? reference = null;
        var deleteFiles = false;
        var command = Leaf("delete", "Take an artifact out of the map of its project. Its folder stays, unless --delete-files.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("delete-files", "Remove its folder too, with everything in it.", value => deleteFiles = value is not null);
        command.Add(async (_, _) => await HandleArtifactDeleteAsync(context, reference, deleteFiles).ConfigureAwait(false));
        AddHelpText(command,
            "Delete only the artifacts you created, or the ones the user asks you to remove. In a git repository, a folder that was committed is found again in its history.",
            "Example: `alta artifact delete old-draft --delete-files`.");
        return command;
    }

    // Where the caller works: its project, the folder of the repository of that project, and the checkout of it the
    // caller works in, which is another folder for a session in a git worktree.
    // `ScratchRoot` is the folder of the artifacts a calling session keeps apart, beside its journal.
    private sealed record ArtifactCaller(ProjectDescriptor? Project, string? MainRoot, string? CheckoutRoot, string? ScratchRoot)
    {
        public bool InWorktree => MainRoot is not null && CheckoutRoot is not null && !SameArtifactFolder(MainRoot, CheckoutRoot);

        // The folder, in the checkout the caller works in, of a folder of the repository.
        public string InCheckout(string folder)
            => InWorktree && IsInsideFolder(folder, MainRoot!) ? Path.GetFullPath(Path.Combine(CheckoutRoot!, Path.GetRelativePath(MainRoot!, folder))) : folder;

        // The folder of the repository a folder of the checkout stands for: what a plugin of a project is scoped by.
        public string InMain(string folder)
            => InWorktree && IsInsideFolder(folder, CheckoutRoot!) ? Path.GetFullPath(Path.Combine(MainRoot!, Path.GetRelativePath(CheckoutRoot!, folder))) : folder;
    }

    // An artifact a command names: its folder, and what the catalog knows of it. `MapRoot` is the folder whose map
    // declares it under `Key`; both are null for a folder no map declares.
    // `Scratch` says that a session keeps it apart, and `Installed` that it came from outside (under `.alta/artifacts` of
    // a project, or of the user when it has no repository): `Key` is then the name of its folder.
    private sealed record ArtifactTarget(string Folder, string? Key, string? MapRoot, ProjectDescriptor? Project, ProjectDescriptor? Repository, string? Scope, bool Scratch = false,
        bool Installed = false)
    {
        // Where the copy is kept, as the catalog tells them apart; null for a folder nothing declares.
        public string? ScopeName => Scratch ? ArtifactCatalogScopes.Scratch
            : Installed ? (Repository is null ? ArtifactCatalogScopes.Global : ArtifactCatalogScopes.Installed)
            : MapRoot is not null ? ArtifactCatalogScopes.Repository
            : null;
    }

    // The folder of a project, or of the user, where the artifacts that came from outside are installed.
    private static string InstalledArtifactsRoot(string home) => ArtifactPlaces.InstalledRoot(home);

    // Whether an artifact is a folder of a project, which the user trusts as a whole: one a map declares, or a folder of
    // a project of the catalog. Never what a session keeps apart, and never a folder under `.alta` or another folder of
    // settings, where what comes from outside is installed: a map that names such a folder does not make it the project's.
    private static bool IsOfProject(ArtifactTarget target)
    {
        if (target.Scratch || target.Installed || (target.MapRoot ?? target.Repository?.ProjectPath) is not { } root) return false;
        var folder = LongPath(target.MapRoot is null && target.Scope is { } main ? main : target.Folder);
        if (!ArtifactPlaces.IsInside(folder, root) || ArtifactPlaces.SettingsFolderBelow(root, folder) is not null) return false;
        var relative = Path.GetRelativePath(NormalizePath(root), NormalizePath(folder));
        // The links are those of the folder that is read: in a worktree, the checkout the artifact is in, not the
        // repository its project is registered at.
        var actual = NormalizePath(LongPath(target.Folder));
        var checkout = relative == "." ? actual
            : actual.EndsWith(Path.DirectorySeparatorChar + relative, ArtifactPathComparison) ? actual[..^(relative.Length + 1)]
            : null;
        return checkout is not null && ArtifactPlaces.LinkedFolderBelow(checkout, actual) is null;
    }

    // A path with the short names Windows may give its folders (`ALTA~1` for `.alta`) replaced by their own: what is
    // decided on the names of the folders of a path is decided on the names they have.
    private static string LongPath(string path)
        => OperatingSystem.IsWindows() && path.Contains('~') ? PhysicalPath.AsStored(Path.GetFullPath(path)) : path;

    // Whether an artifact carries the source that is built: files under `plugin/` without it are no code to build.
    private static bool HasCode(ArtifactTrustSubject? subject, ArtifactManifest? manifest)
        => subject is not null && manifest is not null && subject.PluginFiles.Contains(ArtifactTrust.EntryOf(manifest), StringComparer.Ordinal);

    private static string TrustName(ArtifactTrustState state) => ArtifactTrustNames.Of(state);

    // Tells the window, and the index a search reads, that an artifact or the map that declares it changed.
    private static void NotifyArtifactsChanged(AltaCommandContext context)
    {
        context.Services.Get<ArtifactCatalogIndex>()?.Invalidate();
        NotifySpacesChanged(context);
    }

    private static bool TryGetArtifacts(AltaCommandContext context, out ArtifactService artifacts)
        => context.TryGetRequired(nameof(ArtifactService), out artifacts);

    // The service of artifacts as whoever calls has it: the types, the stores and the formats of the plugins that are
    // assigned to their space, as for whatever else a plugin brings. The space of the session that calls; for the
    // person, the space the window shows; and no space where neither is known (a terminal), which has what every
    // plugin brings. Null, with the error written, when the host has no service of artifacts.
    private static async ValueTask<ArtifactService?> ArtifactsOfCallerAsync(AltaCommandContext context)
    {
        if (!TryGetArtifacts(context, out var artifacts)) return null;
        if (context.Services.Get<SpaceCatalog>() is not { } spaces) return artifacts;
        var space = NormalizeOptionalText(context.Caller.SourceSessionId) is null
            ? await ShownSpaceAsync(context, spaces).ConfigureAwait(false)
            : await CallerSpaceAsync(context, spaces).ConfigureAwait(false);
        return artifacts.InSpace(space?.Id);
    }

    private static bool SameArtifactFolder(string left, string right)
        => string.Equals(NormalizePath(left), NormalizePath(right), ArtifactPathComparison);

    // Whether a folder is another one or inside it.
    private static bool IsInsideFolder(string folder, string root)
    {
        var path = NormalizePath(folder);
        var parent = Path.TrimEndingDirectorySeparator(NormalizePath(root));
        return path.Equals(parent, ArtifactPathComparison) || path.StartsWith(parent + Path.DirectorySeparatorChar, ArtifactPathComparison);
    }

    private static StringComparison ArtifactPathComparison
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // What a session may change follows from this, so none of it comes from the caller: the working folder of a command
    // is one its caller chooses. The project of a session is the one the host started it in, and its checkout is the
    // worktree its session records. A caller that is no session is the user, who is where the command is run.
    private static async Task<ArtifactCaller> ArtifactCallerAsync(AltaCommandContext context)
    {
        var scratch = await ScratchRootAsync(context).ConfigureAwait(false);
        ProjectDescriptor? project;
        string? worktree = null;
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is { } sessionId)
        {
            project = NormalizeOptionalText(context.Caller.SourceProjectId) is { } projectId && context.Services.Get<ProjectCatalog>() is { } catalog
                ? await ResolveProjectAsync(catalog, projectId, context, includeArchived: false).ConfigureAwait(false)
                : null;
            if (project is not null && NormalizeOptionalText(await SessionWorktreeAsync(context, sessionId).ConfigureAwait(false)) is { } recorded
                && Path.IsPathFullyQualified(recorded) && Directory.Exists(recorded) && !SameArtifactFolder(recorded, project.ProjectPath)
                && GitWorktreeService.SameRepository(project.ProjectPath, recorded))
            {
                worktree = NormalizePath(recorded);
            }
        }
        else
        {
            project = await CallerProjectAsync(context).ConfigureAwait(false);
        }

        if (project is null) return new(null, null, null, scratch);
        var main = project.RepositoryPath ?? project.ProjectPath;
        if (worktree is null) return new(project, main, main, scratch);
        // The session works in a worktree: the folder its project has in that checkout, or the root of the checkout. The
        // root is above the folder of the project by as much as the project is under its repository.
        var below = Path.GetRelativePath(main, project.ProjectPath);
        if (below == ".") return new(project, main, worktree, scratch);
        var suffix = Path.DirectorySeparatorChar + below;
        if (worktree.EndsWith(suffix, ArtifactPathComparison)) return new(project, main, worktree[..^suffix.Length], scratch);
        return Directory.Exists(Path.Combine(worktree, below))
            ? new(project, main, worktree, scratch)
            : new(project, project.ProjectPath, worktree, scratch);
    }

    // The worktree the calling session records, as the host knows it.
    private static async Task<string?> SessionWorktreeAsync(AltaCommandContext context, string sessionId)
    {
        if (context.Services.Get<SessionRuntimeService>() is { } runtime
            && await runtime.TryGetActiveSessionDescriptorAsync(sessionId, context.CancellationToken).ConfigureAwait(false) is { } active)
        {
            return active.WorktreeDirectory;
        }

        // A session that is not running a turn here is read from its journal, or asked of a host that lists its sessions
        // its own way.
        if (await TryResolveSessionInfosAsync(context, [sessionId]).ConfigureAwait(false) is [var resolved]) return resolved.Session.WorktreeDirectory;
        if (context.Services.Get<IAltaSessionQueryService>() is { } listed)
        {
            await foreach (var info in listed.LoadAsync(context).ConfigureAwait(false))
            {
                if (string.Equals(info.Session.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)) return info.Session.WorktreeDirectory;
            }
        }

        return null;
    }

    // The folder of the artifacts a session keeps apart: in the folder of its files, beside its journal, so that they
    // are no file of a project and go when the session does. Null for a caller that is no session, or has no journal.
    private static async Task<string?> ScratchRootAsync(AltaCommandContext context)
        => NormalizeOptionalText(context.Caller.SourceSessionId) is { } sessionId && context.Services.Get<SessionViewCatalog>() is { } sessions
            && await sessions.JournalStore.CreateSessionStore().GetAttachmentDirectoryAsync(sessionId, context.CancellationToken).ConfigureAwait(false) is { } folder
            ? Path.Combine(folder, ScratchFolderName)
            : null;

    private const string ScratchFolderName = "artifacts";

    // Whether a folder is one a session keeps apart, by where it is: under the sessions of the instance, or in a folder
    // named as they name it (`<session>.attachments/artifacts/<name>`).
    private static bool IsScratchFolder(AltaCommandContext context, string folder)
        => (context.Services.Get<CatalogOptions>() is { } options && IsInsideFolder(folder, options.SessionsRoot))
            || (Path.GetDirectoryName(folder) is { } parent && Path.GetFileName(parent) == ScratchFolderName
                && Path.GetFileName(Path.GetDirectoryName(parent))?.EndsWith(".attachments", StringComparison.OrdinalIgnoreCase) == true);

    // The artifacts the maps declare, as the caller reaches them: those of the catalog, in the checkout the caller works
    // in when they are there, then those only the map of that checkout declares.
    private static async Task<List<ArtifactTarget>> ListArtifactTargetsAsync(AltaCommandContext context, ArtifactCaller caller)
    {
        var targets = new List<ArtifactTarget>();
        if (caller.ScratchRoot is { } scratch && Directory.Exists(scratch))
        {
            foreach (var folder in Directory.EnumerateDirectories(scratch).Order(StringComparer.Ordinal))
            {
                if (File.Exists(Path.Combine(folder, ArtifactManifest.FileName)))
                    targets.Add(new(NormalizePath(folder), Path.GetFileName(folder), null, null, null, caller.Project?.ProjectPath, Scratch: true));
            }
        }

        if (context.Services.Get<ProjectCatalog>() is not { } catalog) return targets;
        var projects = await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false);
        // In a worktree, the map of the checkout says what its repository declares: a branch can rename a key, move an
        // artifact or drop one, and the catalog, which reads the folder of the project, does not know.
        var ownMap = caller is { InWorktree: true, CheckoutRoot: not null, MainRoot: not null };
        // The artifacts a map declares: an installed one, which no map declares, is listed with the copies that came from outside.
        foreach (var project in projects.Where(static project => project is { Kind: ProjectKind.Artifact, Installed: false }))
        {
            if (ownMap && IsInsideFolder(project.ProjectPath, caller.MainRoot!)) continue;
            var repository = projects.FirstOrDefault(candidate => candidate.Id == project.ParentId);
            targets.Add(new(NormalizePath(project.ProjectPath), project.DeclaredKey, repository?.ProjectPath, project, repository, project.ProjectPath));
        }

        if (ownMap)
        {
            var checkout = caller.CheckoutRoot!;
            var repository = projects.FirstOrDefault(candidate => SameArtifactFolder(candidate.ProjectPath, caller.MainRoot!));
            var map = await catalog.ReadManifestAsync(checkout, context.CancellationToken).ConfigureAwait(false);
            foreach (var entry in map.Projects.Where(static entry => entry.Kind == ProjectKind.Artifact))
            {
                var (folder, state) = ProjectManifest.ResolveFolder(checkout, entry.Path);
                if (state != ProjectManifestFolderState.Ok) continue;
                // The same artifact in the folder of the project, when it is there, for the id the catalog gives it.
                var known = projects.FirstOrDefault(project => project is { Kind: ProjectKind.Artifact, Installed: false } && project.DeclaredKey == entry.Key && SameArtifactFolder(project.ProjectPath, caller.InMain(folder)));
                targets.Add(new(NormalizePath(folder), entry.Key, checkout, known, repository, caller.InMain(folder)));
            }
        }

        // The copies that came from outside: installed in a project, in the checkout the caller works in, or for the user.
        foreach (var project in projects.Where(static project => project is { Kind: ProjectKind.Project, Archived: false }))
        {
            var home = ownMap && IsInsideFolder(project.ProjectPath, caller.MainRoot!) ? caller.InCheckout(project.ProjectPath) : project.ProjectPath;
            AddInstalled(InstalledArtifactsRoot(home), project);
        }

        if (context.Services.Get<CatalogOptions>() is { } options) AddInstalled(Path.Combine(options.GlobalRoot, "artifacts"), null);
        return targets;

        void AddInstalled(string installed, ProjectDescriptor? holder)
        {
            if (!Directory.Exists(installed)) return;
            foreach (var folder in Directory.EnumerateDirectories(installed).Order(StringComparer.Ordinal))
            {
                if (!File.Exists(Path.Combine(folder, ArtifactManifest.FileName)) || targets.Any(target => SameArtifactFolder(target.Folder, folder))) continue;
                targets.Add(new(NormalizePath(folder), Path.GetFileName(folder), null, null, holder, NormalizePath(folder), Installed: true));
            }
        }
    }

    // An artifact by the path of its folder, then by its project id, its slug or its key, then by the id of its manifest.
    private static async Task<(ArtifactTarget? Target, ArtifactCaller Caller, int ExitCode)> ResolveArtifactAsync(AltaCommandContext context, string? reference, string commandPath,
        Func<string, bool>? canShow = null)
    {
        var caller = await ArtifactCallerAsync(context).ConfigureAwait(false);
        if (NormalizeOptionalText(reference) is not { } text)
        {
            return (null, caller, UsageError(context, "usage.missingArtifact", "An artifact is required: its id, its key, its project id or slug, or the path of its folder.", commandPath));
        }

        var targets = await ListArtifactTargetsAsync(context, caller).ConfigureAwait(false);
        if (canShow is not null) targets.RemoveAll(target => !canShow(target.Folder));
        string? path = null;
        try
        {
            path = LongPath(ResolvePath(context, text));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            // Not a path: a name.
        }

        if (path is not null && (canShow is null || canShow(path)) && File.Exists(Path.Combine(path, ArtifactManifest.FileName)))
        {
            if (targets.FirstOrDefault(target => SameArtifactFolder(target.Folder, path)) is { } declared) return (declared, caller, AltaExitCodes.Success);
            // What another session keeps apart is that session's: a session neither reads it nor copies it.
            if (NormalizeOptionalText(context.Caller.SourceSessionId) is not null && IsScratchFolder(context, path))
            {
                return (null, caller, PermissionDenied(context, "artifact.otherSession", $"'{path}' is kept apart by another session: this session does not reach it. Ask the user."));
            }

            // A folder no map declares: its project is the deepest one of the catalog that holds it.
            var scope = caller.InMain(path);
            var holder = context.Services.Get<ProjectCatalog>() is { } catalog
                ? (await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false))
                    .Where(project => project.Kind == ProjectKind.Project && IsInsideFolder(scope, project.ProjectPath))
                    .MaxBy(static project => project.ProjectPath.Length)
                : null;
            return (new(path, null, null, null, holder, scope, IsScratchFolder(context, path)), caller, AltaExitCodes.Success);
        }

        var named = targets.Where(target => target.Project is { } project && (string.Equals(project.Id, text, StringComparison.OrdinalIgnoreCase) || string.Equals(project.Slug, text, StringComparison.OrdinalIgnoreCase))
            || string.Equals(target.Key, text, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (named.Length == 0)
        {
            named = [.. targets.Where(target => string.Equals(ManifestOf(target.Folder).Manifest?.Id, text, StringComparison.OrdinalIgnoreCase))];
        }

        // A key two repositories use names the artifact of the repository the caller works in.
        // And a name both an artifact of a project and one kept apart have names the one of the project.
        if (named.Length > 1 && caller.CheckoutRoot is { } root && named.Where(target => IsInsideFolder(target.Folder, root)).ToArray() is { Length: 1 } own) named = own;
        if (named.Length > 1 && named.Where(static target => target.MapRoot is not null).ToArray() is { Length: 1 } ofProject) named = ofProject;
        return named.Length switch
        {
            1 => (named[0], caller, AltaExitCodes.Success),
            0 => (null, caller, ArtifactNotFound(context, text)),
            _ => (null, caller, UsageError(context, "usage.ambiguousArtifact",
                $"Several artifacts are named '{text}': {string.Join(", ", named.Select(static target => target.Project?.Id ?? target.Folder))}. Use the project id or the path of the folder.", commandPath)),
        };
    }

    // The manifest of an artifact folder, for a list: a folder that cannot be read has an invalid one.
    private static ArtifactManifestReadResult ManifestOf(string folder)
    {
        try
        {
            return ArtifactService.ReadManifest(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(null, ArtifactManifestState.Invalid, [new("manifest.unreadable", exception.Message)]);
        }
    }

    // A session changes the artifacts of the folders it writes: the folder of its project, and the repository of a
    // sub-project whose sessions write the whole repository, in the checkout it works in. Null when allowed; a caller
    // that is no session is the user.
    private static int? RefuseArtifactChange(AltaCommandContext context, ArtifactCaller caller, string folder, string what)
    {
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is null) return null;
        folder = LongPath(folder);
        // What an installed artifact keeps from the session that works in it is kept from its commands too.
        if (ProtectedOfInstalledArtifact(folder) is { } kept)
        {
            return PermissionDenied(context, "artifact.protected", $"'{kept}' is the code of an installed artifact, or the note of where it came from: this session cannot {what} there. Ask the user.");
        }

        // What it keeps apart is its own.
        if (caller.ScratchRoot is { } scratch && IsInsideFolder(folder, scratch) && !SameArtifactFolder(folder, scratch))
        {
            return LinkedFolderBelow(Path.GetDirectoryName(scratch)!, folder) is { } linked
                ? PermissionDenied(context, "artifact.linkedFolder", $"'{linked}' is a link: this session cannot {what} through it. Ask the user.")
                : null;
        }

        if (caller.Project is { } project)
        {
            var allowed = project is { IsSubProject: true, WriteScope: ProjectWriteScope.Repository } && caller.CheckoutRoot is { } root && IsInsideFolder(folder, root)
                ? root
                : caller.InCheckout(project.ProjectPath);
            if (IsInsideFolder(folder, allowed))
            {
                // A link on the way to the artifact leads where the path does not say: it is not followed.
                if (LinkedFolderBelow(allowed, folder) is { } link)
                {
                    return PermissionDenied(context, "artifact.linkedFolder", $"'{link}' is a link: this session cannot {what} through it. Ask the user.");
                }

                // And a folder of settings (`.alta`, `.git`, ...) is one a session does not write, with its tools or with these commands.
                return ArtifactPlaces.SettingsFolderBelow(NormalizePath(allowed), NormalizePath(folder)) is { } hidden
                    ? PermissionDenied(context, "artifact.protectedFolder", $"'{folder}' is under `{hidden}`, a folder that holds the settings of a tool: this session cannot {what} there. Ask the user.")
                    : null;
            }
        }

        return PermissionDenied(context, "artifact.outsideProject",
            $"This session works in {(caller.Project is { } own ? $"the project '{own.Slug}'" : "no project")}: it cannot {what} in '{folder}', outside the folders it writes. Ask the user, or work from a session of that project.");
    }

    private static string? LinkedFolderBelow(string root, string folder) => ArtifactPlaces.LinkedFolderBelow(NormalizePath(root), NormalizePath(folder));

    // What a failure of the service of artifacts is for the caller of a command.
    private static int ArtifactFailure(AltaCommandContext context, Exception exception, string commandPath)
    {
        // A wrong argument names its parameter after its message: the caller reads the message.
        var message = exception.Message;
        if (exception is ArgumentException && message.IndexOf(" (Parameter '", StringComparison.Ordinal) is var parameter and > 0) message = message[..parameter];
        switch (exception)
        {
            case ArtifactConflictException conflict:
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.conflict", AltaExitCodes.Failure,
                    $"{message} Its revision is `{conflict.CurrentRevision}`.", commandPath);
                return AltaExitCodes.Failure;
            case ArtifactTrustRequiredException:
                return PermissionDenied(context, "artifact.trustRequired", message + " Ask the user.");
            case ArtifactOperationException operation:
                return UsageError(context, $"artifact.{operation.Code}", message, commandPath);
            case ArgumentException:
                return UsageError(context, "artifact.invalidInput", message, commandPath);
            case KeyNotFoundException:
                return NotFound(context, "artifact.threadNotFound", message);
            case FileNotFoundException:
                return NotFound(context, "artifact.fileNotFound", message);
            case DirectoryNotFoundException:
                return NotFound(context, "artifact.notFound", message);
            default:
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, exception switch
                {
                    InvalidOperationException => "artifact.notWritable",
                    InvalidDataException => "artifact.invalid",
                    _ => "artifact.io",
                }, AltaExitCodes.Failure, message, commandPath);
                return AltaExitCodes.Failure;
        }
    }

    private static bool IsArtifactFailure(Exception exception)
        => exception is ArtifactConflictException or ArtifactTrustRequiredException or ArtifactOperationException or ArgumentException or KeyNotFoundException or InvalidOperationException
            or InvalidDataException or IOException or UnauthorizedAccessException;

    private static string StateName(ArtifactManifestState state) => state switch
    {
        ArtifactManifestState.Current => "current",
        ArtifactManifestState.NeedsUpgrade => "needsUpgrade",
        ArtifactManifestState.Newer => "newer",
        _ => "invalid",
    };

    private static string SeverityName(ArtifactProblemSeverity severity) => severity switch
    {
        ArtifactProblemSeverity.Warning => "warning",
        ArtifactProblemSeverity.Info => "info",
        _ => "error",
    };

    private static object?[] ProblemRecords(IReadOnlyList<ArtifactProblem> problems)
        => [.. problems.Select(static problem =>
        {
            var rec = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = problem.Code,
                ["severity"] = SeverityName(problem.Severity),
                ["message"] = problem.Message,
                ["path"] = problem.Path,
            };
            if (!string.IsNullOrWhiteSpace(problem.Hint)) rec["hint"] = problem.Hint;
            return rec;
        })];

    // What every record of an artifact says of it: what its manifest holds, and where it is.
    private static Dictionary<string, object?> ArtifactRecord(AltaCommandContext context, string type, ArtifactTarget target, ArtifactManifestReadResult read)
    {
        var manifest = read.Manifest;
        var record = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = type,
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["id"] = manifest?.Id,
            ["key"] = target.Key,
            ["title"] = manifest?.Card?.Title,
            ["description"] = manifest?.Card?.Description,
            ["typeId"] = manifest?.Type,
            ["state"] = StateName(read.State),
            ["path"] = target.Folder,
            ["projectId"] = target.Project?.Id,
            ["repositoryId"] = target.Repository?.Id,
            // Declared by a project map, installed from outside, kept apart by a session, or a folder nothing declares.
            ["scope"] = target.ScopeName,
        };
        if (manifest?.Card?.Icon is { Length: > 0 } icon) record["icon"] = icon;
        if (manifest?.Card?.Color is { Length: > 0 } color) record["color"] = color;
        if (manifest?.Card?.Banner is { Length: > 0 } banner) record["banner"] = banner;
        if (manifest?.Entry is { Length: > 0 } entry) record["entry"] = entry;
        if (UpdatedAtOf(target.Folder, manifest) is { } updatedAt) record["updatedAt"] = updatedAt;
        if (manifest?.Labels is { Count: > 0 } labels) record["labels"] = labels;
        return record;
    }

    private static DateTimeOffset? UpdatedAtOf(string folder, ArtifactManifest? manifest)
    {
        if (manifest?.Provenance?.UpdatedAt is { } recorded) return recorded;
        try
        {
            var manifestFile = new FileInfo(Path.Combine(folder, ArtifactManifest.FileName));
            if (manifestFile.Exists) return new DateTimeOffset(manifestFile.LastWriteTimeUtc, TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Ignore unreadable timestamps.
        }

        return null;
    }

    private static Dictionary<string, object?> ArtifactDetailRecord(AltaCommandContext context, string type, ArtifactTarget target, ArtifactSnapshot artifact)
    {
        var record = ArtifactRecord(context, type, target, artifact.Manifest);
        var manifest = artifact.Manifest.Manifest;
        record["revision"] = artifact.Revision;
        if (manifest is not null)
        {
            record["icon"] = manifest.Card?.Icon;
            record["color"] = manifest.Card?.Color;
            record["banner"] = manifest.Card?.Banner;
            record["entry"] = manifest.Entry;
            record["schemaVersion"] = manifest.SchemaVersion;
            record["typeVersion"] = manifest.TypeVersion;
            record["createdAt"] = manifest.Provenance?.CreatedAt;
            record["updatedAt"] = manifest.Provenance?.UpdatedAt;
            record["remixedFrom"] = manifest.Provenance?.RemixedFrom;
            if (manifest.Uses is { Count: > 0 } uses) record["uses"] = UsesRecords(uses);
        }

        // Without the plugin of its type, an artifact is read and checked, and no operation changes it.
        record["typeAvailable"] = artifact.Type is not null;
        if (artifact.Type is { } registration)
        {
            record["needsTypeUpgrade"] = manifest is not null && manifest.TypeVersion < registration.Contribution.CurrentTypeVersion ? true : null;
            record["skill"] = registration.Contribution.SkillName;
            record["operations"] = registration.Contribution.Handler.Operations.Select(static operation => operation.Name).ToArray();
        }

        if (artifact.Manifest.Problems.Count > 0) record["problems"] = ProblemRecords(artifact.Manifest.Problems);
        return record;
    }

    private static object?[] OperationRecords(IArtifactType type)
        => [.. type.Operations.Select(static operation => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = operation.Name,
            ["description"] = operation.Description,
            ["readOnly"] = operation.ReadOnly,
            ["inputSchema"] = SchemaValue(operation.InputSchema),
            ["outputSchema"] = SchemaValue(operation.OutputSchema),
        })];

    private static object?[] ViewActionRecords(IReadOnlyList<ArtifactViewAction> actions)
        => [.. actions.Select(static action => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = action.Name,
            ["description"] = action.Description,
            ["readOnly"] = action.ReadOnly,
            ["inputSchema"] = SchemaValue(action.InputSchema),
            ["outputSchema"] = SchemaValue(action.OutputSchema),
        })];

    // A schema is given as JSON, not as a text that holds JSON.
    private static object? SchemaValue(string? schema)
    {
        if (schema is null) return null;
        try
        {
            using var document = JsonDocument.Parse(schema);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return schema;
        }
    }

    // What a command reads on stdin as JSON; null without --stdin or for an empty stdin.
    private static async Task<(JsonElement? Input, int ExitCode)> ReadArtifactInputAsync(AltaCommandContext context, bool useStdin, string commandPath)
    {
        if (!useStdin) return (null, AltaExitCodes.Success);
        var text = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return (null, AltaExitCodes.Success);
        try
        {
            using var document = JsonDocument.Parse(text);
            return (document.RootElement.Clone(), AltaExitCodes.Success);
        }
        catch (JsonException exception)
        {
            return (null, UsageError(context, "usage.invalidJson", $"The input on stdin is not JSON: {exception.Message}", commandPath));
        }
    }

    private static async ValueTask<int> HandleArtifactTypesAsync(AltaCommandContext context, string? projectRef)
    {
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        string? scope;
        if (NormalizeOptionalText(projectRef) is { } reference)
        {
            if (context.Services.Get<ProjectCatalog>() is not { } catalog || await ResolveProjectAsync(catalog, reference, context, includeArchived: true).ConfigureAwait(false) is not { } project)
            {
                return NotFound(context, "project.notFound", $"Project '{reference}' was not found.");
            }

            scope = project.ProjectPath;
        }
        else
        {
            scope = (await CallerProjectAsync(context).ConfigureAwait(false))?.ProjectPath;
        }

        var types = artifacts.GetTypes(scope);
        foreach (var registration in types)
        {
            var type = registration.Contribution;
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.type",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["id"] = type.Id,
                ["name"] = type.DisplayName,
                ["description"] = type.Description,
                ["icon"] = type.Icon,
                ["color"] = type.Color,
                ["command"] = "/" + type.Command,
                ["skill"] = type.SkillName,
                ["agentPrompt"] = type.AgentPromptName,
                ["typeVersion"] = type.CurrentTypeVersion,
                ["minTypeVersion"] = type.MinTypeVersion,
                ["pluginId"] = registration.PluginId,
                ["projectPath"] = registration.ProjectPath,
                ["createInputSchema"] = SchemaValue(type.CreateInputSchema),
                ["offeredProtocols"] = type.OfferedProtocols.Select(static offered => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["protocol"] = offered.Protocol,
                    ["displayName"] = offered.DisplayName,
                    ["description"] = offered.Description,
                }).ToArray(),
                ["inputSlots"] = type.InputSlots.Select(static slot => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["slot"] = slot.Slot,
                    ["displayName"] = slot.DisplayName,
                    ["description"] = slot.Description,
                    ["acceptedProtocols"] = slot.AcceptedProtocols,
                    ["required"] = slot.Required,
                    ["maxCount"] = slot.MaxCount,
                }).ToArray(),
                ["operations"] = OperationRecords(type.Handler),
                ["viewActions"] = ViewActionRecords(type.ViewActions),
                // The formats an artifact of this type is exported to (`alta artifact export --format`).
                ["exporters"] = artifacts.GetExporters(scope, type.Id).Select(static exporter => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = exporter.Contribution.Id,
                    ["name"] = exporter.Contribution.DisplayName,
                    ["description"] = exporter.Contribution.Description,
                    ["extension"] = exporter.Contribution.FileExtension,
                    ["optionsSchema"] = SchemaValue(exporter.Contribution.OptionsSchema),
                }).ToArray(),
            });
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.types.summary",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["count"] = types.Count,
            ["truncated"] = false,
        });
        return AltaExitCodes.Success;
    }

    // The most artifacts a search answers with: the best matches, and `truncated` says that there are more.
    private const int MaximumArtifactSearchResults = 500;

    /// <summary>What narrows a list of artifacts beside its project, its type, its label and its words.</summary>
    /// <param name="Origin"><c>project</c> for the artifacts a project declares, <c>outside</c> for the copies that came from outside; null for both.</param>
    /// <param name="Store">The id of the store that keeps them; null for any, and for those no store keeps.</param>
    /// <param name="Space">The space of their project: its id, the start of its id, or its name; null for every space.</param>
    private sealed record ArtifactListFilters(string? Origin = null, string? Store = null, string? Space = null);

    private static async ValueTask<int> HandleArtifactListAsync(AltaCommandContext context, string? projectRef, string? typeRef, string? labelRef, string? queryRef, bool all, bool scratch,
        ArtifactListFilters filters)
    {
        const string CommandPath = "alta artifact list";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var origin = NormalizeOptionalText(filters.Origin);
        var store = NormalizeOptionalText(filters.Store);
        if (scratch && (all || NormalizeOptionalText(projectRef) is not null || NormalizeOptionalText(queryRef) is not null || origin is not null || store is not null || NormalizeOptionalText(filters.Space) is not null))
        {
            return UsageError(context, "usage.scopeConflict", "--scratch lists what the calling session keeps apart: it takes no --project, --all, --query, --origin, --store or --space.", CommandPath);
        }

        if (origin is not (null or "project" or "outside")) return UsageError(context, "usage.invalidOrigin", "--origin is `project` or `outside`.", CommandPath);
        // The projects of the space: an artifact is of a space when its project, or the repository of its project, is.
        HashSet<string>? members = null;
        if (NormalizeOptionalText(filters.Space) is { } spaceRef)
        {
            if (context.Services.Get<SpaceCatalog>() is not { } spaces) return Unsupported(context, "space.unavailable", "This CodeAlta has no spaces to list the artifacts of.");
            var (space, spaceExit) = await ResolveSpaceAsync(context, spaces, spaceRef, CommandPath).ConfigureAwait(false);
            if (space is null) return spaceExit;
            members = new(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in await spaces.LoadMembersAsync(includeArchived: true, context.CancellationToken).ConfigureAwait(false))
            {
                if (entry.Space.Id == space.Id) members.UnionWith(entry.ProjectIds);
            }
        }

        // The store that keeps an artifact; null when none does, or when its folder cannot be read.
        string? KeptIn(string folder)
        {
            try
            {
                return artifacts.GetStoreBinding(folder)?.Store;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        bool Wanted(string? scope, string? repositoryId, string? projectId, string? keptIn)
            => (origin is null || (origin == "outside" ? scope is ArtifactCatalogScopes.Installed or ArtifactCatalogScopes.Global : scope == ArtifactCatalogScopes.Repository))
               && (store is null || string.Equals(keptIn, store, StringComparison.Ordinal))
               && (members is null || (repositoryId is not null && members.Contains(repositoryId)) || (projectId is not null && members.Contains(projectId)));

        if (all && NormalizeOptionalText(projectRef) is not null)
        {
            return UsageError(context, "usage.scopeConflict", "Use either --project or --all, not both.", CommandPath);
        }

        var caller = await ArtifactCallerAsync(context).ConfigureAwait(false);
        string? root = null;
        string? mainRoot = null;
        if (NormalizeOptionalText(projectRef) is { } reference)
        {
            if (context.Services.Get<ProjectCatalog>() is not { } catalog || await ResolveProjectAsync(catalog, reference, context, includeArchived: true).ConfigureAwait(false) is not { } project)
            {
                return NotFound(context, "project.notFound", $"Project '{reference}' was not found.");
            }

            mainRoot = project.ProjectPath;
            root = caller.InCheckout(mainRoot);
        }
        else if (!all)
        {
            mainRoot = caller.MainRoot;
            root = caller.CheckoutRoot;
        }

        // A store is one of those the listed project may use, its own included (`alta artifact stores`); over every
        // project, one that some project may use.
        if (store is not null)
        {
            bool Has(string? project) => artifacts.GetStores(project).Any(candidate => string.Equals(candidate.Id, store, StringComparison.Ordinal));
            var known = Has(mainRoot);
            if (!known && all && context.Services.Get<ProjectCatalog>() is { } projects)
            {
                known = (await projects.LoadAsync(context.CancellationToken).ConfigureAwait(false)).Any(project => Has(project.ProjectPath));
            }

            if (!known) return NotFound(context, "artifact.storeNotFound", $"There is no store of artifacts `{store}`: `alta artifact stores` lists them.");
        }

        var type = NormalizeOptionalText(typeRef);
        var label = NormalizeOptionalText(labelRef);
        var count = 0;
        var truncated = false;
        if (NormalizeOptionalText(queryRef) is { } words)
        {
            // The index knows the folders of the projects, not the checkout a session works in: its answer there would
            // name other folders, and artifacts the branch does not have.
            if (caller.InWorktree && !all)
            {
                return Unsupported(context, "artifact.searchUnavailable", "The search reads the folders of the projects, and this session works in a git worktree: list the artifacts of its checkout without --query, or search every project with --all.");
            }

            if (context.Services.Get<ArtifactCatalogIndex>() is not { } index
                || await index.QueryAsync(new ArtifactCatalogQuery { Text = words, Type = type, Label = label, Folder = mainRoot, Limit = MaximumArtifactSearchResults }, context.CancellationToken)
                    .ConfigureAwait(false) is not { } found)
            {
                return Unsupported(context, "artifact.searchUnavailable", "This CodeAlta keeps no index of the artifacts to search: list them without --query.");
            }

            truncated = found.Truncated;
            // The folders a search names are those of the projects.
            root = mainRoot;
            foreach (var item in found.Items)
            {
                if (item.LocalPath is not { } folder) continue;
                var keptIn = KeptIn(folder);
                if (!Wanted(item.Scope, item.ProjectId, item.SubProjectId, keptIn)) continue;
                var record = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "alta.artifact.item",
                    ["version"] = 1,
                    ["correlationId"] = context.CorrelationId,
                    ["id"] = item.ArtifactId,
                    ["key"] = item.Key,
                    ["title"] = item.Title,
                    ["description"] = item.Description,
                    ["typeId"] = item.Type,
                    ["state"] = StateName(item.State),
                    ["path"] = folder,
                    ["projectId"] = item.SubProjectId,
                    ["repositoryId"] = item.ProjectId,
                    ["scope"] = item.Scope,
                };
                if (item.Icon is { Length: > 0 }) record["icon"] = item.Icon;
                if (item.Color is { Length: > 0 }) record["color"] = item.Color;
                if (item.Banner is { Length: > 0 }) record["banner"] = item.Banner;
                if (item.UpdatedAt is { } itemUpdatedAt) record["updatedAt"] = itemUpdatedAt;
                else if (UpdatedAtOf(folder, null) is { } fileUpdatedAt) record["updatedAt"] = fileUpdatedAt;
                if (item.Labels.Count > 0) record["labels"] = item.Labels;
                if (keptIn is not null) record["store"] = keptIn;
                AltaJsonlWriter.WriteRecord(context.Stdout, record);
                count++;
            }
        }
        else
        {
            foreach (var target in (await ListArtifactTargetsAsync(context, caller).ConfigureAwait(false)).OrderBy(static target => target.Folder, StringComparer.OrdinalIgnoreCase))
            {
                // What a session keeps apart is listed with --scratch, and only then: a search never lists it either.
                if (scratch ? !target.Scratch : target.Scratch || target.Project is { Archived: true } || (root is not null && !IsInsideFolder(target.Folder, root))) continue;
                var read = ManifestOf(target.Folder);
                if (type is not null && !string.Equals(read.Manifest?.Type, type, StringComparison.Ordinal)) continue;
                if (label is not null && read.Manifest?.Labels?.Contains(label, StringComparer.Ordinal) != true) continue;
                var keptIn = scratch ? null : KeptIn(target.Folder);
                if (!scratch && !Wanted(target.ScopeName, target.Repository?.Id, target.Project?.Id, keptIn)) continue;
                var listed = ArtifactRecord(context, "alta.artifact.item", target, read);
                if (keptIn is not null) listed["store"] = keptIn;
                AltaJsonlWriter.WriteRecord(context.Stdout, listed);
                count++;
            }
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.summary",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["count"] = count,
            ["truncated"] = truncated,
            ["root"] = root,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleArtifactShowAsync(AltaCommandContext context, string? reference, bool detailed)
    {
        const string CommandPath = "alta artifact show";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var artifact = artifacts.Open(target.Folder, target.Scope);
            var record = ArtifactDetailRecord(context, "alta.artifact.detail", target, artifact);
            // Whether its code runs and what it asks for is given: `notNeeded` for a page, `project` for a folder of a
            // project, `trusted` or `untrusted` for a copy from outside, `refused` for code no trust can cover.
            var trust = artifacts.GetTrust(target.Folder, IsOfProject(target));
            record["trust"] = TrustName(trust.State);
            // Whether it carries code, which may add operations of its own. Showing an artifact builds none of it.
            record["hasCode"] = HasCode(trust.Subject, artifact.Manifest.Manifest) ? true : null;
            // What a model said of the content it has now, when the user asked one: it informs, and is no state of trust.
            if (artifacts.GetAnalysis(target.Folder) is { } analysis) record["analysis"] = AnalysisRecord(analysis);
            if (detailed)
            {
                // The manifest as its file holds it: one a newer CodeAlta wrote is shown too, and none is written again to be shown.
                if (artifact.Manifest.Manifest is not null)
                {
                    try
                    {
                        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(target.Folder, ArtifactManifest.FileName), context.CancellationToken).ConfigureAwait(false));
                        record["manifest"] = document.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        // It changed since it was read: the record has what was read.
                    }
                }

                if (artifact.Type is { } type)
                {
                    record["operations"] = OperationRecords(type.Contribution.Handler);
                    record["viewActions"] = ViewActionRecords(type.Contribution.ViewActions);
                }
                record["content"] = await artifacts.DescribeAsync(target.Folder, target.Scope, context.CancellationToken).ConfigureAwait(false);
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    // Where a new artifact goes: the repository, the checkout of it the caller works in, and the folder there.
    private sealed record ArtifactPlace(ProjectDescriptor Repository, string Root, string RelativePath, string Folder);

    private static async Task<(ArtifactPlace? Place, ArtifactCaller Caller, int ExitCode)> ResolveArtifactPlaceAsync(AltaCommandContext context, ArtifactCreateOptions options, string commandPath)
    {
        var caller = await ArtifactCallerAsync(context).ConfigureAwait(false);
        if (NormalizeOptionalText(options.Name) is not { } name)
        {
            return (null, caller, UsageError(context, "usage.missingName", "An artifact needs a name, the name of its folder.", commandPath));
        }

        if (!ArtifactName.IsValid(name))
        {
            return (null, caller, UsageError(context, "artifact.invalidName",
                $"'{name}' is not a name of artifact: 1 to {ArtifactName.MaximumLength} lower-case letters, digits and `-`. Use `{ArtifactName.FromTitle(name)}`, and give the title with --title.", commandPath));
        }

        if (await RefuseSettingsChangeAsync(context, "change the project map of a repository").ConfigureAwait(false) is { } settingsRefused)
        {
            return (null, caller, settingsRefused);
        }

        var (_, repository, exitCode) = await ResolveManifestRepositoryAsync(context, options.Project, commandPath).ConfigureAwait(false);
        if (repository is null) return (null, caller, exitCode);
        var root = NormalizePath(caller.InCheckout(repository.ProjectPath));
        var given = NormalizeOptionalText(options.Path) ?? $"artifacts/{name}";
        // A full path inside the repository is taken as its relative path.
        if (Path.IsPathFullyQualified(given)) given = Path.GetRelativePath(root, given);
        if (ProjectManifest.NormalizePath(given, out var problem) is not { } relative)
        {
            return (null, caller, UsageError(context, "artifact.invalidPath", problem ?? "The folder of an artifact is a folder of the repository.", commandPath));
        }

        // Not under `.alta`, `.git` or another folder whose name starts with a dot: those hold the settings of tools, and
        // what is written there is read as settings, as a skill or as code, by CodeAlta or by them.
        if (relative.Split('/').FirstOrDefault(static name => name.StartsWith('.')) is { } hidden)
        {
            return (null, caller, UsageError(context, "artifact.invalidPath", $"An artifact is not kept under `{hidden}`: a folder whose name starts with a dot holds the settings of a tool.", commandPath));
        }

        var folder = NormalizePath(Path.Combine(root, relative));
        // And not inside another artifact, whose files it would become.
        for (var above = Path.GetDirectoryName(folder); above is not null && IsInsideFolder(above, root); above = Path.GetDirectoryName(above))
        {
            if (File.Exists(Path.Combine(above, ArtifactManifest.FileName)))
            {
                return (null, caller, UsageError(context, "artifact.invalidPath", $"'{above}' is an artifact: another one is not kept inside it.", commandPath));
            }
        }

        if (RefuseArtifactChange(context, caller, folder, "create an artifact") is { } refused) return (null, caller, refused);
        return (new(repository, root, relative, folder), caller, AltaExitCodes.Success);
    }

    // Declares in the map of its repository the artifact a command put in a project, and answers with it. When the map
    // refuses it, the command is undone: nothing is left of an artifact it created, and one it moved is back where it was.
    private static async ValueTask<int> DeclareCreatedArtifactAsync(AltaCommandContext context, ArtifactPlace place, ArtifactCaller caller,
        ArtifactCreateOptions options, ArtifactSnapshot artifact, Func<ValueTask> undo, string recordType, string commandPath)
    {
        ProjectManifestChange? change = null;
        string? failure = null;
        try
        {
            change = ProjectManifestEditor.AddArtifact(place.Root, NormalizeOptionalText(options.Key), new ProjectManifestEdit(Path: place.RelativePath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failure = exception.Message;
        }

        if (change is not { Succeeded: true })
        {
            try
            {
                await undo().ConfigureAwait(false);
            }
            catch (Exception exception) when (IsArtifactFailure(exception))
            {
                failure = $"{failure ?? change?.Message} The folder '{place.Folder}' could not be put back as it was: {exception.Message}";
            }

            if (change?.Status == ProjectManifestChangeStatus.Unsupported) return Unsupported(context, "manifest.unsupported", failure ?? change.Message ?? "The map cannot be edited as it is written.");
            if (change is not null && failure is null) return UsageError(context, "manifest.invalid", change.Message ?? "The map refuses the artifact.", commandPath);
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "manifest.writeFailed", AltaExitCodes.Failure, failure ?? "The map could not be written.");
            return AltaExitCodes.Failure;
        }

        var key = change.Key;
        var target = new ArtifactTarget(place.Folder, key, place.Root, null, place.Repository, caller.InMain(place.Folder));
        var record = ArtifactDetailRecord(context, recordType, target, artifact);
        // In the checkout of the repository, the catalog lists it as a sub-project with this id.
        record["projectId"] = key is null || caller.InWorktree ? null : ProjectCatalog.DeriveSubProjectId(place.Repository.Id, key);
        record["manifestPath"] = ProjectManifest.PathOf(place.Root);
        record["next"] = "The folder and the map are files of the repository: tell the user to review them in Changes and commit them.";
        AltaJsonlWriter.WriteRecord(context.Stdout, record);
        NotifyArtifactsChanged(context);
        return AltaExitCodes.Success;
    }

    // The folder of an artifact the calling session keeps apart, by its name.
    private static async Task<(string? Folder, ArtifactCaller Caller, int ExitCode)> ResolveScratchPlaceAsync(AltaCommandContext context, ArtifactCreateOptions options, string commandPath)
    {
        var caller = await ArtifactCallerAsync(context).ConfigureAwait(false);
        if (options.Project is not null || options.Path is not null || options.Key is not null)
        {
            return (null, caller, UsageError(context, "usage.scopeConflict", "--scratch keeps the artifact apart, with the session: it takes no --project, --path or --key.", commandPath));
        }

        if (NormalizeOptionalText(options.Name) is not { } name || !ArtifactName.IsValid(name))
        {
            return (null, caller, UsageError(context, "artifact.invalidName",
                $"An artifact needs a name of 1 to {ArtifactName.MaximumLength} lower-case letters, digits and `-`{(NormalizeOptionalText(options.Name) is { } given ? $": use `{ArtifactName.FromTitle(given)}`, and give the title with --title" : string.Empty)}.", commandPath));
        }

        if (caller.ScratchRoot is not { } root)
        {
            return (null, caller, UsageError(context, "artifact.noSession", "--scratch keeps an artifact with the session that creates it: only a session uses it. Create it in a project instead.", commandPath));
        }

        var folder = NormalizePath(Path.Combine(root, name));
        return RefuseArtifactChange(context, caller, folder, "create an artifact") is { } refused ? (null, caller, refused) : (folder, caller, AltaExitCodes.Success);
    }

    private static async ValueTask<int> HandleArtifactCreateAsync(AltaCommandContext context, ArtifactCreateOptions options)
    {
        const string CommandPath = "alta artifact create";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(options.Type) is not { } type)
        {
            return UsageError(context, "usage.missingType", "An artifact has a type: `--type <id>`. List the types with `alta artifact types`.", CommandPath);
        }

        ArtifactPlace? place = null;
        ArtifactCaller caller;
        string? folder;
        int exitCode;
        if (options.Scratch)
        {
            (folder, caller, exitCode) = await ResolveScratchPlaceAsync(context, options, CommandPath).ConfigureAwait(false);
        }
        else
        {
            (place, caller, exitCode) = await ResolveArtifactPlaceAsync(context, options, CommandPath).ConfigureAwait(false);
            folder = place?.Folder;
        }

        if (folder is null) return exitCode;
        // The types of the plugins of a project are those of the project the artifact is made in, or made from.
        var scope = place is null ? caller.Project?.ProjectPath : caller.InMain(folder);
        if (!artifacts.GetTypes(scope).Any(candidate => candidate.Contribution.Id == type))
        {
            return NotFound(context, "artifact.typeNotFound", $"No type of artifact `{type}` is available in this project. List the types with `alta artifact types`.");
        }

        var (input, inputExit) = await ReadArtifactInputAsync(context, options.UseStdin, CommandPath).ConfigureAwait(false);
        if (inputExit != AltaExitCodes.Success) return inputExit;
        var (resolvedUses, usesExit) = await ResolveCreateUsesAsync(context, options.Uses, CommandPath).ConfigureAwait(false);
        if (usesExit != AltaExitCodes.Success) return usesExit;
        var existed = Directory.Exists(folder);
        ArtifactSnapshot artifact;
        try
        {
            artifact = await artifacts.CreateAsync(new ArtifactCreateRequest
            {
                Folder = folder,
                Type = type,
                Title = NormalizeOptionalText(options.Title) ?? options.Name!.Trim(),
                Description = NormalizeOptionalText(options.Description),
                Labels = options.Labels.Count > 0 ? options.Labels : null,
                Input = input,
                Inputs = resolvedUses.Count > 0 ? resolvedUses : null,
                ProjectPath = scope,
            }, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }

        if (place is null)
        {
            var record = ArtifactDetailRecord(context, "alta.artifact.created", new(folder, Path.GetFileName(folder), null, null, null, scope, Scratch: true), artifact);
            record["next"] = "It is kept apart, with this session, and goes when the session does: `alta artifact keep` moves it into a project.";
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            return AltaExitCodes.Success;
        }

        return await DeclareCreatedArtifactAsync(context, place, caller, options, artifact, () => RemoveCreatedArtifactAsync(artifacts, place.Folder, existed), "alta.artifact.created", CommandPath)
            .ConfigureAwait(false);
    }

    // Nothing is left of an artifact a command created; a folder that was there, empty, is there again.
    // It is not canceled with the command: a command that is canceled after it published still cleans up.
    private static async ValueTask RemoveCreatedArtifactAsync(ArtifactService artifacts, string folder, bool existed)
    {
        await artifacts.DeleteAsync(folder, CancellationToken.None).ConfigureAwait(false);
        if (existed) Directory.CreateDirectory(folder);
    }

    private static async ValueTask<int> HandleArtifactKeepAsync(AltaCommandContext context, string? reference, ArtifactCreateOptions options)
    {
        const string CommandPath = "alta artifact keep";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (source, sourceCaller, sourceExit) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (source is null) return sourceExit;
        if (!source.Scratch)
        {
            return UsageError(context, "artifact.notScratch", $"'{source.Folder}' is not an artifact a session keeps apart: it stays where it is. `alta artifact remix` copies it.", CommandPath);
        }

        if (RefuseArtifactChange(context, sourceCaller, source.Folder, "keep an artifact") is { } refused) return refused;
        options.Name ??= Path.GetFileName(source.Folder);
        var (place, caller, exitCode) = await ResolveArtifactPlaceAsync(context, options, CommandPath).ConfigureAwait(false);
        if (place is null) return exitCode;
        var existed = Directory.Exists(place.Folder);
        ArtifactSnapshot artifact;
        try
        {
            // In a project, the code of an artifact is trusted as the project is: what a session wrote apart does not
            // get that trust by a move. The service judges it on the files it moves.
            artifact = await artifacts.MoveAsync(source.Folder, place.Folder, caller.InMain(place.Folder), refuseWhatNeedsTrust: true, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }

        return await DeclareCreatedArtifactAsync(context, place, caller, options, artifact, async () =>
        {
            await artifacts.MoveAsync(place.Folder, source.Folder, projectPath: null, refuseWhatNeedsTrust: false, CancellationToken.None).ConfigureAwait(false);
            if (existed) Directory.CreateDirectory(place.Folder);
        }, "alta.artifact.kept", CommandPath).ConfigureAwait(false);
    }

    private static async ValueTask<int> HandleArtifactRemixAsync(AltaCommandContext context, string? reference, ArtifactCreateOptions options, bool withReview)
    {
        const string CommandPath = "alta artifact remix";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (source, _, sourceExit) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (source is null) return sourceExit;
        var (place, caller, exitCode) = await ResolveArtifactPlaceAsync(context, options, CommandPath).ConfigureAwait(false);
        if (place is null) return exitCode;
        var existed = Directory.Exists(place.Folder);
        ArtifactSnapshot artifact;
        try
        {
            // The code of an artifact, and what it asks for, is trusted as its project is: it stays in the repository
            // whose map declares it. A copy from anywhere else, or one reached through a link, carries none.
            var sameRepository = source.MapRoot is { } declaredIn && SameArtifactFolder(declaredIn, place.Root) && IsOfProject(source);
            artifact = await artifacts.RemixAsync(source.Folder, place.Folder, NormalizeOptionalText(options.Title), caller.InMain(place.Folder), refuseWhatNeedsTrust: !sameRepository, withReview,
                context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }

        return await DeclareCreatedArtifactAsync(context, place, caller, options, artifact, () => RemoveCreatedArtifactAsync(artifacts, place.Folder, existed), "alta.artifact.remixed", CommandPath)
            .ConfigureAwait(false);
    }

    private static async ValueTask<int> HandleArtifactPackAsync(AltaCommandContext context, string? reference, string? outputRef, bool includeReview)
    {
        const string CommandPath = "alta artifact pack";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (NormalizeOptionalText(outputRef) is not { } given)
        {
            return UsageError(context, "usage.missingOutput", $"The zip to write is required: `--out <name>{ArtifactArchive.FileSuffix}`.", CommandPath);
        }

        string output;
        try
        {
            output = ResolvePath(context, given);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return UsageError(context, "artifact.invalidPath", $"'{given}' is not the path of a file.", CommandPath);
        }

        // A session writes the zip where it writes its files.
        if (RefuseArtifactChange(context, caller, Path.GetDirectoryName(output) ?? output, "write the zip of an artifact") is { } refused) return refused;
        try
        {
            // No person answers a command: a secret that is found keeps the zip from being written.
            var packed = await artifacts.PackAsync(target.Folder, output, includeReview, consent: null, context.CancellationToken).ConfigureAwait(false);
            if (packed.Path is null) return SecretsDetected(context, target, packed.Findings, artifacts.GetKnownSecrets());

            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.packed",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["id"] = ManifestOf(target.Folder).Manifest?.Id,
                ["path"] = target.Folder,
                ["out"] = packed.Path,
                ["files"] = packed.Files,
                ["bytes"] = packed.Bytes,
                ["includeReview"] = includeReview,
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    // The answer of a command that found secrets in what was about to leave: where each is, and what kind, never the
    // secret itself. Nothing was written.
    private static int SecretsDetected(AltaCommandContext context, ArtifactTarget target, IReadOnlyList<ArtifactSecretFinding> findings, IReadOnlyCollection<string> knownSecrets)
    {
        // The folder of an artifact whose name holds a secret is given without that name, which its caller knows:
        // whatever was found, and also when the name itself did not leave (an artifact a store keeps already).
        var inAName = findings.Any(static finding => finding.Path == ArtifactSecretScanner.NamePath)
            || ArtifactSecretScanner.ScanName(Path.GetFileName(Path.TrimEndingDirectorySeparator(target.Folder)), knownSecrets).Count > 0;
        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.secrets",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["path"] = inAName ? Path.GetDirectoryName(target.Folder) : target.Folder,
            ["count"] = findings.Count,
            ["findings"] = findings.Take(100).Select(static finding => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["path"] = finding.Path,
                ["line"] = finding.Line,
                ["rule"] = finding.Rule,
                ["preview"] = finding.Preview,
            }).ToArray(),
        });
        return PermissionDenied(context, "artifact.secretsDetected",
            $"{findings.Count} secret(s) were found in the artifact: nothing was written. Remove them from its files. Only the user lets a secret leave.");
    }

    private static async ValueTask<int> HandleArtifactExportAsync(AltaCommandContext context, string? reference, string? formatRef, string? outputRef, bool includeReview, bool useStdin)
    {
        const string CommandPath = "alta artifact export";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (NormalizeOptionalText(formatRef) is not { } format)
        {
            return UsageError(context, "usage.missingFormat", "A format is required: `--format <id>`. `alta artifact types` lists the formats of each type (`exporters`).", CommandPath);
        }

        if (NormalizeOptionalText(outputRef) is not { } given)
        {
            return UsageError(context, "usage.missingOutput", "The file to write is required: `--out <file>`.", CommandPath);
        }

        string output;
        try
        {
            output = ResolvePath(context, given);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return UsageError(context, "artifact.invalidPath", $"'{given}' is not the path of a file.", CommandPath);
        }

        // A session writes the export where it writes its files.
        if (RefuseArtifactChange(context, caller, Path.GetDirectoryName(output) ?? output, "write the export of an artifact") is { } refused) return refused;
        var (exportOptions, optionsExit) = await ReadArtifactInputAsync(context, useStdin, CommandPath).ConfigureAwait(false);
        if (optionsExit != AltaExitCodes.Success) return optionsExit;
        try
        {
            // No person answers a command: a secret that is found keeps the file from being written.
            var exported = await artifacts.ExportAsync(target.Folder, format, output, includeReview, exportOptions, consent: null, target.Scope, context.CancellationToken).ConfigureAwait(false);
            if (exported.Path is null) return SecretsDetected(context, target, exported.Findings, artifacts.GetKnownSecrets());
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.exported",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["id"] = ManifestOf(target.Folder).Manifest?.Id,
                ["path"] = target.Folder,
                ["format"] = format,
                ["out"] = exported.Path,
                ["bytes"] = exported.Bytes,
                ["includeReview"] = includeReview,
                ["losses"] = ProblemRecords(exported.Losses),
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactUnpackAsync(AltaCommandContext context, string? zipRef, string? projectRef, string? nameRef, bool global)
    {
        const string CommandPath = "alta artifact unpack";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(zipRef) is not { } given)
        {
            return UsageError(context, "usage.missingZip", $"The zip of an artifact is required: `<name>{ArtifactArchive.FileSuffix}`.", CommandPath);
        }

        string zip;
        try
        {
            zip = ResolvePath(context, given);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return UsageError(context, "artifact.invalidPath", $"'{given}' is not the path of a file.", CommandPath);
        }

        if (!File.Exists(zip)) return NotFound(context, "artifact.zipNotFound", $"The file '{zip}' does not exist.");
        var name = NormalizeOptionalText(nameRef) ?? (ArtifactName.TryFromZipFileName(Path.GetFileName(zip), out var fromFile) ? fromFile : null);
        var (place, placeExit) = await ResolveArtifactInstallPlaceAsync(context, projectRef, name, global, CommandPath).ConfigureAwait(false);
        if (place is null) return placeExit;
        try
        {
            var artifact = await artifacts.InstallAsync(zip, place.Folder, context.CancellationToken).ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, await ArtifactInstalledRecordAsync(context, "alta.artifact.unpacked", artifacts, place, artifact).ConfigureAwait(false));
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    // Where a copy that comes from outside is installed: its folder, under the folder of such copies of a project
    // (`Repository`) or of the user.
    private sealed record ArtifactInstallPlace(string Folder, string Name, string Installed, ProjectDescriptor? Repository, bool Global);

    // The folder the copies from outside are installed in, for a project (`Repository`) or for the user.
    private sealed record ArtifactInstallRoot(string Installed, ProjectDescriptor? Repository, bool Global);

    // The folder a copy from outside is installed in, for who asks, under a name that is free there.
    private static async Task<(ArtifactInstallPlace? Place, int ExitCode)> ResolveArtifactInstallPlaceAsync(AltaCommandContext context, string? projectRef, string? name, bool global, string commandPath)
    {
        if (name is null || !ArtifactName.IsValid(name)) return ArtifactInstallPlaceOf(context, null, name, commandPath);
        var (root, exitCode) = await ResolveArtifactInstallRootAsync(context, projectRef, global, commandPath).ConfigureAwait(false);
        return root is null ? (null, exitCode) : ArtifactInstallPlaceOf(context, root, name, commandPath);
    }

    // The folder of a copy of a given name in the folder of such copies: a name that is one, and that is free.
    private static (ArtifactInstallPlace? Place, int ExitCode) ArtifactInstallPlaceOf(AltaCommandContext context, ArtifactInstallRoot? root, string? name, string commandPath)
    {
        if (name is null || !ArtifactName.IsValid(name) || root is null)
        {
            return (null, UsageError(context, "artifact.invalidName",
                $"An artifact is installed under a name of 1 to {ArtifactName.MaximumLength} lower-case letters, digits and `-`: give one with --name.", commandPath));
        }

        var folder = NormalizePath(Path.Combine(root.Installed, name));
        return Directory.Exists(folder) || File.Exists(folder)
            ? (null, UsageError(context, "artifact.nameTaken", $"An artifact is already installed as `{name}` there: give another name with --name.", commandPath))
            : (new(folder, name, root.Installed, root.Repository, root.Global), AltaExitCodes.Success);
    }

    // Where copies from outside are installed, for who asks: a session installs in the repository it works in, and only
    // the user installs outside the projects.
    private static async Task<(ArtifactInstallRoot? Root, int ExitCode)> ResolveArtifactInstallRootAsync(AltaCommandContext context, string? projectRef, bool global, string commandPath)
    {
        var caller = await ArtifactCallerAsync(context).ConfigureAwait(false);
        var session = NormalizeOptionalText(context.Caller.SourceSessionId) is not null;
        if (global)
        {
            if (NormalizeOptionalText(projectRef) is not null) return (null, UsageError(context, "usage.scopeConflict", "Use either --project or --global, not both.", commandPath));
            if (session) return (null, PermissionDenied(context, "artifact.userOnly", "Only the user installs an artifact outside the projects. Install it in the project of this session, or ask the user."));
            if (!context.TryGetRequired<CatalogOptions>(nameof(CatalogOptions), out var options)) return (null, AltaExitCodes.ServiceUnavailable);
            return (new(Path.Combine(options.GlobalRoot, "artifacts"), null, true), AltaExitCodes.Success);
        }

        var (_, repository, projectExit) = await ResolveManifestRepositoryAsync(context, projectRef, commandPath).ConfigureAwait(false);
        if (repository is null) return (null, projectExit);
        var home = NormalizePath(caller.InCheckout(repository.ProjectPath));
        // A session installs in the repository it works in, and nowhere else.
        if (session && !(caller.CheckoutRoot is { } own && SameArtifactFolder(own, home)))
        {
            return (null, PermissionDenied(context, "artifact.outsideProject", $"This session installs an artifact in the project it works in, not in '{repository.Slug}'. Ask the user."));
        }

        // And one that writes in the folder of its sub-project only writes nothing beside it.
        if (session && caller.Project is { IsSubProject: true, WriteScope: not ProjectWriteScope.Repository })
        {
            return (null, PermissionDenied(context, "artifact.outsideProject",
                $"This session writes in the folder of its sub-project '{caller.Project.Slug}' only: an artifact is installed for the whole repository. Ask the user."));
        }

        var installed = InstalledArtifactsRoot(home);
        // A link on the way leads where the path does not say: a session installs nothing through it.
        return session && LinkedFolderBelow(home, installed) is { } link
            ? (null, PermissionDenied(context, "artifact.linkedFolder", $"'{link}' is a link: this session installs nothing through it. Ask the user."))
            : (new(installed, repository, false), AltaExitCodes.Success);
    }

    // What a command answers once a copy from outside is installed. What is installed in a project is no file of its
    // repository: the folder of such copies is ignored by git once something is in it, so a zip that is refused leaves
    // nothing in the project.
    private static async Task<Dictionary<string, object?>> ArtifactInstalledRecordAsync(AltaCommandContext context, string type, ArtifactService artifacts, ArtifactInstallPlace place,
        ArtifactSnapshot artifact)
    {
        var ignore = Path.Combine(place.Installed, ".gitignore");
        if (!place.Global && !File.Exists(ignore)) await File.WriteAllTextAsync(ignore, "*\n", context.CancellationToken).ConfigureAwait(false);
        var record = ArtifactDetailRecord(context, type, new ArtifactTarget(place.Folder, place.Name, null, null, place.Repository, place.Folder, Installed: true), artifact);
        record["trust"] = TrustName(artifacts.GetTrust(place.Folder, ofProject: false).State);
        record["next"] = "It came from outside: its page is shown, and its code, if it has any, runs only once the user trusted it in the CodeAlta window.";
        return record;
    }

    private static async ValueTask<int> HandleArtifactOperationAsync(AltaCommandContext context, string? reference, string? operationName, string? expectedRevision, bool useStdin)
    {
        const string CommandPath = "alta artifact op";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (NormalizeOptionalText(operationName) is not { } name)
        {
            return UsageError(context, "usage.missingOperation", "An operation is required: `alta artifact show <ref>` lists those of the type of the artifact.", CommandPath);
        }

        try
        {
            var artifact = artifacts.Open(target.Folder, target.Scope);
            var ofProject = IsOfProject(target);
            // An operation of its type, or one the code the artifact carries adds. That code is built to know its
            // operations, which starts a program: only for an artifact whose code may run, and for a caller that may start one.
            var operation = artifact.Type?.Contribution.Handler.Operations.FirstOrDefault(candidate => candidate.Name == name);
            if (operation is null)
            {
                var trust = artifacts.GetTrust(target.Folder, ofProject);
                if (!HasCode(trust.Subject, artifact.Manifest.Manifest))
                {
                    return artifact.Type is { } type
                        ? NotFound(context, "artifact.operationNotFound",
                            $"The type `{type.Contribution.Id}` has no operation `{name}`. It has: {string.Join(", ", type.Contribution.Handler.Operations.Select(static candidate => $"`{candidate.Name}`"))}.")
                        : ArtifactFailure(context, new InvalidOperationException(
                            $"No running plugin brings the type `{artifact.Manifest.Manifest?.Type}` of this artifact: it has no operation here."), CommandPath);
                }

                if (trust.State is not (ArtifactTrustState.Project or ArtifactTrustState.Trusted))
                {
                    return PermissionDenied(context, "artifact.untrusted", trust.State == ArtifactTrustState.Refused
                        ? "The code of this artifact would build more than its own folder: it does not run, and `alta artifact check` says why."
                        : "This artifact carries code that nobody trusted: the operations it adds do not run. Only the user trusts an artifact, in the CodeAlta window.");
                }

                if (await CommandRefusalAsync(context, "build the code of an artifact").ConfigureAwait(false) is { } noBuild)
                {
                    return PermissionDenied(context, "artifact.buildRefused", noBuild);
                }
            }

            // Also one that says it only reads: what it does is code, which the service checks afterwards.
            if (RefuseArtifactChange(context, caller, target.Folder, operation is { ReadOnly: true } ? "run an operation of an artifact" : "change an artifact") is { } refused) return refused;
            var (input, inputExit) = await ReadArtifactInputAsync(context, useStdin, CommandPath).ConfigureAwait(false);
            if (inputExit != AltaExitCodes.Success) return inputExit;
            // The code of the artifact is built only by the call that was checked for it above: whatever the artifact
            // became since, an operation that was one of its type builds nothing.
            var outcome = await artifacts.RunOperationAsync(target.Folder, name, input, NormalizeOptionalText(expectedRevision), target.Scope, ofProject, allowCode: operation is null,
                context.CancellationToken).ConfigureAwait(false);
            var record = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.operation",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["id"] = artifact.Manifest.Manifest?.Id,
                ["operation"] = name,
                ["revision"] = outcome.Revision,
                ["changed"] = outcome.Changed,
                ["output"] = outcome.Output,
            };
            if (outcome.Diagnostics is { Count: > 0 } diagnostics)
            {
                const int MaxOperationDiagnostics = 20;
                var opErrors = diagnostics.Where(static p => p.IsError).ToArray();
                var opWarnings = diagnostics.Where(static p => !p.IsError).ToArray();
                if (opErrors.Length > 0)
                {
                    record["errors"] = ProblemRecords(opErrors.Take(MaxOperationDiagnostics).ToArray());
                    if (opErrors.Length > MaxOperationDiagnostics) record["errorCount"] = opErrors.Length;
                }

                if (opWarnings.Length > 0)
                {
                    record["warnings"] = ProblemRecords(opWarnings.Take(MaxOperationDiagnostics).ToArray());
                    if (opWarnings.Length > MaxOperationDiagnostics) record["warningCount"] = opWarnings.Length;
                }
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            if (operation is not { ReadOnly: true }) NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactUpdateAsync(AltaCommandContext context, string? reference, ArtifactUpdateOptions options)
    {
        const string CommandPath = "alta artifact update";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        if (options.NoLabels && options.Labels.Count > 0) return UsageError(context, "usage.labelConflict", "Use either --label or --no-labels, not both.", CommandPath);
        if (options.Title is not null && NormalizeOptionalText(options.Title) is null) return UsageError(context, "artifact.invalidInput", "An artifact has a title.", CommandPath);
        if (options.NoLibraries && options.Libraries.Count > 0) return UsageError(context, "usage.libraryConflict", "Use either --library or --no-libraries, not both.", CommandPath);
        IReadOnlyList<string>? labels = options.NoLabels ? [] : options.Labels.Count > 0 ? options.Labels : null;
        IReadOnlyList<string>? libraries = options.NoLibraries ? [] : options.Libraries.Count > 0 ? options.Libraries : null;
        if (options.Title is null && options.Description is null && options.Icon is null && options.Color is null && options.Banner is null && labels is null && libraries is null)
        {
            return UsageError(context, "usage.missingChange", "Nothing to change: use --title, --description, --icon, --color, --banner, --label, --no-labels, --library or --no-libraries.", CommandPath);
        }

        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (RefuseArtifactChange(context, caller, target.Folder, "change an artifact") is { } refused) return refused;
        try
        {
            // A value that is given empty removes what the card has.
            static string? Changed(string? given, string? current) => given is null ? current : NormalizeOptionalText(given);
            await artifacts.UpdateCardAsync(target.Folder, card => card with
            {
                Title = Changed(options.Title, card.Title),
                Description = Changed(options.Description, card.Description),
                Icon = Changed(options.Icon, card.Icon),
                Color = Changed(options.Color, card.Color),
                Banner = Changed(options.Banner, card.Banner),
            }, labels, libraries, NormalizeOptionalText(options.ExpectedRevision), context.CancellationToken).ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, ArtifactDetailRecord(context, "alta.artifact.updated", target, artifacts.Open(target.Folder, target.Scope)));
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactBannerAsync(
        AltaCommandContext context,
        string? reference,
        string? requestedTarget,
        int? width,
        int? height,
        string? expectedRevision)
    {
        const string CommandPath = "alta artifact banner";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (RefuseArtifactChange(context, caller, target.Folder, "update the card banner of an artifact") is { } refused) return refused;
        if (!ArtifactBannerRenderer.IsBrowserAvailable)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.chromiumAbsent", AltaExitCodes.ServiceUnavailable,
                "No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer to render the artifact banner. Opening the artifact in CodeAlta Desktop captures its banner automatically.",
                CommandPath);
            return AltaExitCodes.ServiceUnavailable;
        }

        try
        {
            await artifacts.EnsureGeneratedAsync(target.Folder, target.Repository?.ProjectPath, context.CancellationToken).ConfigureAwait(false);
            var snapshot = artifacts.Open(target.Folder, target.Repository?.ProjectPath);
            if (snapshot.Manifest is not { IsWritable: true, Manifest: { } manifest })
                return UsageError(context, "artifact.invalidManifest", "The artifact manifest cannot be read or updated.", CommandPath);

            var expected = NormalizeOptionalText(expectedRevision);
            if (expected is not null && !string.Equals(snapshot.Revision, expected, StringComparison.Ordinal))
            {
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.conflict", AltaExitCodes.Failure,
                    "The artifact changed since it was read: read it again before capturing its banner.", CommandPath);
                return AltaExitCodes.Failure;
            }

            var captured = await ArtifactBannerRenderer.CaptureAsync(
                target.Folder,
                manifest,
                ArtifactLibraries.ShippedFolder(),
                requestedTarget,
                width,
                height,
                context.CancellationToken).ConfigureAwait(false);

            await artifacts.UpdateCardAsync(target.Folder, card => card with { Banner = captured.BannerPath }, labels: null, libraries: null, expectedRevision: null, context.CancellationToken).ConfigureAwait(false);
            var updated = artifacts.Open(target.Folder, target.Repository?.ProjectPath);
            var record = ArtifactRecord(context, "alta.artifact.banner", target, updated.Manifest);
            record["banner"] = captured.BannerPath;
            record["target"] = captured.TargetPath;
            record["width"] = captured.Width;
            record["height"] = captured.Height;
            record["bytes"] = captured.Bytes;
            record["revision"] = updated.Revision;
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (CodeAlta.Browser.Tools.PagePrintException exception)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.bannerRenderFailed", AltaExitCodes.Failure, exception.Message, CommandPath);
            return AltaExitCodes.Failure;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactVendorAsync(AltaCommandContext context, string? reference)
    {
        const string CommandPath = "alta artifact vendor";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (RefuseArtifactChange(context, caller, target.Folder, "change an artifact") is { } refused) return refused;
        try
        {
            var vendored = await artifacts.VendorAsync(target.Folder, context.CancellationToken).ConfigureAwait(false);
            var record = ArtifactRecord(context, "alta.artifact.vendored", target, vendored.Artifact.Manifest);
            record["copied"] = vendored.Copied;
            record["carried"] = vendored.Carried;
            record["missing"] = vendored.Missing;
            record["libraryLock"] = (vendored.Artifact.Manifest.Manifest?.Capabilities?.LibraryLock ?? []).Select(static entry => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = entry.Name,
                ["version"] = entry.Version,
                ["sha256"] = entry.Sha256,
            }).ToArray();
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            if (vendored.Copied.Count > 0) NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactCheckAsync(AltaCommandContext context, string? reference)
    {
        const string CommandPath = "alta artifact check";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var check = await artifacts.CheckAsync(target.Folder, target.Scope, context.CancellationToken).ConfigureAwait(false);
            var record = ArtifactRecord(context, "alta.artifact.check", target, check.Manifest);
            record["valid"] = check.IsValid;
            record["errors"] = ProblemRecords(check.Errors);
            record["warnings"] = ProblemRecords(check.Warnings);
            record["files"] = check.Files;
            record["bytes"] = check.Bytes;
            if (check.Trust is { NeedsTrust: true } trust)
            {
                // What a person would be asked to trust: the code of the artifact, and what it asks for beyond its page.
                record["trust"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["state"] = TrustName(artifacts.GetTrust(target.Folder, IsOfProject(target)).State),
                    ["hash"] = trust.Hash,
                    ["canBeTrusted"] = trust.CanBeTrusted,
                    ["pluginFiles"] = trust.PluginFiles,
                    ["packages"] = trust.Packages,
                    ["network"] = trust.Network,
                    ["downloads"] = trust.Downloads,
                    ["sessions"] = trust.Sessions,
                };
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactAnalyzeAsync(AltaCommandContext context, string? reference, string? modelRef)
    {
        const string CommandPath = "alta artifact analyze";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        // The files go to a model provider, and what comes back is what a person reads before trusting: a session
        // chooses neither the provider nor the model that says an artifact is safe.
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not null)
            return PermissionDenied(context, "artifact.userOnly", "Only the user asks for the analysis of an artifact: its files go to the model provider the user names. Ask the user.");
        if (NormalizeOptionalText(modelRef) is null)
        {
            return UsageError(context, "artifact.modelRequired",
                "Name the model that reads the artifact with --model <provider>:<model>[@<reasoning>]: the text of its files is sent to that provider. `alta provider list` lists the providers.", CommandPath);
        }

        if (!AltaModelRef.TryParse(modelRef, out var selection, out var error)) return UsageError(context, "artifact.invalidModel", error ?? "The model is not valid.", CommandPath);
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var model = new ArtifactAnalysisModel(selection.ProviderKey, selection.ModelId, selection.ReasoningEffort?.ToString());
            var analysis = await artifacts.AnalyzeAsync(target.Folder, model, context.CancellationToken).ConfigureAwait(false);
            if (analysis is null)
            {
                AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.analysisUnreadable", AltaExitCodes.Failure,
                    "The model did not answer with an analysis: nothing was kept. Run it again, or name another model.", CommandPath);
                return AltaExitCodes.Failure;
            }

            var record = ArtifactRecord(context, "alta.artifact.analysis", target, ManifestOf(target.Folder));
            foreach (var (name, value) in AnalysisRecord(analysis)) record[name] = value;
            record["note"] = "An analysis informs the person who decides: it trusts nothing, and a model can be wrong.";
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            return AltaExitCodes.Success;
        }
        catch (NotSupportedException exception)
        {
            return Unsupported(context, "artifact.analysisUnsupported", exception.Message);
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(context, "artifact.providerNotFound", exception.Message);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // What a provider answers when it fails is of many kinds: none of them is an analysis.
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.analysisFailed", AltaExitCodes.Failure, exception.GetBaseException().Message, CommandPath);
            return AltaExitCodes.Failure;
        }
    }

    private static Dictionary<string, object?> AnalysisRecord(ArtifactAnalysisRecord analysis) => new(StringComparer.Ordinal)
    {
        ["confidence"] = analysis.Confidence,
        ["riskLevel"] = analysis.RiskLevel,
        ["summary"] = analysis.Summary,
        ["findings"] = analysis.Findings.Select(static finding => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["file"] = finding.File,
            ["line"] = finding.Line,
            ["concern"] = finding.Concern,
        }).ToArray(),
        ["digest"] = analysis.Digest,
        ["provider"] = analysis.Provider,
        ["model"] = analysis.Model,
        ["analyzedAt"] = analysis.AnalyzedAt,
        ["filesRead"] = analysis.FilesRead,
        ["filesLeftOut"] = analysis.FilesLeftOut,
        ["linesLeftOut"] = analysis.LinesLeftOut,
    };

    private static async ValueTask<int> HandleArtifactUpgradeAsync(AltaCommandContext context, string? reference, bool dryRun)
    {
        const string CommandPath = "alta artifact upgrade";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (!dryRun && RefuseArtifactChange(context, caller, target.Folder, "upgrade an artifact") is { } refused) return refused;
        try
        {
            var artifact = artifacts.Open(target.Folder, target.Scope);
            // Only an artifact this version reads is one it upgrades: the dry run says what the upgrade would do.
            var needed = artifact.Manifest.IsWritable && (artifact.Manifest.State == ArtifactManifestState.NeedsUpgrade
                || (artifact is { Type: { } type, Manifest.Manifest: { } manifest } && manifest.TypeVersion < type.Contribution.CurrentTypeVersion
                    && manifest.TypeVersion >= type.Contribution.MinTypeVersion));
            var upgraded = false;
            if (!dryRun) (artifact, upgraded) = await artifacts.UpgradeAsync(target.Folder, target.Scope, context.CancellationToken).ConfigureAwait(false);
            if (upgraded) NotifyArtifactsChanged(context);
            var record = ArtifactDetailRecord(context, "alta.artifact.upgrade", target, artifact);
            record["needed"] = needed;
            record["upgraded"] = upgraded;
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    private static Dictionary<string, object?> ThreadRecord(AltaCommandContext context, ArtifactTarget target, ArtifactReviewThread thread, string? change = null)
        => new(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.thread",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["path"] = target.Folder,
            ["id"] = thread.Id,
            ["status"] = thread.Status,
            ["change"] = change,
            ["revision"] = thread.Revision,
            ["anchor"] = thread.Anchor is { } anchor
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["kind"] = anchor.Kind,
                    ["page"] = anchor.Page,
                    ["selector"] = anchor.Selector,
                    ["text"] = anchor.TextSnippet,
                }
                : null,
            ["comments"] = thread.Comments.Select(static comment => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = comment.Id,
                ["author"] = comment.Author,
                ["authorKind"] = comment.AuthorKind,
                ["createdAt"] = comment.CreatedAt,
                ["body"] = comment.Body,
            }).ToArray(),
        };

    private static async ValueTask<int> HandleArtifactCommentListAsync(AltaCommandContext context, string? reference, string? statusRef)
    {
        const string CommandPath = "alta artifact comment list";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var status = NormalizeOptionalText(statusRef)?.ToLowerInvariant();
        if (status is not (null or ArtifactReviewStatuses.Open or ArtifactReviewStatuses.Addressed or ArtifactReviewStatuses.Resolved))
        {
            return UsageError(context, "usage.invalidStatus", "--status takes `open`, `addressed` or `resolved`.", CommandPath);
        }

        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var read = artifacts.ReadReview(target.Folder);
            // A review that does not read as one has problems to tell, and no thread to show.
            ArtifactReviewThread[] threads = read is { State: not ArtifactManifestState.Invalid, Comments.Threads: { } all } ? [.. all.Where(static thread => thread is not null)] : [];
            var listed = threads.Where(thread => status is null || thread.Status == status).ToArray();
            foreach (var thread in listed) AltaJsonlWriter.WriteRecord(context.Stdout, ThreadRecord(context, target, thread));
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.thread.summary",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["count"] = listed.Length,
                ["truncated"] = false,
                ["open"] = threads.Count(static thread => thread.Status == ArtifactReviewStatuses.Open),
                ["addressed"] = threads.Count(static thread => thread.Status == ArtifactReviewStatuses.Addressed),
                ["resolved"] = threads.Count(static thread => thread.Status == ArtifactReviewStatuses.Resolved),
                ["state"] = StateName(read.State),
                ["problems"] = read.Problems.Count > 0 ? ProblemRecords(read.Problems) : null,
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    // The text of a comment, from --body or from stdin.
    private static async Task<(string? Body, int ExitCode)> ReadArtifactTextAsync(AltaCommandContext context, ArtifactTextOptions options, string commandPath)
    {
        if (options.UseStdin && options.Body is not null)
        {
            return (null, UsageError(context, "usage.contentConflict", "Use either --body or --stdin, not both.", commandPath));
        }

        var body = options.UseStdin ? await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false) : options.Body;
        return NormalizeOptionalText(body) is { } text
            ? (text, AltaExitCodes.Success)
            : (null, UsageError(context, "usage.missingBody", "A comment has a text: --body or --stdin.", commandPath));
    }

    // Who writes a comment. A command of `alta` is run by an agent, unless the host says the user asked for it.
    private static (string Author, string Kind) ArtifactCommentAuthor(AltaCommandContext context)
        => context.Caller.OnBehalfOfUser
            ? ("user", ArtifactReviewAuthorKinds.User)
            : (NormalizeOptionalText(context.Caller.SourceAgentId) ?? "agent", ArtifactReviewAuthorKinds.Agent);

    private static async ValueTask<int> HandleArtifactCommentAddAsync(AltaCommandContext context, string? reference, string? page, string? selector, string? snippet,
        ArtifactTextOptions options)
    {
        const string CommandPath = "alta artifact comment add";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (RefuseArtifactChange(context, caller, target.Folder, "comment an artifact") is { } refused) return refused;
        var (body, bodyExit) = await ReadArtifactTextAsync(context, options, CommandPath).ConfigureAwait(false);
        if (body is null) return bodyExit;
        try
        {
            var anchor = new ArtifactReviewAnchor
            {
                Kind = NormalizeOptionalText(selector) is null ? ArtifactReviewAnchorKinds.Document : ArtifactReviewAnchorKinds.Element,
                Page = NormalizeOptionalText(page),
                Selector = NormalizeOptionalText(selector),
                TextSnippet = NormalizeOptionalText(snippet),
            };
            var (author, kind) = ArtifactCommentAuthor(context);
            // The thread names the content it was opened on: the artifact without its review, which every comment changes.
            var revision = ArtifactArchive.ContentHash(target.Folder, includeReview: false);
            var comments = await artifacts.ChangeReviewAsync(target.Folder, (current, now) => ArtifactReview.Open(current, anchor, revision, author, kind, body, now), context.CancellationToken)
                .ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, ThreadRecord(context, target, comments.Threads[^1], "opened"));
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
    }

    // Replies to a thread (with a text), or marks it addressed (without one).
    private static async ValueTask<int> HandleArtifactCommentChangeAsync(AltaCommandContext context, string? reference, string? threadRef, ArtifactTextOptions? text, string commandPath)
    {
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, commandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (NormalizeOptionalText(threadRef) is not { } threadText)
        {
            return UsageError(context, "usage.missingThread", "A thread is required: its id, as `alta artifact comment list <ref>` gives it, or the start of it.", commandPath);
        }

        if (RefuseArtifactChange(context, caller, target.Folder, "comment an artifact") is { } refused) return refused;
        string? body = null;
        if (text is not null)
        {
            (body, var bodyExit) = await ReadArtifactTextAsync(context, text, commandPath).ConfigureAwait(false);
            if (body is null) return bodyExit;
        }

        try
        {
            string? threadId = null;
            var (author, kind) = ArtifactCommentAuthor(context);
            var comments = await artifacts.ChangeReviewAsync(target.Folder, (current, now) =>
            {
                // The id of the thread, or the start of it when only one thread starts so.
                var found = current.Threads.Where(thread => thread.Id is { } id && id.StartsWith(threadText, StringComparison.OrdinalIgnoreCase)).ToArray();
                threadId = found.FirstOrDefault(thread => string.Equals(thread.Id, threadText, StringComparison.OrdinalIgnoreCase))?.Id ?? (found.Length == 1 ? found[0].Id : null);
                if (threadId is null)
                {
                    throw found.Length == 0
                        ? new KeyNotFoundException($"No thread of the review has the id '{threadText}'. List them with `alta artifact comment list`.")
                        : new ArgumentException($"Several threads have an id that starts with '{threadText}': {string.Join(", ", found.Select(static thread => thread.Id))}. Give more of the id.");
                }

                return body is null ? ArtifactReview.Address(current, threadId) : ArtifactReview.Reply(current, threadId, author, kind, body, now);
            }, context.CancellationToken).ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, ThreadRecord(context, target, comments.Threads.First(thread => thread.Id == threadId), body is null ? "addressed" : "replied"));
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, commandPath);
        }
    }

    private static async ValueTask<int> HandleArtifactDeleteAsync(AltaCommandContext context, string? reference, bool deleteFiles)
    {
        const string CommandPath = "alta artifact delete";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (target.MapRoot is null && !deleteFiles)
        {
            return UsageError(context, "artifact.notDeclared", $"No project map declares '{target.Folder}': there is nothing to take out of a map. `--delete-files` removes the folder.", CommandPath);
        }

        // A copy that came from outside is removed by the user: a session that works in it keeps its code and the note
        // of where it came from, and does not take them away with the rest either.
        if (target.Installed && NormalizeOptionalText(context.Caller.SourceSessionId) is not null)
        {
            return PermissionDenied(context, "artifact.installed", $"'{target.Folder}' is an artifact that came from outside, installed for the user: a session does not remove it. Ask the user.");
        }

        if (RefuseArtifactChange(context, caller, target.Folder, "remove an artifact") is { } refused) return refused;
        if (target is { Key: not null, MapRoot: not null } && await RefuseSettingsChangeAsync(context, "change the project map of a repository").ConfigureAwait(false) is { } settingsRefused)
        {
            return settingsRefused;
        }

        var catalog = context.Services.Get<ProjectCatalog>();
        if (deleteFiles)
        {
            // A folder that holds a project, or another artifact a map declares, is not removed whole as one artifact.
            if (catalog is not null && (await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(project => project.Kind == ProjectKind.Project && IsInsideFolder(caller.InCheckout(project.ProjectPath), target.Folder)) is { } held)
            {
                return PermissionDenied(context, "artifact.holdsProject", $"The folder '{target.Folder}' holds the project '{held.Slug}': it is not removed as an artifact.");
            }

            if ((await ListArtifactTargetsAsync(context, caller).ConfigureAwait(false))
                    .FirstOrDefault(other => !SameArtifactFolder(other.Folder, target.Folder) && IsInsideFolder(other.Folder, target.Folder)) is { } inside)
            {
                return PermissionDenied(context, "artifact.holdsArtifact", $"The folder '{target.Folder}' holds another artifact, '{inside.Folder}': remove that one first.");
            }
        }

        var id = ManifestOf(target.Folder).Manifest?.Id;
        var unregistered = false;
        try
        {
            if (target is { Key: { } key, MapRoot: { } mapRoot })
            {
                // The entry that goes is the one of this artifact: a map that changed since, where the key names something
                // else, is left as it is.
                var map = catalog is null ? null : await catalog.ReadManifestAsync(mapRoot, context.CancellationToken).ConfigureAwait(false);
                if (map?.Find(key) is not { Kind: ProjectKind.Artifact } entry || !SameArtifactFolder(ProjectManifest.ResolveFolder(mapRoot, entry.Path).FullPath, target.Folder))
                {
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.mapChanged", AltaExitCodes.Failure,
                        $"The map of '{mapRoot}' does not declare this artifact as `{key}` any more: nothing was removed. Read the map again (`alta project manifest show`).", CommandPath);
                    return AltaExitCodes.Failure;
                }

                var change = ProjectManifestEditor.RemoveProject(mapRoot, key);
                if (change.Status == ProjectManifestChangeStatus.Unsupported) return Unsupported(context, "manifest.unsupported", change.Message ?? "The map cannot be edited as it is written.");
                if (!change.Succeeded)
                {
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.mapChanged", AltaExitCodes.Failure, change.Message ?? "The map could not be changed: nothing was removed.", CommandPath);
                    return AltaExitCodes.Failure;
                }

                unregistered = change.Status == ProjectManifestChangeStatus.Updated;
            }

            if (deleteFiles) await artifacts.DeleteAsync(target.Folder, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            if (unregistered) NotifyArtifactsChanged(context);
            return ArtifactFailure(context, exception, CommandPath);
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.deleted",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["id"] = id,
            ["key"] = target.Key,
            ["path"] = target.Folder,
            ["unregistered"] = unregistered,
            ["filesDeleted"] = deleteFiles,
            ["next"] = unregistered ? "The map is a file of the repository: tell the user to review it in Changes and commit it." : null,
        });
        if (unregistered || deleteFiles) NotifyArtifactsChanged(context);
        return AltaExitCodes.Success;
    }

    private static Command CreateArtifactFontCommand(AltaCommandContext context)
    {
        var group = Group("font", "Browse open-source web fonts (Fontsource / Google Fonts) and install them offline into any artifact's `assets/fonts/`.");

        // alta artifact font search [query] [--category ...] [--limit N] [--curated]
        string? query = null;
        string? category = null;
        var limit = 30;
        var curatedOnly = false;
        var searchCmd = Leaf("search", "Search the open-source Fontsource font catalog (2,100+ families, no API key required).");
        searchCmd.Add("<query>?", "Optional search query matching font family, id, or category.", value => query = value);
        searchCmd.Add("category=", "Filter by category: `sans-serif`, `serif`, `display`, `monospace`, or `handwriting`.", value => category = value);
        searchCmd.Add("limit=", "Maximum number of fonts to return (1–200, default 30).", value => { if (int.TryParse(value, out var n)) limit = Math.Clamp(n, 1, 200); });
        searchCmd.Add("curated", "Return only the curated featured open-source picks.", value => curatedOnly = value is not null);
        searchCmd.Add(async (_, _) => await HandleArtifactFontSearchAsync(context, query, category, limit, curatedOnly).ConfigureAwait(false));
        AddHelpText(searchCmd,
            "Each hit returns `id` (pass to `alta artifact font install`), `family`, `category`, `weights`, `styles`, `variable`, `license`, and `stack`.",
            "Examples: `alta artifact font search fraunces`; `alta artifact font search --category serif --curated`; `alta artifact font search mono --limit 15`.");
        group.Add(searchCmd);

        // alta artifact font list <ref>
        string? listRef = null;
        var listCmd = Leaf("list", "List local fonts currently bundled in an artifact's `assets/catalog.json`.");
        listCmd.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => listRef = value);
        listCmd.Add(async (_, _) => await HandleArtifactFontListAsync(context, listRef).ConfigureAwait(false));
        AddHelpText(listCmd, "Example: `alta artifact font list brand-system`.");
        group.Add(listCmd);

        // alta artifact font install <ref> <font-id> [--weights 400,600,700] [--styles normal,italic] [--subsets latin]
        string? installRef = null;
        string? fontId = null;
        string? weightsCsv = null;
        string? stylesCsv = null;
        string? subsetsCsv = null;
        var installCmd = Leaf("install", "Download and bundle an open-source Fontsource font into an artifact's `assets/fonts/` and `assets/catalog.json` for offline rendering.");
        installCmd.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => installRef = value);
        installCmd.Add("<font-id>", "Fontsource font id from `alta artifact font search` (e.g. `inter`, `fraunces`, `jetbrains-mono`).", value => fontId = value);
        installCmd.Add("weights=", "Optional comma-separated weights (e.g. `400,600,700`). Defaults to smart weights from 400–700.", value => weightsCsv = value);
        installCmd.Add("styles=", "Optional comma-separated styles (`normal`, `italic`). Defaults to normal plus regular/bold italic when available.", value => stylesCsv = value);
        installCmd.Add("subsets=", "Optional comma-separated subsets (e.g. `latin,latin-ext`). Defaults to `latin` or the font's default subset.", value => subsetsCsv = value);
        installCmd.Add(async (_, _) => await HandleArtifactFontInstallAsync(context, installRef, fontId, weightsCsv, stylesCsv, subsetsCsv).ConfigureAwait(false));
        AddHelpText(installCmd,
            "Downloads WOFF2 files into the shared CodeAlta cache (`~/.alta/cache/fonts`), copies them into `assets/fonts/` with redistribution rights recorded in `assets/catalog.json`, and runs `sync` when the artifact type defines it.",
            "Returns `family`, `stack` (ready to pass to `set-token`, `set-typography-style`, `update-master`, or CSS), `files`, `license`, `rights`, and `revision`.",
            "Examples: `alta artifact font install brand-system fraunces`; `alta artifact font install q4-deck space-grotesk --weights 400,600,700`.");
        group.Add(installCmd);

        AddHelpText(group,
            "Every artifact runs offline without external CDN requests. Use `alta artifact font search` and `alta artifact font install` to bundle any open-source Fontsource / Google Font locally into `assets/fonts/`.",
            "Examples: `alta artifact font search serif`; `alta artifact font install my-deck fraunces`; `alta artifact font list my-deck`.");
        return group;
    }

    private static (ArtifactFontService Service, bool Owned) ResolveFontService(AltaCommandContext context)
    {
        if (context.Services.Get<ArtifactFontService>() is { } shared)
            return (shared, false);
        var globalRoot = context.Services.Get<CatalogOptions>()?.GlobalRoot
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".alta");
        return (new ArtifactFontService(ArtifactFontService.CacheRootOf(globalRoot)), true);
    }

    private static async ValueTask<int> HandleArtifactFontSearchAsync(AltaCommandContext context, string? query, string? category, int limit, bool curatedOnly)
    {
        const string CommandPath = "alta artifact font search";
        var (fonts, owned) = ResolveFontService(context);
        try
        {
            var result = await fonts.SearchCatalogAsync(query, category, limit, curatedOnly, context.CancellationToken).ConfigureAwait(false);
            foreach (var entry in result.Fonts)
            {
                AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["type"] = "alta.artifact.font",
                    ["id"] = entry.Id,
                    ["family"] = entry.Family,
                    ["category"] = entry.Category,
                    ["weights"] = entry.Weights,
                    ["styles"] = entry.Styles,
                    ["subsets"] = entry.Subsets,
                    ["variable"] = entry.Variable,
                    ["license"] = entry.License,
                    ["curated"] = entry.Curated,
                    ["stack"] = ArtifactFontCss.BuildFontStack(entry.Family, entry.Category),
                });
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.font.summary",
                ["returned"] = result.Fonts.Count,
                ["totalCount"] = result.TotalCount,
                ["source"] = result.Source,
                ["offline"] = result.Offline,
            });
            return AltaExitCodes.Success;
        }
        catch (Exception exception) when (IsArtifactFailure(exception) || exception is HttpRequestException)
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
        finally
        {
            if (owned) fonts.Dispose();
        }
    }

    private static async ValueTask<int> HandleArtifactFontListAsync(AltaCommandContext context, string? reference)
    {
        const string CommandPath = "alta artifact font list";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is null) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        var entries = ArtifactFontCss.ReadCatalogFonts(target.Folder);
        foreach (var entry in entries)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.font.local",
                ["family"] = entry.Family,
                ["path"] = entry.Path,
                ["weight"] = entry.Weight,
                ["style"] = entry.Style,
                ["rights"] = entry.Rights,
                ["license"] = entry.License,
                ["source"] = entry.Source,
            });
        }

        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleArtifactFontInstallAsync(
        AltaCommandContext context,
        string? reference,
        string? fontId,
        string? weightsCsv,
        string? stylesCsv,
        string? subsetsCsv)
    {
        const string CommandPath = "alta artifact font install";
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (RefuseArtifactChange(context, caller, target.Folder, "install a font into an artifact") is { } refused) return refused;
        if (!ArtifactFontService.IsValidFontId(fontId))
            return UsageError(context, "usage.invalidFontId", "A Fontsource font id is required (lowercase letters, digits, hyphens — e.g. `fraunces` or `inter`). Run `alta artifact font search` to find ids.", CommandPath);

        int[]? weights = null;
        if (!string.IsNullOrWhiteSpace(weightsCsv))
        {
            var parsed = new List<int>();
            foreach (var token in weightsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(token, out var w) || w is < 100 or > 1000)
                    return UsageError(context, "usage.invalidWeights", $"Invalid font weight `{token}`.", CommandPath);
                parsed.Add(w);
            }
            weights = parsed.ToArray();
        }

        var styles = string.IsNullOrWhiteSpace(stylesCsv) ? null : stylesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var subsets = string.IsNullOrWhiteSpace(subsetsCsv) ? null : subsetsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var (fonts, owned) = ResolveFontService(context);
        try
        {
            var installed = await fonts.InstallIntoArtifactAsync(
                artifacts,
                target.Folder,
                fontId!,
                weights,
                styles,
                subsets,
                target.Repository?.ProjectPath,
                context.CancellationToken).ConfigureAwait(false);

            var record = ArtifactRecord(context, "alta.artifact.font.installed", target, ArtifactService.ReadManifest(target.Folder));
            record["fontId"] = installed.FontId;
            record["family"] = installed.Family;
            record["category"] = installed.Category;
            record["stack"] = installed.Stack;
            record["license"] = installed.License;
            record["rights"] = installed.Rights;
            record["files"] = installed.Files;
            record["revision"] = installed.Revision;
            record["synced"] = installed.Synced;
            if (!string.IsNullOrWhiteSpace(installed.SyncWarning))
                record["syncWarning"] = installed.SyncWarning;
            AltaJsonlWriter.WriteRecord(context.Stdout, record);
            NotifyArtifactsChanged(context);
            return AltaExitCodes.Success;
        }
        catch (KeyNotFoundException ex)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "artifact.fontNotFound", AltaExitCodes.NotFound, ex.Message, CommandPath);
            return AltaExitCodes.NotFound;
        }
        catch (Exception exception) when (IsArtifactFailure(exception) || exception is HttpRequestException)
        {
            return ArtifactFailure(context, exception, CommandPath);
        }
        finally
        {
            if (owned) fonts.Dispose();
        }
    }

    private static Command CreateArtifactViewCommand(AltaCommandContext context)
    {
        var view = Group("view", "Inspect and control open artifact tabs in the CodeAlta Desktop window (list views, read live state, run built-in or type view actions, close tabs).");

        // alta artifact view list [--project <p> | --all]
        string? listProject = null;
        var listAll = false;
        var list = Leaf("list", "List open artifact tabs in the window: id, folder, type, window, active, presenting.");
        list.Add("project=", "Filter open views to artifacts inside this project (id, slug, or path).", value => listProject = value);
        list.Add("all", "List open views across all projects in the current space.", value => listAll = value is not null);
        list.Add(async (_, _) => await HandleArtifactViewListAsync(context, listProject, listAll).ConfigureAwait(false));
        AddHelpText(list, "Example: `alta artifact view list`.");
        view.Add(list);

        // alta artifact view show <ref>
        string? showRef = null;
        var show = Leaf("show", "Read the live UI state and available actions of an open artifact tab.");
        show.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => showRef = value);
        show.Add(async (_, _) => await HandleArtifactViewShowAsync(context, showRef).ConfigureAwait(false));
        AddHelpText(show, "Returns the tab's live state (panels, stage mode, selection, zoom, presentation status; never speaker notes) and all available built-in `view.*` and type-declared actions.");
        view.Add(show);

        // alta artifact view do <ref> <action> [--input <json> | --stdin] [--timeout <seconds>]
        string? doRef = null;
        string? doAction = null;
        string? doInput = null;
        var doStdin = false;
        string? doTimeout = null;
        var run = Leaf("do", "Run a built-in (`view.*`) or type-declared live view action on an open artifact tab (such as `present.start`, `present.next`, `slides.goto`, or `view.stage`).");
        run.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => doRef = value);
        run.Add("<action>", "Action name (for example `view.stage`, `slides.goto`, `present.start`, `present.next`).", value => doAction = value);
        run.Add("input=", "Optional JSON object payload for the action.", value => doInput = value);
        run.Add("stdin", "Read the JSON input payload from stdin (up to 64 KiB).", value => doStdin = value is not null);
        run.Add("timeout=", "Seconds to wait for the tab to answer (default 10, max 60).", value => doTimeout = value);
        run.Add(async (_, _) => await HandleArtifactViewDoAsync(context, doRef, doAction, doInput, doStdin, doTimeout).ConfigureAwait(false));
        AddHelpText(run,
            "Run `alta artifact view show <ref>` to discover the exact built-in and type-declared actions available on the tab.",
            """Examples: `alta artifact view do deck view.stage --input '{"mode":"focused"}'`; `alta artifact view do deck present.start`; `alta artifact view do deck present.next`.""");
        view.Add(run);

        // alta artifact view close <ref> [--timeout <seconds>]
        string? closeRef = null;
        string? closeTimeout = null;
        var close = Leaf("close", "Close an open artifact tab in the window.");
        close.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => closeRef = value);
        close.Add("timeout=", "Seconds to wait for the tab to close (default 10, max 60).", value => closeTimeout = value);
        close.Add(async (_, _) => await HandleArtifactViewCloseAsync(context, closeRef, closeTimeout).ConfigureAwait(false));
        AddHelpText(close, "Example: `alta artifact view close deck`.");
        view.Add(close);

        return view;
    }

    private static TimeSpan ParseViewTimeout(string? raw, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return IAltaArtifactLiveViews.DefaultTimeout;
        if (!double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            || double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0 || seconds > 60)
        {
            error = "--timeout must be a number of seconds between 0 and 60.";
            return IAltaArtifactLiveViews.DefaultTimeout;
        }
        return TimeSpan.FromSeconds(seconds);
    }

    private static object? ParseOptionalJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static int WriteLiveViewError(AltaCommandContext context, string code, string message, string commandPath)
    {
        var exitCode = code switch
        {
            "view.notOpen" or "view.actionNotFound" or "view.closed" => AltaExitCodes.NotFound,
            "view.timeout" => AltaExitCodes.TimeoutOrCancellation,
            "view.busy" or "view.outputTooLarge" => AltaExitCodes.Failure,
            "view.otherSpace" => AltaExitCodes.PolicyDenied,
            "view.invalidInput" => AltaExitCodes.Usage,
            _ => AltaExitCodes.ServiceUnavailable,
        };
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, exitCode, message, commandPath);
        return exitCode;
    }

    private static async ValueTask<int> HandleArtifactViewListAsync(AltaCommandContext context, string? projectRef, bool all)
    {
        const string CommandPath = "alta artifact view list";
        var liveViews = context.Services.Get<IAltaArtifactLiveViews>();
        if (liveViews is null) return WriteLiveViewError(context, "view.unavailable", "No interactive artifact views are available in this host.", CommandPath);

        string? filterRoot = null;
        if (!all)
        {
            if (!string.IsNullOrWhiteSpace(projectRef))
            {
                if (context.Services.Get<ProjectCatalog>() is not { } catalog
                    || await ResolveProjectAsync(catalog, projectRef, context, includeArchived: true).ConfigureAwait(false) is not { } project)
                {
                    AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "project.notFound", AltaExitCodes.NotFound, $"Project '{projectRef}' was not found.", CommandPath);
                    return AltaExitCodes.NotFound;
                }
                filterRoot = Path.GetFullPath(project.ProjectPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            }
            else
            {
                var caller = await ArtifactCallerAsync(context).ConfigureAwait(false);
                if (caller.Project is { } currentProject)
                {
                    var rootPath = caller.CheckoutRoot ?? currentProject.ProjectPath;
                    filterRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                }
            }
        }

        var views = await liveViews.ListAsync(context.Caller.SourceSessionId, context.CancellationToken).ConfigureAwait(false);
        var count = 0;
        foreach (var item in views)
        {
            if (filterRoot is not null)
            {
                var full = Path.GetFullPath(item.Folder);
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!full.StartsWith(filterRoot, cmp) && !string.Equals(full + Path.DirectorySeparatorChar, filterRoot, cmp))
                    continue;
            }
            count++;
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.view.item",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["id"] = item.Id,
                ["folder"] = item.Folder,
                ["title"] = item.Title,
                ["typeId"] = item.TypeId,
                ["window"] = item.WindowLabel,
                ["active"] = item.Active,
                ["presenting"] = item.Presenting,
                ["fromOutside"] = item.FromOutside,
            });
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.view.summary",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["count"] = count,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleArtifactViewShowAsync(AltaCommandContext context, string? reference)
    {
        const string CommandPath = "alta artifact view show";
        var liveViews = context.Services.Get<IAltaArtifactLiveViews>();
        if (liveViews is null) return WriteLiveViewError(context, "view.unavailable", "No interactive artifact views are available in this host.", CommandPath);
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;

        var live = await liveViews.GetStateAsync(target.Folder, context.Caller.SourceSessionId, context.CancellationToken).ConfigureAwait(false);
        if (live is null)
            return WriteLiveViewError(context, "view.notOpen", $"No open tab is currently showing '{target.Folder}'. Open it first with `alta artifact open {reference} --wait`.", CommandPath);

        var open = artifacts.Open(target.Folder, target.Scope);
        var availableActions = new List<ArtifactViewAction>(BuiltInArtifactViewActions.All);
        if (!live.FromOutside && open.Type is { } registeredType)
            availableActions.AddRange(registeredType.Contribution.ViewActions);

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.view.state",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["id"] = open.Manifest.Manifest?.Id,
            ["folder"] = live.Folder,
            ["typeId"] = live.TypeId ?? open.Manifest.Manifest?.Type,
            ["window"] = live.WindowLabel,
            ["active"] = live.Active,
            ["presenting"] = live.Presenting,
            ["fromOutside"] = live.FromOutside,
            ["state"] = ParseOptionalJson(live.StateJson),
            ["registeredActions"] = live.RegisteredActions,
            ["actions"] = ViewActionRecords(availableActions),
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleArtifactViewDoAsync(
        AltaCommandContext context,
        string? reference,
        string? actionName,
        string? inputInline,
        bool useStdin,
        string? timeoutRaw)
    {
        const string CommandPath = "alta artifact view do";
        var liveViews = context.Services.Get<IAltaArtifactLiveViews>();
        if (liveViews is null) return WriteLiveViewError(context, "view.unavailable", "No interactive artifact views are available in this host.", CommandPath);
        if (await ArtifactsOfCallerAsync(context).ConfigureAwait(false) is not { } artifacts) return AltaExitCodes.ServiceUnavailable;

        var normalizedAction = NormalizeOptionalText(actionName);
        if (normalizedAction is null || !ArtifactViewAction.IsValidName(normalizedAction))
            return UsageError(context, "usage.invalidAction", "An action name is required (lowercase segments separated by dots, such as `view.stage` or `present.next`).", CommandPath);

        if (!string.IsNullOrWhiteSpace(inputInline) && useStdin)
            return UsageError(context, "usage.inputConflict", "Pass either --input or --stdin, not both.", CommandPath);

        var timeout = ParseViewTimeout(timeoutRaw, out var timeoutError);
        if (timeoutError is not null) return UsageError(context, "usage.invalidTimeout", timeoutError, CommandPath);

        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;

        var open = artifacts.Open(target.Folder, target.Scope);
        var isBuiltIn = BuiltInArtifactViewActions.Find(normalizedAction) is not null;
        var declaredByType = open.Type?.Contribution.ViewActions.FirstOrDefault(a => string.Equals(a.Name, normalizedAction, StringComparison.Ordinal));
        if (!isBuiltIn && declaredByType is null)
        {
            return WriteLiveViewError(context, "view.actionNotFound",
                $"Action '{normalizedAction}' is not a built-in `view.*` action or declared by artifact type '{open.Manifest.Manifest?.Type ?? "unknown"}'. Run `alta artifact view show {reference}` to list available actions.",
                CommandPath);
        }

        string? inputJson = null;
        if (useStdin)
        {
            var raw = await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(raw)) inputJson = raw.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(inputInline))
        {
            inputJson = inputInline.Trim();
        }

        if (inputJson is not null)
        {
            if (Encoding.UTF8.GetByteCount(inputJson) > IAltaArtifactLiveViews.MaximumPayloadBytes)
                return WriteLiveViewError(context, "view.invalidInput", $"Action input exceeds the {IAltaArtifactLiveViews.MaximumPayloadBytes} byte limit.", CommandPath);
            try
            {
                using var parsed = JsonDocument.Parse(inputJson);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                    return WriteLiveViewError(context, "view.invalidInput", "Action input must be a JSON object.", CommandPath);
            }
            catch (JsonException ex)
            {
                return WriteLiveViewError(context, "view.invalidInput", $"Action input is not valid JSON: {ex.Message}", CommandPath);
            }
        }

        var result = await liveViews.InvokeAsync(target.Folder, normalizedAction, inputJson, timeout, context.Caller.SourceSessionId, context.CancellationToken).ConfigureAwait(false);
        if (!string.Equals(result.Status, "ok", StringComparison.Ordinal))
            return WriteLiveViewError(context, result.ErrorCode ?? "view.unavailable", result.ErrorMessage ?? "The artifact view could not complete the action.", CommandPath);

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.view.action",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["id"] = open.Manifest.Manifest?.Id,
            ["folder"] = target.Folder,
            ["action"] = normalizedAction,
            ["status"] = result.Status,
            ["output"] = ParseOptionalJson(result.OutputJson),
            ["state"] = ParseOptionalJson(result.StateJson),
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleArtifactViewCloseAsync(AltaCommandContext context, string? reference, string? timeoutRaw)
    {
        const string CommandPath = "alta artifact view close";
        var liveViews = context.Services.Get<IAltaArtifactLiveViews>();
        if (liveViews is null) return WriteLiveViewError(context, "view.unavailable", "No interactive artifact views are available in this host.", CommandPath);

        var timeout = ParseViewTimeout(timeoutRaw, out var timeoutError);
        if (timeoutError is not null) return UsageError(context, "usage.invalidTimeout", timeoutError, CommandPath);

        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;

        var result = await liveViews.CloseAsync(target.Folder, timeout, context.Caller.SourceSessionId, context.CancellationToken).ConfigureAwait(false);
        if (!string.Equals(result.Status, "ok", StringComparison.Ordinal))
            return WriteLiveViewError(context, result.ErrorCode ?? "view.unavailable", result.ErrorMessage ?? "The artifact tab could not be closed.", CommandPath);

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.view.closed",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["folder"] = target.Folder,
            ["closed"] = true,
        });
        return AltaExitCodes.Success;
    }

    private sealed class ArtifactCreateOptions
    {
        public string? Name { get; set; }
        public string? Type { get; set; }
        public string? Project { get; set; }
        public string? Path { get; set; }
        public string? Key { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public List<string> Labels { get; } = [];
        public List<string> Uses { get; } = [];
        public bool UseStdin { get; set; }
        public bool Scratch { get; set; }
    }

    private sealed class ArtifactUpdateOptions
    {
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Icon { get; set; }
        public string? Color { get; set; }
        public string? Banner { get; set; }
        public List<string> Labels { get; } = [];
        public bool NoLabels { get; set; }
        public List<string> Libraries { get; } = [];
        public bool NoLibraries { get; set; }
        public string? ExpectedRevision { get; set; }
    }

    private sealed class ArtifactTextOptions
    {
        public string? Body { get; set; }
        public bool UseStdin { get; set; }
    }
}
