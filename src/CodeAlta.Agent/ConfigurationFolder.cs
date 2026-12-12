namespace CodeAlta.Agent;

/// <summary>Expands provider and discovery folder names without consulting a provider's environment.</summary>
public static class ConfigurationFolder
{
    /// <summary>
    /// Expands the configuration folder a provider is given (<c>config_dir</c>): a leading <c>~</c> is the home folder,
    /// a backslash is a separator on every system, and a relative path is made full. Blank is no folder of its own.
    /// </summary>
    /// <param name="value">The folder as the configuration writes it.</param>
    /// <param name="home">The home folder.</param>
    /// <returns>The full path of the folder, or null when <paramref name="value"/> is blank.</returns>
    /// <exception cref="ArgumentException">The folder is not a valid path.</exception>
    public static string? ExpandConfigDirectory(string? value, string? home)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(ExpandHome(value, home)));
    }

    internal static string ExpandHome(string value, string? home)
    {
        var path = value.Trim();

        // A configuration written on Windows (`~\.claude-business\`) names the same folder on macOS and Linux, where a
        // backslash would otherwise be part of a file name.
        if (!OperatingSystem.IsWindows())
        {
            path = path.Replace('\\', '/');
        }

        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(home))
            {
                throw new ArgumentException($"The folder '{path}' starts with ~ and the home folder is not known.", nameof(home));
            }

            path = Path.Combine(home, path[1..].TrimStart('/', '\\'));
        }

        return path;
    }
}
