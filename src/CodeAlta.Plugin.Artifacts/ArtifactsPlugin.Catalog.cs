using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Artifacts;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ArtifactCatalogCall))]
[JsonSerializable(typeof(ArtifactCatalogAnswer))]
internal sealed partial class ArtifactCatalogJsonContext : JsonSerializerContext;

/// <content>
/// The catalog of artifacts: a canvas of CodeAlta Desktop that lists the artifacts of the projects, finds one by its
/// words, starts a new one from a card of its type, and opens one in a tab; and the stores an artifact can be kept
/// in, whose places the person connects there. Every action is a command of <c>alta artifact</c>, run for the person
/// who clicked: the catalog lists and creates as an agent does, and connects a store as only the user may.
/// </content>
public sealed partial class ArtifactsPlugin
{
    /// <summary>The identifier of the canvas: <c>alta canvas open builtin:artifacts/catalog</c>.</summary>
    internal const string CatalogCanvasId = "catalog";

    /// <summary>The identifier of the button of the rail.</summary>
    internal const string CatalogButtonId = "artifacts";

    /// <summary>
    /// The icon of the catalog, on its button and its tab: the one the window draws artifacts with (<c>artifact</c> in
    /// its <c>AppIcon.tsx</c>).
    /// </summary>
    internal const string CatalogIcon = "layout-template";

    /// <summary>The name of the command that opens the catalog; <c>/artifacts</c> in the palette.</summary>
    internal const string CatalogCommandName = "artifacts";

    /// <summary>The name of the module the application builds for the canvas.</summary>
    internal const string CatalogModuleName = "artifacts";

    /// <summary>
    /// The most bytes of what one command answers that the canvas is given: what is carried to the window is that text
    /// as a JSON string, which can be several times longer, and a frame holds 4 MiB. A longer answer is cut between two
    /// records, and the canvas says that there is more.
    /// </summary>
    internal const int MaximumCatalogAnswerBytes = 512 * 1024;

    /// <summary>
    /// How long a store is given to connect a place: a drive signs the person in and lets them choose in a web
    /// browser, which waits for them. The store has limits of its own for each of the two; this one ends a command
    /// that nothing else ends.
    /// </summary>
    internal static readonly TimeSpan StoreConnectPatience = TimeSpan.FromMinutes(15);

    // Only the window has canvases: the terminal and the command line list and create artifacts with the commands.
    // Known once the host attached the plugin: before that it brings no catalog.
    private bool _hasCatalog;

    /// <inheritdoc />
    public override ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        _hasCatalog = Context.Host.Frontend == PluginFrontends.Desktop;
        return base.InitializeAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override IEnumerable<PluginCanvasContribution> GetCanvases()
    {
        if (!_hasCatalog) yield break;
        yield return new PluginCanvasContribution
        {
            Id = CatalogCanvasId,
            Title = "Artifacts",
            Description = "The artifacts of your projects: find one, open it, or start a new one from its type.",
            Icon = CatalogIcon,
            Scope = PluginCanvasScope.Application,
            Open = OpenCatalogAsync,
            Describe = static (_, _) => new("The catalog of artifacts. The same list is `alta artifact list --all`, and the types are `alta artifact types`."),
        };
    }

    /// <inheritdoc />
    public override IEnumerable<PluginUiContribution> GetUiContributions()
    {
        if (!_hasCatalog) yield break;
        yield return PluginUi.Button(PluginButtonPlace.Rail, CatalogButtonId, CatalogIcon, "Artifacts") with { Canvas = CatalogCanvasId };
    }

