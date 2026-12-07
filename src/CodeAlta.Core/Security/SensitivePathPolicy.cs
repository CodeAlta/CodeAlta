using System.Collections.Frozen;

namespace CodeAlta.Core.Security;

/// <summary>
/// Provider-neutral policy identifying sensitive credential files and directories that must never be
/// loaded into agent prompts or instruction imports.
/// </summary>
public static class SensitivePathPolicy
{
    /// <summary>File basenames that hold secrets or credentials.</summary>
    public static readonly FrozenSet<string> SecretFileNames = new[]
    {
        ".env",
        ".npmrc",
        ".pypirc",
        ".netrc",
        ".git-credentials",
        "id_rsa",
        "id_dsa",
        "id_ecdsa",
        "id_ed25519",
        "credentials",
        "credentials.json",
        "secrets.json",
        "secrets.toml",
        "known_hosts",
        "application_default_credentials.json",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>File extensions that hold private keys or keystores.</summary>
    public static readonly FrozenSet<string> SecretExtensions = new[]
    {
        ".pem",
        ".key",
        ".pfx",
        ".p12",
        ".kdbx",
        ".keystore",
        ".jks",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Single-segment credential directories.</summary>
    public static readonly FrozenSet<string> SecretDirectories = new[]
    {
        ".ssh",
        ".gnupg",
        ".aws",
        ".azure",
        ".kube",
        ".docker",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> names a secret file, private key,
    /// credential directory, or sensitive CodeAlta configuration/data file that must not be read as an instruction document.
    /// </summary>
    /// <param name="path">Logical or physical path to inspect.</param>
    /// <param name="userCodeAltaRoot">Optional user CodeAlta root (e.g. <c>~/.alta</c>), where only <c>AGENTS.md</c> is an intended instruction location.</param>
    public static bool IsProtectedInstructionPath(string path, string? userCodeAltaRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var fileName = Path.GetFileName(path);
        if (!string.IsNullOrEmpty(fileName))
        {
            if (SecretFileNames.Contains(fileName)) return true;
            if (fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
            var ext = Path.GetExtension(fileName);
            if (!string.IsNullOrEmpty(ext) && SecretExtensions.Contains(ext)) return true;
        }

        var parts = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var segment = parts[i];
            if (SecretDirectories.Contains(segment)) return true;

            // Cloud & CLI credential directories under ~/.config/ (e.g. ~/.config/gh, ~/.config/gcloud).
            if (string.Equals(segment, ".config", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length &&
                (string.Equals(parts[i + 1], "gh", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parts[i + 1], "gcloud", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            // `.alta` contains credentials, sessions, config.toml, and local secrets:
            // allow ONLY intended instruction locations (`.alta/rules/...`, `.alta/AGENTS.md`, `.alta/AGENTS.local.md`, or inside `.alta/worktrees/<repo>/<name>/...`).
            if (string.Equals(segment, ".alta", StringComparison.OrdinalIgnoreCase))
            {
                if (IsWorktreeSegment(parts, i))
                {
                    // Jump past `.alta/worktrees/<repo>/<name>` and keep checking the inner path segments.
                    i += 3;
                    continue;
                }

                if (i + 1 < parts.Length && string.Equals(parts[i + 1], "rules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (i + 1 == parts.Length - 1 &&
                    (string.Equals(parts[i + 1], "AGENTS.md", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(parts[i + 1], "AGENTS.local.md", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                return true;
            }
        }

        // Also guard non-default custom CodeAlta global roots (separate profiles placed outside `.alta`).
        if (!string.IsNullOrWhiteSpace(userCodeAltaRoot))
        {
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userCodeAltaRoot));
            string full;
            try
            {
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return true;
            }

            if (full.StartsWith(root + Path.DirectorySeparatorChar, comparison))
            {
                var rel = Path.GetRelativePath(root, full);
                var relParts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                var isAllowedUserInstruction =
                    (relParts.Length == 1 && (string.Equals(relParts[0], "AGENTS.md", StringComparison.OrdinalIgnoreCase) || string.Equals(relParts[0], "AGENTS.local.md", StringComparison.OrdinalIgnoreCase))) ||
                    (relParts.Length >= 2 && string.Equals(relParts[0], "rules", StringComparison.OrdinalIgnoreCase)) ||
                    (relParts.Length >= 4 && string.Equals(relParts[0], "worktrees", StringComparison.OrdinalIgnoreCase));
                if (!isAllowedUserInstruction) return true;
            }
        }

        return false;
    }

    private static bool IsWorktreeSegment(string[] parts, int altaIndex)
        => altaIndex + 3 < parts.Length &&
           string.Equals(parts[altaIndex + 1], "worktrees", StringComparison.OrdinalIgnoreCase);
}
