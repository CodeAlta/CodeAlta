using System.Globalization;
using System.Text;

namespace CodeAlta.Artifacts;

/// <summary>
/// The name of an artifact where it needs one that every system accepts: the folder it is unpacked in and its zip,
/// <c>name.alta-artifact.zip</c>. It is made of lowercase letters, digits and hyphens.
/// </summary>
public static class ArtifactName
{
    /// <summary>The longest name.</summary>
    public const int MaximumLength = 64;

    /// <summary>The name of an artifact whose title gives none.</summary>
    public const string Default = "artifact";

    /// <summary>
    /// Says whether a text is a name: 1 to 64 lowercase letters, digits and hyphens, with no hyphen at an end or twice
    /// in a row, and not a name a system keeps for a device.
    /// </summary>
    /// <param name="name">The text.</param>
    /// <returns>Whether it is a name.</returns>
    public static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaximumLength || name[0] == '-' || name[^1] == '-') return false;
        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];
            if (character == '-' ? name[index - 1] == '-' : character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9'))) return false;
        }

        return ArtifactPath.IsSafe(name);
    }

    /// <summary>Makes a name from the title of an artifact: its letters without their accents, in lowercase, and a hyphen for everything else.</summary>
    /// <param name="title">The title.</param>
    /// <returns>A name; <see cref="Default"/> when the title has no letter or digit of the Latin alphabet.</returns>
    public static string FromTitle(string? title)
    {
        var builder = new StringBuilder(MaximumLength);
        foreach (var character in (title ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (builder.Length == MaximumLength) break;
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            var lower = char.ToLowerInvariant(character);
            if (lower is (>= 'a' and <= 'z') or (>= '0' and <= '9')) builder.Append(lower);
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }

        while (builder.Length > 0 && builder[^1] == '-') builder.Length--;
        if (builder.Length == 0) return Default;
        var name = builder.ToString();
        // `con`, `nul` and the like are names of devices on Windows: such a title keeps its word behind the default name.
        return ArtifactPath.IsSafe(name) ? name : Default + "-" + name;
    }

    /// <summary>Gives the file name of the zip of an artifact.</summary>
    /// <param name="name">The name of the artifact.</param>
    /// <returns>The file name, such as <c>q4-metrics.alta-artifact.zip</c>.</returns>
    /// <exception cref="ArgumentException">The text is not a name.</exception>
    public static string ToZipFileName(string name)
        => IsValid(name) ? name + ArtifactArchive.FileSuffix : throw new ArgumentException($"'{name}' is not the name of an artifact: lowercase letters, digits and hyphens.", nameof(name));

    /// <summary>Reads the name of an artifact from the file name of its zip.</summary>
    /// <param name="fileName">A file name or a path.</param>
    /// <param name="name">Receives the name. A zip whose own name is no valid name gets one made from it.</param>
    /// <returns>Whether the file is named as the zip of an artifact.</returns>
    public static bool TryFromZipFileName(string? fileName, out string name)
    {
        name = Default;
        var file = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(file) || file.Length <= ArtifactArchive.FileSuffix.Length || !file.EndsWith(ArtifactArchive.FileSuffix, StringComparison.OrdinalIgnoreCase)) return false;
        name = FromTitle(file[..^ArtifactArchive.FileSuffix.Length]);
        return true;
    }
}
