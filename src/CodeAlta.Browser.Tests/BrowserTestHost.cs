using System.Collections.Concurrent;
using System.Text.Json;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Drivers.Cdp;
using CodeAlta.Browser.Launch;
using CodeAlta.Browser.Tools;

namespace CodeAlta.Browser.Tests;

/// <summary>
/// A test of pages, not of starting or stopping a browser. Each test has exclusive use of a browser, even
/// when two methods of the class run together: input, focus and the clipboard belong to the browser.
/// </summary>
public abstract class BrowserPageTests
{
    private protected const string DedicatedBrowser = nameof(DedicatedBrowser);

    public TestContext TestContext { get; set; } = null!;

    private protected virtual BrowserEngine Engine => BrowserEngine.Chromium;

    private protected BrowserTestHost Host { get; private set; } = null!;

    [TestInitialize]
    public async Task StartAsync()
    {
        Host = await BrowserTestHost.StartAsync(Engine, TestContext.Properties.ContainsKey(DedicatedBrowser) ? null : TestContext)
            ?? throw new AssertInconclusiveException($"No {Engine} browser is installed on this computer.");
    }

    [TestCleanup]
    public async Task StopAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
    }
}

/// <summary>A fresh site, files and isolated browser contexts per test. Only the headless process and connection can be reused.</summary>
internal sealed class BrowserTestHost : IAsyncDisposable
{
    // At most one connection per worker. On a change of engine, close the previous browser rather
    // than keeping separate sets of idle Chromium and Firefox processes until assembly cleanup.
    private static readonly IdleBrowserPool Idle = new();
    private readonly TestContext? _reusableTest;

    private sealed class IdleBrowserPool
    {
        private readonly ConcurrentStack<IBrowserConnection> _connections = new();

        public bool TryPop(out IBrowserConnection connection) => _connections.TryPop(out connection!);

        public void Push(IBrowserConnection connection) => _connections.Push(connection);
    }

    private BrowserTestHost(IBrowserConnection connection, TestSite site, string folder, TestContext? reusableTest)
    {
        Connection = connection;
        Site = site;
        Folder = folder;
        _reusableTest = reusableTest;
    }

    public IBrowserConnection Connection { get; }

    public TestSite Site { get; }

    /// <summary>The folder the files of the tests go to.</summary>
    public string Folder { get; }

