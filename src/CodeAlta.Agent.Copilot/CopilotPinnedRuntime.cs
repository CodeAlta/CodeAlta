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
    public const string Version = "1.0.121";

    /// <summary>Gets the runtime version declared by the restored Copilot SDK.</summary>
    internal static string SdkVersion => SdkCopilotCliVersion;

    /// <summary>The name of the file that marks a complete installation in its folder.</summary>
    public const string MarkerFileName = "codealta-copilot-runtime.json";

    private const string ReleaseAddress = "https://github.com/github/copilot-cli/releases/download/v" + Version + "/";

    private static readonly FrozenDictionary<string, CopilotRuntimePackage> PackagesByPlatform = new CopilotRuntimePackage[]
    {
        new("darwin-arm64", 125_714_511, "a6beab70c612af6f496a7061de32bf821e5b71a21ed3ee202504e10713216629"),
        new("darwin-x64", 130_984_351, "b74235a10ae060323f5b0930d364f03ad3dbf1116e6666e8d5c41b6f20f4da14"),
        new("linux-arm64", 130_268_360, "62dc5d93f229cf0c028b793a97eb12ec47cde8b87910e2989a0f5a94da2e2bfa"),
        new("linux-x64", 135_758_588, "05463c1cefb11e0c50b881033fe944c7a243cea3201c92973ebcc5f22cdbbecf"),
        new("linuxmusl-arm64", 121_583_943, "bf4856c7a8f07f71aaa13358d8f151dc0614b25274ee14ea52f33170919720dd"),
        new("linuxmusl-x64", 135_800_789, "53f724031c46f24d46d5550b3466c715f6da9113b372a8bd4846d3e066c979ed"),
        new("win32-arm64", 121_154_241, "800a639642f836a3a2a17079358e3ce4834a17fb9ad3e3d18f877043d97c1f32"),
        new("win32-x64", 114_564_065, "86d86a0cd83bf7910863eab64c42c00dc515c7179a0adbcc2234597fa1848228"),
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