    /// <inheritdoc />
    public override IEnumerable<PluginCommandContribution> GetCommands()
    {
        if (!_hasCatalog) yield break;
        yield return Command.Shell(CatalogCommandName, "Opens the catalog of artifacts: find one, open it, or start a new one.", async (_, cancellationToken) =>
        {
            var result = await Services.Canvases.OpenAsync(CatalogCanvasId, cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.Requested ? PluginCommandResult.Handled : PluginCommandResult.Message("The catalog of artifacts cannot be shown here.");
        }) with
        {
            Label = "Artifacts",
            SearchText = "artifacts catalog pages slides designs",
        };
    }

    internal ValueTask<PluginCanvasView> OpenCatalogAsync(PluginCanvasContext canvas, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        // The calls of the script are registered before the view that names the script is returned.
        canvas.Rpc.JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = ArtifactCatalogJsonContext.Default };
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.context", (_, _) => new(new ArtifactCatalogAnswer(0, string.Empty)
        {
            ProjectId = Services.Workspace.SelectedProjectId,
        }));
        // What this tab listed: an artifact is created in a project it listed as one that can hold one, and what it
        // opens is an artifact it listed or made. A call that names anything else is refused, whatever the command would take.
        var listed = new CatalogListed();
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.projects", async (_, token) => listed.Projects(await RunAsync(ProjectsArguments, token).ConfigureAwait(false)));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.types", (call, token) => RunAsync(TypesArguments(call), token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.spaces", (_, token) => RunAsync(SpacesArguments, token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.list", async (call, token) => listed.Artifacts(await RunAsync(ListArguments(call), token).ConfigureAwait(false)));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.create", async (call, token) =>
            listed.Artifacts(await RunAsync(listed.HoldsProject(call.ProjectId) ? CreateArguments(call) : [], token).ConfigureAwait(false)));
        // A copy somebody gave the person, installed from its zip in a project the tab listed. (A canvas has no way to
        // ask for a file: the person writes where the zip is.)
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.install", async (call, token) =>
            listed.Artifacts(await RunAsync(listed.HoldsProject(call.ProjectId) ? InstallArguments(call) : [], token).ConfigureAwait(false)));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.open", (call, token) => RunAsync(listed.HoldsArtifact(call.Folder) ? OpenArguments(call) : [], token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.rename", (call, token) => RunAsync(listed.HoldsArtifact(call.Folder) ? RenameArguments(call) : [], token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.delete", (call, token) => RunAsync(listed.HoldsArtifact(call.Folder) ? DeleteArguments(call) : [], token));
        // The stores: a place is connected to, or forgotten of, a store this tab listed, and the place forgotten is one it listed.
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.stores", async (_, token) => listed.Stores(await RunAsync(StoresArguments, token).ConfigureAwait(false)));
        // Connecting a drive waits for the person in a web browser, longer than a call may last: the answer is the one item of a stream.
        canvas.Rpc.Stream<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.store-connect", (call, token) => ConnectStoreAsync(listed, call, token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.store-disconnect", (call, token) =>
            RunAsync(listed.HoldsPlace(call.Store, call.Location) ? StoreDisconnectArguments(call) : [], token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.store-signout", (call, token) =>
            RunAsync(listed.HoldsStore(call.Store) == CatalogStoreKind.Drive ? StoreSignOutArguments(call) : [], token));
        return new(new PluginCanvasView
        {
            Fragment = "<div class=\"alta-muted\">Loading the artifacts…</div>",
            Script = PluginScript.App(CatalogModuleName),
            Title = "Artifacts",
        });
    }

    /// <summary>The arguments of <c>alta project list</c> for the canvas: one record per project, whatever its spaces, as the artifacts are listed.</summary>
    internal static IReadOnlyList<string> ProjectsArguments { get; } = ["project", "list", "--detailed", "--all"];

    /// <summary>The arguments of <c>alta space list</c> for the canvas: the spaces a list of artifacts is narrowed by.</summary>
    internal static IReadOnlyList<string> SpacesArguments { get; } = ["space", "list"];

    /// <summary>The arguments of <c>alta artifact types</c> for a call of the canvas; an empty list for a call that is not valid.</summary>
    internal static IReadOnlyList<string> TypesArguments(ArtifactCatalogCall call)
        => !Text(call.ProjectId, out var project) ? [] : project is null ? ["artifact", "types"] : ["artifact", "types", "--project", project];

    /// <summary>
    /// The arguments of <c>alta artifact list</c> for a call of the canvas: the artifacts of one project, or of all of
    /// them. An empty list for a call that is not valid: a value that cannot be given to the command never widens what is listed.
    /// </summary>
    internal static IReadOnlyList<string> ListArguments(ArtifactCatalogCall call)
    {
        if (!Text(call.ProjectId, out var project) || !Text(call.Type, out var type) || !Text(call.Label, out var label) || !Text(call.Query, out var query)
            || !Text(call.Origin, out var origin) || origin is not (null or "project" or "outside") || !Text(call.Store, out var store) || !Text(call.Space, out var space))
        {
            return [];
        }

        var arguments = new List<string> { "artifact", "list" };
        if (project is not null) arguments.AddRange(["--project", project]);
        else arguments.Add("--all");
        if (type is not null) arguments.AddRange(["--type", type]);
        if (label is not null) arguments.AddRange(["--label", label]);
        if (query is not null) arguments.AddRange(["--query", query]);
        // What narrows the list beside that: where an artifact came from, the store that keeps it, the space of its project.
        if (origin is not null) arguments.AddRange(["--origin", origin]);
        if (store is not null) arguments.AddRange(["--store", store]);
        if (space is not null) arguments.AddRange(["--space", space]);
        return arguments;
    }

    /// <summary>The arguments of <c>alta artifact create</c> for a call of the canvas; an empty list when the call names no artifact, type or project, or is not valid.</summary>
    internal static IReadOnlyList<string> CreateArguments(ArtifactCatalogCall call)
    {
        if (!Text(call.Name, out var name) || !Text(call.Type, out var type) || !Text(call.ProjectId, out var project) || !Text(call.Title, out var title) || !Text(call.Description, out var description)
            || !Text(call.Path, out var path)
            || name is null || type is null || project is null || !CodeAlta.Artifacts.ArtifactName.IsValid(name) || !CodeAlta.Artifacts.ArtifactManifest.IsTypeId(type)
            || (path is not null && !CodeAlta.Artifacts.ArtifactPath.IsSafe(path)))
        {
            return [];
        }

        var arguments = new List<string> { "artifact", "create", name, "--type", type, "--project", project };
        if (path is not null) arguments.AddRange(["--path", path]);
        if (title is not null) arguments.AddRange(["--title", title]);
        if (description is not null) arguments.AddRange(["--description", description]);
        return arguments;
    }

    /// <summary>The arguments of <c>alta artifact update</c> to rename an artifact (and optionally update its description).</summary>
    internal static IReadOnlyList<string> RenameArguments(ArtifactCatalogCall call)
    {
        if (!Text(call.Folder, out var folder) || folder is null || !Path.IsPathFullyQualified(folder)
            || !Text(call.Title, out var title) || title is null || title.Length > CodeAlta.Artifacts.ArtifactCard.MaximumTitleLength
            || (call.Description is not null && !Text(call.Description, out _)))
        {
            return [];
        }

        var arguments = new List<string> { "artifact", "update", folder, "--title", title };
        if (call.Description is not null) arguments.AddRange(["--description", call.Description.Trim()]);
        return arguments;
    }

    /// <summary>The arguments of <c>alta artifact delete</c> to remove an artifact from its project map, and optionally delete its folder.</summary>
    internal static IReadOnlyList<string> DeleteArguments(ArtifactCatalogCall call)
    {
        if (!Text(call.Folder, out var folder) || folder is null || !Path.IsPathFullyQualified(folder)) return [];
        return call.DeleteFiles == true ? ["artifact", "delete", folder, "--delete-files"] : ["artifact", "delete", folder];
    }

    /// <summary>
    /// The arguments of <c>alta artifact unpack</c> for a call of the canvas: the zip of an artifact, named by its full
    /// path, installed in a project as a copy that came from outside. An empty list when the call names no such zip or
    /// no project, or is not valid.
    /// </summary>
    internal static IReadOnlyList<string> InstallArguments(ArtifactCatalogCall call)
    {
        if (!Text(call.Zip, out var zip) || !Text(call.ProjectId, out var project) || zip is null || project is null || !Path.IsPathFullyQualified(zip)
            || !CodeAlta.Artifacts.ArtifactName.TryFromZipFileName(Path.GetFileName(zip), out _))
        {
            return [];
        }

        return ["artifact", "unpack", zip, "--project", project];
    }

    /// <summary>The arguments of <c>alta artifact open</c> for a call of the canvas; an empty list when the call names no folder, or is not valid.</summary>
    internal static IReadOnlyList<string> OpenArguments(ArtifactCatalogCall call)
        => Text(call.Folder, out var folder) && folder is not null && Path.IsPathFullyQualified(folder) ? ["artifact", "open", folder] : [];

    /// <summary>The arguments of <c>alta artifact stores</c> for the canvas.</summary>
    internal static IReadOnlyList<string> StoresArguments { get; } = ["artifact", "stores"];

    /// <summary>
    /// The arguments of <c>alta artifact store connect</c> for a call of the canvas: a folder for a store of this
    /// computer, named by its full path, and no place for a drive, which lets the person choose in its own way. An empty
    /// list for a store the tab did not list, or a call that is not valid.
    /// </summary>
    internal static IReadOnlyList<string> StoreConnectArguments(ArtifactCatalogCall call, CatalogStoreKind kind)
    {
        if (kind == CatalogStoreKind.None || !Text(call.Store, out var store) || store is null) return [];
        if (kind == CatalogStoreKind.Drive) return string.IsNullOrWhiteSpace(call.Location) ? ["artifact", "store", "connect", store] : [];
        return Place(call.Location) is { } folder && Path.IsPathFullyQualified(folder) ? ["artifact", "store", "connect", store, "--location=" + folder] : [];
    }

    /// <summary>The arguments of <c>alta artifact store disconnect</c> for a call of the canvas; an empty list when the call names no store or no place, or is not valid.</summary>
    internal static IReadOnlyList<string> StoreDisconnectArguments(ArtifactCatalogCall call)
        => Text(call.Store, out var store) && store is not null && Place(call.Location) is { } place ? ["artifact", "store", "disconnect", store, "--location=" + place] : [];

    /// <summary>The arguments of <c>alta artifact store signout</c> for a call of the canvas; an empty list when the call names no store, or is not valid.</summary>
    internal static IReadOnlyList<string> StoreSignOutArguments(ArtifactCatalogCall call)
        => Text(call.Store, out var store) && store is not null ? ["artifact", "store", "signout", store] : [];

    // The place of a store as the value of `--location=`, which no place is read as an option through, whatever its
    // first character (the id a drive gives a folder may start with a hyphen): as it was given, for a store compares
    // its ids by their characters. Null for none, and for one a command is not given.
    private static string? Place(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumPlaceLength && !value.Any(char.IsControl) ? value : null;

    private const int MaximumPlaceLength = 4096;

    private async IAsyncEnumerable<ArtifactCatalogAnswer> ConnectStoreAsync(CatalogListed listed, ArtifactCatalogCall call, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A stream carries no error of a call to the page: a call that names nothing is answered as a command that failed.
        var arguments = StoreConnectArguments(call, listed.HoldsStore(call.Store));
        yield return arguments.Count == 0
            ? new ArtifactCatalogAnswer(InvalidCallExitCode, string.Empty) { Error = InvalidCall }
            : await RunAsync(arguments, cancellationToken, StoreConnectPatience).ConfigureAwait(false);
    }

    private const string InvalidCall = "The call names nothing the command can act on.";

    // The exit code of a command that was given a wrong argument.
    private const int InvalidCallExitCode = 2;

    // A value of a call as an argument of a command: null when the call gives none, the value without the spaces around
    // it otherwise. False for a value a command is not given: more than a line, too long, or one a command would read
    // as an option.
    private static bool Text(string? value, out string? text)
    {
        text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || (text.Length <= 1024 && !text.StartsWith('-') && !text.Any(char.IsControl));
    }

    /// <summary>What a store is to a tab of the catalog that listed it.</summary>
    internal enum CatalogStoreKind
    {
        /// <summary>The tab did not list the store.</summary>
        None,

        /// <summary>A store of this computer: its places are folders the person names.</summary>
        Local,

        /// <summary>A store a plugin brings, such as a drive: the person signs in and chooses in the store's own way.</summary>
        Drive,
    }

    /// <summary>What a tab of the catalog listed: the projects an artifact can be created in, the folders of the artifacts, and the stores with their places.</summary>
    internal sealed class CatalogListed
    {
        private readonly HashSet<string> _projects = new(StringComparer.Ordinal);
        private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (CatalogStoreKind Kind, HashSet<string> Places)> _stores = new(StringComparer.Ordinal);

        /// <summary>Tells what a store is to this tab: <see cref="CatalogStoreKind.None"/> for one it did not list.</summary>
        public CatalogStoreKind HoldsStore(string? storeId)
        {
            lock (_stores) return storeId is not null && _stores.TryGetValue(storeId.Trim(), out var store) ? store.Kind : CatalogStoreKind.None;
        }

        /// <summary>Tells whether a place was listed as one the person connected to a store, which can be forgotten.</summary>
        public bool HoldsPlace(string? storeId, string? place)
        {
            lock (_stores) return storeId is not null && place is not null && _stores.TryGetValue(storeId.Trim(), out var store) && store.Places.Contains(place);
        }

        /// <summary>Keeps the stores of an answer of <c>alta artifact stores</c> and the places the person connected to each, in place of those before.</summary>
        public ArtifactCatalogAnswer Stores(ArtifactCatalogAnswer answer)
        {
            var found = new Dictionary<string, (CatalogStoreKind, HashSet<string>)>(StringComparer.Ordinal);
            foreach (var record in Records(answer))
            {
                if (Value(record, "type") != "alta.artifact.store" || Value(record, "id") is not { } id) continue;
                var places = new HashSet<string>(StringComparer.Ordinal);
                if (record.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array)
                {
                    foreach (var location in locations.EnumerateArray())
                    {
                        if (location.ValueKind == JsonValueKind.Object && Value(location, "id") is { } place
                            && !(location.TryGetProperty("permanent", out var permanent) && permanent.ValueKind == JsonValueKind.True))
                        {
                            places.Add(place);
                        }
                    }
                }

                found[id] = (Value(record, "plugin") is null ? CatalogStoreKind.Local : CatalogStoreKind.Drive, places);
            }

            lock (_stores)
            {
                _stores.Clear();
                foreach (var (id, store) in found) _stores[id] = store;
            }

            return answer;
        }

        /// <summary>Tells whether a project was listed as one that can hold a new artifact: one of its own, not archived.</summary>
        public bool HoldsProject(string? projectId)
        {
            lock (_projects) return projectId is not null && _projects.Contains(projectId.Trim());
        }

        /// <summary>Tells whether a folder is the one of an artifact that was listed or made.</summary>
        public bool HoldsArtifact(string? folder)
        {
            lock (_folders) return folder is not null && _folders.Contains(folder.Trim());
        }

        /// <summary>Keeps the projects of an answer of <c>alta project list --detailed</c>, in place of those before.</summary>
        public ArtifactCatalogAnswer Projects(ArtifactCatalogAnswer answer)
        {
            var found = new List<string>();
            foreach (var record in Records(answer))
            {
                if (Value(record, "type") == "alta.project.item" && Value(record, "projectId") is { } id && Value(record, "parentId") is null
                    && !(record.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True))
                {
                    found.Add(id);
                }
            }

            lock (_projects)
            {
                _projects.Clear();
                _projects.UnionWith(found);
            }

            return answer;
        }

        /// <summary>Keeps the folders of the artifacts an answer of <c>alta artifact list</c>, <c>create</c> or <c>unpack</c> names, beside those before.</summary>
        public ArtifactCatalogAnswer Artifacts(ArtifactCatalogAnswer answer)
        {
            foreach (var record in Records(answer))
            {
                if (Value(record, "type") is "alta.artifact.item" or "alta.artifact.created" or "alta.artifact.unpacked" && Value(record, "path") is { } path)
                {
                    lock (_folders)
                    {
                        // What a tab remembers is bounded: a list that long is listed again before one of it is opened.
                        if (_folders.Count >= MaximumRememberedFolders) _folders.Clear();
                        _folders.Add(path);
                    }
                }
            }

            return answer;
        }

        private const int MaximumRememberedFolders = 20_000;

        private static string? Value(JsonElement record, string name)
            => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

        private static IEnumerable<JsonElement> Records(ArtifactCatalogAnswer answer)
        {
            foreach (var line in answer.Records.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                JsonElement record;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    record = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }

                if (record.ValueKind == JsonValueKind.Object) yield return record;
            }
        }
    }

    private async ValueTask<ArtifactCatalogAnswer> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? patience = null)
    {
        if (arguments.Count == 0) throw new PluginRpcException("invalid_request", InvalidCall, retryable: false);
        var result = await Services.Alta.InvokeAsync(arguments, options: new PluginAltaInvocationOptions { OnBehalfOfUser = true, MaxOutputBytes = MaximumCatalogAnswerBytes, Timeout = patience },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ArtifactCatalogAnswer(result.ExitCode, result.TranscriptJsonl) { Truncated = result.Truncated ? true : null, Error = result.Error };
    }
}

