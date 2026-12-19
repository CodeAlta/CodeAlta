namespace CodeAlta.Core.IO;

/// <summary>
/// Checks that a path and every folder between it and a trusted root are real entries rather than symbolic links or
/// junctions, so a catalog read, write or delete inside a project or profile root cannot be redirected outside it.
/// </summary>
public static class LinkFreePath
{
    /// <summary>
    /// Verifies that neither <paramref name="path"/> nor any ancestor strictly below <paramref name="root"/> is a
    /// reparse point (symbolic link or junction).
    /// </summary>
    /// <param name="root">The trusted root folder; links at or above it are not rejected.</param>
    /// <param name="path">The file or directory path below <paramref name="root"/> to inspect.</param>
    /// <param name="message">Optional error message used if a link is detected.</param>
    /// <exception cref="ArgumentException"><paramref name="root"/> or <paramref name="path"/> is blank.</exception>
    /// <exception cref="UnauthorizedAccessException">A component strictly below <paramref name="root"/> is a link or lies outside <paramref name="root"/>.</exception>
    public static void Check(string root, string path, string? message = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(full, top, comparison)
            && !full.StartsWith(Path.EndsInDirectorySeparator(top) ? top : top + Path.DirectorySeparatorChar, comparison))
        {
            throw new UnauthorizedAccessException(message ?? "The path lies outside its allowed root folder.");
        }

        for (var component = full; component.Length > top.Length; component = Path.GetDirectoryName(component)!)
        {
            try
            {
                if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException(message ?? "This file is not read or written through a link.");
                }
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }
}
