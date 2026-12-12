using System.Collections.Frozen;
using System.Runtime.InteropServices;

namespace CodeAlta.Browser.Discovery;

/// <summary>
/// Full Chrome, not headless-shell: the same browser runs with and without a window and writes DevToolsActivePort.
/// To bump, take Stable's downloads.chrome from the manifest and measure each zip (bytes and SHA-256).
/// The manifest is advisory: only the archives pinned here are installed and launched.
/// </summary>
internal sealed record ChromeForTesting(string Platform, long Size, string Sha256)
{
    public const string Id = "chrome-for-testing";
    public const string Version = "159.0.8154.59";
    public const string Marker = "installed";
    public const string Manifest = "https://googlechromelabs.github.io/chrome-for-testing/last-known-good-versions-with-downloads.json";

    private static readonly FrozenDictionary<string, ChromeForTesting> Assets = new ChromeForTesting[]
    {
        new("win64", 218_201_634, "111c3b64dde36b711af2b676d7a36ed224f7de9cce7f59690b272e5809b7716d"),
        new("mac-arm64", 201_375_010, "f5ee4cd641f1c3b0b15ec3f5126881fc08a9bf61a35c84b869379c842b6da0b4"),
        new("mac-x64", 212_996_302, "e1d5e822c1d4041ca189a316996476d88f1925169d6f8398e1d2234f55eece05"),
        new("linux64", 208_943_154, "90a50ae501264dcba9ebacf3986475a8ca4fc42c455d06e431da85bea4cca423"),
    }.ToFrozenDictionary(static asset => asset.Platform, StringComparer.Ordinal);

    public static ChromeForTesting? FindAsset(string platform) => Assets.GetValueOrDefault(platform);

    public static ChromeForTesting? Current => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 when OperatingSystem.IsWindows() => Assets["win64"],
        Architecture.Arm64 when OperatingSystem.IsMacOS() => Assets["mac-arm64"],
        Architecture.X64 when OperatingSystem.IsMacOS() => Assets["mac-x64"],
        Architecture.X64 when OperatingSystem.IsLinux() && !RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal) => Assets["linux64"],
        _ => null,
    };

    public string Folder => $"chrome-{Platform}";
    public Uri Address => new($"https://storage.googleapis.com/chrome-for-testing-public/{Version}/{Platform}/{Folder}.zip");

    public string DirectoryOf(string root) => Path.Combine(root, Version, Platform);

    public string Executable(string directory) => Path.Combine(directory, Folder, Platform switch
    {
        "win64" => "chrome.exe",
        "linux64" => "chrome",
        _ => "Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing",
    });

    public bool Installed(string directory) => File.Exists(Path.Combine(directory, Marker)) && File.Exists(Executable(directory));
}
