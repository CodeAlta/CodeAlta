using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>
/// Whether WebKitGTK draws the windows with the GPU, as the user set it. Its one switch is an environment variable,
/// which it reads when the first view is created: the choice applies at the next start. Left alone, the variable is
/// NeoAstra's to set, which turns the GPU off where a window is known to freeze with it (KDE Plasma on Wayland with
/// WebKitGTK 2.54, https://github.com/CodeAlta/CodeAlta/issues/706).
/// </summary>
internal static class DesktopGpuRendering
{
    /// <summary>The variable of WebKitGTK: <c>1</c> turns the GPU off; any value keeps NeoAstra from choosing.</summary>
    internal const string Variable = "WEBKIT_DISABLE_DMABUF_RENDERER";

    /// <summary>NeoAstra decides: the setting of a new profile.</summary>
    internal const string Automatic = "auto";

    /// <summary>Gets whether a text is a value of the setting: <c>auto</c>, <c>on</c> or <c>off</c>.</summary>
    /// <param name="value">The text.</param>
    internal static bool IsMode(string? value) => value is Automatic or "on" or "off";

    /// <summary>
    /// Gives the value to set the variable to. <c>--no-gpu</c> wins over everything: it is the way back in when a window
    /// freezes. A variable that is already set, even to nothing, wins over the setting.
    /// </summary>
    /// <param name="noGpu">Whether the start asked for no GPU.</param>
    /// <param name="variable">The variable as this process was started with; null when it is not set.</param>
    /// <param name="mode">The setting of the user.</param>
    /// <returns>The value and what chose it; a null value leaves the variable as it is.</returns>
    internal static (string? Value, string Source) Choose(bool noGpu, string? variable, string mode)
        => noGpu ? ("1", DesktopCommandLine.NoGpuOption)
            : variable is not null ? (null, $"{Variable}={variable}")
            : mode switch
            {
                "on" => ("0", "setting: on"),
                "off" => ("1", "setting: off"),
                _ => (null, "automatic"),
            };

    /// <summary>Says why <c>--no-gpu</c> does nothing while CodeAlta runs, and how to exit the one that runs.</summary>
    /// <param name="options">The options of the start.</param>
    internal static string AlreadyRunning(DesktopLaunchOptions options)
        => $"CodeAlta is already running, and {DesktopCommandLine.NoGpuOption} applies when it starts. Exit it first with {DesktopCommandLine.ExitCommand(options)}, or end its process when its window is frozen.";

    /// <summary>Applies the choice to this process, before the application starts GTK.</summary>
    /// <param name="options">The options of the start.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    [SupportedOSPlatform("linux")]
    internal static void Apply(DesktopLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var (value, source) = Choose(options.NoGpu, Environment.GetEnvironmentVariable(Variable), DesktopPreferences.Load(options.DataRoot).GpuRendering);
        var logger = LogManager.GetLogger("CodeAlta.Desktop");
        try
        {
            // There is no managed way: Environment.SetEnvironmentVariable changes a copy of .NET, which native code does
            // not read, and NeoAstra has no option for it. The programs CodeAlta starts get that copy, and so never this
            // choice. GLib adds no dependency: NeoAstra sets the variable with the same function of the same library.
            if (value is not null) g_setenv(Variable, value, overwrite: 1);
            logger.Info($"GPU rendering: {source}");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // Without GLib there is no window either: the start reports it.
            logger.Warn($"GPU rendering could not be set ({source}): {exception.Message}");
        }
    }

    [DllImport("libglib-2.0.so.0")]
    private static extern int g_setenv([MarshalAs(UnmanagedType.LPUTF8Str)] string variable, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);
}
