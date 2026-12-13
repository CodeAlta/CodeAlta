using CodeAlta.Core.IO;

namespace CodeAlta.Orchestration.Runtime.SystemPrompts;

/// <summary>
/// Resolves CodeAlta instruction content roots and shipped content paths.
/// </summary>
public interface ISystemPromptContentLocator
{
    /// <summary>
    /// Gets the prompt content roots for a build context.
    /// </summary>
    /// <param name="context">The discovery context.</param>
    /// <returns>The resolved prompt content roots.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="context"/> is <see langword="null"/>.</exception>
    SystemPromptContentRoots GetRoots(SystemPromptDiscoveryContext context);

    /// <summary>
    /// Resolves a path under the shipped prompt resource root.
    /// </summary>
    /// <param name="relativePromptPath">Relative path under <c>content/prompts</c>.</param>
    /// <returns>The absolute path.</returns>
    /// <exception cref="ArgumentException">Thrown when the path is empty or escapes the prompt root.</exception>
    string ResolveBuiltInPromptPath(string relativePromptPath);

    /// <summary>
    /// Resolves a path under the shipped documentation root.
    /// </summary>
    /// <param name="fileName">Relative path under <c>content/docs</c>.</param>
    /// <returns>The absolute path.</returns>
    /// <exception cref="ArgumentException">Thrown when the path is empty or escapes the docs root.</exception>
    string ResolveBuiltInDocPath(string fileName);
}

/// <summary>
/// Inputs used when discovering prompt roots.
/// </summary>
public sealed class SystemPromptDiscoveryContext
{
    /// <summary>
    /// Gets or sets the application base directory. Defaults to <see cref="AppContext.BaseDirectory"/>.
    /// </summary>
    public string? AppBaseDirectory { get; init; }

    /// <summary>
    /// Gets or sets the user profile directory. Defaults to the current user profile.
    /// </summary>
    public string? UserProfileRoot { get; init; }

    /// <summary>Gets the other tools' sources selected by the user's global settings.</summary>
    public CodeAlta.Agent.OtherToolFolders? OtherTools { get; init; }

    /// <summary>
    /// Gets or sets the CodeAlta user-global root. Defaults to <c>~/.alta</c>.
    /// </summary>
    public string? UserCodeAltaRoot { get; init; }

    /// <summary>
    /// Gets or sets the project root for project-local prompt overrides.
    /// </summary>
    public string? ProjectRoot { get; init; }

    /// <summary>
    /// Gets or sets the folders the project inherits its prompts from, the nearest first: for a sub-project, the declared
    /// folders above it, then its repository (<see cref="Catalog.ProjectResourceRoots.Inherited"/>). Their prompts come
    /// before those of the project, which replace or add to them as a project prompt does to a global one.
    /// </summary>
    public IReadOnlyList<string> InheritedProjectRoots { get; init; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether project-local prompt resources are trusted.
    /// </summary>
    public bool ProjectPromptResourcesTrusted { get; init; }
}

/// <summary>
/// Resolved prompt and documentation content roots.
/// </summary>
/// <param name="ShippedPromptRoot">Built-in prompt resource root.</param>
/// <param name="ShippedDocsRoot">Built-in documentation root.</param>
/// <param name="GlobalPromptRoot">User-global prompt resource root.</param>
/// <param name="ProjectPromptRoot">Project-local prompt resource root, when available.</param>
/// <param name="ProjectPromptResourcesTrusted">Whether the project-local prompt root is trusted for prompt composition.</param>
public sealed record SystemPromptContentRoots(
    string ShippedPromptRoot,
    string ShippedDocsRoot,
    string GlobalPromptRoot,
    string? ProjectPromptRoot,
    bool ProjectPromptResourcesTrusted)
{
    internal PrivatePluginPaths PrivatePlugins { get; } = new([Path.GetDirectoryName(GlobalPromptRoot)]);

    /// <summary>
    /// Gets the folder of the user guide of CodeAlta that ships with the application, beside the built-in
    /// documentation: the pages of the site (<c>readme.md</c> lists them) and, in <c>img</c>, the pictures they show.
    /// An application that ships none does not have the folder.
    /// </summary>
    public string ShippedUserGuideRoot => Path.Combine(Path.GetDirectoryName(ShippedDocsRoot) ?? ShippedDocsRoot, "user-guide");

    /// <summary>
    /// Gets the prompt resource roots (<c>.alta/prompts</c>) of the folders the project inherits from, the nearest first;
    /// trusted as <see cref="ProjectPromptRoot"/> is.
    /// </summary>
    public IReadOnlyList<string> InheritedProjectPromptRoots { get; init; } = [];

    // The trusted prompt roots of the project, the farthest first and its own last, with their precedence from
    // `basePrecedence` up: a nearer root replaces or adds to a farther one.
    internal IEnumerable<(int Precedence, string Root)> ProjectPromptRoots(int basePrecedence)
    {
        if (!ProjectPromptResourcesTrusted || ProjectPromptRoot is null) yield break;
        var inherited = InheritedProjectPromptRoots;
        for (var index = inherited.Count - 1; index >= 0; index--) yield return (basePrecedence + inherited.Count - 1 - index, inherited[index]);
        yield return (basePrecedence + inherited.Count, ProjectPromptRoot);
    }

    /// <summary>
    /// Gets the folder of the custom agents GitHub Copilot keeps in the project (<c>.github/agents</c>), when a
    /// project is named.
    /// </summary>
    public string? CopilotProjectAgentsRoot { get; init; }

    /// <summary>
    /// Gets the folder of the custom agents GitHub Copilot keeps for the user (<c>~/.copilot/agents</c>), when a
    /// profile is named.
    /// </summary>
    public string? CopilotUserAgentsRoot { get; init; }

    /// <summary>
    /// Gets the folder of the subagents Claude Code keeps in the project (<c>.claude/agents</c>), when a project is named.
    /// </summary>
    public string? ClaudeProjectAgentsRoot { get; init; }

    /// <summary>
    /// Gets the folder of the subagents Claude Code keeps for the user (<c>~/.claude/agents</c>), when a profile is named.
    /// </summary>
    public string? ClaudeUserAgentsRoot { get; init; }
}

/// <summary>
/// Default file-system implementation of <see cref="ISystemPromptContentLocator"/>.
/// </summary>
public sealed class FileSystemPromptContentLocator : ISystemPromptContentLocator
{
    private readonly string? _appBaseDirectory;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemPromptContentLocator"/> class.
    /// </summary>
    /// <param name="appBaseDirectory">Optional application base directory override.</param>
    public FileSystemPromptContentLocator(string? appBaseDirectory = null)
    {
        _appBaseDirectory = NormalizeOptionalRoot(appBaseDirectory);
    }

