using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.Processes;
using MxcFilesystem = Microsoft.Mxc.Sdk.V1.Policy.Filesystem;

namespace CodeAlta.Sandbox;

/// <summary>What this computer gives a sandbox, read from the running application.</summary>
public static class SandboxHostDiscovery
{
    /// <summary>Gets the folder where the sandboxes keep their homes, temporary folders and caches.</summary>
    /// <returns><c>%LOCALAPPDATA%\CodeAlta\sandbox</c> on Windows, <c>~/Library/Caches/CodeAlta/sandbox</c> on macOS,
    /// <c>$XDG_CACHE_HOME/codealta/sandbox</c> on Linux: outside <c>~/.alta</c>, whose secrets no sandbox reads.</returns>
    public static string DefaultDataRoot()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodeAlta", "sandbox");
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Caches", "CodeAlta", "sandbox");
        var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        return Path.Combine(string.IsNullOrWhiteSpace(cache) ? Path.Combine(home, ".cache") : cache, "codealta", "sandbox");
    }

    /// <summary>The folder under <see cref="DefaultDataRoot"/> that holds the sandboxes of the separate profiles of CodeAlta.</summary>
    public const string SeparateProfilesFolder = "codealta-profiles";

    /// <summary>
    /// Gets the folder where the sandboxes of a CodeAlta profile keep their data: <see cref="DefaultDataRoot"/> for
    /// <c>~/.alta</c> (its normal and developer instances), and a folder of its own under it for a separate profile
    /// (<c>--profile</c>, <c>CODEALTA_HOME</c>), so that two profiles never share the home or the caches of a sandbox profile.
    /// </summary>
    /// <param name="codeAltaRoot">The global root of the profile.</param>
    /// <returns>The folder.</returns>
    /// <exception cref="ArgumentException"><paramref name="codeAltaRoot"/> is blank.</exception>
    public static string DataRootFor(string codeAltaRoot)
        => DataRootFor(codeAltaRoot, DefaultDataRoot(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".alta"));

    // The folder of the sandboxes of a profile, given the default folder and the default profile.
    internal static string DataRootFor(string codeAltaRoot, string defaultDataRoot, string defaultProfile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeAltaRoot);
        var comparer = SandboxPolicyBuilder.PathComparer;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(codeAltaRoot));
        if (comparer.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultProfile)))) return defaultDataRoot;
        // A name of the path that the system compares as it does: the same folder written in another case is one profile.
        var key = comparer == StringComparer.OrdinalIgnoreCase ? root.ToUpperInvariant() : root;
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        return Path.Combine(defaultDataRoot, SeparateProfilesFolder, name);
    }

    /// <summary>Reads the host from the running application.</summary>
    /// <param name="dataRoot">Where the sandboxes keep their data (<see cref="DefaultDataRoot"/>).</param>
    /// <param name="secretFolders">The folders of CodeAlta that hold secrets when they are not <c>~/.alta</c> (its global and state roots).</param>
    /// <returns>The host.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static SandboxHost Current(string dataRoot, IEnumerable<string> secretFolders)
        => Current(dataRoot, secretFolders, SystemEnvironment.GetProcessVariables());

    /// <summary>Reads the host with the environment variables the application had at some time.</summary>
    /// <param name="dataRoot">Where the sandboxes keep their data (<see cref="DefaultDataRoot"/>).</param>
    /// <param name="secretFolders">The folders of CodeAlta that hold secrets when they are not <c>~/.alta</c> (its global and state roots).</param>
    /// <param name="variables">The environment variables of the application.</param>
    /// <returns>The host.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static SandboxHost Current(string dataRoot, IEnumerable<string> secretFolders, IReadOnlyDictionary<string, string> variables)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentNullException.ThrowIfNull(secretFolders);
        ArgumentNullException.ThrowIfNull(variables);
        var environment = new Dictionary<string, string>(variables, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return new SandboxHost
        {
            DataRoot = dataRoot,
            HomeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment = environment,
            ToolFolders = ToolFolders(environment),
            ProgramFolders = ProgramFolders(environment),
            SecretFolders = [.. secretFolders],
        };
    }

    /// <summary>Adds the current private folders, including the targets of links, to a discovered host.</summary>
    public static SandboxHost WithOtherTools(this SandboxHost host, Agent.OtherToolFolders tools)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(tools);
        var folders = new HashSet<string>(SandboxPolicyBuilder.PathComparer);
        foreach (var tool in new[] { tools.Claude, tools.Copilot, tools.Shared })
        {
            if (tool.Error is not null || tool.Folder is not { } folder) continue;
            folders.Add(folder);
            if (SandboxPolicyBuilder.RealPath(folder) is { } real) folders.Add(real);
        }

        return host with { OtherToolFolders = [.. folders], ClaudeFolder = tools.Claude.Error is null ? tools.Claude.Folder : null };
    }

    // The tool folders of PATH and of the variables tools are found with, read-only. mxc also grants the history
    // of PSReadLine read-write; a sandbox has no interactive shell and gets nothing of the user's history.
    internal static IReadOnlyList<string> ToolFolders(Dictionary<string, string> environment)
    {
        var tools = MxcFilesystem.GetAvailableToolsPolicy(environment.ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value, environment.Comparer)).ReadonlyPaths
            .Where(static path => !string.IsNullOrWhiteSpace(path)).ToList();
        if (OperatingSystem.IsWindows()) tools.RemoveAll(UnusableToolFolder);
        tools.AddRange(LinkedToolFolders(tools));
        if (OperatingSystem.IsMacOS() && DeveloperFolder() is { } developer) tools.Add(DeveloperGrant(developer));
        return [.. tools.Distinct(SandboxPolicyBuilder.PathComparer)];
    }

    // On Windows a stale PATH link (for example an uninstalled Node version) passes Directory.Exists
    // and mxc's discovery, but its read-only grant fails CreateProcessSecurityEnvironment with ERROR_PATH_NOT_FOUND.
    private static bool UnusableToolFolder(string path)
    {
        try
        {
            // Trim trailing separators so DirectoryInfo inspects the link itself and resolves relative targets from its parent.
            var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(path));
            return !folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0 && folder.ResolveLinkTarget(returnFinalTarget: true) is { Exists: false };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An optional grant that cannot be resolved is safer left out.
            return true;
        }
    }

    // The folders of a Homebrew prefix its commands need: `bin/node` is a link into `Cellar`, which loads its libraries
    // through `opt` and `lib`, and its certificates from `etc`. `var`, the data of its services (databases, logs), is not.
    private static readonly string[] HomebrewFolders = ["Cellar", "Caskroom", "opt", "lib", "libexec", "share", "etc", "include", "Frameworks"];

    /// <summary>
    /// Gets the folders the commands of the tool folders need beside them: those of the Homebrew prefix (macOS, Linux)
    /// whose <c>bin</c> or <c>sbin</c> is a tool folder.
    /// </summary>
    /// <param name="toolFolders">The tool folders, those of <c>PATH</c>.</param>
    /// <returns>The folders to grant read-only, besides the tool folders.</returns>
    internal static IReadOnlyList<string> LinkedToolFolders(IEnumerable<string> toolFolders)
    {
        var folders = new List<string>();
        if (OperatingSystem.IsWindows()) return folders;
        foreach (var folder in toolFolders)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(folder);
            if (Path.GetFileName(trimmed) is not ("bin" or "sbin") || Path.GetDirectoryName(trimmed) is not { } prefix) continue;
            if (!Directory.Exists(Path.Combine(prefix, "Cellar"))) continue;
            folders.AddRange(HomebrewFolders.Select(name => Path.Combine(prefix, name)).Where(Directory.Exists));
        }

        return [.. folders.Distinct(SandboxPolicyBuilder.PathComparer)];
    }

    /// <summary>
    /// Gets the active developer folder of macOS, as <c>xcrun</c> finds it: the link <c>xcode-select</c> writes, else
    /// Xcode in <c>/Applications</c>, else the Command Line Tools. The commands of <c>/usr/bin</c> (<c>git</c>,
    /// <c>python3</c>) are shims that load <c>libxcrun</c> from there; mxc grants it only through the link.
    /// </summary>
    /// <returns>The folder, or null.</returns>
    internal static string? DeveloperFolder()
    {
        foreach (var link in (string[])["/private/var/db/xcode_select_link", "/private/var/select/developer_dir"])
        {
            try
            {
                if (new FileInfo(link).LinkTarget is { } target && Path.GetFullPath(target, Path.GetDirectoryName(link)!) is var resolved && Directory.Exists(resolved))
                    return resolved;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return ((string[])["/Applications/Xcode.app/Contents/Developer", "/Library/Developer/CommandLineTools"]).FirstOrDefault(Directory.Exists);
    }

    /// <summary>
    /// Gets what is granted for a developer folder: the whole bundle of an Xcode, whose tools load its
    /// <c>SharedFrameworks</c>, else the folder.
    /// </summary>
    /// <param name="developerFolder">The developer folder.</param>
    /// <returns>The folder to grant read-only.</returns>
    internal static string DeveloperGrant(string developerFolder)
    {
        var folder = Path.TrimEndingDirectorySeparator(developerFolder);
        return Path.GetFileName(folder) == "Developer" && Path.GetDirectoryName(folder) is { } contents && Path.GetFileName(contents) == "Contents"
               && Path.GetDirectoryName(contents) is { } bundle && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            ? bundle
            : folder;
    }

    // CodeAlta's own folder, which holds the worker, and the .NET runtime it runs on.
    private static IReadOnlyList<string> ProgramFolders(Dictionary<string, string> environment)
        => ProgramFolders(
            AppContext.BaseDirectory,
            Environment.ProcessPath,
            RuntimeEnvironment.GetRuntimeDirectory(),
            environment,
            [
                OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet") : null,
                OperatingSystem.IsMacOS() ? "/usr/local/share/dotnet" : null,
                OperatingSystem.IsLinux() ? "/usr/share/dotnet" : null,
                OperatingSystem.IsLinux() ? "/usr/lib/dotnet" : null,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"),
            ]);

    internal static IReadOnlyList<string> ProgramFolders(
        string baseDirectory,
        string? processPath,
        string? runtimeDirectory,
        Dictionary<string, string> environment,
        IEnumerable<string?> fallbackDotnetRoots)
    {
        var folders = new List<string> { Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)) };
        var runtimeRoot = DotnetRootOf(runtimeDirectory);
        var processFolder = !string.IsNullOrWhiteSpace(processPath)
            && Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(processPath)
            : null;
        static bool IsInstallation(string? path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
            && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) is not null
            && Directory.Exists(Path.Combine(path, "shared", "Microsoft.NETCore.App"));

        // An apphost needs to find the runtime too. A desktop launch may have found it through an
        // architecture-specific variable that the sandbox doesn't inherit. Avoid granting a second,
        // linked spelling of the same installation: the contained browser rejects linked grants.
        environment.TryGetValue("DOTNET_ROOT", out var explicitRoot);
        if (IsInstallation(runtimeRoot))
        {
            folders.Add(runtimeRoot!);
            if (string.IsNullOrWhiteSpace(explicitRoot) ||
                (Path.IsPathFullyQualified(explicitRoot) && SandboxPolicyBuilder.RealPath(explicitRoot) is { } target
                 && SandboxPolicyBuilder.PathComparer.Equals(runtimeRoot, target)))
                environment["DOTNET_ROOT"] = explicitRoot = runtimeRoot!;
        }

        // A separate installation explicitly selected for tools remains available.
        foreach (var root in new[] { processFolder, explicitRoot })
        {
            if (IsInstallation(root)) folders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root!)));
        }

        if (folders.Count == 1 && fallbackDotnetRoots.FirstOrDefault(IsInstallation) is { } fallback)
            folders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(fallback)));

        return [.. folders.Distinct(SandboxPolicyBuilder.PathComparer)];
    }

    internal static string? DotnetRootOf(string? runtimeDirectory)
    {
        if (string.IsNullOrWhiteSpace(runtimeDirectory)) return null;
        var framework = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(runtimeDirectory));
        var shared = Path.GetDirectoryName(framework);
        var root = Path.GetDirectoryName(shared);
        return root is not null && string.Equals(Path.GetFileName(framework), "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(shared), "shared", StringComparison.OrdinalIgnoreCase) ? root : null;
    }
}
