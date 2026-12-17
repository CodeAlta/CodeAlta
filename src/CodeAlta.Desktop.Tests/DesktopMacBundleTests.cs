using System.Diagnostics;
using System.Text;
using CodeAlta.Core.IO;
using CodeAlta.Desktop;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopMacBundleTests
{
    // The buffer of the SDK's host: the path of the application, then zeros up to 1025 bytes.
    private static byte[] Apphost(string path = "alta.dll", int zeros = 1025)
    {
        var bytes = new List<byte>(Encoding.ASCII.GetBytes("MACHO-HEADER"));
        var name = Encoding.UTF8.GetBytes(path);
        bytes.AddRange(name);
        bytes.AddRange(new byte[zeros - name.Length]);
        bytes.AddRange(Encoding.ASCII.GetBytes("TRAILER"));
        return [.. bytes];
    }

    [TestMethod]
    public void Host_StartsTheApplicationThroughTheLink_AndChangesNothingElse()
    {
        var apphost = Apphost();
        var host = DesktopMacBundle.Host(apphost, "../../../data/app/alta.dll");
        Assert.IsNotNull(host);
        Assert.AreEqual(apphost.Length, host.Length);
        var at = "MACHO-HEADER".Length;
        Assert.AreEqual("../../../data/app/alta.dll", Encoding.UTF8.GetString(host, at, "../../../data/app/alta.dll".Length));
        Assert.IsTrue(host.AsSpan(at + "../../../data/app/alta.dll".Length, 1024 - "../../../data/app/alta.dll".Length).IndexOfAnyExcept((byte)0) < 0);
        CollectionAssert.AreEqual(apphost[..at], host[..at]);
        CollectionAssert.AreEqual(apphost[(at + 1024)..], host[(at + 1024)..]);
        // The input is left as it was.
        Assert.AreEqual((byte)'a', apphost[at]);
    }

    [TestMethod]
    public void Host_IsNull_WhenThePathCannotBeReplacedSafely()
    {
        Assert.IsNull(DesktopMacBundle.Host(Apphost("other.dll"), "x/alta.dll"), "no path of the application");
        Assert.IsNull(DesktopMacBundle.Host([.. Apphost(), .. Apphost()], "x/alta.dll"), "two of them");
        Assert.IsNull(DesktopMacBundle.Host(Apphost(), new string('a', 1024)), "too long for the buffer");
        var dirty = Apphost();
        dirty["MACHO-HEADER".Length + 900] = 1;
        Assert.IsNull(DesktopMacBundle.Host(dirty, "x/alta.dll"), "something else follows the path");
        Assert.IsNull(DesktopMacBundle.Host(Apphost(zeros: 64), "x/alta.dll"), "the buffer is cut");
    }

    [TestMethod]
    public void HostPath_IsRelativeToTheBundlesExecutable()
    {
        Assert.AreEqual("../../../../Library/Application Support/CodeAlta/desktop/integration/app/alta.dll".Replace('/', Path.DirectorySeparatorChar),
            DesktopMacBundle.HostPath(Path.Combine("/Users", "me", "Applications", "CodeAlta.app"),
                Path.Combine("/Users", "me", "Library", "Application Support", "CodeAlta", "desktop", "integration", "app")));
    }

    [TestMethod]
    public void Fingerprint_DependsOnTheContent()
    {
        var host = new byte[] { 1, 2, 3 };
        var hosted = DesktopMacBundle.Fingerprint("plist", host, "script", "alta.icns");
        Assert.AreEqual(hosted, DesktopMacBundle.Fingerprint("plist", [1, 2, 3], "other script", "alta.icns"), "a host leaves the script out");
        Assert.IsTrue(hosted.StartsWith("host ", StringComparison.Ordinal));
        Assert.IsTrue(DesktopMacBundle.Fingerprint("plist", null, "script", "alta.icns").StartsWith("script ", StringComparison.Ordinal));
        Assert.AreNotEqual(hosted, DesktopMacBundle.Fingerprint("plist", [1, 2, 4], "script", "alta.icns"));
        Assert.AreNotEqual(hosted, DesktopMacBundle.Fingerprint("plist2", host, "script", "alta.icns"));
        Assert.AreNotEqual(hosted, DesktopMacBundle.Fingerprint("plist", host, "script", "alta-full.icns"));
    }

    [TestMethod]
    public void LoginShell_BecomesTheBundleAgain()
    {
        CollectionAssert.AreEqual(new string?[] { "/bin/zsh", "-l", "-c", "exec \"$0\" \"$@\"", "/Users/me/Applications/CodeAlta.app/Contents/MacOS/CodeAlta", "a b", "--dev", null },
            DesktopMacBundle.LoginShellArguments("/bin/zsh", "/Users/me/Applications/CodeAlta.app/Contents/MacOS/CodeAlta", ["a b", "--dev"]));
        Assert.IsTrue(DesktopMacBundle.IsBundleExecutable("/Users/me/Applications/CodeAlta.app/Contents/MacOS/CodeAlta"));
        Assert.IsFalse(DesktopMacBundle.IsBundleExecutable("/Users/me/.dotnet/tools/.store/codealta/1.9.0/codealta.osx-arm64/1.9.0/tools/net10.0/osx-arm64/alta"));
        Assert.IsFalse(DesktopMacBundle.IsBundleExecutable(null));
        foreach (var shell in new[] { "/bin/zsh", "/opt/homebrew/bin/bash", "/bin/sh", "/bin/dash", "/bin/ksh" }) Assert.IsTrue(DesktopMacBundle.IsLoginShell(shell), shell);
        foreach (var shell in new[] { "/opt/homebrew/bin/fish", "/usr/bin/nu", "zsh", "", null }) Assert.IsFalse(DesktopMacBundle.IsLoginShell(shell), shell ?? "null");
    }

    [TestMethod]
    public void IsRunningFromBundle_MatchesOnlyTheBundlesExecutable()
    {
        var bundle = Path.Combine(Path.GetTempPath(), "codealta-running", "CodeAlta.app");
        var executable = Path.Combine(bundle, "Contents", "MacOS", DesktopMacBundle.Executable);
        Assert.IsTrue(DesktopMacBundle.IsRunningFromBundle(executable, bundle));
        Assert.IsTrue(DesktopMacBundle.IsRunningFromBundle(executable, bundle + Path.DirectorySeparatorChar));
        Assert.IsFalse(DesktopMacBundle.IsRunningFromBundle("/Users/me/.dotnet/tools/.store/codealta/5.2.0/alta", bundle));
        Assert.IsFalse(DesktopMacBundle.IsRunningFromBundle(null, bundle));
        Assert.IsFalse(DesktopMacBundle.IsRunningFromBundle(executable, null));
    }

    [TestMethod]
    public void IsRunningFromBundle_ResolvesSymlinkedBundleParent()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("POSIX realpath symlink resolution is Unix-only.");
        var root = Path.Combine(Path.GetTempPath(), "codealta-running-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            var realApps = Path.Combine(root, "other", "real-apps");
            var linkApps = Path.Combine(root, "link-apps");
            var realBundle = Path.Combine(realApps, "CodeAlta.app");
            var realExecutable = Path.Combine(realBundle, "Contents", "MacOS", DesktopMacBundle.Executable);
            Directory.CreateDirectory(realApps);
            Directory.CreateSymbolicLink(linkApps, realApps);
            var linkedBundle = Path.Combine(linkApps, "CodeAlta.app");

            // The host resolves its own path before following the relative path embedded in it.
            var link = DesktopMacBundle.AppLink(Path.Combine(root, "data"));
            var version = Path.Combine(root, "store");
            Directory.CreateDirectory(version);
            DesktopMacBundle.RefreshAppLink(link, version);
            var relative = DesktopMacBundle.HostPath(linkedBundle, link);
            Assert.IsNotNull(relative);
            Assert.AreEqual(Path.Combine(link, "alta.dll"), Path.GetFullPath(relative, Path.GetDirectoryName(realExecutable)!));

            Directory.CreateDirectory(Path.GetDirectoryName(realExecutable)!);
            File.WriteAllText(realExecutable, string.Empty);
            Assert.IsTrue(DesktopMacBundle.IsRunningFromBundle(realExecutable, linkedBundle));
            Assert.AreEqual(relative, DesktopMacBundle.HostPath(linkedBundle, link), "a rewrite keeps the same target");

            // Even while Contents is momentarily absent mid-swap, the bundle folder still resolves through the symlinked parent.
            var contents = Path.Combine(realBundle, "Contents");
            var movedAside = Path.Combine(root, "moved-contents");
            Directory.Move(contents, movedAside);
            try { Assert.IsTrue(DesktopMacBundle.IsRunningFromBundle(realExecutable, linkedBundle)); }
            finally { Directory.Move(movedAside, contents); }

            var otherBundle = Path.Combine(realApps, "codealta.app");
            if (!Directory.Exists(otherBundle))
            {
                var otherExecutable = Path.Combine(otherBundle, "Contents", "MacOS", DesktopMacBundle.Executable);
                Directory.CreateDirectory(Path.GetDirectoryName(otherExecutable)!);
                File.WriteAllText(otherExecutable, string.Empty);
                Assert.IsFalse(DesktopMacBundle.IsRunningFromBundle(otherExecutable, realBundle));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void LauncherScript_ReexecKeepsTheWorkingDirectoryAndArguments()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("The bundle fallback runs under /bin/sh.");
        var root = Path.Combine(Path.GetTempPath(), "codealta-script-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var script = Path.Combine(root, "launcher");
            File.WriteAllText(script, DesktopIntegration.MacLauncherScript("/bin/sh", null));
            // Stand in for the tool with a shell that reports its argument and whether it is still in the starting folder.
            var start = new ProcessStartInfo("/bin/sh", ["-c", $"export {DesktopMacBundle.ReexecVariable}=$$:icon; exec /bin/sh \"$@\"",
                "start", script, "-c", "test -f launcher && printf '%s' \"$1\"", "tool", "my profile"])
            {
                WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, InheritedHandles = [],
            };
            start.Environment["HOME"] = "/";
            start.Environment["SHELL"] = "";
            var result = Process.RunAndCaptureText(start, TestTime.Seconds(10));
            Assert.AreEqual("my profile", result.StandardOutput, result.StandardError);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void ReexecArguments_PrependsExecutableAndNullTerminates()
    {
        var executable = "/Users/me/Applications/CodeAlta.app/Contents/MacOS/CodeAlta";
        CollectionAssert.AreEqual(new string?[] { executable, null }, DesktopMacBundle.ReexecArguments(executable, []));
        CollectionAssert.AreEqual(new string?[] { executable, "--profile", "/tmp/my profile", null },
            DesktopMacBundle.ReexecArguments(executable, ["--profile", "/tmp/my profile"]));
    }

    [TestMethod]
    public void EnvironmentWith_ReplacesKeyAndNullTerminates()
    {
        var env = new Dictionary<string, string>
        {
            [DesktopMacBundle.LoginVariable] = "1",
            [DesktopMacBundle.ReexecVariable] = "stale",
            ["PATH"] = "/usr/bin",
        };
        var updated = DesktopMacBundle.EnvironmentWith(env, DesktopMacBundle.ReexecVariable, "icon");
        Assert.IsNull(updated[^1]);
        CollectionAssert.Contains(updated, DesktopMacBundle.LoginVariable + "=1");
        CollectionAssert.Contains(updated, "PATH=/usr/bin");
        CollectionAssert.Contains(updated, DesktopMacBundle.ReexecVariable + "=icon");
        CollectionAssert.DoesNotContain(updated, DesktopMacBundle.ReexecVariable + "=stale");
    }

    [TestMethod]
    [DoNotParallelize]
    public void ConsumeReexec_ReadsClearsAndDecodesIconChange()
    {
        var previous = Environment.GetEnvironmentVariable(DesktopMacBundle.ReexecVariable);
        try
        {
            Environment.SetEnvironmentVariable(DesktopMacBundle.ReexecVariable, null);
            Assert.IsFalse(DesktopMacBundle.ConsumeReexec(out var iconChanged));
            Assert.IsFalse(iconChanged);

            Environment.SetEnvironmentVariable(DesktopMacBundle.ReexecVariable, string.Empty);
            Assert.IsFalse(DesktopMacBundle.ConsumeReexec(out iconChanged));
            Assert.IsFalse(iconChanged);
            Assert.IsNull(Environment.GetEnvironmentVariable(DesktopMacBundle.ReexecVariable));

            Environment.SetEnvironmentVariable(DesktopMacBundle.ReexecVariable, $"{Environment.ProcessId + 1}:icon");
            Assert.IsFalse(DesktopMacBundle.ConsumeReexec(out iconChanged));
            Assert.IsFalse(iconChanged);
            Assert.IsNull(Environment.GetEnvironmentVariable(DesktopMacBundle.ReexecVariable));

            Environment.SetEnvironmentVariable(DesktopMacBundle.ReexecVariable, DesktopMacBundle.ReexecMarker(iconChanged: false));
            Assert.IsTrue(DesktopMacBundle.ConsumeReexec(out iconChanged));
            Assert.IsFalse(iconChanged);
            Assert.IsNull(Environment.GetEnvironmentVariable(DesktopMacBundle.ReexecVariable));
            Assert.IsFalse(DesktopMacBundle.ConsumeReexec(out _));

            Environment.SetEnvironmentVariable(DesktopMacBundle.ReexecVariable, DesktopMacBundle.ReexecMarker(iconChanged: true));
            Assert.IsTrue(DesktopMacBundle.ConsumeReexec(out iconChanged));
            Assert.IsTrue(iconChanged);
            Assert.IsNull(Environment.GetEnvironmentVariable(DesktopMacBundle.ReexecVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DesktopMacBundle.ReexecVariable, previous);
        }
    }

    [TestMethod]
    public void AppLink_NamesTheRunningVersion()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("The link of the bundle is a macOS file.");
        var root = Path.Combine(Path.GetTempPath(), "codealta-applink-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (first, second) = (Path.Combine(root, "store", "1.0.0"), Path.Combine(root, "store", "1.1.0"));
            Directory.CreateDirectory(first);
            Directory.CreateDirectory(second);
            var link = DesktopMacBundle.AppLink(Path.Combine(root, "data"));
            Assert.IsTrue(DesktopMacBundle.RefreshAppLink(link, first + "/"));
            Assert.AreEqual(first, new DirectoryInfo(link).LinkTarget);
            Assert.IsFalse(DesktopMacBundle.RefreshAppLink(link, first), "already there");
            Assert.IsTrue(DesktopMacBundle.RefreshAppLink(link, second));
            Assert.AreEqual(second, new DirectoryInfo(link).LinkTarget);
            Directory.Delete(second);
            Assert.IsTrue(DesktopMacBundle.RefreshAppLink(link, first), "a link to a removed version is replaced");
            Assert.AreEqual(first, new DirectoryInfo(link).LinkTarget);
            Assert.IsFalse(File.Exists(link + ".new"));
            CollectionAssert.AreEqual(new[] { link }, Directory.GetFileSystemEntries(Path.GetDirectoryName(link)!));

            Directory.Delete(link);
            Directory.CreateDirectory(link);
            Assert.Throws<IOException>(() => DesktopMacBundle.RefreshAppLink(link, first));
            CollectionAssert.AreEqual(new[] { link }, Directory.GetFileSystemEntries(Path.GetDirectoryName(link)!),
                "failed replacement must clean up its temporary symlink");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task RefreshLocked_SerializesOverlappingRefreshes_AndEnsuresBothLaunchesUseLiveExecutable()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-bundle-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            var apps = Path.Combine(root, "Applications");
            var bundle = Path.Combine(apps, "CodeAlta.app");
            var dataRoot = Path.Combine(root, "data");
            var lockPath = DesktopMacBundle.LockPath(dataRoot);
            var stampPath = Path.Combine(dataRoot, "integration", "installed.txt");

            // Seed an existing bundle plus stale staging folders from prior interrupted runs.
            Assert.IsTrue(DesktopMacBundle.WriteCore(bundle, "OLD-PLIST", Encoding.UTF8.GetBytes("OLD-HOST"), "#!/bin/sh\necho old\n",
                icon: null, sign: _ => true, Directory.Move, cleanupStaleStaging: false));
            Directory.CreateDirectory(Path.GetDirectoryName(stampPath)!);
            File.WriteAllText(stampPath, "old-stamp");
            var legacyStale = Path.Combine(apps, ".CodeAlta-staging");
            var uniqueStale = Path.Combine(apps, $".CodeAlta-staging-99999-{Guid.NewGuid():N}");
            Directory.CreateDirectory(legacyStale);
            Directory.CreateDirectory(uniqueStale);

            using var firstInSign = new ManualResetEventSlim();
            using var allowFirstToFinish = new ManualResetEventSlim();
            using var secondReady = new ManualResetEventSlim();
            string? firstStagingDir = null;
            var prepareCount = 0;
            var writeCount = 0;
            var newHost = Encoding.UTF8.GetBytes("NEW-HOST");

            var firstTask = Task.Run(() => DesktopMacBundle.RefreshLocked(
                lockPath,
                TestTime.Seconds(10),
                stampPath,
                bundle,
                prepareStamp: () =>
                {
                    Interlocked.Increment(ref prepareCount);
                    return "new-stamp";
                },
                writeBundle: () =>
                {
                    Interlocked.Increment(ref writeCount);
                    var hosted = DesktopMacBundle.WriteCore(
                        bundle,
                        "NEW-PLIST",
                        newHost,
                        "#!/bin/sh\necho new\n",
                        icon: null,
                        sign: staged =>
                        {
                            firstStagingDir = Path.GetDirectoryName(staged);
                            firstInSign.Set();
                            Assert.IsTrue(allowFirstToFinish.Wait(TestTime.Seconds(10)), "first writer timed out waiting to finish");
                            return true;
                        },
                        Directory.Move,
                        cleanupStaleStaging: true);
                    Assert.IsTrue(hosted);
                    return false;
                }));

            Assert.IsTrue(firstInSign.Wait(TestTime.Seconds(10)), "first writer did not reach sign");
            Assert.IsNotNull(firstStagingDir);
            Assert.IsTrue(Directory.Exists(firstStagingDir), "first writer's staging folder should exist while signing");
            Assert.IsTrue(Directory.Exists(legacyStale), "staging cleanup must wait for a successful replacement");
            Assert.IsTrue(Directory.Exists(uniqueStale));

            var secondPrepared = 0;
            var secondTask = Task.Run(() =>
            {
                // Actually attempt the lock before releasing the first writer, independent of scheduling.
                var blocked = DesktopMacBundle.RefreshLocked(lockPath, TimeSpan.Zero, stampPath, bundle,
                    () => throw new AssertFailedException("concurrent prepare"), () => throw new AssertFailedException("concurrent write"));
                Assert.IsTrue(blocked.Contended);
                secondReady.Set();
                return DesktopMacBundle.RefreshLocked(
                    lockPath,
                    TestTime.Seconds(10),
                    stampPath,
                    bundle,
                    prepareStamp: () =>
                    {
                        Interlocked.Increment(ref prepareCount);
                        Interlocked.Increment(ref secondPrepared);
                        return "new-stamp";
                    },
                    writeBundle: () =>
                    {
                        Interlocked.Increment(ref writeCount);
                        return false;
                    });
            });

            Assert.IsTrue(secondReady.Wait(TestTime.Seconds(10)));
            Assert.AreEqual(0, Volatile.Read(ref secondPrepared), "second refresh must wait for the lock before preparing/checking stamp");
            Assert.IsTrue(Directory.Exists(firstStagingDir), "second refresh must not delete first writer's staging folder");

            allowFirstToFinish.Set();
            var changes = await Task.WhenAll(firstTask, secondTask).WithinAsync(TestTime.Seconds(20));

            Assert.IsTrue(changes[0].Written, "first launch should write the bundle");
            Assert.IsFalse(changes[0].Added);
            Assert.IsFalse(changes[1].Written, "second launch should see the updated stamp after acquiring the lock");
            Assert.IsFalse(changes[1].Added);
            Assert.AreEqual(2, prepareCount, "both launches should prepare and check the stamp under the lock");
            Assert.AreEqual(1, writeCount, "only the first launch should rewrite the bundle");
            Assert.AreEqual("new-stamp", File.ReadAllText(stampPath));
            var executable = DesktopMacBundle.ExecutablePath(bundle);
            CollectionAssert.AreEqual(newHost, File.ReadAllBytes(executable));
            Assert.AreEqual("NEW-PLIST", File.ReadAllText(Path.Combine(bundle, "Contents", "Info.plist")));
            Assert.IsFalse(Directory.EnumerateDirectories(apps, ".CodeAlta-staging*").Any(), "no staging directories should remain");

            // Both launches started from the old bundle executable:
            // - Launch 1 re-execs because it wrote the bundle.
            // - Launch 2 did not write, but its running binary was unlinked by Launch 1 (proc_pidpath returns null or staging/previous),
            //   so NeedsReexec still triggers re-exec and both processes end up on the live executable.
            var executableExists = File.Exists(executable);
            Assert.IsTrue(DesktopMacBundle.NeedsReexec(changes[0], liveProcessPath: null, bundle, executableExists));
            Assert.IsTrue(DesktopMacBundle.NeedsReexec(changes[1], liveProcessPath: null, bundle, executableExists));
            var staleMovedPath = Path.Combine(firstStagingDir!, "previous", "MacOS", DesktopMacBundle.Executable);
            Assert.IsTrue(DesktopMacBundle.NeedsReexec(changes[1], staleMovedPath, bundle, executableExists));
            Assert.IsFalse(DesktopMacBundle.NeedsReexec(default, liveProcessPath: executable, bundle, executableExists));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task RefreshLocked_SerializesTwoDistinctWrites_WithoutOverlappingStagingOrSwap()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-bundle-distinct-" + Guid.NewGuid().ToString("N"));
        try
        {
            var apps = Path.Combine(root, "Applications");
            var bundle = Path.Combine(apps, "CodeAlta.app");
            var dataRoot = Path.Combine(root, "data");
            var lockPath = DesktopMacBundle.LockPath(dataRoot);
            var stampPath = Path.Combine(dataRoot, "integration", "installed.txt");

            using var firstInSign = new ManualResetEventSlim();
            using var allowFirstToFinish = new ManualResetEventSlim();
            var activeWriters = 0;
            var maxConcurrentWriters = 0;

            void EnterWriter()
            {
                var current = Interlocked.Increment(ref activeWriters);
                int observed;
                while (current > (observed = Volatile.Read(ref maxConcurrentWriters)))
                    Interlocked.CompareExchange(ref maxConcurrentWriters, current, observed);
            }

            var firstTask = Task.Run(() => DesktopMacBundle.RefreshLocked(
                lockPath,
                TestTime.Seconds(10),
                stampPath,
                bundle,
                prepareStamp: () => "stamp-1",
                writeBundle: () =>
                {
                    EnterWriter();
                    try
                    {
                        DesktopMacBundle.WriteCore(
                            bundle,
                            "PLIST-1",
                            Encoding.UTF8.GetBytes("HOST-1"),
                            "#!/bin/sh\n",
                            icon: null,
                            sign: _ =>
                            {
                                firstInSign.Set();
                                Assert.IsTrue(allowFirstToFinish.Wait(TestTime.Seconds(10)));
                                return true;
                            },
                            Directory.Move,
                            cleanupStaleStaging: true);
                        return false;
                    }
                    finally { Interlocked.Decrement(ref activeWriters); }
                }));

            Assert.IsTrue(firstInSign.Wait(TestTime.Seconds(10)));

            using var secondReady = new ManualResetEventSlim();
            var secondTask = Task.Run(() =>
            {
                var blocked = DesktopMacBundle.RefreshLocked(lockPath, TimeSpan.Zero, stampPath, bundle,
                    () => "stamp-2", () => throw new AssertFailedException("concurrent write"));
                Assert.IsTrue(blocked.Contended);
                secondReady.Set();
                return DesktopMacBundle.RefreshLocked(
                    lockPath,
                    TestTime.Seconds(10),
                    stampPath,
                    bundle,
                    prepareStamp: () => "stamp-2",
                    writeBundle: () =>
                    {
                        EnterWriter();
                        try
                        {
                            DesktopMacBundle.WriteCore(
                                bundle,
                                "PLIST-2",
                                Encoding.UTF8.GetBytes("HOST-2"),
                                "#!/bin/sh\n",
                                icon: null,
                                sign: _ => true,
                                Directory.Move,
                                cleanupStaleStaging: true);
                            return false;
                        }
                        finally { Interlocked.Decrement(ref activeWriters); }
                    });
            });

            Assert.IsTrue(secondReady.Wait(TestTime.Seconds(10)));
            allowFirstToFinish.Set();
            var changes = await Task.WhenAll(firstTask, secondTask).WithinAsync(TestTime.Seconds(20));

            Assert.AreEqual(1, maxConcurrentWriters, "writers must never overlap");
            Assert.IsTrue(changes[0].Written);
            Assert.IsTrue(changes[0].Added);
            Assert.IsTrue(changes[1].Written);
            Assert.IsFalse(changes[1].Added);
            Assert.AreEqual("stamp-2", File.ReadAllText(stampPath));
            Assert.AreEqual("HOST-2", File.ReadAllText(DesktopMacBundle.ExecutablePath(bundle)));
            Assert.IsFalse(Directory.EnumerateDirectories(apps, ".CodeAlta-staging*").Any());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void WriteCore_RollsBackPreviousBundle_WhenSwapFails()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-bundle-rollback-" + Guid.NewGuid().ToString("N"));
        try
        {
            var apps = Path.Combine(root, "Applications");
            var bundle = Path.Combine(apps, "CodeAlta.app");
            var dataRoot = Path.Combine(root, "data");
            var lockPath = DesktopMacBundle.LockPath(dataRoot);
            var stampPath = Path.Combine(dataRoot, "integration", "installed.txt");

            Assert.IsTrue(DesktopMacBundle.WriteCore(bundle, "OLD-PLIST", Encoding.UTF8.GetBytes("OLD-EXE"), "#!/bin/sh\n",
                icon: null, sign: _ => true, Directory.Move, cleanupStaleStaging: false));
            File.WriteAllText(Path.Combine(bundle, "kept"), "stay");
            Directory.CreateDirectory(Path.GetDirectoryName(stampPath)!);
            File.WriteAllText(stampPath, "old-stamp");

            var targetContents = Path.Combine(bundle, "Contents");
            var change = DesktopMacBundle.RefreshLocked(
                lockPath,
                TestTime.Seconds(10),
                stampPath,
                bundle,
                prepareStamp: () => "new-stamp",
                writeBundle: () =>
                {
                    DesktopMacBundle.WriteCore(
                        bundle,
                        "NEW-PLIST",
                        Encoding.UTF8.GetBytes("NEW-EXE"),
                        "#!/bin/sh\n",
                        icon: null,
                        sign: _ => true,
                        moveDirectory: (source, destination) =>
                        {
                            if (Path.GetFileName(source) == "Contents" && destination == targetContents)
                                throw new IOException("simulated swap failure");
                            Directory.Move(source, destination);
                        },
                        cleanupStaleStaging: true);
                    return false;
                });

            Assert.IsFalse(change.Written, "failed write must not report Written");
            Assert.AreEqual("old-stamp", File.ReadAllText(stampPath), "stamp must remain unchanged after rollback");
            Assert.AreEqual("OLD-PLIST", File.ReadAllText(Path.Combine(bundle, "Contents", "Info.plist")));
            Assert.AreEqual("OLD-EXE", File.ReadAllText(DesktopMacBundle.ExecutablePath(bundle)));
            Assert.AreEqual("stay", File.ReadAllText(Path.Combine(bundle, "kept")));
            Assert.IsFalse(Directory.EnumerateDirectories(apps, ".CodeAlta-staging*").Any(), "staging directory should be removed after successful rollback");
            Assert.IsFalse(DesktopMacBundle.NeedsReexec(change, DesktopMacBundle.ExecutablePath(bundle), bundle, File.Exists(DesktopMacBundle.ExecutablePath(bundle))));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void WriteCore_PreservesStagingBackup_WhenRollbackAlsoFails()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-bundle-rollback-fail-" + Guid.NewGuid().ToString("N"));
        try
        {
            var apps = Path.Combine(root, "Applications");
            var bundle = Path.Combine(apps, "CodeAlta.app");
            Assert.IsTrue(DesktopMacBundle.WriteCore(bundle, "OLD-PLIST", Encoding.UTF8.GetBytes("OLD-EXE"), "#!/bin/sh\n",
                icon: null, sign: _ => true, Directory.Move, cleanupStaleStaging: false));

            var targetContents = Path.Combine(bundle, "Contents");
            Assert.Throws<IOException>(() => DesktopMacBundle.WriteCore(
                bundle,
                "NEW-PLIST",
                Encoding.UTF8.GetBytes("NEW-EXE"),
                "#!/bin/sh\n",
                icon: null,
                sign: _ => true,
                moveDirectory: (source, destination) =>
                {
                    if (destination == targetContents)
                        throw new IOException("simulated swap and rollback failure");
                    Directory.Move(source, destination);
                },
                cleanupStaleStaging: false));

            var remainingStaging = Directory.GetDirectories(apps, ".CodeAlta-staging-*");
            Assert.HasCount(1, remainingStaging, "staging must be kept when rollback fails so the previous bundle is not lost");
            var backup = Path.Combine(remainingStaging[0], "previous", "MacOS", DesktopMacBundle.Executable);
            Assert.AreEqual("OLD-EXE", File.ReadAllText(backup));

            // A retry can itself fail before any replacement is available.
            Assert.Throws<IOException>(() => DesktopMacBundle.WriteCore(bundle, "RETRY", [1], "#!/bin/sh\n", icon: null,
                sign: _ => throw new IOException("signing failed"), Directory.Move, cleanupStaleStaging: true));
            Assert.AreEqual("OLD-EXE", File.ReadAllText(backup));

            var unrelated = Path.Combine(apps, ".CodeAlta-staging-my-files");
            Directory.CreateDirectory(unrelated);
            DesktopMacBundle.WriteCore(bundle, "RETRY", [1], "#!/bin/sh\n", icon: null, sign: _ => true, Directory.Move, cleanupStaleStaging: true);
            Assert.IsFalse(Directory.Exists(remainingStaging[0]));
            Assert.IsTrue(Directory.Exists(unrelated));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void RefreshLocked_ReportsTheCommittedReplacementEvenIfWritingTheStampFails()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-bundle-stamp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bundle = Path.Combine(root, "CodeAlta.app");
            Directory.CreateDirectory(bundle);
            var stamp = Directory.CreateDirectory(Path.Combine(root, "installed.txt")).FullName;
            var change = DesktopMacBundle.RefreshLocked(DesktopMacBundle.LockPath(root), TimeSpan.Zero, stamp, bundle,
                () => "new-stamp", () =>
                {
                    DesktopMacBundle.WriteCore(bundle, "PLIST", [1], "#!/bin/sh\n", null, _ => true, Directory.Move, cleanupStaleStaging: true);
                    return true;
                });
            Assert.IsTrue(change.Written);
            Assert.IsTrue(change.IconChanged);
            Assert.IsTrue(File.Exists(DesktopMacBundle.ExecutablePath(bundle)));
            Assert.IsTrue(Directory.Exists(stamp));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void RefreshLocked_SkipsNonFatally_WhenLockTimesOut()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-bundle-timeout-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bundle = Path.Combine(root, "Applications", "CodeAlta.app");
            var dataRoot = Path.Combine(root, "data");
            var lockPath = DesktopMacBundle.LockPath(dataRoot);
            var stampPath = Path.Combine(dataRoot, "integration", "installed.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

            using var held = LockFile.Acquire(lockPath, TimeSpan.Zero);
            var prepared = false;
            var wrote = false;
            var change = DesktopMacBundle.RefreshLocked(
                lockPath,
                TimeSpan.Zero,
                stampPath,
                bundle,
                prepareStamp: () => { prepared = true; return "stamp"; },
                writeBundle: () => { wrote = true; return false; });

            Assert.IsFalse(change.Written);
            Assert.IsFalse(change.Added);
            Assert.IsTrue(change.Contended);
            Assert.IsTrue(DesktopMacBundle.NeedsReexec(change, DesktopMacBundle.ExecutablePath(bundle), bundle, bundleExecutableExists: true),
                "a concurrent writer may already have replaced the binary at the same path");
            Assert.IsFalse(prepared);
            Assert.IsFalse(wrote);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task WriteCore_UsesUniqueStagingDirectories_WhenCalledConcurrentlyWithoutLock()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-bundle-unique-staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            var apps = Path.Combine(root, "Applications");
            var bundleA = Path.Combine(apps, "CodeAltaA.app");
            var bundleB = Path.Combine(apps, "CodeAltaB.app");
            using var barrier = new Barrier(2);
            string? stagingA = null;
            string? stagingB = null;

            var taskA = Task.Run(() => DesktopMacBundle.WriteCore(
                bundleA, "PLIST-A", Encoding.UTF8.GetBytes("A"), "#!/bin/sh\n", icon: null,
                sign: staged =>
                {
                    stagingA = Path.GetDirectoryName(staged);
                    Assert.IsTrue(barrier.SignalAndWait(TestTime.Seconds(10)));
                    Assert.IsTrue(Directory.Exists(stagingA));
                    return true;
                },
                Directory.Move,
                cleanupStaleStaging: false));

            var taskB = Task.Run(() => DesktopMacBundle.WriteCore(
                bundleB, "PLIST-B", Encoding.UTF8.GetBytes("B"), "#!/bin/sh\n", icon: null,
                sign: staged =>
                {
                    stagingB = Path.GetDirectoryName(staged);
                    Assert.IsTrue(barrier.SignalAndWait(TestTime.Seconds(10)));
                    Assert.IsTrue(Directory.Exists(stagingB));
                    return true;
                },
                Directory.Move,
                cleanupStaleStaging: false));

            var results = await Task.WhenAll(taskA, taskB).WithinAsync(TestTime.Seconds(20));
            Assert.IsTrue(results[0] && results[1]);
            Assert.IsNotNull(stagingA);
            Assert.IsNotNull(stagingB);
            Assert.AreNotEqual(stagingA, stagingB);
            Assert.IsFalse(Directory.EnumerateDirectories(apps, ".CodeAlta-staging*").Any());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void NeedsReexec_CoversWrittenUnlinkedMovedAndLiveStates()
    {
        var bundle = Path.Combine(Path.GetTempPath(), "codealta-reexec", "CodeAlta.app");
        var executable = DesktopMacBundle.ExecutablePath(bundle);
        var written = new DesktopIntegration.DesktopEntryChange { Written = true };
        var movedPrevious = Path.Combine(Path.GetTempPath(), "codealta-reexec", ".CodeAlta-staging-123", "previous", "MacOS", DesktopMacBundle.Executable);

        Assert.IsTrue(DesktopMacBundle.NeedsReexec(written, liveProcessPath: executable, bundle, bundleExecutableExists: true));
        Assert.IsFalse(DesktopMacBundle.NeedsReexec(written, liveProcessPath: executable, bundle, bundleExecutableExists: false));
        Assert.IsTrue(DesktopMacBundle.NeedsReexec(default, liveProcessPath: null, bundle, bundleExecutableExists: true));
        Assert.IsTrue(DesktopMacBundle.NeedsReexec(default, liveProcessPath: movedPrevious, bundle, bundleExecutableExists: true));
        Assert.IsFalse(DesktopMacBundle.NeedsReexec(default, liveProcessPath: executable, bundle, bundleExecutableExists: true));
        Assert.IsFalse(DesktopMacBundle.NeedsReexec(default, liveProcessPath: null, bundle, bundleExecutableExists: false));
    }

    [TestMethod]
    public async Task LiveProcessPath_DetectsAReplacedBundleWhileTheOldExecutableStillRuns()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("proc_pidpath and bundle exchange are macOS APIs.");
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), "codealta-live-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bundle = Path.Combine(root, "Applications", "CodeAlta.app");
            var executable = DesktopMacBundle.ExecutablePath(bundle);
            // Build and ad-hoc sign the initial bundle around /bin/cat so macOS arm64 executes the copied binary cleanly.
            // cat stays alive until we close its input. An echo confirms exec completed before the swap.
            DesktopMacBundle.Write(bundle, DesktopIntegration.MacInfoPlist(null), File.ReadAllBytes("/bin/cat"), "#!/bin/sh\n", icon: null);
            using var child = Process.Start(new ProcessStartInfo(executable)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                InheritedHandles = [],
            })!;
            try
            {
                child.StandardInput.WriteLine("ready");
                child.StandardInput.Flush();
                Assert.AreEqual("ready", await child.StandardOutput.ReadLineAsync().WithinAsync(TestTime.Seconds(10)));
                Assert.IsTrue(DesktopMacBundle.IsRunningFromBundle(DesktopMacBundle.LiveProcessPath(child.Id), bundle));

                DesktopMacBundle.Write(bundle, DesktopIntegration.MacInfoPlist(null), null, "#!/bin/sh\n", icon: null);
                Assert.IsFalse(child.HasExited);
                Assert.IsTrue(DesktopMacBundle.NeedsReexec(default, DesktopMacBundle.LiveProcessPath(child.Id), bundle, File.Exists(executable)));
            }
            finally
            {
                try { child.StandardInput.Close(); } catch { }
                try
                {
                    await child.WaitForExitAsync().WithinAsync(TestTime.Seconds(5));
                }
                catch (TimeoutException)
                {
                    try { child.Kill(entireProcessTree: true); } catch { }
                    try { await child.WaitForExitAsync().WithinAsync(TestTime.Seconds(2)); } catch { }
                }
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void Bundle_IsSignedAsCodeAlta_AndStartsTheApplicationOfItsLink()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("A bundle is a macOS application.");
            return;
        }
        var apphost = Path.Combine(AppContext.BaseDirectory, "alta");
        if (!File.Exists(apphost)) Assert.Inconclusive("The host of the application is not beside the tests.");
        var root = Path.Combine(Path.GetTempPath(), "codealta-bundle-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bundle = Path.Combine(root, "Applications", "CodeAlta.app");
            var link = DesktopMacBundle.AppLink(Path.Combine(root, "data"));
            DesktopMacBundle.RefreshAppLink(link, AppContext.BaseDirectory);
            var host = DesktopMacBundle.Host(File.ReadAllBytes(apphost), DesktopMacBundle.HostPath(bundle, link)!);
            Assert.IsNotNull(host, "the SDK's host has the path of the application where it is replaced");
            Directory.CreateDirectory(bundle);
            File.WriteAllText(Path.Combine(bundle, "kept"), string.Empty);
            Assert.IsTrue(DesktopMacBundle.Write(bundle, DesktopIntegration.MacInfoPlist(null), host, "#!/bin/sh\n", icon: null));

            // The system knows the process as the bundle: its identifier, its Info.plist.
            var signature = Run("/usr/bin/codesign", "-dvv", bundle);
            StringAssert.Contains(signature, "Identifier=org.codealta.desktop");
            StringAssert.Contains(signature, "Format=app bundle with Mach-O");
            // Its folder is the one the Dock knows: only its contents were replaced.
            Assert.IsTrue(File.Exists(Path.Combine(bundle, "kept")));
            Assert.IsFalse(Directory.EnumerateDirectories(Path.Combine(root, "Applications"), ".CodeAlta-staging*").Any());
            Assert.IsFalse(string.IsNullOrEmpty(DesktopMacBundle.LiveProcessPath(Environment.ProcessId)));
            File.Delete(Path.Combine(bundle, "kept"));
            Assert.AreEqual(string.Empty, Run("/usr/bin/codesign", "--verify", "--strict", bundle).Trim());
            // The bundle's own executable starts the application, through the link.
            StringAssert.StartsWith(Run(Path.Combine(bundle, "Contents", "MacOS", "CodeAlta"), "--version"), "alta ");

            // Without a host, the script; a signature of the previous contents does not stay behind.
            Assert.IsFalse(DesktopMacBundle.Write(bundle, DesktopIntegration.MacInfoPlist(null), null, "#!/bin/sh\necho script\n", icon: null));
            Assert.AreEqual("#!/bin/sh\necho script\n", File.ReadAllText(Path.Combine(bundle, "Contents", "MacOS", "CodeAlta")));
            Assert.IsFalse(Directory.Exists(Path.Combine(bundle, "Contents", "_CodeSignature")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static string Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, InheritedHandles = [] };
        var result = Process.RunAndCaptureText(start, TestTime.Seconds(60));
        Assert.IsFalse(result.ExitStatus.Canceled, program);
        return result.StandardOutput + result.StandardError;
    }
}
