using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Launch;
using CodeAlta.Plugin.Browser;

namespace CodeAlta.Browser.Tests;

[TestClass]
public sealed class ChromeForTestingTests
{
    [TestMethod]
    [DataRow("win64", "chrome.exe")]
    [DataRow("mac-arm64", "Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing")]
    [DataRow("mac-x64", "Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing")]
    [DataRow("linux64", "chrome")]
    public void PinsTheFullStableBrowser(string platform, string executable)
    {
        var asset = ChromeForTesting.FindAsset(platform)!;
        Assert.AreEqual($"https://storage.googleapis.com/chrome-for-testing-public/{ChromeForTesting.Version}/{platform}/chrome-{platform}.zip", asset.Address.AbsoluteUri);
        Assert.IsGreaterThan(0L, asset.Size);
        Assert.HasCount(32, Convert.FromHexString(asset.Sha256));
        Assert.AreEqual($"chrome-{platform}/{executable}", asset.Executable("").Replace('\\', '/'));
    }

    [TestMethod]
    public async Task TheManifestReportsOnlyStableAndCannotChangeThePin()
    {
        using var folder = new BrowserPluginTests.TempFolder();
        var manifest = """{"channels":{"Beta":{"version":"999.0.1.1"},"Stable":{"version":"888.0.2.3","downloads":{"chrome":[]}}}}""";
        var installer = new ChromeForTestingInstaller(folder.Path, ChromeForTesting.FindAsset("win64")!,
            new Handler(ChromeForTesting.Manifest, Encoding.UTF8.GetBytes(manifest)));
        Assert.IsNull(installer.Status.Stable);
        await installer.CheckAsync(CancellationToken.None);
        Assert.AreEqual("888.0.2.3", installer.Status.Stable);
        Assert.IsTrue(installer.Status.NewerStable);
        Assert.AreEqual(ChromeForTesting.Version, installer.Status.Version);
        foreach (var invalid in new[] { "{}", """{"channels":{"Stable":{"version":"1.0"}}}""", """{"channels":{"Stable":{"version":123}}}""" })
            Assert.Throws<InvalidDataException>(() => ChromeForTestingInstaller.ReadStable(Encoding.UTF8.GetBytes(invalid)));
    }

    [TestMethod]
    public async Task OnlyACompleteVerifiedDownloadJoinsTheCatalogAndRemovalLeavesProfilesAlone()
    {
        var asset = ChromeForTesting.Current ?? throw new AssertInconclusiveException("No pin for this platform.");
        using var folder = new BrowserPluginTests.TempFolder();
        var root = folder.Path;
        var directory = asset.DirectoryOf(root);
        var previous = Path.Combine(root, "1.0.0.0", asset.Platform);
        Directory.CreateDirectory(Path.GetDirectoryName(asset.Executable(previous))!);
        File.WriteAllText(asset.Executable(previous), "old");
        File.WriteAllText(Path.Combine(previous, ChromeForTesting.Marker), "");
        var profile = Path.Combine(root, "profile");
        Directory.CreateDirectory(profile);
        var environment = new BrowserEnvironment { Platform = BrowserPlatform.Windows, Home = root, Variable = _ => null };
        var zip = Archive(asset.Executable("").Replace('\\', '/'));
        var installer = Fake(root, asset, zip);
        Assert.AreEqual("1.0.0.0", installer.Status.InstalledVersion);
        Assert.IsEmpty(BrowserCatalog.Find(environment, root));
        var progress = await installer.DownloadAsync(CancellationToken.None).ToListAsync();
        Assert.IsTrue(progress.All(item => item.Error is null));
        Assert.IsTrue(progress.Any(item => item.Installing && item.Received == zip.Length));
        Assert.IsFalse(Directory.Exists(previous));
        Assert.IsFalse(File.Exists(Path.Combine(directory, asset.Folder + ".zip")));
        Assert.AreEqual(ChromeForTesting.Version, installer.Status.InstalledVersion);
        var browser = BrowserCatalog.Find(environment, root).Single();
        Assert.AreEqual(ChromeForTesting.Id, browser.Id);
        Assert.AreEqual(ChromeForTesting.Version, browser.Version);
        Assert.AreEqual("program", File.ReadAllText(browser.ExecutablePath));
        if (!OperatingSystem.IsWindows()) Assert.IsTrue(File.GetUnixFileMode(browser.ExecutablePath).HasFlag(UnixFileMode.UserExecute));
        Assert.IsNotNull(browser.Refusal(BrowserProfileKind.User));
        Assert.IsNull(browser.Refusal(BrowserProfileKind.Persistent));
        var usage = BrowserChoice.ReadUsage(environment, [browser]);
        Assert.AreEqual(browser, BrowserChoice.Choose(usage, null, null, BrowserProfileKind.Isolated, DateTimeOffset.UtcNow, out _)!.Browser);
        File.Delete(Path.Combine(directory, ChromeForTesting.Marker));
        Assert.IsEmpty(BrowserCatalog.Find(environment, root));
        installer.Remove();
        Assert.IsFalse(Directory.Exists(directory));
        Assert.IsTrue(Directory.Exists(profile));
    }

