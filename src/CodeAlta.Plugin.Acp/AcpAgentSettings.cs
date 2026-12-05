using CodeAlta.Acp;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Acp;

/// <summary>
/// What starts the agent of an ACP provider, from its settings (<c>[providers.&lt;key&gt;]</c> with <c>type = "acp"</c>).
/// </summary>
/// <param name="Command">The executable: a command on <c>PATH</c> (<c>npx</c>) or a full path.</param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="Environment">The environment variables set for it.</param>
/// <param name="AgentId">The id of the agent in the ACP registry, or <see langword="null"/> for an agent added by hand.</param>
/// <param name="AgentVersion">The version installed from the registry, or <see langword="null"/>.</param>
internal sealed record AcpAgentSettings(
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string? AgentId,
    string? AgentVersion)
{
    public const string ProviderType = "acp";
    public const string CommandKey = "command";
    public const string ArgumentsKey = "arguments";
    public const string EnvironmentKey = "env";
    public const string AgentKey = "agent";
    public const string AgentVersionKey = "agent_version";
    public const string DistributionKey = "distribution";
    public const string SandboxHostsKey = "sandbox_hosts";
    public const string DataDirectoryKey = "data_dir";

    /// <summary>Reads the settings of a provider; the command is required.</summary>
    /// <exception cref="InvalidOperationException">The provider names no command.</exception>
    public static AcpAgentSettings Read(PluginProviderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var command = settings.GetString(CommandKey)
            ?? throw new InvalidOperationException($"The ACP provider '{settings.ProviderKey}' names no command.");
        return new AcpAgentSettings(
            command,
            settings.GetList(ArgumentsKey),
            settings.GetMap(EnvironmentKey),
            settings.GetString(AgentKey),
            settings.GetString(AgentVersionKey))
        {
            SandboxHosts = settings.GetList(SandboxHostsKey),
            DataDirectory = settings.GetString(DataDirectoryKey),
        };
    }

    /// <summary>Gets the hosts the agent reaches in the sandbox of a session besides those CodeAlta knows for it: the service of its vendor.</summary>
    public IReadOnlyList<string> SandboxHosts { get; init; } = [];

    /// <summary>
    /// Gets the folder where this provider keeps its own cache, settings and account state, or <see langword="null"/>
    /// to use the agent's default folder.
    /// </summary>
    public string? DataDirectory { get; init; }

    /// <summary>
    /// Returns a fresh default isolated data folder path for a provider key under the owning CodeAlta profile root
    /// (<paramref name="userDataDirectory"/>), using a portable <c>~</c> prefix when the path lies inside the user's
    /// home directory so separate <c>--profile</c> / <c>CODEALTA_HOME</c> roots never collide. When a leftover folder
    /// for <paramref name="providerKey"/> already exists on disk (for example after removing and re-adding a provider),
    /// appends a unique suffix so an old account's credentials are never silently reused.
    /// </summary>
    public static string DefaultDataDirectory(string userDataDirectory, string providerKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        var folder = new string([.. providerKey.Trim().Select(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '_')]);
        if (folder.Length == 0)
        {
            folder = "agent";
        }

        var parent = Path.GetFullPath(Path.Combine(userDataDirectory, "plugin-data", "acp"));
        var full = Path.Combine(parent, folder);
        while (Directory.Exists(full) || File.Exists(full))
        {
            full = Path.Combine(parent, $"{folder}-{Guid.NewGuid().ToString("N")[..8]}");
        }

        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var normalizedHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (full.StartsWith(normalizedHome + Path.DirectorySeparatorChar, comparison))
            {
                var relative = full[(normalizedHome.Length + 1)..].Replace('\\', '/');
                return "~/" + relative;
            }
        }

        return full;
    }

    /// <summary>Checks the settings of a provider.</summary>
    public static IReadOnlyList<string> Validate(PluginProviderSettings settings)
    {
        var problems = new List<string>();
        if (settings.GetString(CommandKey) is null)
        {
            problems.Add($"The ACP provider '{settings.ProviderKey}' names no command.");
        }

        if (settings.GetString(DataDirectoryKey) is { } dataDir)
        {
            try
            {
                _ = ExpandPath(dataDir);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or InvalidOperationException)
            {
                problems.Add($"The data folder '{dataDir}' is not a valid folder.");
            }
        }

        return problems;
    }

    /// <summary>Resolves <see cref="DataDirectory"/> to a full path, expanding a leading <c>~</c>, or <see langword="null"/> when unset.</summary>
    public string? ResolveDataDirectory() => ExpandPath(DataDirectory);

    internal static string? ExpandPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (trimmed.Contains('\0'))
        {
            throw new ArgumentException($"The data folder '{trimmed}' contains an invalid character.", nameof(path));
        }

        if (trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
            {
                throw new InvalidOperationException("The user home folder is not available.");
            }

            trimmed = trimmed.Length == 1 ? home : Path.Combine(home, trimmed[2..]);
        }

        return Path.GetFullPath(trimmed);
    }

    /// <summary>Gets the name of the executable, without its folder and extension, as the window names the agent.</summary>
    public string CommandName => Path.GetFileNameWithoutExtension(Command);

    /// <summary>Gets whether the agent runs through a package runner, which may download it at its first start.</summary>
    public bool UsesPackageRunner => CommandName is "npx" or "uvx" or "bunx" or "pnpx";

    /// <summary>Gets the command line as it is shown.</summary>
    public string CommandLine
        => string.Join(' ', [Command, .. Arguments.Select(static argument => argument.Contains(' ', StringComparison.Ordinal) ? $"\"{argument}\"" : argument)]);

    /// <summary>Returns the full path of the executable, or <see langword="null"/> when it is not found.</summary>
    public string? ResolveExecutable() => AcpCommandLocator.FindCommandPath(Command);
}
