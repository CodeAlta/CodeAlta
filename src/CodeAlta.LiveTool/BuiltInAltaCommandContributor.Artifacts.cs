using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using XenoAtom.CommandLine;
// The contracts of plugins have a `Command` of their own: only the two types of artifacts used here are named.
using ArtifactOperationException = CodeAlta.Plugins.Abstractions.ArtifactOperationException;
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
        // An operation of a type that only reads changes nothing; the others do.
        Mutating("artifact op", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact update", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact check", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact upgrade", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Read("artifact comment list", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact comment add", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact comment reply", requiresRuntime: false, supportsCatalogOnlyContext: true),
        Mutating("artifact comment address", requiresRuntime: false, supportsCatalogOnlyContext: true),
        new() { Path = "artifact delete", IsMutating = true, IsDisruptive = true, SupportsCatalogOnlyContext = true },
    ];

    private static Command CreateArtifactCommand(AltaCommandContext context)
    {
        var group = Group("artifact", "Use the artifacts of CodeAlta: a page, slides or a design kept as a folder of a project, that the user opens, reviews and shares.");
        group.Add(CreateArtifactTypesCommand(context));
        group.Add(CreateArtifactListCommand(context));
        group.Add(CreateArtifactShowCommand(context));
        group.Add(CreateArtifactCreateCommand(context));
        group.Add(CreateArtifactRemixCommand(context));
        group.Add(CreateArtifactKeepCommand(context));
        group.Add(CreateArtifactOperationCommand(context));
        group.Add(CreateArtifactUpdateCommand(context));
        group.Add(CreateArtifactCheckCommand(context));
        group.Add(CreateArtifactUpgradeCommand(context));
        group.Add(CreateArtifactCommentCommand(context));
        group.Add(CreateArtifactDeleteCommand(context));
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
        var command = Leaf("list", "List the artifacts the project maps declare: id, key, title, description, type, state and folder.");
        command.Add("project=", "List the artifacts under this project: id, slug or path.", value => project = value);
        command.Add("type=", "List only the artifacts of this type.", value => type = value);
        command.Add("label=", "List only the artifacts that have this label.", value => label = value);
        command.Add("query=", "List the artifacts whose title, description, type, labels or project have these words, the best matches first.", value => query = value);
        command.Add("all", "List the artifacts of every project.", value => all = value is not null);
        command.Add("scratch", "List the artifacts the calling session keeps apart.", value => scratch = value is not null);
        command.Add(async (_, _) => await HandleArtifactListAsync(context, project, type, label, query, all, scratch).ConfigureAwait(false));
        AddHelpText(command,
            "Without --project or --all, the artifacts are those of the repository of the calling session, else of the project of the current folder, else all of them.",
            "`state` is `current`, `needsUpgrade` (written by an older version: `alta artifact upgrade`), `newer` (written by a newer CodeAlta: read-only here) or `invalid`.",
            "--query searches the index CodeAlta keeps of the artifacts of the folders of the projects: a session that works in a git worktree lists the artifacts of its own checkout without it.",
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
            "Examples: `alta artifact show q4-metrics`; `alta artifact show artifacts/q4-metrics --detailed`.");
        return command;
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
        var command = Leaf("remix", "Copy an artifact as a new one that starts from what the other holds, without its review, and says where it comes from.");
        command.Add("<ref>", "The artifact to copy: id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("name=", "Name of the new artifact, the name of its folder: 1 to 64 lower-case letters, digits and `-`.", value => options.Name = value);
        AddArtifactPlaceOptions(command, options);
        command.Add("title=", "Its title; the title of the other by default.", value => options.Title = value);
        command.Add(async (_, _) => await HandleArtifactRemixAsync(context, reference, options).ConfigureAwait(false));
        AddHelpText(command, "Example: `alta artifact remix q4-metrics --name q1-metrics --title \"Q1 metrics\"`.");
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
            "Example: `alta artifact op q4-metrics write-file --stdin` with `{\"path\":\"index.html\",\"content\":\"<h1>Q4</h1>\"}` on stdin.");
        return command;
    }

    private static Command CreateArtifactUpdateCommand(AltaCommandContext context)
    {
        var options = new ArtifactUpdateOptions();
        string? reference = null;
        var command = Leaf("update", "Change the card of an artifact: its title, its description, its icon, its color, its banner, and its labels.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add("title=", "New title.", value => options.Title = value);
        command.Add("description=", "What it is, in a sentence; empty removes it.", value => options.Description = value);
        command.Add("icon=", "Name of its icon, as the CodeAlta window lists them, or a file of its `card/` folder; empty removes it.", value => options.Icon = value);
        command.Add("color=", "Its color, `#rgb` or `#rrggbb`; empty removes it.", value => options.Color = value);
        command.Add("banner=", "An image of its `card/` folder; empty removes it.", value => options.Banner = value);
        command.Add("label=", "A label, which replaces the ones it has. Repeat it for several.", value => { if (value is not null) options.Labels.Add(value); });
        command.Add("no-labels", "Remove its labels.", value => options.NoLabels = value is not null);
        command.Add("expected-revision=", "The revision read with `alta artifact show`: the change is refused when the artifact changed since.", value => options.ExpectedRevision = value);
        command.Add(async (_, _) => await HandleArtifactUpdateAsync(context, reference, options).ConfigureAwait(false));
        AddHelpText(command,
            "What is not given stays as it is.",
            "Examples: `alta artifact update q4-metrics --title \"Q4 metrics (final)\"`; `alta artifact update q4-metrics --label finance --label 2026`.");
        return command;
    }

    private static Command CreateArtifactCheckCommand(AltaCommandContext context)
    {
        string? reference = null;
        var command = Leaf("check", "Check an artifact as a whole without changing it: its manifest, its files, its review, what its type checks, and what a trust would cover.");
        command.Add("<ref>", "Artifact id, key, project id or slug, or folder path.", value => reference = value);
        command.Add(async (_, _) => await HandleArtifactCheckAsync(context, reference).ConfigureAwait(false));
        AddHelpText(command,
            "The command succeeds when the check ran: `valid` says whether the artifact is one, and `errors` what is wrong, each with a `code`, a `message` and the `path` of the file.",
            "Run it after editing the files of an artifact. Example: `alta artifact check q4-metrics`.");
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
    // `Scratch` says that a session keeps it apart: `Key` is then the name of its folder.
    private sealed record ArtifactTarget(string Folder, string? Key, string? MapRoot, ProjectDescriptor? Project, ProjectDescriptor? Repository, string? Scope, bool Scratch = false);

    // Tells the window, and the index a search reads, that an artifact or the map that declares it changed.
    private static void NotifyArtifactsChanged(AltaCommandContext context)
    {
        context.Services.Get<ArtifactCatalogIndex>()?.Invalidate();
        NotifySpacesChanged(context);
    }

    private static bool TryGetArtifacts(AltaCommandContext context, out ArtifactService artifacts)
        => context.TryGetRequired(nameof(ArtifactService), out artifacts);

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

    private static async Task<ArtifactCaller> ArtifactCallerAsync(AltaCommandContext context)
    {
        var scratch = await ScratchRootAsync(context).ConfigureAwait(false);
        if (await CallerProjectAsync(context).ConfigureAwait(false) is not { } project) return new(null, null, null, scratch);
        var main = project.RepositoryPath ?? project.ProjectPath;
        if (CallerWorktree(context, project) is not { } worktree) return new(project, main, main, scratch);
        // The session works in a worktree, in the folder its project has there: the root of that checkout is above it
        // by as much as the project is under its repository.
        var below = Path.GetRelativePath(main, project.ProjectPath);
        if (below == ".") return new(project, main, worktree, scratch);
        var suffix = Path.DirectorySeparatorChar + below;
        return worktree.EndsWith(suffix, ArtifactPathComparison)
            ? new(project, main, worktree[..^suffix.Length], scratch)
            : new(project, project.ProjectPath, worktree, scratch);
    }

    // The folder of the artifacts a session keeps apart: in the folder of its files, beside its journal, so that they
    // are no file of a project and go when the session does. Null for a caller that is no session, or has no journal.
    private static async Task<string?> ScratchRootAsync(AltaCommandContext context)
        => NormalizeOptionalText(context.Caller.SourceSessionId) is { } sessionId && context.Services.Get<SessionViewCatalog>() is { } sessions
            && await sessions.JournalStore.CreateSessionStore().GetAttachmentDirectoryAsync(sessionId, context.CancellationToken).ConfigureAwait(false) is { } folder
            ? Path.Combine(folder, ScratchFolderName)
            : null;

    private const string ScratchFolderName = "artifacts";

    // Whether a folder is one a session keeps apart, by where it is: `<session>.attachments/artifacts/<name>`.
    private static bool IsScratchFolder(string folder)
        => Path.GetDirectoryName(folder) is { } parent && Path.GetFileName(parent) == ScratchFolderName
            && Path.GetFileName(Path.GetDirectoryName(parent))?.EndsWith(".attachments", StringComparison.OrdinalIgnoreCase) == true;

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
        foreach (var project in projects.Where(static project => project.Kind == ProjectKind.Artifact))
        {
            var repository = projects.FirstOrDefault(candidate => candidate.Id == project.ParentId);
            var folder = project.ProjectPath;
            var mapRoot = repository?.ProjectPath;
            if (caller.InCheckout(folder) is var mine && !SameArtifactFolder(mine, folder) && Directory.Exists(mine))
            {
                folder = mine;
                mapRoot = mapRoot is null ? null : caller.InCheckout(mapRoot);
            }

            targets.Add(new(NormalizePath(folder), project.DeclaredKey, mapRoot, project, repository, project.ProjectPath));
        }

        if (caller is { InWorktree: true, CheckoutRoot: { } checkout, MainRoot: { } main })
        {
            var repository = projects.FirstOrDefault(candidate => SameArtifactFolder(candidate.ProjectPath, main));
            var map = await catalog.ReadManifestAsync(checkout, context.CancellationToken).ConfigureAwait(false);
            foreach (var entry in map.Projects.Where(static entry => entry.Kind == ProjectKind.Artifact))
            {
                var (folder, state) = ProjectManifest.ResolveFolder(checkout, entry.Path);
                if (state != ProjectManifestFolderState.Ok || targets.Any(target => SameArtifactFolder(target.Folder, folder))) continue;
                targets.Add(new(NormalizePath(folder), entry.Key, checkout, null, repository, caller.InMain(folder)));
            }
        }

        return targets;
    }

    // An artifact by the path of its folder, then by its project id, its slug or its key, then by the id of its manifest.
    private static async Task<(ArtifactTarget? Target, ArtifactCaller Caller, int ExitCode)> ResolveArtifactAsync(AltaCommandContext context, string? reference, string commandPath)
    {
        var caller = await ArtifactCallerAsync(context).ConfigureAwait(false);
        if (NormalizeOptionalText(reference) is not { } text)
        {
            return (null, caller, UsageError(context, "usage.missingArtifact", "An artifact is required: its id, its key, its project id or slug, or the path of its folder.", commandPath));
        }

        var targets = await ListArtifactTargetsAsync(context, caller).ConfigureAwait(false);
        string? path = null;
        try
        {
            path = ResolvePath(context, text);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Not a path: a name.
        }

        if (path is not null && File.Exists(Path.Combine(path, ArtifactManifest.FileName)))
        {
            if (targets.FirstOrDefault(target => SameArtifactFolder(target.Folder, path)) is { } declared) return (declared, caller, AltaExitCodes.Success);
            // A folder no map declares: its project is the deepest one of the catalog that holds it.
            var scope = caller.InMain(path);
            var holder = context.Services.Get<ProjectCatalog>() is { } catalog
                ? (await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false))
                    .Where(project => project.Kind == ProjectKind.Project && IsInsideFolder(scope, project.ProjectPath))
                    .MaxBy(static project => project.ProjectPath.Length)
                : null;
            return (new(path, null, null, null, holder, scope, IsScratchFolder(path)), caller, AltaExitCodes.Success);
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
        if (named.Length > 1 && named.Where(static target => !target.Scratch).ToArray() is { Length: 1 } ofProject) named = ofProject;
        return named.Length switch
        {
            1 => (named[0], caller, AltaExitCodes.Success),
            0 => (null, caller, NotFound(context, "artifact.notFound", $"No artifact has the id, the key or the folder '{text}'. List them with `alta artifact list --all`.")),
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
        // What it keeps apart is its own.
        if (caller.ScratchRoot is { } scratch && IsInsideFolder(folder, scratch) && !SameArtifactFolder(folder, scratch))
        {
            return LinkedFolderBelow(scratch, folder) is { } linked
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
                return LinkedFolderBelow(allowed, folder) is { } link
                    ? PermissionDenied(context, "artifact.linkedFolder", $"'{link}' is a link: this session cannot {what} through it. Ask the user.")
                    : null;
            }
        }

        return PermissionDenied(context, "artifact.outsideProject",
            $"This session works in {(caller.Project is { } own ? $"the project '{own.Slug}'" : "no project")}: it cannot {what} in '{folder}', outside the folders it writes. Ask the user, or work from a session of that project.");
    }

    // The first folder that is a link, from below a root down to a folder inside it; null when none is.
    private static string? LinkedFolderBelow(string root, string folder)
    {
        var current = Path.TrimEndingDirectorySeparator(NormalizePath(root));
        foreach (var name in Path.GetRelativePath(current, NormalizePath(folder)).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == ".") continue;
            current = Path.Combine(current, name);
            if (new DirectoryInfo(current) is { Exists: true } directory && (directory.LinkTarget is not null || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))) return current;
        }

        return null;
    }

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
        => exception is ArtifactConflictException or ArtifactOperationException or ArgumentException or KeyNotFoundException or InvalidOperationException
            or InvalidDataException or IOException or UnauthorizedAccessException;

    private static string StateName(ArtifactManifestState state) => state switch
    {
        ArtifactManifestState.Current => "current",
        ArtifactManifestState.NeedsUpgrade => "needsUpgrade",
        ArtifactManifestState.Newer => "newer",
        _ => "invalid",
    };

    private static object?[] ProblemRecords(IReadOnlyList<ArtifactProblem> problems)
        => [.. problems.Select(static problem => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = problem.Code,
            ["message"] = problem.Message,
            ["path"] = problem.Path,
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
            // Declared by a project map, kept apart by a session, or a folder nothing declares.
            ["scope"] = target.Scratch ? ArtifactCatalogScopes.Scratch : target.MapRoot is not null ? ArtifactCatalogScopes.Repository : null,
        };
        if (manifest?.Labels is { Count: > 0 } labels) record["labels"] = labels;
        return record;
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
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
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
                ["typeVersion"] = type.CurrentTypeVersion,
                ["minTypeVersion"] = type.MinTypeVersion,
                ["pluginId"] = registration.PluginId,
                ["projectPath"] = registration.ProjectPath,
                ["createInputSchema"] = SchemaValue(type.CreateInputSchema),
                ["operations"] = OperationRecords(type.Handler),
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

    private static async ValueTask<int> HandleArtifactListAsync(AltaCommandContext context, string? projectRef, string? typeRef, string? labelRef, string? queryRef, bool all, bool scratch)
    {
        const string CommandPath = "alta artifact list";
        if (!TryGetArtifacts(context, out _)) return AltaExitCodes.ServiceUnavailable;
        if (scratch && (all || NormalizeOptionalText(projectRef) is not null || NormalizeOptionalText(queryRef) is not null))
        {
            return UsageError(context, "usage.scopeConflict", "--scratch lists what the calling session keeps apart: it takes no --project, --all or --query.", CommandPath);
        }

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

        var type = NormalizeOptionalText(typeRef);
        var label = NormalizeOptionalText(labelRef);
        var count = 0;
        if (NormalizeOptionalText(queryRef) is { } words)
        {
            // The words are searched in the index of the application, which knows the folders of the projects.
            if (context.Services.Get<ArtifactCatalogIndex>() is not { } index
                || await index.QueryAsync(new ArtifactCatalogQuery { Text = words, Type = type, Label = label, Limit = 10_000 }, context.CancellationToken).ConfigureAwait(false) is not { } found)
            {
                return Unsupported(context, "artifact.searchUnavailable", "This CodeAlta keeps no index of the artifacts to search: list them without --query.");
            }

            foreach (var item in found)
            {
                if (item.LocalPath is not { } folder || (mainRoot is not null && !IsInsideFolder(folder, mainRoot))) continue;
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
                if (item.Labels.Count > 0) record["labels"] = item.Labels;
                AltaJsonlWriter.WriteRecord(context.Stdout, record);
                count++;
            }
        }
        else
        {
            foreach (var target in (await ListArtifactTargetsAsync(context, caller).ConfigureAwait(false)).OrderBy(static target => target.Folder, StringComparer.OrdinalIgnoreCase))
            {
                if (scratch ? !target.Scratch : target.Project is { Archived: true } || (root is not null && !IsInsideFolder(target.Folder, root))) continue;
                var read = ManifestOf(target.Folder);
                if (type is not null && !string.Equals(read.Manifest?.Type, type, StringComparison.Ordinal)) continue;
                if (label is not null && read.Manifest?.Labels?.Contains(label, StringComparer.Ordinal) != true) continue;
                AltaJsonlWriter.WriteRecord(context.Stdout, ArtifactRecord(context, "alta.artifact.item", target, read));
                count++;
            }
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "alta.artifact.summary",
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["count"] = count,
            ["truncated"] = false,
            ["root"] = root,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleArtifactShowAsync(AltaCommandContext context, string? reference, bool detailed)
    {
        const string CommandPath = "alta artifact show";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var artifact = artifacts.Open(target.Folder, target.Scope);
            var record = ArtifactDetailRecord(context, "alta.artifact.detail", target, artifact);
            if (detailed)
            {
                if (artifact.Manifest.Manifest is { } manifest)
                {
                    using var document = JsonDocument.Parse(ArtifactManifestFile.Write(manifest));
                    record["manifest"] = document.RootElement.Clone();
                }

                if (artifact.Type is { } type) record["operations"] = OperationRecords(type.Contribution.Handler);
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

        var folder = NormalizePath(Path.Combine(root, relative));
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

        return caller.ScratchRoot is { } root
            ? (NormalizePath(Path.Combine(root, name)), caller, AltaExitCodes.Success)
            : (null, caller, UsageError(context, "artifact.noSession", "--scratch keeps an artifact with the session that creates it: only a session uses it. Create it in a project instead.", commandPath));
    }

    private static async ValueTask<int> HandleArtifactCreateAsync(AltaCommandContext context, ArtifactCreateOptions options)
    {
        const string CommandPath = "alta artifact create";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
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

        return await DeclareCreatedArtifactAsync(context, place, caller, options, artifact, () => RemoveCreatedArtifactAsync(context, artifacts, place.Folder, existed), "alta.artifact.created", CommandPath)
            .ConfigureAwait(false);
    }

    // Nothing is left of an artifact a command created; a folder that was there, empty, is there again.
    private static async ValueTask RemoveCreatedArtifactAsync(AltaCommandContext context, ArtifactService artifacts, string folder, bool existed)
    {
        await artifacts.DeleteAsync(folder, context.CancellationToken).ConfigureAwait(false);
        if (existed) Directory.CreateDirectory(folder);
    }

    private static async ValueTask<int> HandleArtifactKeepAsync(AltaCommandContext context, string? reference, ArtifactCreateOptions options)
    {
        const string CommandPath = "alta artifact keep";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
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
            // get that trust by a move.
            if (ArtifactService.ReadManifest(source.Folder).Manifest is { } manifest && ArtifactTrust.Describe(source.Folder, manifest).NeedsTrust)
            {
                return PermissionDenied(context, "artifact.trustRequired",
                    "This artifact carries code, or asks for what needs the trust of a person: a command does not bring it into a project. Ask the user.");
            }

            artifact = await artifacts.MoveAsync(source.Folder, place.Folder, caller.InMain(place.Folder), context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }

        return await DeclareCreatedArtifactAsync(context, place, caller, options, artifact, async () =>
        {
            await artifacts.MoveAsync(place.Folder, source.Folder, projectPath: null, context.CancellationToken).ConfigureAwait(false);
            if (existed) Directory.CreateDirectory(place.Folder);
        }, "alta.artifact.kept", CommandPath).ConfigureAwait(false);
    }

    private static async ValueTask<int> HandleArtifactRemixAsync(AltaCommandContext context, string? reference, ArtifactCreateOptions options)
    {
        const string CommandPath = "alta artifact remix";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (source, _, sourceExit) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (source is null) return sourceExit;
        var (place, caller, exitCode) = await ResolveArtifactPlaceAsync(context, options, CommandPath).ConfigureAwait(false);
        if (place is null) return exitCode;
        var existed = Directory.Exists(place.Folder);
        ArtifactSnapshot artifact;
        try
        {
            // The code of an artifact, and what it asks for, is trusted as its project is: it does not come into another
            // project by a copy.
            if (!IsInsideFolder(source.Folder, place.Root) && ArtifactService.ReadManifest(source.Folder).Manifest is { } manifest && ArtifactTrust.Describe(source.Folder, manifest).NeedsTrust)
            {
                return PermissionDenied(context, "artifact.trustRequired",
                    "This artifact carries code, or asks for what needs the trust of a person, and it comes from outside this repository: it is not copied into it. Ask the user.");
            }

            artifact = await artifacts.RemixAsync(source.Folder, place.Folder, NormalizeOptionalText(options.Title), caller.InMain(place.Folder), context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsArtifactFailure(exception))
        {
            return ArtifactFailure(context, exception, CommandPath);
        }

        return await DeclareCreatedArtifactAsync(context, place, caller, options, artifact, () => RemoveCreatedArtifactAsync(context, artifacts, place.Folder, existed), "alta.artifact.remixed", CommandPath)
            .ConfigureAwait(false);
    }

    private static async ValueTask<int> HandleArtifactOperationAsync(AltaCommandContext context, string? reference, string? operationName, string? expectedRevision, bool useStdin)
    {
        const string CommandPath = "alta artifact op";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (NormalizeOptionalText(operationName) is not { } name)
        {
            return UsageError(context, "usage.missingOperation", "An operation is required: `alta artifact show <ref>` lists those of the type of the artifact.", CommandPath);
        }

        try
        {
            var artifact = artifacts.Open(target.Folder, target.Scope);
            if (artifact.Type is not { } type)
            {
                return ArtifactFailure(context, new InvalidOperationException(
                    $"No running plugin brings the type `{artifact.Manifest.Manifest?.Type}` of this artifact: it has no operation here."), CommandPath);
            }

            if (type.Contribution.Handler.Operations.FirstOrDefault(candidate => candidate.Name == name) is not { } operation)
            {
                return NotFound(context, "artifact.operationNotFound",
                    $"The type `{type.Contribution.Id}` has no operation `{name}`. It has: {string.Join(", ", type.Contribution.Handler.Operations.Select(static candidate => $"`{candidate.Name}`"))}.");
            }

            if (!operation.ReadOnly && RefuseArtifactChange(context, caller, target.Folder, "change an artifact") is { } refused) return refused;
            var (input, inputExit) = await ReadArtifactInputAsync(context, useStdin, CommandPath).ConfigureAwait(false);
            if (inputExit != AltaExitCodes.Success) return inputExit;
            var outcome = await artifacts.RunOperationAsync(target.Folder, name, input, NormalizeOptionalText(expectedRevision), target.Scope, context.CancellationToken).ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = "alta.artifact.operation",
                ["version"] = 1,
                ["correlationId"] = context.CorrelationId,
                ["id"] = artifact.Manifest.Manifest?.Id,
                ["operation"] = name,
                ["revision"] = outcome.Revision,
                ["changed"] = outcome.Changed,
                ["output"] = outcome.Output,
            });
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
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        if (options.NoLabels && options.Labels.Count > 0) return UsageError(context, "usage.labelConflict", "Use either --label or --no-labels, not both.", CommandPath);
        if (options.Title is not null && NormalizeOptionalText(options.Title) is null) return UsageError(context, "artifact.invalidInput", "An artifact has a title.", CommandPath);
        IReadOnlyList<string>? labels = options.NoLabels ? [] : options.Labels.Count > 0 ? options.Labels : null;
        if (options.Title is null && options.Description is null && options.Icon is null && options.Color is null && options.Banner is null && labels is null)
        {
            return UsageError(context, "usage.missingChange", "Nothing to change: use --title, --description, --icon, --color, --banner, --label or --no-labels.", CommandPath);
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
            }, labels, NormalizeOptionalText(options.ExpectedRevision), context.CancellationToken).ConfigureAwait(false);
            AltaJsonlWriter.WriteRecord(context.Stdout, ArtifactDetailRecord(context, "alta.artifact.updated", target, artifacts.Open(target.Folder, target.Scope)));
            NotifyArtifactsChanged(context);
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
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (target, _, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        try
        {
            var check = await artifacts.CheckAsync(target.Folder, target.Scope, context.CancellationToken).ConfigureAwait(false);
            var record = ArtifactRecord(context, "alta.artifact.check", target, check.Manifest);
            record["valid"] = check.IsValid;
            record["errors"] = ProblemRecords(check.Problems);
            record["files"] = check.Files;
            record["bytes"] = check.Bytes;
            if (check.Trust is { NeedsTrust: true } trust)
            {
                // What a person would be asked to trust: the code of the artifact, and what it asks for beyond its page.
                record["trust"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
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

    private static async ValueTask<int> HandleArtifactUpgradeAsync(AltaCommandContext context, string? reference, bool dryRun)
    {
        const string CommandPath = "alta artifact upgrade";
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (!dryRun && RefuseArtifactChange(context, caller, target.Folder, "upgrade an artifact") is { } refused) return refused;
        try
        {
            var artifact = artifacts.Open(target.Folder, target.Scope);
            var needed = artifact.Manifest.State == ArtifactManifestState.NeedsUpgrade
                || (artifact is { Type: { } type, Manifest.Manifest: { } manifest } && manifest.TypeVersion < type.Contribution.CurrentTypeVersion);
            var upgraded = false;
            if (!dryRun) (artifact, upgraded) = await artifacts.UpgradeAsync(target.Folder, target.Scope, context.CancellationToken).ConfigureAwait(false);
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
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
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
            var threads = read.Comments?.Threads ?? [];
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
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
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
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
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
                    throw new KeyNotFoundException(found.Length == 0
                        ? $"No thread of the review has the id '{threadText}'. List them with `alta artifact comment list`."
                        : $"Several threads have an id that starts with '{threadText}': {string.Join(", ", found.Select(static thread => thread.Id))}.");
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
        if (!TryGetArtifacts(context, out var artifacts)) return AltaExitCodes.ServiceUnavailable;
        var (target, caller, exitCode) = await ResolveArtifactAsync(context, reference, CommandPath).ConfigureAwait(false);
        if (target is null) return exitCode;
        if (target.MapRoot is null && !deleteFiles)
        {
            return UsageError(context, "artifact.notDeclared", $"No project map declares '{target.Folder}': there is nothing to take out of a map. `--delete-files` removes the folder.", CommandPath);
        }

        if (RefuseArtifactChange(context, caller, target.Folder, "remove an artifact") is { } refused) return refused;
        if (target is { Key: not null, MapRoot: not null } && await RefuseSettingsChangeAsync(context, "change the project map of a repository").ConfigureAwait(false) is { } settingsRefused)
        {
            return settingsRefused;
        }

        // A folder that holds a project is not an artifact to remove, whatever its manifest says.
        if (deleteFiles && context.Services.Get<ProjectCatalog>() is { } catalog
            && (await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false))
                .FirstOrDefault(project => project.Kind == ProjectKind.Project && IsInsideFolder(caller.InCheckout(project.ProjectPath), target.Folder)) is { } held)
        {
            return PermissionDenied(context, "artifact.holdsProject", $"The folder '{target.Folder}' holds the project '{held.Slug}': it is not removed as an artifact.");
        }

        var id = ManifestOf(target.Folder).Manifest?.Id;
        var unregistered = false;
        try
        {
            if (target is { Key: { } key, MapRoot: { } mapRoot })
            {
                var change = ProjectManifestEditor.RemoveProject(mapRoot, key);
                if (change.Status == ProjectManifestChangeStatus.Unsupported) return Unsupported(context, "manifest.unsupported", change.Message ?? "The map cannot be edited as it is written.");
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
        public string? ExpectedRevision { get; set; }
    }

    private sealed class ArtifactTextOptions
    {
        public string? Body { get; set; }
        public bool UseStdin { get; set; }
    }
}
