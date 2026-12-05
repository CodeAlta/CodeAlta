using System.Collections.Frozen;
using System.Runtime.InteropServices;

namespace CodeAlta.Agent.Copilot;

/// <summary>The package of the Copilot runtime of one platform in a release of the Copilot CLI on GitHub.</summary>
/// <param name="Platform">The platform the release names it with, such as <c>win32-x64</c> or <c>darwin-arm64</c>.</param>
/// <param name="Size">The size of the package, in bytes.</param>
/// <param name="Sha256">The SHA-256 of the package, in lowercase hexadecimal, as the <c>digest</c> of the asset gives it.</param>
public sealed record CopilotRuntimePackage(string Platform, long Size, string Sha256)
{
    /// <summary>Gets the name of the package in the release.</summary>
    public string FileName => $"github-copilot-{CopilotPinnedRuntime.Version}-{Platform}.tgz";
}

/// <summary>
/// The release of the Copilot runtime that the Copilot SDK of this build pins (<c>CopilotCliVersion</c> of
/// <c>Microsoft.Copilot.SDK.props</c>). CodeAlta does not ship it: it downloads it the first time a Copilot provider
/// needs the managed settings of its account, into a cache shared by the normal and the developer instance.
/// </summary>
/// <remarks>
/// Bumping the SDK bumps this pin: the version of its props file, then the size and the <c>digest</c> of each
/// <c>github-copilot-&lt;version&gt;-&lt;platform&gt;.tgz</c> asset
/// (<c>gh release view v&lt;version&gt; -R github/copilot-cli --json assets</c>).
/// </remarks>
public static partial class CopilotPinnedRuntime
{
    /// <summary>The version of the Copilot runtime CodeAlta runs.</summary>
    public const string Version = "1.0.117";

    /// <summary>Gets the runtime version declared by the restored Copilot SDK.</summary>
    internal static string SdkVersion => SdkCopilotCliVersion;

    /// <summary>The name of the file that marks a complete installation in its folder.</summary>
    public const string MarkerFileName = "codealta-copilot-runtime.json";

    private const string ReleaseAddress = "https://github.com/github/copilot-cli/releases/download/v" + Version + "/";

    private static readonly FrozenDictionary<string, CopilotRuntimePackage> PackagesByPlatform = new CopilotRuntimePackage[]
    {
        new("darwin-arm64", 117_438_484, "ab9cbf77070712e4cd6ba71dc96cf56102425acf31f72a79f4e6c4f1050e0c72"),
        new("darwin-x64", 124_420_808, "e623c9396eff4f7c82dc690eb943b2e8093ff9982a2e8f1958bd46e621bc6e54"),
        new("linux-arm64", 120_288_216, "d548560166da2f6d1f57d78048025e5c3115c18061e5814c4a67d438481e4b5b"),
        new("linux-x64", 125_523_417, "08028767179c283df82d1ca8b0eb8004e6ac8ea9e9a5d2b9b82d52dd7b9b837e"),
        new("linuxmusl-arm64", 116_907_627, "7849d5e9170040572f659bee94105478e9ddac60c347fafd6d526325d3da65c8"),
        new("linuxmusl-x64", 130_919_763, "b25690ab04f8ae62aba9811fe903d7a46ea16b60477f69e5724f018c2f70c18d"),
        new("win32-arm64", 116_964_425, "565f3b7f4812757504d40f3b8819d47744e4aa46f249276dcbda3ce6311c6fd8"),
        new("win32-x64", 110_305_888, "444a124fc7316410e0359f3318741663fb8b682039db31f5f44301b19be38331"),
    }.ToFrozenDictionary(static package => package.Platform, StringComparer.Ordinal);

    /// <summary>Gets the packages of the pinned release, one per platform.</summary>
    public static IReadOnlyCollection<CopilotRuntimePackage> Packages => PackagesByPlatform.Values;

    /// <summary>Gets the name of the runtime's entry point on this system, beside which <c>runtime.node</c> lies.</summary>
    public static string ExecutableName => OperatingSystem.IsWindows() ? "copilot-runtime.exe" : "copilot-runtime";

    /// <summary>Gets the package of a platform.</summary>
    /// <param name="platform">A platform such as <c>win32-x64</c>, or <see langword="null"/>.</param>
    /// <returns>The package, or <see langword="null"/> when the release has none for it.</returns>
    public static CopilotRuntimePackage? FindPackage(string? platform)
        => platform is not null && PackagesByPlatform.TryGetValue(platform, out var package) ? package : null;

    /// <summary>Gets the address a package of the pinned release is downloaded from.</summary>
    /// <param name="package">The package.</param>
    /// <returns>Its address in the GitHub release.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="package"/> is null.</exception>
    public static Uri AddressOf(CopilotRuntimePackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return new Uri(ReleaseAddress + package.FileName);
    }

    /// <summary>
    /// Gets the platform of this computer: the architecture of the system, not of this process; on Linux, the musl
    /// build where the system's C library is musl.
    /// </summary>
    /// <returns>The platform, or <see langword="null"/> on a platform the release has no package for.</returns>
    public static string? CurrentPlatform()
    {
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        if (architecture is null) return null;
        if (OperatingSystem.IsWindows()) return "win32-" + architecture;
        if (OperatingSystem.IsMacOS()) return "darwin-" + architecture;
        if (OperatingSystem.IsLinux()) return (RuntimeInformation.RuntimeIdentifier.StartsWith("linux-musl", StringComparison.Ordinal) ? "linuxmusl-" : "linux-") + architecture;
        return null;
    }

    /// <summary>Gets the folder the pinned package of a platform is installed in.</summary>
    /// <param name="root">The folder of the Copilot runtime in the cache of CodeAlta.</param>
    /// <param name="platform">The platform.</param>
    /// <returns><c>&lt;root&gt;/&lt;version&gt;/&lt;platform&gt;</c>.</returns>
    /// <exception cref="ArgumentException">An argument is null or blank.</exception>
    public static string GetInstallDirectory(string root, string platform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);
        return Path.Combine(root, Version, platform);
    }
}
