namespace CodeAlta.Artifacts;

/// <summary>
/// The paths inside an artifact: relative, with forward slashes, and safe on every system an artifact is unpacked on.
/// </summary>
public static class ArtifactPath
{
    /// <summary>The longest path inside an artifact.</summary>
    public const int MaximumLength = 1024;

    /// <summary>The prefix of the paths the host serves and never stores in an artifact.</summary>
    public const string HostPrefix = "_codealta";

    /// <summary>The file beside an unpacked artifact in which the host keeps where it came from. It is never packed or served.</summary>
    public const string SourceFileName = ".source.json";

    // The folders of an artifact whose content the core gives a meaning to. Every other path is the type's.
    private static readonly string[] ReservedFolders = ["card", "design-system", "review", "plugin", "vendor", HostPrefix];

    // What an artifact never carries, at any depth. The folders and the files of settings are those the sessions of a
    // project may not write (AgentWriteGuard, ProjectManifest), with the other version-control folders; the secrets
    // are those the browser tools never serve (BrowserFiles.IsSecret). Step 1.4 of the plan of the artifact core
    // replaces these copies with one API shared by the three.
    private static readonly string[] SettingsFolders = [".git", ".hg", ".svn", ".alta", ".claude", ".codex", ".copilot", ".gemini", ".vscode", ".cursor"];
    private static readonly string[] SettingsFiles = ["AGENTS.md", "CLAUDE.md", ".mcp.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "nuget.config"];
    private static readonly string[] SecretFiles = [".env", ".npmrc", ".netrc"];
    private static readonly string[] SecretExtensions = [".pem", ".key", ".pfx", ".p12", ".kdbx"];
    private static readonly string[] ProgramExtensions = [".dll", ".exe", ".so", ".dylib", ".bat", ".cmd", ".ps1", ".sh"];

    // The names Windows keeps for devices, with or without an extension.
    private static readonly string[] DeviceNames =
    [
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>
    /// Says whether a path can name a file of an artifact: relative, with forward slashes only, no empty, <c>.</c> or
    /// <c>..</c> segment, no control character, colon or backslash, no segment that ends with a dot or a space, and no
    /// device name of Windows.
    /// </summary>
    /// <param name="path">The path, as written in a manifest or in a zip.</param>
    /// <returns>Whether the path is safe.</returns>
    public static bool IsSafe(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaximumLength || path[0] == '/' || path[^1] == '/') return false;
        var rest = path.AsSpan();
        while (!rest.IsEmpty)
        {
            var slash = rest.IndexOf('/');
            var segment = slash < 0 ? rest : rest[..slash];
            rest = slash < 0 ? [] : rest[(slash + 1)..];
            if (!IsSafeSegment(segment)) return false;
        }

        return true;
    }

    /// <summary>Says whether a safe path is in one of the folders the core gives a meaning to, or is the manifest.</summary>
    /// <param name="path">A path <see cref="IsSafe"/> accepts.</param>
    /// <returns>Whether the core, and not the type, owns the path.</returns>
    public static bool IsReserved(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Equals(ArtifactManifest.FileName, StringComparison.OrdinalIgnoreCase) || path.Equals(SourceFileName, StringComparison.OrdinalIgnoreCase)) return true;
        return FirstSegment(path) is { } first && ReservedFolders.Contains(first, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Says whether a safe path is inside a folder of the artifact.</summary>
    /// <param name="path">A path <see cref="IsSafe"/> accepts.</param>
    /// <param name="folder">The name of the folder, at the root of the artifact.</param>
    /// <returns>Whether the path is a file under that folder.</returns>
    public static bool IsUnder(string path, string folder)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return path.Length > folder.Length + 1 && path[folder.Length] == '/' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Says why a safe path cannot be a file of an artifact: it is a file that git, a coding agent, a build or a tool
    /// reads as settings, instructions or code, a file that holds secrets, or a program.
    /// </summary>
    /// <param name="path">A path <see cref="IsSafe"/> accepts.</param>
    /// <returns>The reason, for a person; null when the file may be part of an artifact.</returns>
    public static string? ForbiddenReason(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var segments = path.Split('/');
        var name = segments[^1];
        if (segments[0].Equals(HostPrefix, StringComparison.OrdinalIgnoreCase)) return $"`{HostPrefix}/` is kept for what CodeAlta serves to a page.";
        if (name.Equals(SourceFileName, StringComparison.OrdinalIgnoreCase)) return $"`{SourceFileName}` is the file CodeAlta keeps beside an artifact it unpacked.";
        if (segments.FirstOrDefault(static segment => SettingsFolders.Contains(segment, StringComparer.OrdinalIgnoreCase)) is { } folder)
            return $"`{folder}` is a folder that a tool reads its settings from.";
        if (SettingsFiles.Contains(name, StringComparer.OrdinalIgnoreCase) || (segments.Length >= 2 && segments[^2].Equals(".github", StringComparison.OrdinalIgnoreCase) && name.Equals("mcp.json", StringComparison.OrdinalIgnoreCase)))
            return $"`{name}` is a file that a coding agent or a build reads as instructions or settings.";
        if (SecretFiles.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) || SecretExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
            return $"`{name}` is a file that holds secrets.";
        return ProgramExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) ? $"`{name}` is a program: an artifact carries pages and C# source, never a binary or a script of the system." : null;
    }

    private static string? FirstSegment(string path)
    {
        var slash = path.IndexOf('/');
        return slash < 0 ? null : path[..slash];
    }

    private static bool IsSafeSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty || segment is "." or ".." || segment[^1] is '.' or ' ') return false;
        foreach (var character in segment)
        {
            if (char.IsControl(character) || character is '\\' or ':') return false;
        }

        var dot = segment.IndexOf('.');
        var stem = dot < 0 ? segment : segment[..dot];
        foreach (var device in DeviceNames)
        {
            if (stem.Equals(device, StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }
}
