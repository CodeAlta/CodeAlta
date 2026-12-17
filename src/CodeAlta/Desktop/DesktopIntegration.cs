using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>
/// Makes the installed tool an application of the desktop it runs on, so it is started like any other:
/// a Start Menu shortcut on Windows, <c>CodeAlta.app</c> in the user's Applications folder on macOS, and a
/// desktop entry on Linux. On Linux the entry starts the tool's launcher (<c>alta</c> in the .NET tools
/// folder), so an update of the tool needs nothing here. On Windows that launcher is a script, which would
/// show a console window: the shortcut starts the executable of the installed version instead, and is
/// written again by the first start of each version. On macOS the bundle's executable is a .NET host that
/// starts the version a link names (<see cref="DesktopMacBundle"/>), so that the system knows the process as
/// CodeAlta; each start of an installed version points that link at itself. Everything is written in the
/// user's own folders: no elevation.
/// </summary>
/// <remarks>
/// Only a tool installed with <c>dotnet tool install -g</c> is integrated; a build output or a local tool
/// leaves the desktop alone. The files are rewritten when the version or the launcher's path changed, and on
/// macOS when the content of the bundle changed (not the version: a bundle that changes is signed again,
/// and the system asks again for what it had allowed) or the system now wants the other icon of the bundle.
/// </remarks>
internal static class DesktopIntegration
{
    /// <summary>What a start changed in the desktop's entry for the application.</summary>
    /// <param name="Added">The entry did not exist and was added: the user is told where to find the application.</param>
    /// <param name="IconChanged">
    /// An existing macOS bundle got another icon. The Dock keeps the picture it has of an application that
    /// runs, and shows the new one at the next start: until then the application sets it.
    /// </param>
    internal readonly record struct DesktopEntryChange(bool Added, bool IconChanged)
    {
        /// <summary>Whether the desktop entry was written or replaced during this start.</summary>
        internal bool Written { get; init; }

        /// <summary>Another process held the bundle lock when this launch tried to refresh it.</summary>
        internal bool Contended { get; init; }
    }

    /// <summary>The identity Windows groups the application's windows, its shortcut and its taskbar pin under.</summary>
    internal const string WindowsAppId = "CodeAlta.Desktop";

    /// <summary>The identity of the developer instance, which is not the installed application.</summary>
    internal const string WindowsDeveloperAppId = "CodeAlta.Desktop.Dev";

    internal const string MacBundleIdentifier = "org.codealta.desktop";

    /// <summary>
    /// The launcher of a globally installed tool: <c>alta</c> beside the <c>.store</c> folder this process
    /// runs from. Null for anything else (a build output, a local tool run through <c>dotnet</c>). For a tool
    /// packed per runtime the SDK writes a script on Windows (<c>alta.cmd</c>) and a link elsewhere.
    /// </summary>
    internal static string? InstalledLauncher(string baseDirectory, bool windows)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        var separator = windows ? '\\' : '/';
        var normalized = windows ? baseDirectory.Replace('/', '\\') : baseDirectory;
        var index = normalized.IndexOf(separator + ".store" + separator, windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return index <= 0 ? null : normalized[..index] + separator + (windows ? "alta.cmd" : "alta");
    }

    /// <summary>
    /// What the desktop's entry starts: the launcher, except on Windows, where it is the executable beside the
    /// application (a shortcut to the launcher's script would show a console window while CodeAlta starts).
    /// </summary>
    internal static string EntryStart(string launcher, string baseDirectory, bool windows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(launcher);
        ArgumentNullException.ThrowIfNull(baseDirectory);
        if (!windows) return launcher;
        var folder = baseDirectory.Replace('/', '\\');
        return (folder.EndsWith('\\') ? folder : folder + '\\') + "alta.exe";
    }

