using System.Globalization;
using System.Text;
using CodeAlta.Core.IO;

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

    /// <summary>The folder at the root of an artifact where materialized inputs from other artifacts are kept.</summary>
    public const string InputsFolder = "inputs";

    /// <summary>The file beside an unpacked artifact in which the host keeps where it came from. It is never packed or served.</summary>
    public const string SourceFileName = ".source.json";

    // The folders of an artifact whose content the core gives a meaning to. Every other path is the type's.
    private static readonly string[] ReservedFolders = ["card", InputsFolder, "review", "plugin", "vendor", HostPrefix];

    // What an artifact never carries, at any depth. A name that starts with a dot is refused whole: the folders and the
    // files tools read as settings or secrets are nearly all such names (`.git`, `.github`, `.vscode`, `.env`, `.npmrc`,
    // `.ssh`, `.cursorrules`). The lists below are the names without a dot: the instruction files of coding agents, what
    // a build reads by itself, the files of keys, and what a system runs. They copy names that AgentWriteGuard,
    // AgentInstructionFileReader and BrowserFiles hold for their own checks: one shared list is still to make.
    private static readonly string[] InstructionFiles = ["AGENTS.md", "AGENTS.override.md", "CLAUDE.md", "CLAUDE.local.md", "GEMINI.md"];
    private static readonly string[] BuildFiles = ["Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props", "MSBuild.rsp", "global.json", "nuget.config", "dotnet-tools.json"];
    private static readonly string[] BuildExtensions = [".csproj", ".fsproj", ".vbproj", ".proj", ".sln", ".slnx", ".props", ".targets", ".rsp"];
    // (The files a page of the browser never gets are the same, in a list of its own: `BrowserFiles`, which references
    // nothing of the host. A test keeps the two alike.)
    internal static readonly string[] SecretFiles = ["id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "credentials", "known_hosts"];
    internal static readonly string[] SecretExtensions = [".pem", ".key", ".pfx", ".p12", ".kdbx", ".keystore", ".jks"];
    private static readonly string[] ProgramExtensions =
    [
        ".dll", ".exe", ".com", ".msi", ".scr", ".so", ".dylib", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".sh", ".bash", ".zsh", ".vbs", ".vbe", ".hta", ".lnk",
        ".wsf", ".reg", ".command", ".tool", ".pkg", ".dmg", ".app", ".jar", ".apk", ".deb", ".rpm",
    ];

    // The names Windows keeps for devices, with or without an extension.
    private static readonly string[] DeviceNames =
    [
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3", "CONIN$", "CONOUT$", "CLOCK$",
    ];

    // The longest name of a file or of a folder, in UTF-8 bytes, that every file system takes.
    private const int MaximumSegmentBytes = 255;

    /// <summary>
    /// Says whether a path can name a file of an artifact on every system: relative, with forward slashes only, no
    /// empty, <c>.</c> or <c>..</c> segment, no control or invisible character, none of <c>\ : &lt; &gt; " | ? *</c>, no
    /// segment that ends with a dot or a space or is longer than a file system takes, and no device name of Windows.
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
    /// Gives the full path of a file of an artifact folder, after checking that the system reaches it inside that folder:
    /// a link in the folder that points outside of it is not followed by whoever writes the files of an artifact.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="path">A path <see cref="IsSafe"/> accepts.</param>
    /// <returns>The full path of the file.</returns>
    /// <exception cref="ArgumentException">The path is not safe.</exception>
    /// <exception cref="IOException">A link along the path leaves the folder of the artifact.</exception>
    public static string Combine(string folder, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        if (!IsSafe(path)) throw new ArgumentException($"'{path}' is not a path inside an artifact.", nameof(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        // Both are resolved: the folder itself may be reached through a link, which is the choice of its owner.
        var physicalRoot = Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(root)) + Path.DirectorySeparatorChar;
        var physical = PhysicalPath.Resolve(full);
        if (physical.StartsWith(physicalRoot, StringComparison.Ordinal)) return full;
        // Under another spelling: the same folder where the volume does not tell the case of letters apart, and another
        // one where it does. The disk says which, name by name.
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && physical.StartsWith(physicalRoot, StringComparison.OrdinalIgnoreCase)
            && PhysicalPath.AsStored(physical).StartsWith(PhysicalPath.AsStored(Path.TrimEndingDirectorySeparator(physicalRoot)) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return full;
        }

        throw new IOException($"'{path}' goes through a link that leaves the folder of the artifact.");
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
        if (segments.FirstOrDefault(static segment => segment.StartsWith('.')) is { } hidden)
            return $"`{hidden}` starts with a dot: such names are the settings and the secrets of tools, and an artifact carries none.";
        if (InstructionFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) return $"`{name}` is a file that a coding agent reads as instructions.";
        if (BuildFiles.Contains(name, StringComparer.OrdinalIgnoreCase) || BuildExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
            return $"`{name}` is a file that a build reads as settings or as a project.";
        if (SecretFiles.Contains(name, StringComparer.OrdinalIgnoreCase) || SecretExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
            return $"`{name}` is a file that holds secrets.";
        // A shared library of Unix has its version after its extension: `libx.so.1.2`.
        return ProgramExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) || name.Contains(".so.", StringComparison.OrdinalIgnoreCase)
            ? $"`{name}` is a program: an artifact carries pages and C# source, never a binary or a script of the system."
            : null;
    }

    private static string? FirstSegment(string path)
    {
        var slash = path.IndexOf('/');
        return slash < 0 ? null : path[..slash];
    }

    private static bool IsSafeSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty || segment is "." or ".." || segment[^1] is '.' or ' ' || Encoding.UTF8.GetByteCount(segment) > MaximumSegmentBytes) return false;
        for (var index = 0; index < segment.Length; index++)
        {
            var character = segment[index];
            if (character is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*') return false;
            // A surrogate without its pair is no character at all.
            if (char.IsHighSurrogate(character) ? index + 1 >= segment.Length || !char.IsLowSurrogate(segment[index + 1]) : char.IsLowSurrogate(character) && (index == 0 || !char.IsHighSurrogate(segment[index - 1])))
                return false;
            // What is not shown, or changes the direction of what is shown, makes a name read as another one.
            if (CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        }

        // Windows takes the name of a device whatever follows its first dot, and whatever spaces end it.
        var dot = segment.IndexOf('.');
        var stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ');
        foreach (var device in DeviceNames)
        {
            if (stem.Equals(device, StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }
}
