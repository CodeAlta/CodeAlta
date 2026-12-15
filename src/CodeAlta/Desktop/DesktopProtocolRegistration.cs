using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using CodeAlta.Core.IO;
using CodeAlta.Core.Processes;
using Microsoft.Win32;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>Abstraction over Windows HKCU protocol registration so tests never touch the real registry.</summary>
internal interface IWindowsProtocolRegistry
{
    /// <summary>Registers a per-user URL protocol handler under <c>HKCU\Software\Classes\&lt;scheme&gt;</c>.</summary>
    void WriteScheme(string scheme, string displayName, string command, string? iconLocation);

    /// <summary>Removes the per-user URL protocol handler under <c>HKCU\Software\Classes\&lt;scheme&gt;</c> if present.</summary>
    void DeleteScheme(string scheme);
}

/// <summary>Abstraction over Linux <c>.desktop</c> and <c>xdg-mime</c> URL handler registration for test isolation.</summary>
internal interface ILinuxProtocolIntegration
{
    /// <summary>Reads the <c>.desktop</c> entry at <paramref name="path"/>; null when there is none.</summary>
    string? ReadDesktopEntry(string path);

    /// <summary>Writes the <c>.desktop</c> entry text to <paramref name="path"/>.</summary>
    void WriteDesktopEntry(string path, string content);

    /// <summary>Removes the <c>.desktop</c> entry at <paramref name="path"/> if present.</summary>
    void DeleteDesktopEntry(string path);

    /// <summary>Associates <paramref name="mimeType"/> with <paramref name="desktopFileName"/> via <c>xdg-mime default</c>.</summary>
    void SetDefaultHandler(string desktopFileName, string mimeType);
}

/// <summary>
/// Registers or unregisters the <c>codealta://</c> URL scheme handler for the installed CodeAlta Desktop tool.
/// Everything is per-user (no elevation): <c>HKCU\Software\Classes\codealta</c> on Windows, <c>codealta-url.desktop</c>
/// with <c>x-scheme-handler/codealta</c> on Linux, and <c>CFBundleURLTypes</c> in <c>CodeAlta.app/Contents/Info.plist</c>
/// on macOS (where runtime policy gates handling without re-signing the bundle).
/// </summary>
internal static class DesktopProtocolRegistration
{
    internal const string DisplayName = "URL:CodeAlta Protocol";
    internal const string LinuxMimeType = "x-scheme-handler/" + DesktopDeepLink.Scheme;
    internal const string LinuxDesktopFileName = DesktopIntegration.LinuxApplicationId + "-url.desktop";

