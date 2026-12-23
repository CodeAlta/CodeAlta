using System.Runtime.InteropServices;
using CodeAlta.Desktop;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopWebRenderingTests
{
    private static readonly DesktopWebRendering.Facts Kde = new(WaylandDisplay: "wayland-0", GdkBackend: null, Desktop: "KDE", Variable: null);

    private static bool Needs(DesktopWebRendering.Facts facts, int major = 2, int minor = 54)
        => DesktopWebRendering.NeedsWorkaround(facts, () => new Version(major, minor));

    [TestMethod]
    public void a_kde_wayland_session_on_webkitgtk_2_54_gets_the_workaround()
    {
        Assert.IsTrue(Needs(Kde));
        Assert.IsTrue(Needs(Kde with { Desktop = "ubuntu:KDE", GdkBackend = "wayland,x11" }));
    }

    [TestMethod]
    public void a_value_the_user_set_is_kept()
    {
        foreach (var value in new[] { "1", "0", "" })
            Assert.IsFalse(Needs(Kde with { Variable = value }), $"'{value}'");
    }

    [TestMethod]
    public void other_sessions_and_versions_are_left_alone()
    {
        Assert.IsFalse(Needs(Kde with { WaylandDisplay = null }), "X11");
        Assert.IsFalse(Needs(Kde with { WaylandDisplay = "" }), "X11, variable empty");
        Assert.IsFalse(Needs(Kde with { GdkBackend = "x11" }), "XWayland");
        Assert.IsFalse(Needs(Kde with { GdkBackend = "x11,wayland" }), "XWayland first");
        Assert.IsFalse(Needs(Kde with { Desktop = null }));
        Assert.IsFalse(Needs(Kde with { Desktop = "GNOME" }));
        Assert.IsFalse(Needs(Kde with { Desktop = "NotKDE" }));
        Assert.IsFalse(Needs(Kde, 2, 52));
        Assert.IsFalse(Needs(Kde, 2, 56));
        Assert.IsFalse(Needs(Kde, 3, 54));
        Assert.IsFalse(DesktopWebRendering.NeedsWorkaround(Kde with { Desktop = "GNOME" },
            static () => throw new AssertFailedException("WebKitGTK was asked.")));
    }

    [TestMethod]
    public void the_workaround_reaches_the_native_environment_for_the_whole_process()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string name = "WEBKIT_DISABLE_DMABUF_RENDERER";
        var original = Marshal.PtrToStringUTF8(getenv(name));
        try
        {
            _ = unsetenv(name);
            DesktopWebRendering.Apply(Kde with { Desktop = "GNOME" }, static () => new Version(2, 54));
            Assert.IsNull(Marshal.PtrToStringUTF8(getenv(name)));

            DesktopWebRendering.Apply(Kde, static () => new Version(2, 54));
            Assert.AreEqual("1", Marshal.PtrToStringUTF8(getenv(name)));

            _ = setenv(name, "0", 1);
            DesktopWebRendering.Apply(Kde, static () => new Version(2, 54));
            Assert.AreEqual("0", Marshal.PtrToStringUTF8(getenv(name)), "a value already there is kept");

            _ = unsetenv(name);
            DesktopWebRendering.Apply(Kde, static () => throw new DllNotFoundException("libwebkitgtk-6.0.so.4"));
            Assert.IsNull(Marshal.PtrToStringUTF8(getenv(name)));
        }
        finally
        {
            if (original is null) _ = unsetenv(name);
            else _ = setenv(name, original, 1);
        }
    }

    [DllImport("libc")]
    private static extern nint getenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libc")]
    private static extern int setenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);

    [DllImport("libc")]
    private static extern int unsetenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}