    [TestMethod]
    public async Task RejectsCorruptionUnexpectedPathsAndMissingPrograms()
    {
        var asset = ChromeForTesting.FindAsset("linux64")!;
        foreach (var path in new[] { "chrome-linux64/chrome", "chrome-linux64/../../escape", "chrome-linux64/not-chrome" })
        {
            using var folder = new BrowserPluginTests.TempFolder();
            var bytes = Archive(path);
            var installer = Fake(folder.Path, asset, bytes);
            var corrupt = path == "chrome-linux64/chrome";
            if (corrupt) bytes[^1] ^= 1;
            var progress = await installer.DownloadAsync(CancellationToken.None).ToListAsync();
            Assert.AreEqual(corrupt ? "checksum" : "disk", progress[^1].Error);
            Assert.IsNull(installer.Status.InstalledVersion);
            Assert.IsFalse(Directory.Exists(asset.DirectoryOf(folder.Path)));
            Assert.IsFalse(File.Exists(Path.Combine(folder.Path, ChromeForTesting.Version, "escape")));
        }
    }

    [TestMethod]
    public async Task APreviouslyDownloadedZipIsRecheckedBeforeExtraction()
    {
        using var folder = new BrowserPluginTests.TempFolder();
        var asset = ChromeForTesting.FindAsset("linux64")!;
        var bytes = Archive("chrome-linux64/chrome");
        var installer = Fake(folder.Path, asset, bytes);
        var partial = Directory.CreateDirectory(asset.DirectoryOf(folder.Path) + ".partial");
        bytes[^1] ^= 1;
        var path = Path.Combine(partial.FullName, asset.Folder + ".zip");
        File.WriteAllBytes(path, bytes);
        var progress = await installer.DownloadAsync(CancellationToken.None).ToListAsync();
        Assert.AreEqual("checksum", progress[^1].Error);
        Assert.IsFalse(File.Exists(path));
        Assert.IsNull(installer.Status.InstalledVersion);
    }

    [TestMethod]
    public async Task CancelStopsTheRequestAndDoesNotPublishTheBrowser()
    {
        using var folder = new BrowserPluginTests.TempFolder();
        using var cancellation = new CancellationTokenSource();
        var asset = ChromeForTesting.FindAsset("linux64")!;
        var installer = new ChromeForTestingInstaller(folder.Path, asset, new Handler(asset.Address.AbsoluteUri, [], cancellation.Cancel));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await installer.DownloadAsync(cancellation.Token).ToListAsync());
        Assert.IsNull(installer.Status.InstalledVersion);
        installer.Remove();
        Assert.IsFalse(Directory.Exists(asset.DirectoryOf(folder.Path) + ".partial"));
    }

    [TestMethod]
    public void NamesTheLibraryReportedByTheLinuxLoader()
    {
        foreach (var name in new[] { "libnss3.so", "libgbm.so.1" })
            Assert.AreEqual(name, ChromiumLauncher.MissingLibrary($"chrome: error while loading shared libraries: {name}: cannot open shared object file: No such file or directory"));
        Assert.IsNull(ChromiumLauncher.MissingLibrary("profile is in use"));
    }

    private static ChromeForTestingInstaller Fake(string root, ChromeForTesting asset, byte[] bytes)
        => new(root, asset with { Size = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) }, new Handler(asset.Address.AbsoluteUri, bytes));

    private static byte[] Archive(string name)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(name);
            entry.ExternalAttributes = unchecked((int)0x81ed0000);
            using var output = entry.Open();
            output.Write("program"u8);
        }

        return bytes.ToArray();
    }

    private sealed class Handler(string address, byte[] bytes, Action? start = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(address, request.RequestUri!.AbsoluteUri);
            start?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }
}
