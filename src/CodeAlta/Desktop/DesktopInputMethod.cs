using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

/// <summary>
/// Keeps the dead keys and the Compose key working on Wayland. Since GTK 4.20 the input method GTK takes there
/// (<c>wayland</c>) composes nothing itself: it counts on an input method of the desktop, such as IBus or Fcitx. On a
/// desktop that runs none (Hyprland, Sway, KDE Plasma as installed), <c>'</c> then <c>e</c> typed <c>e</c>, and the
/// quotes of a US International keyboard typed nothing. GTK is then given its own input method, which composes as it
/// did before 4.20. To be removed once the <c>wayland</c> input method of GTK composes without one of the desktop.
/// </summary>
internal static class DesktopInputMethod
{
    private const string SettingName = "gtk-im-module";
    private const string Composing = "gtk-im-context-simple";
    private const nuint StringType = 16 << 2; // G_TYPE_STRING

    // The input methods that type through the compositor, as /proc names them (15 characters at most): those of a
    // language, and the keyboards on the screen. With the input method of GTK, nothing they write would arrive.
    private static readonly FrozenSet<string> Programs = new[]
    {
        "ibus-daemon", "fcitx5", "fcitx", "kime", "maliit-keyboard", "plasma-keyboard", "squeekboard",
        "phosh-osk-stub", "phosh-osk-stevi", // phosh-osk-stevia
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>What the choice of the input method depends on.</summary>
    /// <param name="Wayland">Whether GTK opened a Wayland display.</param>
    /// <param name="Gtk">The version of GTK that runs.</param>
    /// <param name="Variable">The value of <c>GTK_IM_MODULE</c>.</param>
    /// <param name="Setting">The input method the settings of GTK name.</param>
    /// <param name="Modifiers">The value of <c>XMODIFIERS</c>, which names the input method of the session.</param>
    /// <param name="Desktop">The value of <c>XDG_CURRENT_DESKTOP</c>.</param>
    internal sealed record Facts(bool Wayland, Version Gtk, string? Variable, string? Setting, string? Modifiers, string? Desktop);

    /// <summary>
    /// Whether GTK is to compose the keys itself: on Wayland, from GTK 4.20 on, when the user chose no input method and
    /// the desktop runs none.
    /// </summary>
    /// <param name="facts">What is known of the session.</param>
    /// <param name="programs">Gives the names of the programs that run; asked only when the rest does not decide.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    internal static bool ComposesInGtk(Facts facts, Func<IEnumerable<string>> programs)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(programs);
        if (!facts.Wayland || facts.Gtk < new Version(4, 20)) return false;
        if (!string.IsNullOrEmpty(facts.Variable) || !string.IsNullOrEmpty(facts.Setting)) return false;
        // GNOME always types through IBus, which it may start after the application.
        if (facts.Desktop?.Split(':').Contains("GNOME", StringComparer.OrdinalIgnoreCase) == true) return false;
        const string method = "@im=";
        if (facts.Modifiers is { } modifiers && modifiers.IndexOf(method, StringComparison.Ordinal) is >= 0 and var at)
        {
            var value = modifiers.AsSpan(at + method.Length);
            if (value.IndexOfAny(" \t\r\n@") is >= 0 and var end) value = value[..end];
            if (!value.IsEmpty
                && !value.Equals("none", StringComparison.OrdinalIgnoreCase)
                && !value.Equals("local", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return !programs().Any(Programs.Contains);
    }

    /// <summary>
    /// Gives GTK the input method that composes when the session needs it. Called on the thread of GTK once it opened its
    /// display, before the first view. A GTK that cannot be asked keeps its own choice.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal static void Apply()
    {
        try
        {
            var display = gdk_display_get_default();
            var settings = gtk_settings_get_default();
            if (display == 0 || settings == 0) return;
            var wayland = g_type_from_name("GdkWaylandDisplay"); // 0 for a GTK built without it.
            var facts = new Facts(wayland != 0 && g_type_check_instance_is_a(display, wayland) != 0,
                new Version((int)gtk_get_major_version(), (int)gtk_get_minor_version()),
                Environment.GetEnvironmentVariable("GTK_IM_MODULE"), ReadSetting(settings),
                Environment.GetEnvironmentVariable("XMODIFIERS"), Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"));
            if (!ComposesInGtk(facts, static () => RunningPrograms("/proc"))) return;
            WriteSetting(settings, Composing);
            LogManager.GetLogger("CodeAlta.Desktop").Info($"Input method: GTK {facts.Gtk.ToString()} composes the dead keys itself, no input method runs in this Wayland session.");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            LogManager.GetLogger("CodeAlta.Desktop").Warn($"The input method of GTK could not be read: {exception.Message}");
        }
    }

    /// <summary>Reads the program names in a proc filesystem, excluding other users' input methods.</summary>
    internal static IEnumerable<string> RunningPrograms(string proc)
    {
        string[] folders;
        try { folders = Directory.GetDirectories(proc); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { yield break; }
        var currentUid = TryReadEffectiveUid(Path.Combine(proc, "self", "status"));
        foreach (var folder in folders)
        {
            if (Path.GetFileName(folder) is not [var first, ..] || !char.IsAsciiDigit(first)) continue;
            string name;
            try { name = File.ReadAllText(Path.Combine(folder, "comm")).TrimEnd('\n'); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; } // It ended meanwhile.
            // Ignore a dead process awaiting collection and another user's input method (e.g. the greeter's).
            if (Programs.Contains(name) && (TryReadEffectiveUid(Path.Combine(folder, "status")) is not { } uid
                || currentUid is not null && uid != currentUid)) continue;
            yield return name;
        }
    }

    private static uint? TryReadEffectiveUid(string path)
    {
        try { return ParseEffectiveUid(File.ReadAllText(path)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Reads a live process's effective UID from Linux <c>/proc/&lt;pid&gt;/status</c>.</summary>
    internal static uint? ParseEffectiveUid(string status)
    {
        ArgumentNullException.ThrowIfNull(status);
        foreach (var line in status.AsSpan().EnumerateLines())
        {
            if (line.StartsWith("State:", StringComparison.Ordinal) && line["State:".Length..].TrimStart() is ['Z' or 'X', ..]) return null;
            if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
            var rest = line["Uid:".Length..].TrimStart(" \t");
            var split = rest.IndexOfAny(" \t");
            if (split < 0) return null;
            rest = rest[(split + 1)..].TrimStart(" \t");
            var end = rest.IndexOfAny(" \t");
            if (end >= 0) rest = rest[..end];
            return uint.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? uid : null;
        }
        return null;
    }

    private static string? ReadSetting(nint settings)
    {
        var value = default(GValue);
        g_value_init(ref value, StringType);
        try
        {
            g_object_get_property(settings, SettingName, ref value);
            return Marshal.PtrToStringUTF8(g_value_get_string(ref value));
        }
        finally { g_value_unset(ref value); }
    }

    private static void WriteSetting(nint settings, string text)
    {
        var value = default(GValue);
        g_value_init(ref value, StringType);
        try
        {
            g_value_set_string(ref value, text);
            g_object_set_property(settings, SettingName, ref value);
        }
        finally { g_value_unset(ref value); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GValue
    {
        public nuint Type;
        public ulong First;
        public ulong Second;
    }

    private const string GtkLibrary = "libgtk-4.so.1";
    private const string GObjectLibrary = "libgobject-2.0.so.0";

    [DllImport(GtkLibrary)]
    private static extern uint gtk_get_major_version();

    [DllImport(GtkLibrary)]
    private static extern uint gtk_get_minor_version();

    [DllImport(GtkLibrary)]
    private static extern nint gdk_display_get_default();

    [DllImport(GtkLibrary)]
    private static extern nint gtk_settings_get_default();

    [DllImport(GObjectLibrary)]
    private static extern nuint g_type_from_name([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(GObjectLibrary)]
    private static extern int g_type_check_instance_is_a(nint instance, nuint type);

    [DllImport(GObjectLibrary)]
    private static extern nint g_value_init(ref GValue value, nuint type);

    [DllImport(GObjectLibrary)]
    private static extern void g_value_unset(ref GValue value);

    [DllImport(GObjectLibrary)]
    private static extern nint g_value_get_string(ref GValue value);

    [DllImport(GObjectLibrary)]
    private static extern void g_value_set_string(ref GValue value, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(GObjectLibrary)]
    private static extern void g_object_get_property(nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref GValue value);

    [DllImport(GObjectLibrary)]
    private static extern void g_object_set_property(nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref GValue value);
}
