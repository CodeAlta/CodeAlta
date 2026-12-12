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
    public const string Version = "0.177.3";

    /// <summary>The tag of the release in the Codex repository.</summary>
    public const string Tag = "rust-v" + Version;

    /// <summary>The name of the file that marks a complete installation in its folder.</summary>
    public const string MarkerFileName = "codealta-codex-app-server.json";

    /// <summary>The name of the file of the package that describes it.</summary>
    public const string PackageManifestFileName = "codex-package.json";

    private const string ReleaseAddress = "https://github.com/openai/codex/releases/download/" + Tag + "/";

    private static readonly FrozenDictionary<string, CodexAppServerPackage> PackagesByTarget = new CodexAppServerPackage[]
    {
        new("aarch64-apple-darwin", 135_286_555, "b3ac37367b48c7388b6814827e41089ab5dc65b44999e690de85b81f8df90084"),
        new("x86_64-apple-darwin", 146_585_570, "424be3b183cdb13bbe539de8dd28e568c614d2708d1e122ae62b8da1bd4a08a3"),
        new("aarch64-unknown-linux-musl", 148_117_486, "cce9f4fa29922d3444a7de1171368f2dc3dfd659cf733018bb09b5ac88c6c172"),
        new("x86_64-unknown-linux-musl", 146_491_059, "1a60babf6e4b62981a2e67e95c4404b2263a4c2b1ca4e5c5e6aa65108993b81d"),
        new("aarch64-pc-windows-msvc", 150_628_136, "97392dd949fc3d852e845c5d0e72c41a51e2330e48f60f2fd3f5501646045c62"),
        new("x86_64-pc-windows-msvc", 162_949_419, "2dd369cfcba5c45c9eac0e7190f470725a5583643e131830968d39d656a39943"),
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
