using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

// @law: on KDE Plasma Wayland with WebKitGTK 2.54 the window can stop painting (seen in Settings) while its page runs.
// @law: the DMABUF renderer is turned off there, see https://github.com/CodeAlta/CodeAlta/issues/706
// @law: remove this class once a fixed WebKitGTK is known.
internal static class DesktopWebRendering
{
    private const string VariableName = "WEBKIT_DISABLE_DMABUF_RENDERER";
    private const string WebKitLibrary = "libwebkitgtk-6.0.so.4";

    internal sealed record Facts(string? WaylandDisplay, string? GdkBackend, string? Desktop, string? Variable);

    // @law: call before GTK starts its threads: setenv is not thread-safe.
    [SupportedOSPlatform("linux")]
    internal static void Apply()
        => Apply(new Facts(
                Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"), Environment.GetEnvironmentVariable("GDK_BACKEND"),
                Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"), Environment.GetEnvironmentVariable(VariableName)),
            static () => new Version((int)webkit_get_major_version(), (int)webkit_get_minor_version()));

    [SupportedOSPlatform("linux")]
    internal static void Apply(Facts facts, Func<Version> webKit)
    {
        try
        {
            if (!NeedsWorkaround(facts, webKit)) return;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Warn($"The version of WebKitGTK could not be read: {exception.Message}");
            return;
        }

        // @law: Environment.SetEnvironmentVariable does not reach native code on Linux.
        _ = setenv(VariableName, "1", 0);
        if (LogManager.IsInitialized) LogManager.GetLogger("CodeAlta.Desktop").Info($"Web rendering: {VariableName}=1, the window of this KDE Wayland session could stop painting.");
    }

    internal static bool NeedsWorkaround(Facts facts, Func<Version> webKit)
        => facts.Variable is null && IsKdeWayland(facts) && webKit() is { Major: 2, Minor: 54 };

    private static bool IsKdeWayland(Facts facts)
        => !string.IsNullOrEmpty(facts.WaylandDisplay)
            && facts.GdkBackend?.StartsWith("x11", StringComparison.Ordinal) != true
            && facts.Desktop?.Split(':').Contains("KDE", StringComparer.OrdinalIgnoreCase) == true;

    [DllImport(WebKitLibrary)]
    private static extern uint webkit_get_major_version();

    [DllImport(WebKitLibrary)]
    private static extern uint webkit_get_minor_version();

    [DllImport("libc")]
    private static extern int setenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);
}
