using System.Security.Cryptography;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>
/// The secret of a profile from which the origins of its artifacts are made (<see cref="ArtifactOrigin.Compute"/>):
/// <c>artifacts/origin.key</c> under the folder of the user. It keeps an artifact from choosing its origin, and so from
/// reading what the page of another copy stored. It protects nothing else, and is not shown to a page.
/// </summary>
public static class ArtifactOriginSecret
{
    /// <summary>The length of the secret, in bytes.</summary>
    public const int Length = 32;

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Gets the file of the secret under the folder of the user.</summary>
    /// <param name="globalRoot">The folder of the user (<c>~/.alta</c>).</param>
    /// <returns>The path of the file.</returns>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is empty.</exception>
    public static string PathOf(string globalRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(globalRoot);
        return Path.Combine(globalRoot, "artifacts", "origin.key");
    }

    /// <summary>
    /// Reads the secret of the profile, and creates it the first time. Two CodeAlta that start together read the same
    /// one. A file that is not a secret is replaced: the pages of the artifacts then start with empty storage.
    /// </summary>
    /// <param name="globalRoot">The folder of the user (<c>~/.alta</c>).</param>
    /// <returns>The secret.</returns>
    /// <exception cref="ArgumentException"><paramref name="globalRoot"/> is empty.</exception>
    /// <exception cref="TimeoutException">Another CodeAlta held the file for too long.</exception>
    /// <exception cref="IOException">The file cannot be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    public static byte[] LoadOrCreate(string globalRoot)
    {
        var path = PathOf(globalRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var held = LockFile.Acquire(path + ".lock", LockTimeout);
        if (SafeFile.ReadAllBytes(path) is { Length: Length } existing) return existing;
        var secret = RandomNumberGenerator.GetBytes(Length);
        // Written beside its place as a file of the user alone, where the system has such a thing to say, then put in
        // its place: it is never a file others can read, not even for an instant.
        var staged = path + ".new-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(staged, options))
            {
                stream.Write(secret);
                stream.Flush(flushToDisk: true);
            }

            File.Move(staged, path, overwrite: true);
        }
        finally
        {
            File.Delete(staged);
        }

        return secret;
    }
}
