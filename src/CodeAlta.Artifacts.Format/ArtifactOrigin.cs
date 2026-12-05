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
        // As the disk spells it: one folder has one spelling there, whatever the case or the composition of the letters it is asked by.
        var physical = PhysicalPath.AsStored(Path.TrimEndingDirectorySeparator(PhysicalPath.Resolve(Path.GetFullPath(folder))));
        var hash = HMACSHA256.HashData(profileSecret, Encoding.UTF8.GetBytes("codealta.artifact.origin.v1\n" + physical));
        return Convert.ToHexStringLower(hash.AsSpan(0, Length / 2));
    }
}
