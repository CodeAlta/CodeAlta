using System.Collections.Frozen;
using System.Runtime.InteropServices;

namespace CodeAlta.CodexAppServer;

/// <summary>The package of the Codex app-server of one platform in a release of Codex on GitHub.</summary>
/// <param name="Target">The target Codex names the platform with, such as <c>aarch64-apple-darwin</c>.</param>
/// <param name="Size">The size of the package, in bytes.</param>
/// <param name="Sha256">The SHA-256 of the package, in lowercase hexadecimal, as the <c>digest</c> of the asset gives it.</param>
public sealed record CodexAppServerPackage(string Target, long Size, string Sha256)
{
    /// <summary>Gets the name of the package in the release.</summary>
    public string FileName => $"codex-app-server-package-{Target}.tar.gz";
}

/// <summary>
/// The release of Codex this build of CodeAlta is tested with: the latest stable release when it was pinned, never a
/// pre-release. Its standalone <c>codex-app-server</c> package is downloaded the first time a provider needs it, into
/// a cache shared by the normal and the developer instance.
/// </summary>
/// <remarks>
/// Bumping the pin is a step of the release: the latest stable tag
/// (<c>gh release list -R openai/codex --exclude-pre-releases --limit 1</c>), the size and the <c>digest</c> of each
/// <c>codex-app-server-package-&lt;target&gt;.tar.gz</c> asset (<c>gh release view &lt;tag&gt; -R openai/codex --json assets</c>),
/// the protocol types generated again at that tag, then the live tests.
/// </remarks>
public static class CodexPinnedRelease
{
    /// <summary>The version of Codex CodeAlta runs.</summary>
    public const string Version = "0.180.0";

    /// <summary>The tag of the release in the Codex repository.</summary>
    public const string Tag = "rust-v" + Version;

    /// <summary>The name of the file that marks a complete installation in its folder.</summary>
    public const string MarkerFileName = "codealta-codex-app-server.json";

    /// <summary>The name of the file of the package that describes it.</summary>
    public const string PackageManifestFileName = "codex-package.json";

    private const string ReleaseAddress = "https://github.com/openai/codex/releases/download/" + Tag + "/";

    private static readonly FrozenDictionary<string, CodexAppServerPackage> PackagesByTarget = new CodexAppServerPackage[]
    {
        new("aarch64-apple-darwin", 140_043_428, "7ccbc8fe7dee6e607b6c112327a1462c794f4a494eb3ce5f8d8a2b3764c43588"),
        new("x86_64-apple-darwin", 151_529_498, "cc067ea3b7eb44755eb0f1bdfd7181189f2f9982aa189924bd3eca27cf958fff"),
        new("aarch64-unknown-linux-musl", 153_053_131, "0b32b8f991453c5fd558e357eead3db600e8933c17d62c206a40e3c7cdcfae88"),
        new("x86_64-unknown-linux-musl", 151_380_250, "16c2e25259ffa3d225efabef97df62222e121c37f0c14e25e08d98d0c1ef6351"),
        new("aarch64-pc-windows-msvc", 154_270_842, "7e1503dc5f50ec1d139ecb082b866bb35b2fe5a685d687ecda8e005782ce761e"),
        new("x86_64-pc-windows-msvc", 167_176_258, "08bea6b41148358cae01a29158ad0019dc5423080c972c6ec5a83a259276a9f4"),
    }.ToFrozenDictionary(static package => package.Target, StringComparer.Ordinal);

    /// <summary>Gets the packages of the pinned release, one per platform.</summary>
    public static IReadOnlyCollection<CodexAppServerPackage> Packages => PackagesByTarget.Values;

    /// <summary>Gets the package of a target.</summary>
    /// <param name="target">A target such as <c>x86_64-pc-windows-msvc</c>, or <see langword="null"/>.</param>
    /// <returns>The package, or <see langword="null"/> when Codex has none for it.</returns>
    public static CodexAppServerPackage? FindPackage(string? target)
        => target is not null && PackagesByTarget.TryGetValue(target, out var package) ? package : null;

    /// <summary>Gets the address a package of the pinned release is downloaded from.</summary>
    /// <param name="package">The package.</param>
    /// <returns>Its address in the GitHub release.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="package"/> is null.</exception>
    public static Uri AddressOf(CodexAppServerPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return new Uri(ReleaseAddress + package.FileName);
    }

    /// <summary>
    /// Gets the target of this computer: the architecture of the system, not of this process. Linux uses the static
    /// musl build, which runs on every distribution.
    /// </summary>
    /// <returns>The target, or <see langword="null"/> on a platform Codex is not built for.</returns>
    public static string? CurrentTarget()
    {
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x86_64",
            Architecture.Arm64 => "aarch64",
            _ => null,
        };
        if (architecture is null)
        {
            return null;
        }

        if (OperatingSystem.IsWindows()) return architecture + "-pc-windows-msvc";
        if (OperatingSystem.IsMacOS()) return architecture + "-apple-darwin";
        if (OperatingSystem.IsLinux()) return architecture + "-unknown-linux-musl";
        return null;
    }

    /// <summary>Gets the folder the pinned package of a target is installed in.</summary>
    /// <param name="root">The folder of the Codex app-server in the cache of CodeAlta.</param>
    /// <param name="target">The target.</param>
    /// <returns><c>&lt;root&gt;/&lt;version&gt;/&lt;target&gt;</c>.</returns>
    /// <exception cref="ArgumentException">An argument is null or blank.</exception>
    public static string GetInstallDirectory(string root, string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        return Path.Combine(root, Version, target);
    }

    /// <summary>Gets the name of the executable of the app-server on this system.</summary>
    public static string ExecutableName => OperatingSystem.IsWindows() ? "codex-app-server.exe" : "codex-app-server";
}
