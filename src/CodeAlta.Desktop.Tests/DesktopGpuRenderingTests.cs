using System.Runtime.InteropServices;
using CodeAlta.Desktop;

namespace CodeAlta.Desktop.Tests;

/// <summary>Which of the option, the variable of the user and the setting decides whether the GPU draws the windows.</summary>
[TestClass]
public sealed class DesktopGpuRenderingTests
{
    [TestMethod]
    [DataRow(false, null, "auto", null, DisplayName = "Automatic leaves the choice to NeoAstra")]
    [DataRow(false, null, "on", "0", DisplayName = "On")]
    [DataRow(false, null, "off", "1", DisplayName = "Off")]
    [DataRow(false, "0", "off", null, DisplayName = "The variable of the user wins over the setting")]
    [DataRow(false, "", "on", null, DisplayName = "An empty variable too")]
    [DataRow(true, null, "on", "1", DisplayName = "--no-gpu wins over the setting")]
    [DataRow(true, "0", "on", "1", DisplayName = "--no-gpu wins over the variable")]
    public void Choose_GivesTheValueOfTheVariable(bool noGpu, string? variable, string mode, string? expected)
        => Assert.AreEqual(expected, DesktopGpuRendering.Choose(noGpu, variable, mode).Value);

    [TestMethod]
    public void NoGpuOption_IsParsedAndForwardedOnLinux_AndRefusedElsewhere()
    {
        var parsed = DesktopCommandLine.TryParse(["--dev", "--no-gpu"], static _ => true, static _ => false, out var options, out var error);
        if (!OperatingSystem.IsLinux())
        {
            Assert.IsFalse(parsed);
            Assert.AreEqual("--no-gpu is for Linux.", error);
            return;
        }

        Assert.IsTrue(parsed, error);
        Assert.IsTrue(options!.Developer && options.NoGpu);
        var forwarded = DesktopTerminalStart.Arguments(options).ToArray();
        Assert.IsTrue(DesktopCommandLine.TryParse(forwarded, static _ => true, static _ => false, out var again, out error), error);
        Assert.IsTrue(again!.Developer && again.NoGpu);

        Assert.IsFalse(DesktopCommandLine.TryParse(["--exit", "--no-gpu"], static _ => true, static _ => false, out _, out _));
        Assert.IsFalse(DesktopCommandLine.TryParse(["--no-gpu", "--no-gpu"], static _ => true, static _ => false, out _, out _));
    }

    [TestMethod]
    [DoNotParallelize] // Changes the environment of the process.
    public void Apply_ReachesNativeCode_AndNotTheProgramsCodeAltaStarts()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string variable = DesktopGpuRendering.Variable;
        var root = Directory.CreateTempSubdirectory("codealta-gpu-").FullName;
        var (managed, native) = (Environment.GetEnvironmentVariable(variable), Native());
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            g_unsetenv(variable);
            var options = new DesktopLaunchOptions(root, root, new(root, null, null, null));
            DesktopGpuRendering.Apply(options);
            Assert.IsNull(Native(), "Automatic leaves the variable to NeoAstra.");

            Assert.IsTrue((DesktopPreferences.Default with { GpuRendering = "on" }).Save(root));
            DesktopGpuRendering.Apply(options);
            Assert.AreEqual("0", Native());

            DesktopGpuRendering.Apply(options with { NoGpu = true });
            Assert.AreEqual("1", Native());
            Assert.IsNull(Environment.GetEnvironmentVariable(variable), "The programs CodeAlta starts get the environment of .NET.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, managed);
            if (native is null) g_unsetenv(variable);
            else g_setenv(variable, native, 1);
            Directory.Delete(root, recursive: true);
        }

        static string? Native() => Marshal.PtrToStringUTF8(g_getenv(variable));
    }

    [TestMethod]
    public void AlreadyRunning_NamesTheCommandThatExitsThatInstance()
    {
        var options = new DesktopLaunchOptions("data", "catalog", new("project", null, null, null)) { NoGpu = true };
        StringAssert.Contains(DesktopGpuRendering.AlreadyRunning(options), " with alta --exit,");
        StringAssert.Contains(DesktopGpuRendering.AlreadyRunning(options with { Developer = true }), " with alta --dev --exit,");
        StringAssert.Contains(DesktopGpuRendering.AlreadyRunning(options with { Profile = "/work/my profile" }), " with alta --profile \"/work/my profile\" --exit,");
    }

    [DllImport("libglib-2.0.so.0")]
    private static extern nint g_getenv([MarshalAs(UnmanagedType.LPUTF8Str)] string variable);

    [DllImport("libglib-2.0.so.0")]
    private static extern int g_setenv([MarshalAs(UnmanagedType.LPUTF8Str)] string variable, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);

    [DllImport("libglib-2.0.so.0")]
    private static extern void g_unsetenv([MarshalAs(UnmanagedType.LPUTF8Str)] string variable);
}
