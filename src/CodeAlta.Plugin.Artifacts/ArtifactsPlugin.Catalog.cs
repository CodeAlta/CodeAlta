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
/// words, starts a new one from a card of its type, and opens one in a tab. It does nothing an agent cannot: every
/// action is a command of <c>alta artifact</c>, run for the person who clicked.
/// </content>
public sealed partial class ArtifactsPlugin
{
    /// <summary>The identifier of the canvas: <c>alta canvas open builtin:artifacts/catalog</c>.</summary>
    internal const string CatalogCanvasId = "catalog";

    /// <summary>The identifier of the button of the rail.</summary>
    internal const string CatalogButtonId = "artifacts";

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
            Icon = "panel-top",
            Scope = PluginCanvasScope.Application,
            Open = OpenCatalogAsync,
            Describe = static (_, _) => new("The catalog of artifacts. The same list is `alta artifact list --all`, and the types are `alta artifact types`."),
        };
    }

    /// <inheritdoc />
    public override IEnumerable<PluginUiContribution> GetUiContributions()
    {
        if (!_hasCatalog) yield break;
        yield return PluginUi.Button(PluginButtonPlace.Rail, CatalogButtonId, "panel-top", "Artifacts") with { Canvas = CatalogCanvasId };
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

    private ValueTask<PluginCanvasView> OpenCatalogAsync(PluginCanvasContext canvas, CancellationToken cancellationToken)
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
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.list", async (call, token) => listed.Artifacts(await RunAsync(ListArguments(call), token).ConfigureAwait(false)));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.create", async (call, token) =>
            listed.Artifacts(await RunAsync(listed.HoldsProject(call.ProjectId) ? CreateArguments(call) : [], token).ConfigureAwait(false)));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.open", (call, token) => RunAsync(listed.HoldsArtifact(call.Folder) ? OpenArguments(call) : [], token));
        return new(new PluginCanvasView
        {
            Fragment = "<div class=\"alta-muted\">Loading the artifacts…</div>",
            Script = PluginScript.App(CatalogModuleName),
            Title = "Artifacts",
        });
    }

    /// <summary>The arguments of <c>alta project list</c> for the canvas: one record per project, whatever its spaces, as the artifacts are listed.</summary>
    internal static IReadOnlyList<string> ProjectsArguments { get; } = ["project", "list", "--detailed", "--all"];

    /// <summary>The arguments of <c>alta artifact types</c> for a call of the canvas; an empty list for a call that is not valid.</summary>
    internal static IReadOnlyList<string> TypesArguments(ArtifactCatalogCall call)
        => !Text(call.ProjectId, out var project) ? [] : project is null ? ["artifact", "types"] : ["artifact", "types", "--project", project];

    /// <summary>
    /// The arguments of <c>alta artifact list</c> for a call of the canvas: the artifacts of one project, or of all of
    /// them. An empty list for a call that is not valid: a value that cannot be given to the command never widens what is listed.
    /// </summary>
    internal static IReadOnlyList<string> ListArguments(ArtifactCatalogCall call)
    {
        if (!Text(call.ProjectId, out var project) || !Text(call.Type, out var type) || !Text(call.Label, out var label) || !Text(call.Query, out var query)) return [];
        var arguments = new List<string> { "artifact", "list" };
        if (project is not null) arguments.AddRange(["--project", project]);
        else arguments.Add("--all");
        if (type is not null) arguments.AddRange(["--type", type]);
        if (label is not null) arguments.AddRange(["--label", label]);
        if (query is not null) arguments.AddRange(["--query", query]);
        return arguments;
    }

    /// <summary>The arguments of <c>alta artifact create</c> for a call of the canvas; an empty list when the call names no artifact, type or project, or is not valid.</summary>
    internal static IReadOnlyList<string> CreateArguments(ArtifactCatalogCall call)
    {
        if (!Text(call.Name, out var name) || !Text(call.Type, out var type) || !Text(call.ProjectId, out var project) || !Text(call.Title, out var title) || !Text(call.Description, out var description)
            || name is null || type is null || project is null || !CodeAlta.Artifacts.ArtifactName.IsValid(name) || !CodeAlta.Artifacts.ArtifactManifest.IsTypeId(type))
        {
            return [];
        }

        var arguments = new List<string> { "artifact", "create", name, "--type", type, "--project", project };
        if (title is not null) arguments.AddRange(["--title", title]);
        if (description is not null) arguments.AddRange(["--description", description]);
        return arguments;
    }

    /// <summary>The arguments of <c>alta artifact open</c> for a call of the canvas; an empty list when the call names no folder, or is not valid.</summary>
    internal static IReadOnlyList<string> OpenArguments(ArtifactCatalogCall call)
        => Text(call.Folder, out var folder) && folder is not null && Path.IsPathFullyQualified(folder) ? ["artifact", "open", folder] : [];

    // A value of a call as an argument of a command: null when the call gives none, the value without the spaces around
    // it otherwise. False for a value a command is not given: more than a line, too long, or one a command would read
    // as an option.
    private static bool Text(string? value, out string? text)
    {
        text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || (text.Length <= 1024 && !text.StartsWith('-') && !text.Any(char.IsControl));
    }

    /// <summary>What a tab of the catalog listed: the projects an artifact can be created in, and the folders of the artifacts.</summary>
    internal sealed class CatalogListed
    {
        private readonly HashSet<string> _projects = new(StringComparer.Ordinal);
        private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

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

        /// <summary>Keeps the folders of the artifacts an answer of <c>alta artifact list</c> or <c>create</c> names, beside those before.</summary>
        public ArtifactCatalogAnswer Artifacts(ArtifactCatalogAnswer answer)
        {
            foreach (var record in Records(answer))
            {
                if (Value(record, "type") is "alta.artifact.item" or "alta.artifact.created" && Value(record, "path") is { } path)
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

    private async ValueTask<ArtifactCatalogAnswer> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        if (arguments.Count == 0) throw new PluginRpcException("invalid_request", "The call names nothing the command can act on.", retryable: false);
        var result = await Services.Alta.InvokeAsync(arguments, options: new PluginAltaInvocationOptions { OnBehalfOfUser = true, MaxOutputBytes = MaximumCatalogAnswerBytes },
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

    public string? Query { get; init; }

    public string? Name { get; init; }

    public string? Title { get; init; }

    public string? Description { get; init; }

    public string? Folder { get; init; }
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
