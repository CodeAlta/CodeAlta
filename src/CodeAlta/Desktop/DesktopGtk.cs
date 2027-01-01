using System.Runtime.InteropServices;

namespace CodeAlta.Desktop;

/// <summary>What the GTK, the WebKitGTK and the GLib that the process loaded on Linux say; null where they are not there.</summary>
internal static class DesktopGtk
{
    /// <summary>The library of GTK, as Linux names it.</summary>
    internal const string GtkLibrary = "libgtk-4.so.1";

    private const string WebKitLibrary = "libwebkitgtk-6.0.so.4";

    /// <summary>The version of GTK.</summary>
    internal static Version? Version => Read(static () => new((int)gtk_get_major_version(), (int)gtk_get_minor_version(), (int)gtk_get_micro_version()));

    /// <summary>The version of WebKitGTK, which NeoAstra does not tell.</summary>
    internal static Version? WebKitVersion => Read(static () => new((int)webkit_get_major_version(), (int)webkit_get_minor_version(), (int)webkit_get_micro_version()));

    /// <summary>
    /// Reads an environment variable as GTK and WebKit do. .NET keeps a copy of the environment from its start, which
    /// misses what NeoAstra sets in the process for them.
    /// </summary>
    internal static string? GetEnvironmentVariable(string name)
    {
        try { return Marshal.PtrToStringUTF8(g_getenv(name)); }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return Environment.GetEnvironmentVariable(name); }
    }

    private static Version? Read(Func<Version> read)
    {
        try { return read(); }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [DllImport("libglib-2.0.so.0")]
    private static extern nint g_getenv([MarshalAs(UnmanagedType.LPUTF8Str)] string variable);

    [DllImport(GtkLibrary)]
    private static extern uint gtk_get_major_version();

    [DllImport(GtkLibrary)]
    private static extern uint gtk_get_minor_version();

    [DllImport(GtkLibrary)]
    private static extern uint gtk_get_micro_version();

    [DllImport(WebKitLibrary)]
    private static extern uint webkit_get_major_version();

    [DllImport(WebKitLibrary)]
    private static extern uint webkit_get_minor_version();

    [DllImport(WebKitLibrary)]
    private static extern uint webkit_get_micro_version();
}