/// <summary>A call of the catalog canvas: what the command it runs is given. Each call reads the fields it needs.</summary>
internal sealed record ArtifactCatalogCall
{
    public string? ProjectId { get; init; }

    public string? Type { get; init; }

    public string? Label { get; init; }

    /// <summary>For a list: <c>project</c> or <c>outside</c>, where the artifacts came from; null for both.</summary>
    public string? Origin { get; init; }

    /// <summary>For a list: the space of the projects whose artifacts are listed; null for every space.</summary>
    public string? Space { get; init; }

    public string? Query { get; init; }

    public string? Name { get; init; }

    public string? Title { get; init; }

    public string? Description { get; init; }

    /// <summary>Gets the optional project-relative folder path for <c>create</c>.</summary>
    public string? Path { get; init; }

    public string? Folder { get; init; }

    /// <summary>Gets whether <c>delete</c> also removes the artifact folder from disk.</summary>
    public bool? DeleteFiles { get; init; }

    /// <summary>Gets the full path of the zip of an artifact to install.</summary>
    public string? Zip { get; init; }

    /// <summary>Gets the id of a store, for the calls of the stores; for a list, the store that keeps the artifacts.</summary>
    public string? Store { get; init; }

    /// <summary>Gets a place of a store: a folder to connect, or the id of a place to forget.</summary>
    public string? Location { get; init; }
}

/// <summary>What a command answered: its exit code and its records, one JSON object per line, as an agent reads them.</summary>
/// <param name="ExitCode">The exit code of the command: 0 when it succeeded.</param>
/// <param name="Records">The records the command wrote, one JSON object per line.</param>
internal sealed record ArtifactCatalogAnswer(int ExitCode, string Records)
{
    public bool? Truncated { get; init; }

    public string? Error { get; init; }

    /// <summary>Gets the project the window shows, for <c>artifacts.context</c>.</summary>
    public string? ProjectId { get; init; }
}
