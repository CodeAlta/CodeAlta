using System.Security.Cryptography;
using System.Text;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>
/// The origin the page of an artifact is shown on. Each copy of an artifact has its own, so that no two pages share
/// the storage a browser keeps per origin. The origin comes from where the copy is on this computer and from a secret
/// of the profile: nothing the artifact holds takes part, so an artifact cannot choose its origin, nor guess the
/// origin of another one, and two copies with the same identity are still apart.
/// </summary>
public static class ArtifactOrigin
{
    /// <summary>The length of an origin, in hexadecimal digits.</summary>
    public const int Length = 32;

    /// <summary>The shortest secret of a profile, in bytes.</summary>
    public const int MinimumSecretLength = 16;

    /// <summary>Computes the origin of a copy of an artifact.</summary>
    /// <param name="profileSecret">A secret of the profile, random and kept for as long as the profile.</param>
    /// <param name="folder">The folder of the copy. A link in its path is followed, so that two ways to the same folder give one origin.</param>
    /// <returns>The origin: <see cref="Length"/> lowercase hexadecimal digits, usable as the host of a URL.</returns>
    /// <exception cref="ArgumentException">The secret is too short, or the folder is empty.</exception>
    /// <exception cref="IOException">The path goes through too many links, or a folder on the way could not be read.</exception>
    public static string Compute(ReadOnlySpan<byte> profileSecret, string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        if (profileSecret.Length < MinimumSecretLength) throw new ArgumentException($"The secret of the profile has at least {MinimumSecretLength} bytes.", nameof(profileSecret));
        var physical = AsStored(Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(Path.GetFullPath(folder))));
        var hash = HMACSHA256.HashData(profileSecret, Encoding.UTF8.GetBytes("codealta.artifact.origin.v1\n" + physical));
        return Convert.ToHexStringLower(hash.AsSpan(0, Length / 2));
    }

    // The path as the disk spells it, name by name: one folder has one spelling there, whatever the case or the
    // composition of the letters it is asked by, and two folders a volume keeps apart stay two. A part of the path that
    // does not exist is kept as it is written.
    private static string AsStored(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return path;
        var current = root;
        foreach (var name in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, Stored(current, name));
        }

        return current;
    }

    private static string Stored(string parent, string name)
    {
        try
        {
            string? folded = null;
            var key = Fold(name);
            foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
            {
                var stored = Path.GetFileName(entry);
                if (string.Equals(stored, name, StringComparison.Ordinal)) return stored;
                // Another spelling of the name is the entry only when a single one answers to it, and the system agrees.
                if (Fold(stored) != key) continue;
                if (folded is not null) return name;
                folded = stored;
            }

            return folded is not null && Directory.Exists(Path.Combine(parent, name)) ? folded : name;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return name;
        }
    }

    private static string Fold(string name) => name.Normalize(NormalizationForm.FormC).ToUpperInvariant();
}
