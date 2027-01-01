using CodeAlta.Desktop.Rpc;
using CodeAlta.ModelServers;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopSystemInfoTests
{
    private static Task<HardwareInventory> Hardware(CancellationToken cancellationToken) => Task.FromResult(new HardwareInventory("linux", "x64", "Ryzen", 64L << 30,
        [new GpuInfo("gpu0", "amd", "Radeon RX", 24L << 30, false, null, "1002:744c"), new GpuInfo("gpu1", "amd", "Radeon Graphics", 512L << 20, true, null, null)],
        new MachineLibraries(null, null, null, false, false, null), []));

    [TestMethod]
    public async Task TheFacts_NameTheSystem_AndNothingOfTheUser()
    {
        var variables = new Dictionary<string, string> { ["XDG_CURRENT_DESKTOP"] = "KDE", ["XDG_SESSION_TYPE"] = "wayland", ["GSK_RENDERER"] = "/home/someone/gl", ["WEBKIT_INSPECTOR_SERVER"] = "workstation:9222", ["TOKEN"] = "token-value" };
        var info = new DesktopSystemInfo(Hardware)
        {
            Run = static (program, arguments, _) => Task.FromResult<string?>(program switch { "busctl" when arguments is ["--system", "--auto-start=no", "call", ..] => "v s \"power-saver\"\n", "pmset" => " lowpowermode         1\n", _ => null }),
            Home = "/home/someone", WebView = "webkitgtk 2.54.5", Arguments = ["--dev", "--profile=/home/someone/secret-project", "--root", "/home/someone/other"],
            Variable = name => variables.GetValueOrDefault(name),
            Plugins = static () => ["Browser", "Mine 1.2.0"],
        };
        var facts = (await info.ReadAsync(default)).ToDictionary(static fact => fact.Label, static fact => fact.Value);
        StringAssert.StartsWith(facts["Processor"], "Ryzen, ");
        Assert.AreEqual("64 GiB", facts["Installed memory"]);
        Assert.AreEqual("Radeon RX (1002:744c, 24 GiB); Radeon Graphics (integrated)", facts["GPU"]);
        Assert.AreEqual("webkitgtk 2.54.5", facts["Web view"]);
        Assert.AreEqual("--dev --profile --root", facts["Start options"]);
        Assert.AreEqual("Browser, Mine 1.2.0", facts["Plugins"]);
        Assert.IsFalse(string.IsNullOrEmpty(facts["Operating system"]));
        Assert.IsFalse(facts.ContainsKey("Monitors"), "what cannot be read is left out");
        if (OperatingSystem.IsLinux())
        {
            Assert.AreEqual("power-saver", facts["Power mode"]);
            Assert.AreEqual("KDE, wayland", facts["Desktop session"]);
            Assert.AreEqual("GSK_RENDERER=~/gl", facts["Drawing variables"]);
        }
        else
        {
            Assert.IsFalse(facts.ContainsKey("Drawing variables"));
        }

        var line = DesktopSystemInfo.Describe(await info.ReadAsync(default), "; ");
        StringAssert.StartsWith(line, "CodeAlta: ");
        foreach (var secret in new[] { "someone", "secret-project", "token-value", "workstation", "\n" }) Assert.IsFalse(line.Contains(secret, StringComparison.Ordinal), $"{secret}: {line}");
    }

    [TestMethod]
    public async Task AComputerThatTellsNothing_StillGivesTheRest()
    {
        var info = new DesktopSystemInfo(static _ => Task.FromException<HardwareInventory>(new IOException("no")))
        {
            Run = static (_, _, _) => Task.FromResult<string?>(null), Displays = static () => throw new InvalidOperationException("closed"), Arguments = [], Variable = static _ => null,
        };
        var ids = (await info.ReadAsync(default)).Select(static fact => fact.Label).ToArray();
        CollectionAssert.Contains(ids, "Operating system");
        CollectionAssert.Contains(ids, "Processor");
        foreach (var missing in new[] { "Installed memory", "GPU", "Monitors", "Start options", "Plugins", "Drawing variables", "Desktop session" }) CollectionAssert.DoesNotContain(ids, missing);
    }

    [TestMethod]
    public async Task TheFacts_SayWhichDotnetRunsAndWhere()
    {
        var facts = (await new DesktopSystemInfo(Hardware) { Home = "", Run = static (_, _, _) => Task.FromResult<string?>(null) }.ReadAsync(default)).ToDictionary(static fact => fact.Label, static fact => fact.Value);
        // The version as the runtime names itself: the one of a preview says so.
        Assert.AreEqual(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, facts[".NET runtime"]);
        Assert.AreEqual(Environment.ProcessPath, facts["Executable"]);
        // The tests run on the shared runtime of a .NET installation: the folder that holds `shared/Microsoft.NETCore.App/<version>`.
        var (folder, root) = (facts["Runtime folder"], facts[".NET installation"]);
        Assert.IsTrue(File.Exists(Path.Combine(folder, Path.GetFileName(typeof(object).Assembly.Location))), folder);
        Assert.AreEqual(Path.GetFullPath(folder), Path.GetFullPath(Path.Combine(root, "shared", "Microsoft.NETCore.App", Path.GetFileName(folder))));
        Assert.IsTrue(File.Exists(Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")), root);
    }

    [TestMethod]
    public void WhatTheSystemsAnswer_IsRead()
    {
        Assert.AreEqual("balanced", DesktopSystemInfo.BusString("v s \"balanced\"\n"));
        foreach (var answer in new[] { null, "", "v s \"\"", "v u 3" }) Assert.IsNull(DesktopSystemInfo.BusString(answer));
        Assert.IsTrue(DesktopSystemInfo.LowPowerMode("System-wide power settings:\n lowpowermode         1\n sleep 1"));
        Assert.IsFalse(DesktopSystemInfo.LowPowerMode(" lowpowermode         0"));
        Assert.IsNull(DesktopSystemInfo.LowPowerMode(" sleep 1"));
        StringAssert.Matches(DesktopSystemInfo.DescribeWebView("webkitgtk", "2.54.5"), new(@"^webkitgtk 2\.54\.5 \(NeoAstra \d+\.\d+\.\d+[^+]*\)$"));
        Assert.AreEqual("2560x1440 at 164.958 Hz, scale 1.25", DesktopSystemInfo.DescribeDisplay(2560, 1440, 164.958, 1.25));
        Assert.AreEqual("1920x1080, scale 1", DesktopSystemInfo.DescribeDisplay(1920, 1080, null, 1));
        Assert.AreEqual("~/a and ~/b", DesktopSystemInfo.ShortenHome("/home/me/a and /home/me/b", "/home/me/"));
        Assert.AreEqual("~ GSK_RENDERER=~/gl \"~\"", DesktopSystemInfo.ShortenHome("/home/me GSK_RENDERER=/home/me/gl \"/home/me\"", "/home/me"));
        foreach (var other in new[] { "/home/mette/a", "/home/me.old/a", "/home/me-2" }) Assert.AreEqual(other, DesktopSystemInfo.ShortenHome(other, "/home/me"));
        Assert.AreEqual("/a", DesktopSystemInfo.ShortenHome("/a", ""));
    }

    [TestMethod]
    public void TheStartOptions_AreToldWithoutTheirValues()
    {
        Assert.AreEqual("--dev --prompt --space --automated", DesktopSystemInfo.StartOptions(["--dev", "--prompt", "- fix the login\n- call Ann", "--space", "Secret", "--automated", "/home/me/a", "--", "-folder"]));
        Assert.AreEqual("--prompt", DesktopSystemInfo.StartOptions(["--prompt", "--wait"]), "what follows is the prompt");
        Assert.IsNull(DesktopSystemInfo.StartOptions(["/home/me/a"]));
    }

    [TestMethod]
    public async Task ThePage_ReadsTheFacts_UnlessItsHostKeepsNone()
    {
        Assert.AreEqual("unavailable", (await new BootService(developer: false).SystemInfoAsync(new(), default)).Status);
        var answer = await new BootService("epoch")
        {
            SystemInfo = new DesktopSystemInfo(Hardware)
            {
                Home = "/home/me", Run = static (_, _, _) => Task.FromResult<string?>(null),
                WebView = "bad\ntext", Plugins = static () => ["bad\u202etext"],
            },
        }.SystemInfoAsync(new(), default);
        Assert.AreEqual("ok", answer.Status);
        Assert.IsTrue(answer.Facts.Any(static fact => fact.Label == "GPU"));
        Assert.IsFalse(answer.Facts.Any(static fact => fact.Label is "Web view" or "Plugins"));
    }
}
