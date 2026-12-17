namespace CodeAlta.Sandbox.Tests;

[TestClass]
public sealed class SandboxCommandLineTests
{
    [TestMethod]
    public void OnWindows_EachArgumentReachesTheProgramAsItIs()
    {
        Assert.AreEqual("\"C:\\Program Files\\claude.exe\" -p plain \"two words\" \"\"",
            SandboxCommandLine.CreateForWindows("C:\\Program Files\\claude.exe", ["-p", "plain", "two words", ""]));
        // Quotes are escaped, and the backslashes before them doubled; other backslashes stay as they are.
        Assert.AreEqual("\"x\" \"{\\\"a\\\":\\\"b\\\"}\" C:\\dir\\ \"C:\\my dir\\\\\" \"a\\\\\\\"b\"",
            SandboxCommandLine.CreateForWindows("x", ["{\"a\":\"b\"}", "C:\\dir\\", "C:\\my dir\\", "a\\\"b"]));
    }

    [TestMethod]
    public void ForAShell_EachArgumentIsQuotedWhole()
    {
        Assert.AreEqual("'/usr/bin/claude' '--mcp-config' '{\"a\":\"$HOME\"}' 'it'\\''s'",
            SandboxCommandLine.CreateForShell("/usr/bin/claude", ["--mcp-config", "{\"a\":\"$HOME\"}", "it's"]));
    }

    [TestMethod]
    public void OnWindows_TheLineSplitsBackIntoTheSameArguments()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The rules of CommandLineToArgvW are those of Windows.");
        string[] arguments = ["--mcp-config", "{\"mcpServers\":{\"codealta\":{\"type\":\"sdk\",\"name\":\"codealta\"}}}", "C:\\a b\\", "x\\\"y", "", "plain"];

        var split = Split(SandboxCommandLine.CreateForWindows("C:\\tools\\claude.exe", arguments));

        CollectionAssert.AreEqual(new[] { "C:\\tools\\claude.exe" }.Concat(arguments).ToArray(), split);
    }

    [TestMethod]
    public void ForWorker_MacOsBundleProcessPath_PrefersUnpatchedApphostInBaseDirectory()
    {
        const string bundleExe = "/Users/alice/Applications/CodeAlta.app/Contents/MacOS/CodeAlta";
        const string baseDir = "/Users/alice/.dotnet/tools/.store/codealta/5.2.0/codealta.osx-arm64/5.2.0/tools/net11.0/osx-arm64/";
        const string apphost = "/Users/alice/.dotnet/tools/.store/codealta/5.2.0/codealta.osx-arm64/5.2.0/tools/net11.0/osx-arm64/alta";

        var line = SandboxCommandLine.ForWorker(
            bundleExe,
            baseDir,
            "alta",
            apphost + ".dll",
            isWindows: false,
            path => path == apphost);

        Assert.AreEqual($"'{apphost}' '--sandbox-worker'", line);
    }

    [TestMethod]
    public void ForWorker_OutsideLauncherAndPrefixSibling_PreferBaseDirectoryApphost()
    {
        const string baseDir = "/Users/alice/.dotnet/tools/.store/codealta/bin";
        const string apphost = "/Users/alice/.dotnet/tools/.store/codealta/bin/alta";
        const string sibling = "/Users/alice/.dotnet/tools/.store/codealta/bin2/alta";

        var fromSymlink = SandboxCommandLine.ForWorker("/Users/alice/.dotnet/tools/alta", baseDir, "alta", null, isWindows: false, path => path == apphost);
        var fromSiblingPrefix = SandboxCommandLine.ForWorker(sibling, baseDir, "alta", null, isWindows: false, path => path == apphost);

        Assert.AreEqual($"'{apphost}' '--sandbox-worker'", fromSymlink);
        Assert.AreEqual($"'{apphost}' '--sandbox-worker'", fromSiblingPrefix);
    }

    [TestMethod]
    public void ForWorker_ProcessInsideBaseDirectory_KeepsProcessPath()
    {
        const string bundleDir = "/Applications/CodeAlta.app/Contents/MacOS/";
        const string bundleExe = "/Applications/CodeAlta.app/Contents/MacOS/CodeAlta";

        var line = SandboxCommandLine.ForWorker(bundleExe, bundleDir, "alta", null, isWindows: false, _ => true);

        Assert.AreEqual($"'{bundleExe}' '--sandbox-worker'", line);
    }

    [TestMethod]
    public void ForWorker_DotnetHost_PassesEntryAssemblyBeforeWorkerOption()
    {
        const string dll = "/Users/alice/app/alta.dll";
        var unix = SandboxCommandLine.ForWorker("/usr/local/share/dotnet/dotnet", "/Users/alice/app/", "alta", dll, isWindows: false, path => path == dll);
        Assert.AreEqual("'/usr/local/share/dotnet/dotnet' '/Users/alice/app/alta.dll' '--sandbox-worker'", unix);

        const string winDll = @"C:\code\my app\alta.dll";
        var windows = SandboxCommandLine.ForWorker(@"C:\Program Files\dotnet\dotnet.exe", @"C:\code\my app\", "alta", null, isWindows: true, path => path == winDll);
        Assert.AreEqual("\"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\code\\my app\\alta.dll\" --sandbox-worker", windows);
    }

    [TestMethod]
    public void ForWorker_SpecialCharactersInPath_QuotesSafelyForShell()
    {
        const string baseDir = "/Users/o'neil/$dir/";
        const string apphost = "/Users/o'neil/$dir/alta";

        var line = SandboxCommandLine.ForWorker("/Users/o'neil/Applications/CodeAlta.app/Contents/MacOS/CodeAlta", baseDir, "alta", null, isWindows: false, path => path == apphost);

        Assert.AreEqual("'/Users/o'\\''neil/$dir/alta' '--sandbox-worker'", line);
    }

    private static string[] Split(string line)
    {
        var pointer = CommandLineToArgvW(line, out var count);
        try
        {
            var result = new string[count];
            for (var index = 0; index < count; index++)
                result[index] = System.Runtime.InteropServices.Marshal.PtrToStringUni(System.Runtime.InteropServices.Marshal.ReadIntPtr(pointer, index * IntPtr.Size))!;
            return result;
        }
        finally
        {
            LocalFree(pointer);
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
