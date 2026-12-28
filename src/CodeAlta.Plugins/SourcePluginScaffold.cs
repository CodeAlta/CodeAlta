using System.Text;
using System.Text.RegularExpressions;
using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

/// <summary>The result of creating a source plugin package.</summary>
public sealed record SourcePluginScaffoldResult
{
    /// <summary>Gets the package that was created; null when it was not.</summary>
    public SourcePluginPackage? Package { get; init; }

    /// <summary>Gets why the package was not created: <c>invalid_id</c>, <c>exists</c> or <c>write_failed</c>; null when it was.</summary>
    public string? Error { get; init; }

    /// <summary>Gets a sentence for <see cref="Error"/>.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// Creates the folder of a source plugin package with a first <c>plugin.cs</c> that builds and starts: a plugin
/// with one command, to be replaced by what the plugin is for.
/// </summary>
public static partial class SourcePluginScaffold
{
    /// <summary>The longest package id that is created: the id is also the name of the first command.</summary>
    public const int MaximumIdLength = 64;

    /// <summary>Creates the package folder, its <c>plugin.cs</c> and its <c>README.md</c>.</summary>
    /// <param name="root">The plugin folder that gets the package: the global one, or the one of a project.</param>
    /// <param name="packageId">The id of the package, which names its folder.</param>
    /// <param name="displayName">The name shown for the plugin; null derives one from the id.</param>
    /// <param name="description">One sentence that says what the plugin does; null writes a placeholder.</param>
    /// <returns>The package, or why it was not created. An existing package is never written over.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="root"/> is null.</exception>
    public static SourcePluginScaffoldResult Create(PluginRoot root, string? packageId, string? displayName = null, string? description = null)
        => Create(root, packageId, displayName, description, PluginFrontends.All);

    /// <summary>Creates the package folder, its <c>plugin.cs</c> and its <c>README.md</c>, targeting <paramref name="hostFrontend"/>.</summary>
    /// <param name="root">The plugin folder that gets the package: the global one, or the one of a project.</param>
    /// <param name="packageId">The id of the package, which names its folder.</param>
    /// <param name="displayName">The name shown for the plugin; null derives one from the id.</param>
    /// <param name="description">One sentence that says what the plugin does; null writes a placeholder.</param>
    /// <param name="hostFrontend">The frontend creating the plugin; when headless (<see cref="PluginFrontends.Node"/> or <see cref="PluginFrontends.Cli"/>), the starter declares headless frontend support so it loads immediately.</param>
    /// <returns>The package, or why it was not created. An existing package is never written over.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="root"/> is null.</exception>
    public static SourcePluginScaffoldResult Create(PluginRoot root, string? packageId, string? displayName, string? description, PluginFrontends hostFrontend)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(root.RootPath);
        if (packageId is not { Length: > 0 and <= MaximumIdLength } id || !PackageId().IsMatch(id))
        {
            return Refused("invalid_id", $"A plugin id starts with a letter or a digit and uses letters, digits, '.', '_' or '-' ({MaximumIdLength} at most).");
        }

        var directory = Path.Combine(root.RootPath, id);
        if (root.Inherited || root.Origin.Kind != PluginOriginKind.Local)
            return Refused("read_only", "Choose an editable local plugin root.");