    /// <summary>
    /// Formats the Windows registry shell open command for <paramref name="executablePath"/>:
    /// uses explicit <c>--open-url "%1"</c> so the URL is never interpreted as another CLI flag.
    /// </summary>
    /// <exception cref="ArgumentException">The executable path is blank or contains unsafe characters.</exception>
    internal static string WindowsOpenCommand(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (executablePath.Contains('"') || executablePath.Contains('%') || executablePath.Any(char.IsControl)
            || !executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The handler requires a literal executable path.", nameof(executablePath));
        return $"\"{executablePath}\" {DesktopCommandLine.OpenUrlOption} \"%1\"";
    }

    /// <summary>Formats the Windows registry <c>DefaultIcon</c> value, or null when no icon is available.</summary>
    internal static string? WindowsIconLocation(string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath) || iconPath.Contains('"') || iconPath.Any(char.IsControl)) return null;
        return $"\"{iconPath}\",0";
    }

    /// <summary>
    /// Synchronizes the Windows <c>codealta://</c> registry registration using <paramref name="registry"/>.
    /// Never throws on expected registry/security failures.
    /// </summary>
    internal static bool SyncWindows(bool enabled, string? executablePath, string? iconPath, IWindowsProtocolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        try
        {
            if (!enabled)
            {
                registry.DeleteScheme(DesktopDeepLink.Scheme);
                return true;
            }

            if (string.IsNullOrWhiteSpace(executablePath)) return false;
            var command = WindowsOpenCommand(executablePath);
            registry.WriteScheme(DesktopDeepLink.Scheme, DisplayName, command, WindowsIconLocation(iconPath));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or PlatformNotSupportedException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Warn($"The codealta:// URL handler could not be updated on Windows: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Synchronizes the Linux <c>.desktop</c> entry and <c>xdg-mime</c> registration using <paramref name="linux"/>.
    /// Never throws on expected IO/process failures.
    /// </summary>
    internal static bool SyncLinux(bool enabled, string entryPath, string launcher, string? iconPath, string? dotnetRoot, ILinuxProtocolIntegration linux)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(launcher);
        ArgumentNullException.ThrowIfNull(linux);
        try
        {
            // xdg-mime has no unset operation. Remove the dedicated handler file, not the user's
            // application launcher or the associations belonging to other applications.
            if (!enabled)
            {
                linux.DeleteDesktopEntry(entryPath);
                return true;
            }
            var content = DesktopIntegration.LinuxDesktopEntry(launcher, iconPath, dotnetRoot, registerUrlScheme: true);
            // The handler is claimed when it is written or changes, not at every start: the desktop does not
            // rebuild its caches for a file that did not change.
            if (linux.ReadDesktopEntry(entryPath) == content) return true;
            linux.WriteDesktopEntry(entryPath, content);
            linux.SetDefaultHandler(LinuxDesktopFileName, LinuxMimeType);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or PlatformNotSupportedException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Warn($"The codealta:// URL handler could not be updated on Linux: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Synchronizes the platform URL scheme handler for the installed tool.
    /// Does nothing for build outputs, local tools, or macOS (where Info.plist declares the scheme once and runtime settings gate handling).
    /// </summary>
    internal static void SyncForInstalledTool(bool enabled, string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        if (OperatingSystem.IsMacOS()) return;
        var launcher = DesktopIntegration.InstalledLauncher(AppContext.BaseDirectory, OperatingSystem.IsWindows());
        if (launcher is null || (enabled && !File.Exists(launcher))) return;

        if (OperatingSystem.IsWindows())
        {
            var exe = DesktopIntegration.EntryStart(launcher, AppContext.BaseDirectory, windows: true);
            if (enabled && !File.Exists(exe)) return;
            var icon = Path.Combine(dataRoot, "integration", "alta.ico");
            SyncWindows(enabled, exe, File.Exists(icon) ? icon : null, WindowsRegistryProtocolBackend.Instance);
        }
        else if (OperatingSystem.IsLinux())
        {
            var entryPath = DesktopIntegration.EntryPath();
            if (entryPath is null) return;
            var icon = Path.Combine(dataRoot, "integration", "alta.png");
            SyncLinux(enabled, Path.Combine(Path.GetDirectoryName(entryPath)!, LinuxDesktopFileName), launcher, File.Exists(icon) ? icon : null, DesktopIntegration.DotnetRoot(), LinuxDesktopProtocolBackend.Instance);
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsRegistryProtocolBackend : IWindowsProtocolRegistry
    {
        internal static readonly WindowsRegistryProtocolBackend Instance = new();

        public void WriteScheme(string scheme, string displayName, string command, string? iconLocation)
        {
            var rootPath = $@"Software\Classes\{scheme}";
            using var root = Registry.CurrentUser.CreateSubKey(rootPath, writable: true)
                ?? throw new IOException($"Could not open HKCU\\{rootPath}.");
            root.SetValue(null, displayName, RegistryValueKind.String);
            root.SetValue("URL Protocol", string.Empty, RegistryValueKind.String);

            if (iconLocation is not null)
            {
                using var iconKey = root.CreateSubKey("DefaultIcon", writable: true);
                iconKey?.SetValue(null, iconLocation, RegistryValueKind.String);
            }

            using var commandKey = root.CreateSubKey(@"shell\open\command", writable: true)
                ?? throw new IOException($"Could not open HKCU\\{rootPath}\\shell\\open\\command.");
            // Always REG_SZ (not REG_EXPAND_SZ) so environment variables are never expanded in command text.
            commandKey.SetValue(null, command, RegistryValueKind.String);
        }

        public void DeleteScheme(string scheme)
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{scheme}", throwOnMissingSubKey: false);
        }
    }

    private sealed class LinuxDesktopProtocolBackend : ILinuxProtocolIntegration
    {
        internal static readonly LinuxDesktopProtocolBackend Instance = new();

        public string? ReadDesktopEntry(string path) => SafeFile.ReadAllText(path);

        public void WriteDesktopEntry(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SafeFile.WriteAllText(path, content);
        }

        public void DeleteDesktopEntry(string path) => File.Delete(path);

        public void SetDefaultHandler(string desktopFileName, string mimeType)
        {
            var start = new ProcessStartInfo("xdg-mime", ["default", desktopFileName, mimeType]);
            var result = ProcessRunner.Run(start, TimeSpan.FromSeconds(5));
            if (!result.Succeeded && result.StartFailure is null && LogManager.IsInitialized)
                LogManager.GetLogger("CodeAlta.Desktop").Warn($"xdg-mime default failed: {result.StandardError.Trim()}");
        }
    }
}
