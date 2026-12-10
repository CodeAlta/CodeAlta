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
    public const string Version = "1.0.124";

    /// <summary>Gets the runtime version declared by the restored Copilot SDK.</summary>
    internal static string SdkVersion => SdkCopilotCliVersion;

    /// <summary>The name of the file that marks a complete installation in its folder.</summary>
    public const string MarkerFileName = "codealta-copilot-runtime.json";

    private const string ReleaseAddress = "https://github.com/github/copilot-cli/releases/download/v" + Version + "/";

    private static readonly FrozenDictionary<string, CopilotRuntimePackage> PackagesByPlatform = new CopilotRuntimePackage[]
    {
        new("darwin-arm64", 128_702_947, "119a8f5f0648a500baa74a055519519279c20999e1a465a580e926f8e4412718"),
        new("darwin-x64", 134_040_364, "24ea1bc436941ca4cf996cc2cfef14cde550352f8c7bb35c25e396cdd71a4adb"),
        new("linux-arm64", 133_328_713, "b49189854654692e2f9b6fcc03a45bc86fd798527a656b6e949f36551addbd7d"),
        new("linux-x64", 138_928_053, "70d45cf4c5a45f5c17d6801cc1571059e0446fb3536c5886c1f26f0c11b34458"),
        new("linuxmusl-arm64", 124_696_652, "90752080178f2b608def7f4f05c864b7313c3ad763d599bb2f77c5f4eb4b7574"),
        new("linuxmusl-x64", 139_004_801, "9435b4db8fa7c9ac61bd9b227d3d7586a4642327ba5892442832f92693e2056c"),
        new("win32-arm64", 124_042_081, "4378332e24b8aaef5224f16e8b49272eb862595961eb0c758bc8b8b99cfd9ff3"),
        new("win32-x64", 117_175_853, "59db2e4d89fb0ef3416492ae8105aa1b748ab560c513d3d18d3ad71af02201cb"),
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