    /// <summary>The first installed browser of an engine: <c>CODEALTA_TEST_CHROMIUM</c> or <c>CODEALTA_TEST_FIREFOX</c> names another program.</summary>
    public static InstalledBrowser? Find(BrowserEngine engine)
    {
        var variable = engine == BrowserEngine.Firefox ? "CODEALTA_TEST_FIREFOX" : "CODEALTA_TEST_CHROMIUM";
        var browsers = BrowserCatalog.Find(BrowserEnvironment.Current());
        if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } program && File.Exists(program))
        {
            return new InstalledBrowser(engine == BrowserEngine.Firefox ? "firefox" : "chromium", Path.GetFileNameWithoutExtension(program), engine, program, null, null, []);
        }

        string[] order = engine == BrowserEngine.Firefox ? ["firefox", "firefox-developer", "firefox-nightly"] : ["edge", "chrome", "chromium", "brave", "chrome-beta", "edge-beta"];
        return order.Select(id => browsers.FirstOrDefault(browser => browser.Id == id)).FirstOrDefault(static browser => browser is not null);
    }

    public static async Task<BrowserTestHost?> StartAsync(BrowserEngine engine, TestContext? reusableTest = null)
    {
        if (Find(engine) is not { } browser) return null;
        var folder = Directory.CreateTempSubdirectory("codealta-browser-tests-").FullName;
        TestSite? site = null;
        try
        {
            site = await TestSite.StartAsync();
            if (reusableTest is not null && Idle.TryPop(out var idle))
            {
                if (!idle.IsClosed && idle.Browser.Engine == engine) return new BrowserTestHost(idle, site, folder, reusableTest);
                await idle.DisposeAsync();
            }

            return new BrowserTestHost(await LaunchAsync(browser), site, folder, reusableTest);
        }
        catch
        {
            if (site is not null) await site.DisposeAsync();
            await BrowserProcess.DeleteDirectoryAsync(folder);
            throw;
        }
    }

    private static async Task<IBrowserConnection> LaunchAsync(InstalledBrowser browser)
    {
        // The process owns the temporary profile. It must outlive the files of the test that first started it.
        var profile = Path.Combine(Path.GetTempPath(), "codealta-browser-tests", Guid.NewGuid().ToString("N"));
        var options = new BrowserLaunchOptions { Executable = browser.ExecutablePath, ProfileDirectory = profile, Headless = true, StartTimeout = TimeSpan.FromMinutes(2) };
        if (browser.Engine == BrowserEngine.Firefox)
            return await Drivers.BiDi.BiDiBrowserConnection.LaunchAsync(browser, options, CancellationToken.None);

        var launch = await ChromiumLauncher.LaunchAsync(options, CancellationToken.None);
        try
        {
            return await CdpBrowserConnection.ConnectAsync(browser, launch.Endpoint, launch.Process, CancellationToken.None);
        }
        catch
        {
            await launch.Process.DisposeAsync();
            throw;
        }
    }

    internal static async Task CloseIdleAsync()
    {
        while (Idle.TryPop(out var connection)) await connection.DisposeAsync();
    }

    /// <summary>
    /// A session of the tools in a context of its own, or in the windows of the browser's profile when not isolated; its
    /// selected tab follows the tab in front of the browser when asked, as in a browser the user opened.
    /// </summary>
    public BrowserSession NewSession(Func<Uri, CancellationToken, ValueTask<string?>>? checkNavigation = null, bool isolated = true, bool followFrontTab = false, BrowserSignIn? signIn = null,
        Func<BrowserContextOptions, BrowserContextOptions>? context = null)
    {
        var files = new BrowserFiles(Folder, [Folder], [Folder], Path.Combine(Folder, "tmp"));
        var options = new BrowserContextOptions { Isolated = isolated, DownloadDirectory = Path.Combine(Folder, "downloads") };
        if (context is not null) options = context(options);
        if (!options.Isolated && _reusableTest is not null) Assert.Fail("A test using the browser's own profile needs a dedicated browser.");
        return new BrowserSession(new BrowserSessionOptions
        {
            OpenContext = cancellationToken => Connection.CreateContextAsync(options, cancellationToken),
            Files = _ => ValueTask.FromResult(files),
            CheckNavigation = checkNavigation,
            NavigationTimeout = BrowserToolTesting.Deadline,
            FollowFrontTab = followFrontTab ? static () => true : null,
            SignIn = signIn,
        });
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Site.DisposeAsync();
            await BrowserProcess.DeleteDirectoryAsync(Folder);
        }
        catch
        {
            await Connection.DisposeAsync();
            throw;
        }

        // A failed test may have left a tab, a dialog or an unfinished operation behind.
        if (_reusableTest?.CurrentTestOutcome == UnitTestOutcome.Passed && !Connection.IsClosed) Idle.Push(Connection);
        else await Connection.DisposeAsync();
    }
}

/// <summary>Calls of tools in tests.</summary>
internal static class BrowserToolTesting
{
    /// <summary>
    /// How long a test waits for a call that may start the browser, or open its first context: the start of the browser,
    /// which may take its two minutes, and a command of the browser after it. Measured 2026-11-06 on Windows: Firefox opens
    /// its BiDi session in about 1 s alone, in 5 to 18 s under a load of a busy pwsh per core, and in more than 60 s in a full
    /// validation, where a deadline of 60 s failed the call. The deadline is only there to end a test that hangs.
    /// </summary>
    public static readonly TimeSpan Deadline = TestTime.Minutes(3);

    public static async Task<BrowserToolResult> CallAsync(this BrowserSession session, string tool, string arguments = "{}")
    {
        using var document = JsonDocument.Parse(arguments);
        using var timeout = new CancellationTokenSource(Deadline);
        return await session.CallAsync(tool, document.RootElement, timeout.Token);
    }

    public static async Task<string> OkAsync(this BrowserSession session, string tool, string arguments = "{}")
    {
        var result = await session.CallAsync(tool, arguments);
        Assert.IsFalse(result.IsError, $"{tool} failed: {result.Text}");
        return result.Text;
    }

    /// <summary>The uid of the first line of a snapshot that holds a text.</summary>
    public static string Uid(string snapshot, string text)
    {
        foreach (var line in snapshot.Split('\n'))
        {
            if (!line.Contains(text, StringComparison.Ordinal)) continue;
            var start = line.IndexOf("uid=", StringComparison.Ordinal) + 4;
            var end = line.IndexOf(' ', start);
            return end < 0 ? line[start..].Trim() : line[start..end];
        }

        Assert.Fail($"No line of the snapshot holds \"{text}\":\n{snapshot}");
        return string.Empty;
    }
}
