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

    /// <summary>The most characters of what one command answers that the canvas is given.</summary>
    internal const int MaximumCatalogAnswerBytes = 2 * 1024 * 1024;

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
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.projects", (_, token) => RunAsync(["project", "list"], token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.types", (call, token) => RunAsync(TypesArguments(call), token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.list", (call, token) => RunAsync(ListArguments(call), token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.create", (call, token) => RunAsync(CreateArguments(call), token));
        canvas.Rpc.Handle<ArtifactCatalogCall, ArtifactCatalogAnswer>("artifacts.open", (call, token) => RunAsync(OpenArguments(call), token));
        return new(new PluginCanvasView
        {
            Fragment = "<div class=\"alta-muted\">Loading the artifacts…</div>",
            Script = PluginScript.App(CatalogModuleName),
            Title = "Artifacts",
        });
    }

    /// <summary>The arguments of <c>alta artifact types</c> for a call of the canvas.</summary>
    internal static IReadOnlyList<string> TypesArguments(ArtifactCatalogCall call)
        => Text(call.ProjectId) is { } project ? ["artifact", "types", "--project", project] : ["artifact", "types"];

    /// <summary>The arguments of <c>alta artifact list</c> for a call of the canvas: the artifacts of one project, or of all of them.</summary>
    internal static IReadOnlyList<string> ListArguments(ArtifactCatalogCall call)
    {
        var arguments = new List<string> { "artifact", "list" };
        if (Text(call.ProjectId) is { } project) arguments.AddRange(["--project", project]);
        else arguments.Add("--all");
        if (Text(call.Type) is { } type) arguments.AddRange(["--type", type]);
        if (Text(call.Label) is { } label) arguments.AddRange(["--label", label]);
        if (Text(call.Query) is { } query) arguments.AddRange(["--query", query]);
        return arguments;
    }

    /// <summary>The arguments of <c>alta artifact create</c> for a call of the canvas; an empty list when the call names no artifact, type or project.</summary>
    internal static IReadOnlyList<string> CreateArguments(ArtifactCatalogCall call)
    {
        if (Text(call.Name) is not { } name || Text(call.Type) is not { } type || Text(call.ProjectId) is not { } project) return [];
        var arguments = new List<string> { "artifact", "create", name, "--type", type, "--project", project };
        if (Text(call.Title) is { } title) arguments.AddRange(["--title", title]);
        if (Text(call.Description) is { } description) arguments.AddRange(["--description", description]);
        return arguments;
    }

    /// <summary>The arguments of <c>alta artifact open</c> for a call of the canvas; an empty list when the call names no folder.</summary>
    internal static IReadOnlyList<string> OpenArguments(ArtifactCatalogCall call)
        => Text(call.Folder) is { } folder ? ["artifact", "open", folder] : [];

    // A value of a call as an argument of a command: one line, and never read as an option.
    private static string? Text(string? value)
        => string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.StartsWith('-') || value.Any(char.IsControl) ? null : value.Trim();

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
