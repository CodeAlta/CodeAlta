using CodeAlta.Desktop;

namespace CodeAlta.Desktop.Tests;

/// <summary>When GTK composes the dead keys itself, and when an input method of the desktop keeps them.</summary>
[TestClass]
public sealed class DesktopInputMethodTests
{
    // Hyprland on Arch Linux, as installed: nothing composes the dead keys.
    private static readonly DesktopInputMethod.Facts Bare = new(Wayland: true, new Version(4, 24), Variable: null, Setting: null, Modifiers: null, Desktop: "Hyprland");

    private static bool Composes(DesktopInputMethod.Facts facts, params string[] programs) => DesktopInputMethod.ComposesInGtk(facts, () => programs);

    [TestMethod]
    public void AWaylandSessionWithoutInputMethod_ComposesInGtk()
    {
        Assert.IsTrue(Composes(Bare, "systemd", "Hyprland", "alta"));
        Assert.IsTrue(Composes(Bare with { Desktop = "KDE" }, "kwin_wayland", "plasmashell"));
        Assert.IsTrue(Composes(Bare with { Desktop = null, Variable = "", Setting = "", Modifiers = "" }), "a variable that is empty names nothing");
        Assert.IsTrue(Composes(Bare with { Modifiers = "@im=none" }));
        Assert.IsTrue(Composes(Bare with { Modifiers = "@im=none @other=value" }));
        Assert.IsTrue(Composes(Bare with { Modifiers = "@im=local" }));
        Assert.IsTrue(Composes(Bare with { Modifiers = "@im= @other=value" }));
        Assert.IsTrue(Composes(Bare with { Gtk = new Version(4, 20) }), "the first version that stopped composing");
    }

    [TestMethod]
    public void AGtkThatComposes_IsLeftAlone()
    {
        Assert.IsFalse(Composes(Bare with { Wayland = false }), "X11");
        Assert.IsFalse(Composes(Bare with { Gtk = new Version(4, 18) }));
    }

    [TestMethod]
    public void AnInputMethodOfTheSession_IsKept()
    {
        foreach (var program in new[] { "ibus-daemon", "fcitx5", "fcitx", "kime", "maliit-keyboard", "plasma-keyboard", "squeekboard", "phosh-osk-stub", "phosh-osk-stevi" })
            Assert.IsFalse(Composes(Bare, "Hyprland", program), program);
        // Named by the session, or started by GNOME, it may run only later.
        Assert.IsFalse(Composes(Bare with { Modifiers = "@im=fcitx" }));
        Assert.IsFalse(Composes(Bare with { Modifiers = "@other=value @im=ibus @extra=1" }));
        Assert.IsFalse(Composes(Bare with { Desktop = "ubuntu:GNOME" }));
        Assert.IsFalse(Composes(Bare with { Desktop = "gnome:GNOME-Classic" }));
        Assert.IsTrue(Composes(Bare with { Desktop = "NotGNOME" }));
    }

    [TestMethod]
    public void OnlyLiveInputMethodsOfTheCurrentUserCount()
    {
        var proc = Directory.CreateTempSubdirectory("codealta-proc-");
        try
        {
            void Process(string pid, string name, int effectiveUid, string state)
            {
                var folder = proc.CreateSubdirectory(pid).FullName;
                File.WriteAllText(Path.Combine(folder, "comm"), name + "\n");
                File.WriteAllText(Path.Combine(folder, "status"), $"State:\t{state}\nUid:\t0\t{effectiveUid}\t0\t0\n");
            }

            bool ComposesHere() => DesktopInputMethod.ComposesInGtk(Bare, () => DesktopInputMethod.RunningPrograms(proc.FullName));
            Process("self", "alta", 1000, "R (running)");
            Process("1", "ibus-daemon", 120, "S (sleeping)");
            Process("2", "fcitx5", 1000, "Z (zombie)");
            proc.CreateSubdirectory("3"); // Exited before comm could be read.
            Assert.IsTrue(ComposesHere());
            Process("4", "fcitx5", 1000, "S (sleeping)");
            Assert.IsFalse(ComposesHere());
        }
        finally { proc.Delete(recursive: true); }
    }

    [TestMethod]
    public void EffectiveUid_IsReadFromProcStatus()
    {
        Assert.AreEqual(1000u, DesktopInputMethod.ParseEffectiveUid("Name:\tibus-daemon\nUid:\t1000\t1000\t1000\t1000\nGid:\t1000\t1000\t1000\t1000\n"));
        Assert.AreEqual(120u, DesktopInputMethod.ParseEffectiveUid("Name:\tibus-daemon\nUid:\t0\t120\t120\t120\n"));
        Assert.IsNull(DesktopInputMethod.ParseEffectiveUid("Name:\tibus-daemon\n"));
    }

    [TestMethod]
    public void AnInputMethodTheUserChose_IsKept_WithoutLookingAtThePrograms()
    {
        static IEnumerable<string> Unasked() => throw new AssertFailedException("The programs were read.");
        Assert.IsFalse(DesktopInputMethod.ComposesInGtk(Bare with { Variable = "wayland" }, Unasked));
        Assert.IsFalse(DesktopInputMethod.ComposesInGtk(Bare with { Setting = "fcitx" }, Unasked));
    }
}