        var name = OneLine(displayName) is { Length: > 0 } given ? given : DisplayName(id);
        var summary = OneLine(description) is { Length: > 0 } text ? text : $"Adds the /{id} command.";
        try
        {
            // Serialize the two directions of creation with SavePluginSources. Only a declaration
            // in this file conflicts; it is valid for a child to shadow an ancestor.
            var owner = Path.GetDirectoryName(Path.GetFullPath(Path.TrimEndingDirectorySeparator(root.RootPath)))!;
            var profile = root.ProfileRoot ?? owner;
            using var writing = CodeAltaConfigStore.LockConfigFile(Path.Combine(owner, "config.toml"));
            var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = profile });
            var (sourceOwner, declarations) = root.ProjectPath is not null && root.ProfileRoot is not null
                ? store.LoadProjectPluginSources(root.ProjectPath) : store.LoadGlobalPluginSources();
            if (declarations.Any(entry => string.Equals(entry.PackageId, id, StringComparison.OrdinalIgnoreCase)))
                return Refused("exists", $"Plugin '{id}' is already declared in '{sourceOwner.ConfigPath}'.");
            if (PluginInventory.IsManagedPath(profile, directory)
                || PluginInventory.LocalDirectories(profile, root.RootPath).Any(path =>
                    string.Equals(Path.GetFileName(path), id, StringComparison.OrdinalIgnoreCase)
                    && (Path.GetFileName(path) != id || Directory.EnumerateFileSystemEntries(path).Any())))
                return Refused("exists", $"The plugin folder '{directory}' is already in use.");

            Directory.CreateDirectory(directory);
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var headless = hostFrontend is PluginFrontends.Node or PluginFrontends.Cli;
            File.WriteAllText(Path.Combine(directory, "plugin.cs"), Source(id, name, summary, headless), encoding);
            File.WriteAllText(Path.Combine(directory, "README.md"), $"# {name}\n\n{summary}\n", encoding);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return Refused("write_failed", $"The plugin could not be written to '{directory}': {exception.Message}");
        }

        var package = SourcePluginDiscoveryService.DiscoverPackage(root, directory);
        return package is null ? Refused("write_failed", $"The plugin was written to '{directory}' and is not found there.") : new() { Package = package };
    }

    /// <summary>The first <c>plugin.cs</c> of a package.</summary>
    /// <param name="id">The package id: the key of the plugin and the name of its command.</param>
    /// <param name="displayName">The name shown for the plugin.</param>
    /// <param name="description">What the plugin does.</param>
    /// <param name="headless">When true, emits <c>Frontends = PluginFrontends.All | PluginFrontends.Cli</c> so the plugin also loads on headless hosts (<c>altanode</c> and <c>altacli</c>).</param>
    internal static string Source(string id, string displayName, string description, bool headless = false)
        => SourceText(id, displayName, description, headless).ReplaceLineEndings("\n");

    private static string SourceText(string id, string displayName, string description, bool headless)
    {
        var frontends = headless ? ", Frontends = PluginFrontends.All | PluginFrontends.Cli" : "";
        return $$"""
using CodeAlta.Plugins.Abstractions;

[Plugin("{{id}}", DisplayName = "{{Literal(displayName)}}", Description = "{{Literal(description)}}"{{frontends}})]
public sealed class {{ClassName(id)}} : PluginBase
{
    public override IEnumerable<PluginCommandContribution> GetCommands()
    {
        yield return Command.Shell("{{id}}", "{{Literal(description)}}", static async (context, cancellationToken) =>
        {
            await context.Ui.NotifyAsync("Hello from {{Literal(displayName)}}.", cancellationToken);
            return PluginCommandResult.Handled;
        });
    }
}

""";
    }

    // "my-notes" names the class MyNotesPlugin.
    internal static string ClassName(string id)
    {
        var builder = new StringBuilder();
        foreach (var word in id.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            builder.Append(char.ToUpperInvariant(word[0])).Append(word.AsSpan(1));
        }

        if (builder.Length == 0 || !char.IsAsciiLetter(builder[0])) builder.Insert(0, "My");
        var name = builder.ToString();
        // "notes-plugin" is NotesPlugin; a class named Plugin would hide the attribute of the same name.
        return name.Length > "Plugin".Length && name.EndsWith("Plugin", StringComparison.Ordinal) ? name : name + "Plugin";
    }

    // "my-notes" is shown as "My notes".
    internal static string DisplayName(string id)
    {
        var words = string.Join(' ', id.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries));
        return words.Length == 0 ? id : char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string? OneLine(string? text)
        => text is null ? null : new string([.. text.Where(static character => !char.IsControl(character))]).Trim();

    private static string Literal(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static SourcePluginScaffoldResult Refused(string error, string message) => new() { Error = error, Message = message };

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageId();
}