    /// <summary>Where Windows keeps the copy of the shortcut that a pin on the taskbar starts.</summary>
    internal static string WindowsTaskbarPin(string applicationData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationData);
        return applicationData.TrimEnd('\\') + @"\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\CodeAlta.lnk";
    }

    /// <summary>
    /// Gives this process the application's identity on Windows, before any window exists: the taskbar then
    /// groups the window with the Start Menu shortcut, and a pin keeps the application's name and icon.
    /// </summary>
    internal static void IdentifyProcess(bool developer)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { _ = SetCurrentProcessExplicitAppUserModelID(developer ? WindowsDeveloperAppId : WindowsAppId); }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { /* The window keeps the executable's identity. */ }
    }

    /// <summary>
    /// Writes or refreshes the desktop's entry for the installed tool. Never throws: an entry that cannot be
    /// written leaves the application as it is, started from a terminal.
    /// </summary>
    /// <param name="dataRoot">The application data root: the icons are copied below it, where they stay across updates.</param>
    /// <param name="version">The running version.</param>
    /// <returns>What this start changed: nothing for an entry that is up to date or cannot be written.</returns>
    internal static DesktopEntryChange Ensure(string dataRoot, string version)
    {
        var existed = false;
        var iconChanged = false;
        var written = false;
        try
        {
            var launcher = InstalledLauncher(AppContext.BaseDirectory, OperatingSystem.IsWindows());
            if (launcher is null || !File.Exists(launcher)) return default;
            var start = EntryStart(launcher, AppContext.BaseDirectory, OperatingSystem.IsWindows());
            if (!File.Exists(start)) return default;
            var folder = Path.Combine(dataRoot, "integration");
            var stamp = Path.Combine(folder, "installed.txt");
            // The icon of the macOS bundle depends on the system: an upgrade of macOS writes the bundle again.
            var bundleIcon = OperatingSystem.IsMacOS() ? MacBundleIconFile(OperatingSystem.IsMacOSVersionAtLeast(26)) : null;
            var current = version + "\n" + start + (bundleIcon is null ? string.Empty : "\n" + bundleIcon);
            // The Linux entry names the .NET installation the tool runs on: another one writes the entry again.
            if (OperatingSystem.IsLinux()) current += "\n" + DotnetRoot();
            var target = EntryPath();
            if (target is null) return default;
            if (bundleIcon is not null && OperatingSystem.IsMacOS())
                return EnsureMacBundle(dataRoot, target, stamp, launcher, start, bundleIcon);
            Directory.CreateDirectory(folder);
            using var held = DesktopMacBundle.TryAcquireRefreshLock(DesktopMacBundle.LockPath(dataRoot), DesktopMacBundle.DefaultLockTimeout, out _);
            if (held is null) return default;
            existed = File.Exists(target) || Directory.Exists(target);
            if (existed && File.Exists(stamp) && File.ReadAllText(stamp) == current) return default;
            if (OperatingSystem.IsWindows())
            {
                var icon = CopyIcon(folder, "alta.ico");
                WriteWindowsShortcut(target, start, icon);
                // The executable's path holds the version: a pin made from the previous one would start nothing.
                var pin = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) is { Length: > 0 } data ? WindowsTaskbarPin(data) : null;
                if (pin is not null && File.Exists(pin)) WriteWindowsShortcut(pin, start, icon);
            }
            else WriteLinuxEntry(target, launcher, CopyIcon(folder, "alta.png"));
            written = true;
            CodeAlta.Core.IO.SafeFile.WriteAllText(stamp, current);
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Info($"Desktop entry written: {target}");
            return new(!existed, existed && iconChanged) { Written = true };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or COMException
            or InvalidCastException or NotSupportedException or ArgumentException or PlatformNotSupportedException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Warn($"The desktop entry could not be written: {exception.Message}");
            return written ? new(!existed, existed && iconChanged) { Written = true } : default;
        }
    }

    /// <summary>Where this platform keeps the user's own entry for the application; null when it has no such place.</summary>
    internal static string? EntryPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            return programs.Length == 0 ? null : Path.Combine(programs, "CodeAlta.lnk");
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length == 0) return null;
        if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Applications", "CodeAlta.app");
        return LinuxEntryPath(home, Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
    }

    /// <summary>The desktop entry of Linux: in the data folder of the user (<c>XDG_DATA_HOME</c>, else <c>~/.local/share</c>), named by <see cref="LinuxApplicationId"/>.</summary>
    /// <param name="home">The home folder of the user.</param>
    /// <param name="dataHome">The value of <c>XDG_DATA_HOME</c>, or null; it is used when it is an absolute path.</param>
    internal static string LinuxEntryPath(string home, string? dataHome)
        => Path.Combine(string.IsNullOrWhiteSpace(dataHome) || !Path.IsPathFullyQualified(dataHome) ? Path.Combine(home, ".local", "share") : dataHome,
            "applications", LinuxApplicationId + ".desktop");

    /// <summary>
    /// Whether the user is told that the application was added to the desktop, and on macOS shown how it gets
    /// into the Dock. Not an application that was started as a bundle: its user has found it already.
    /// </summary>
    /// <param name="added">This start added the entry.</param>
    /// <param name="macOS">Whether the platform is macOS.</param>
    /// <param name="bundleIdentifier">The identifier of the bundle the process was started as; null for none.</param>
    internal static bool AnnouncesEntry(bool added, bool macOS, string? bundleIdentifier) => added && (!macOS || bundleIdentifier is null);

    /// <summary>
    /// Shows the entry of this platform in its file manager, selected: the place to drag <c>CodeAlta.app</c>
    /// to the Dock from.
    /// </summary>
    /// <returns>False when there is no entry, or the file manager could not be started.</returns>
    internal static bool RevealEntry()
        => EntryPath() is { } entry && (Directory.Exists(entry) || File.Exists(entry)) && DesktopFileReveal.Show(entry);

    /// <summary>
    /// The icon family beside the application that becomes the icon of the macOS bundle. From macOS 26 the
    /// system gives every icon its own rounded shape, at the size of its neighbours, but only to a picture
    /// that is opaque up to its edges: it shrinks any other onto a grey tile. Earlier versions draw the
    /// picture as it is, so there the tile has its own shape and the margin of the system's icon grid.
    /// </summary>
    /// <param name="shapedBySystem">Whether the system shapes the icon: macOS 26 and later.</param>
    internal static string MacBundleIconFile(bool shapedBySystem) => shapedBySystem ? "alta-full.icns" : "alta.icns";

    /// <summary>
    /// The <c>Info.plist</c> of the macOS bundle. It holds no version: the bundle starts whichever version is
    /// installed, and a bundle that changes is signed again, which the system takes for another application
    /// whose permissions it asks for again.
    /// </summary>
    /// <param name="dotnetRoot">
    /// The .NET installation the host of the bundle runs on, given to it by the system; null for none (the host
    /// then looks in the default place).
    /// </param>
    internal static string MacInfoPlist(string? dotnetRoot)
    {
        var environment = string.IsNullOrWhiteSpace(dotnetRoot) ? string.Empty
            : $"\n  <key>LSEnvironment</key><dict><key>DOTNET_ROOT</key><string>{SecurityElement.Escape(dotnetRoot)}</string></dict>";
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>CFBundleName</key><string>CodeAlta</string>
              <key>CFBundleDisplayName</key><string>CodeAlta</string>
              <key>CFBundleIdentifier</key><string>{MacBundleIdentifier}</string>
              <key>CFBundleExecutable</key><string>{DesktopMacBundle.Executable}</string>
              <key>CFBundleIconFile</key><string>alta</string>
              <key>CFBundlePackageType</key><string>APPL</string>
              <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
              <key>CFBundleGetInfoString</key><string>The CodeAlta installed with dotnet tool install -g CodeAlta</string>
              <key>LSMinimumSystemVersion</key><string>11.0</string>{environment}
              <key>LSApplicationCategoryType</key><string>public.app-category.developer-tools</string>
              <key>NSHighResolutionCapable</key><true/>
              <key>CFBundleURLTypes</key>
              <array>
                <dict>
                  <key>CFBundleURLName</key><string>{MacBundleIdentifier}</string>
                  <key>CFBundleURLSchemes</key>
                  <array>
                    <string>{DesktopDeepLink.Scheme}</string>
                  </array>
                </dict>
              </array>
              <key>NSMicrophoneUsageDescription</key><string>CodeAlta listens to the microphone to write what you say in the prompt. The audio stays on this computer.</string>
              <key>NSLocalNetworkUsageDescription</key><string>CodeAlta connects to your Fleet servers and machines on the local network, to run and follow their sessions.</string>
            </dict>
            </plist>

            """.ReplaceLineEndings("\n");
    }

    /// <summary>
    /// The executable of the macOS bundle: a script that becomes the installed tool. An application started
    /// from the Finder gets a bare environment, so the tool is started through the user's login shell, which
    /// gives it the PATH their terminal has (git, node, the .NET runtime); the process stays the one the
    /// Finder started, which keeps the bundle's icon in the Dock.
    /// </summary>
    internal static string MacLauncherScript(string launcher, string? dotnetRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(launcher);
        var script = new StringBuilder();
        script.Append("#!/bin/sh\n");
        script.Append("# Written by CodeAlta: starts the tool installed with `dotnet tool install -g CodeAlta`.\n");
        script.Append("TOOL=").Append(ShellQuote(launcher)).Append('\n');
        script.Append("if [ ! -x \"$TOOL\" ]; then\n");
        script.Append("  /usr/bin/osascript -e 'display alert \"CodeAlta is not installed\" message \"Install it again with: dotnet tool install -g CodeAlta\"' >/dev/null 2>&1\n");
        script.Append("  exit 1\n");
        script.Append("fi\n");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
            script.Append("[ -n \"$DOTNET_ROOT\" ] || [ ! -d ").Append(ShellQuote(dotnetRoot)).Append(" ] || export DOTNET_ROOT=").Append(ShellQuote(dotnetRoot)).Append('\n');
        // A host replaced by this script has already entered the login shell. Keep its working
        // directory too: a relative --profile or project must mean the same thing after exec.
        script.Append("case \"$").Append(DesktopMacBundle.ReexecVariable).Append("\" in \"$$\":1|\"$$\":icon) exec \"$TOOL\" \"$@\" ;; esac\n");
        // The Finder starts applications in the root folder, which is nobody's project.
        script.Append("cd \"$HOME\" 2>/dev/null\n");
        // Only shells that read this syntax; any other starts the tool with the environment it was given.
        script.Append("case \"$SHELL\" in\n");
        script.Append("  */zsh|*/bash|*/sh|*/dash|*/ksh) [ -x \"$SHELL\" ] && exec \"$SHELL\" -l -c 'exec \"$0\" \"$@\"' \"$TOOL\" \"$@\" ;;\n");
        script.Append("esac\n");
        script.Append("exec \"$TOOL\" \"$@\"\n");
        return script.ToString();
    }

    /// <summary>The Linux desktop entry.</summary>
    /// <param name="launcher">The installed tool the entry starts.</param>
    /// <param name="icon">The icon of the entry; null for none.</param>
    /// <param name="dotnetRoot">
    /// The .NET installation the tool runs on, given to it as <c>DOTNET_ROOT</c>: a desktop session reads no shell
    /// profile, and the tool finds by itself only an installation of the system, not one of the user (<c>~/.dotnet</c>).
    /// Null to give none.
    /// </param>
    internal static string LinuxDesktopEntry(string launcher, string? icon, string? dotnetRoot)
        => LinuxDesktopEntry(launcher, icon, dotnetRoot, registerUrlScheme: false);

    /// <summary>The Linux desktop entry, optionally registering the <c>codealta://</c> URL scheme handler.</summary>
    internal static string LinuxDesktopEntry(string launcher, string? icon, string? dotnetRoot, bool registerUrlScheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(launcher);
        var entry = new StringBuilder();
        entry.Append("[Desktop Entry]\n");
        entry.Append("Type=Application\n");
        entry.Append("Name=CodeAlta\n");
        entry.Append("GenericName=Coding agent workspace\n");
        entry.Append("Comment=Work with coding agents across your projects\n");
        entry.Append("Exec=");
        if (!string.IsNullOrWhiteSpace(dotnetRoot)) entry.Append("env ").Append(DesktopEntryArgument("DOTNET_ROOT=" + dotnetRoot)).Append(' ');
        entry.Append(DesktopEntryArgument(launcher));
        if (registerUrlScheme) entry.Append(" --open-url %u");
        entry.Append('\n');
        if (icon?.Any(char.IsControl) == true) throw new ArgumentException("Invalid icon path.", nameof(icon));
        if (!string.IsNullOrWhiteSpace(icon)) entry.Append("Icon=").Append(icon.Replace("\\", "\\\\", StringComparison.Ordinal)).Append('\n');
        entry.Append("Terminal=false\n");
        entry.Append("Categories=Development;IDE;\n");
        if (registerUrlScheme) entry.Append("NoDisplay=true\nMimeType=").Append(DesktopProtocolRegistration.LinuxMimeType).Append(";\n");
        entry.Append("StartupNotify=true\n");
        entry.Append("StartupWMClass=").Append(LinuxApplicationId).Append('\n');
        return entry.ToString();
    }

    // A single-quoted shell word: the only character to escape is the quote itself.
    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // An Exec argument of a desktop entry: quoted, with the characters the specification reserves escaped.
    internal static string DesktopEntryArgument(string value)
    {
        if (value.Any(char.IsControl)) throw new ArgumentException("Invalid desktop entry argument.", nameof(value));
        var escaped = new StringBuilder("\"");
        foreach (var character in value)
        {
            // The desktop entry reader unescapes backslashes once before parsing Exec quoting.
            if (character is '"' or '`' or '$' or '\\') escaped.Append(@"\\");
            escaped.Append(character switch { '%' => "%%", '\\' => @"\\", _ => character.ToString() });
        }
        return escaped.Append('"').ToString();
    }

    // The .NET installation this process runs on: three folders above the runtime's own directory
    // (<root>/shared/Microsoft.NETCore.App/<version>).
    internal static string? DotnetRoot() => DotnetRootOf(Path.GetDirectoryName(typeof(object).Assembly.Location));

    /// <summary>
    /// The .NET installation the folder of a runtime belongs to, null for a folder that is not the shared runtime of one:
    /// a program that carries its own runtime runs on no installation, whatever lies three folders above it.
    /// </summary>
    internal static string? DotnetRootOf(string? runtimeDirectory)
    {
        if (string.IsNullOrEmpty(runtimeDirectory)) return null;
        var framework = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(runtimeDirectory));
        var shared = Path.GetDirectoryName(framework);
        var root = Path.GetDirectoryName(shared);
        return root is not null && string.Equals(Path.GetFileName(framework), "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(shared), "shared", StringComparison.OrdinalIgnoreCase) ? root : null;
    }

    private static string? CopyIcon(string folder, string name)
    {
        var source = Path.Combine(AppContext.BaseDirectory, name);
        if (!File.Exists(source)) return null;
        var target = Path.Combine(folder, name);
        File.Copy(source, target, overwrite: true);
        return target;
    }

    /// <summary>
    /// Whether a file is to be written because its content is not the source's: the icon of a bundle that
    /// changes while the application runs leaves the Dock with the picture it had.
    /// </summary>
    internal static bool Differs(string source, string target)
        => !File.Exists(target) || !File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(target));

    // What the macOS bundle is made of: its host is null when the script starts the tool instead.
    private sealed record MacBundle(string InfoPlist, byte[]? Host, string Script);

    [SupportedOSPlatform("macos")]
    private static DesktopEntryChange EnsureMacBundle(string dataRoot, string target, string stamp, string launcher, string start, string bundleIcon)
    {
        var appLink = DesktopMacBundle.AppLink(dataRoot);
        var iconSource = Path.Combine(AppContext.BaseDirectory, bundleIcon);
        MacBundle? macBundle = null;
        return DesktopMacBundle.RefreshLocked(
            DesktopMacBundle.LockPath(dataRoot),
            DesktopMacBundle.DefaultLockTimeout,
            stamp,
            target,
            prepareStamp: () =>
            {
                // The bundle starts the version this link names: each start of an installed version names its own.
                DesktopMacBundle.RefreshAppLink(appLink, AppContext.BaseDirectory);
                var infoPlist = MacInfoPlist(DotnetRoot());
                var script = MacLauncherScript(launcher, DotnetRoot());
                var apphost = Path.Combine(AppContext.BaseDirectory, Path.GetFileName(launcher));
                var host = DesktopMacBundle.HostPath(target, appLink) is { } hostPath && File.Exists(apphost)
                    ? DesktopMacBundle.Host(File.ReadAllBytes(apphost), hostPath) : null;
                macBundle = new(infoPlist, host, script);
                // Not the version: an update leaves the bundle, and what the system allowed it, as they are.
                return DesktopMacBundle.Fingerprint(infoPlist, host, script, bundleIcon) + "\n" + start;
            },
            writeBundle: () => WriteMacBundle(target, macBundle!, iconSource));
    }

    // Returns whether the bundle got another icon than it had.
    [SupportedOSPlatform("macos")]
    private static bool WriteMacBundle(string bundle, MacBundle content, string icon)
    {
        var iconChanged = File.Exists(icon) && Differs(icon, Path.Combine(bundle, "Contents", "Resources", "alta.icns"));
        var hosted = DesktopMacBundle.Write(bundle, content.InfoPlist, content.Host, content.Script, icon, cleanupStaleStaging: true);
        if (!hosted && content.Host is not null && LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Warn("The bundle starts the tool through its script: its host could not be signed.");
        // The Finder and the Dock notice a changed bundle by its modification time.
        try { Directory.SetLastWriteTimeUtc(bundle, DateTime.UtcNow); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The bundle contents are already replaced; updating the folder timestamp is best-effort.
        }
        return iconChanged;
    }

    /// <summary>
    /// The identifier a window of the application gives its desktop on Linux (the <c>app_id</c> of Wayland, the
    /// window class of X11): the name of the desktop entry without its extension, which is how the dock and the
    /// task switcher find the entry, and so the icon, of a window. The developer instance has it too: it has no entry
    /// of its own, so it shares the icon, and groups with the installed application in the dock.
    /// </summary>
    internal const string LinuxApplicationId = "codealta";

    /// <summary>
    /// Names the program <see cref="LinuxApplicationId"/> before the toolkit opens a window. GTK takes the
    /// identifier of its windows from the program name, and without one it says <c>GTK Application</c>, which no
    /// desktop entry has: the window then has the generic icon in the dock.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal static void SetLinuxApplicationId()
    {
        try { g_set_prgname(LinuxApplicationId); }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { /* The identifier stays the toolkit's. */ }
    }

    [DllImport("libglib-2.0.so.0")]
    private static extern void g_set_prgname([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    private static void WriteLinuxEntry(string path, string launcher, string? icon)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CodeAlta.Core.IO.SafeFile.WriteAllText(path, LinuxDesktopEntry(launcher, icon, DotnetRoot()));
    }

    /// <summary>
    /// The identifier of the application bundle this process was started as (<c>CodeAlta.app</c> opened from
    /// the Dock, the Finder or <c>open</c>), as the system knows it; null for a process started by its
    /// executable. The environment does not tell: a process started from a session of the application
    /// inherits its variables, and the executable is the tool's, outside the bundle, when the bundle starts
    /// it through its script.
    /// </summary>
    [SupportedOSPlatform("macos")]
    internal static string? MacRunningBundleIdentifier()
    {
        var application = Send(objc_getClass("NSRunningApplication"), sel_registerName("currentApplication"));
        var identifier = application == 0 ? 0 : Send(application, sel_registerName("bundleIdentifier"));
        return identifier == 0 ? null : Marshal.PtrToStringUTF8(Send(identifier, sel_registerName("UTF8String")));
    }

    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjectiveC)]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjectiveC)]
    private static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector);

    [SupportedOSPlatform("windows")]
    internal static void WriteWindowsShortcut(string path, string launcher, string? icon)
    {
        Exception? failure = null;
        // The shell's link object lives in a single-threaded apartment.
        var thread = new Thread(() =>
        {
            try
            {
                var link = (IShellLinkW)new ShellLink();
                try
                {
                    link.SetPath(launcher);
                    link.SetWorkingDirectory(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                    link.SetDescription("CodeAlta");
                    if (icon is not null) link.SetIconLocation(icon, 0);
                    var key = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5); // System.AppUserModel.ID
                    var value = new PropVariant { Type = 31 /* VT_LPWSTR */, Pointer = Marshal.StringToCoTaskMemUni(WindowsAppId) };
                    try
                    {
                        var store = (IPropertyStore)link;
                        Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value));
                        Marshal.ThrowExceptionForHR(store.Commit());
                    }
                    finally { Marshal.FreeCoTaskMem(value.Pointer); }
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    ((IPersistFile)link).Save(path, true);
                }
                finally { Marshal.FinalReleaseComObject(link); }
            }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        if (failure is not null) throw new IOException(failure.Message, failure);
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string id);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, nint data, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010B-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid format, uint id)
    {
        public Guid Format = format;
        public uint Id = id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1, Reserved2, Reserved3;
        public nint Pointer;
        public nint Extra;
    }
}