    /// <inheritdoc />
    public SystemPromptContentRoots GetRoots(SystemPromptDiscoveryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var appBaseDirectory = NormalizeOptionalRoot(context.AppBaseDirectory) ?? _appBaseDirectory ?? Path.GetFullPath(AppContext.BaseDirectory);
        var userProfile = NormalizeOptionalRoot(context.UserProfileRoot) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var userCodeAltaRoot = NormalizeOptionalRoot(context.UserCodeAltaRoot) ?? Path.Combine(userProfile, ".alta");
        var projectRoot = NormalizeOptionalRoot(context.ProjectRoot);
        var tools = context.OtherTools ?? Agent.OtherToolFolders.Resolve(NormalizeOptionalRoot(context.UserProfileRoot));

        return new SystemPromptContentRoots(
            ShippedPromptRoot: Path.Combine(appBaseDirectory, "content", "prompts"),
            ShippedDocsRoot: Path.Combine(appBaseDirectory, "content", "docs"),
            GlobalPromptRoot: Path.Combine(userCodeAltaRoot, "prompts"),
            ProjectPromptRoot: projectRoot is null ? null : Path.Combine(projectRoot, ".alta", "prompts"),
            ProjectPromptResourcesTrusted: context.ProjectPromptResourcesTrusted)
        {
            InheritedProjectPromptRoots = projectRoot is null ? []
                : [.. context.InheritedProjectRoots.Select(NormalizeOptionalRoot).OfType<string>().Select(static root => Path.Combine(root, ".alta", "prompts"))],
            CopilotProjectAgentsRoot = projectRoot is null ? null : Path.Combine(projectRoot, ".github", "agents"),
            ClaudeProjectAgentsRoot = projectRoot is null ? null : Path.Combine(projectRoot, ".claude", "agents"),
            // The profile the caller names: a caller that names none is given no file of the real one.
            CopilotUserAgentsRoot = tools.Copilot.AgentsRoot,
            ClaudeUserAgentsRoot = tools.Claude.AgentsRoot,
        };
    }

    /// <inheritdoc />
    public string ResolveBuiltInPromptPath(string relativePromptPath)
        => ResolveUnderRoot(Path.Combine(GetAppBaseDirectory(), "content", "prompts"), relativePromptPath);

    /// <inheritdoc />
    public string ResolveBuiltInDocPath(string fileName)
        => ResolveUnderRoot(Path.Combine(GetAppBaseDirectory(), "content", "docs"), fileName);

    private string GetAppBaseDirectory()
        => _appBaseDirectory ?? Path.GetFullPath(AppContext.BaseDirectory);

    private static string ResolveUnderRoot(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException("Path must be relative.", nameof(relativePath));
        }

        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Path must stay under the content root.", nameof(relativePath));
        }

        return fullPath;
    }

    private static string? NormalizeOptionalRoot(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? null
            : Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
