using System.Text;
using CodeAlta.Browser.Annotations;
using CodeAlta.Browser.Performance;
using CodeAlta.Browser.Tools;

namespace CodeAlta.Browser.Tests;

[TestClass]
public sealed class BrowserFilesAndTraceTests
{
    [TestMethod]
    public void TheFilesOfSecretsAPageNeverGets_AreThoseAnArtifactMayNotCarry()
    {
        // Two lists, kept apart on purpose: this library references nothing of the host. They say the same of a file
        // of secrets, so that a name added to one is added to the other.
        foreach (var name in BrowserFiles.SecretNames) Assert.IsNotNull(CodeAlta.Artifacts.ArtifactPath.ForbiddenReason(name), name);
        foreach (var extension in BrowserFiles.SecretExtensions) Assert.IsNotNull(CodeAlta.Artifacts.ArtifactPath.ForbiddenReason("server" + extension), extension);
        foreach (var folder in BrowserFiles.SecretFolders) Assert.IsNotNull(CodeAlta.Artifacts.ArtifactPath.ForbiddenReason(folder + "/config"), folder);
        Assert.IsNotNull(CodeAlta.Artifacts.ArtifactPath.ForbiddenReason(".env.local"));
        foreach (var name in CodeAlta.Artifacts.ArtifactPath.SecretFiles) Assert.IsTrue(BrowserFiles.IsSecret(name), name);
        foreach (var extension in CodeAlta.Artifacts.ArtifactPath.SecretExtensions) Assert.IsTrue(BrowserFiles.IsSecret("server" + extension), extension);
        // An artifact refuses every name that starts with a dot by one rule; what is left of the names is the same list.
        CollectionAssert.AreEquivalent(BrowserFiles.SecretNames.Where(static name => !name.StartsWith('.')).ToArray(), CodeAlta.Artifacts.ArtifactPath.SecretFiles);
        CollectionAssert.AreEquivalent(BrowserFiles.SecretExtensions.ToArray(), CodeAlta.Artifacts.ArtifactPath.SecretExtensions);
    }

    [TestMethod]
    public async Task ContainedFiles_UseOnlyWorkerBytesForTheProjectAndStageUploadsApart()
    {
        using var folder = new BrowserPluginTests.TempFolder();
        var project = Path.Combine(folder.Path, "unmounted");
        var uploads = Directory.CreateDirectory(Path.Combine(folder.Path, "uploads")).FullName;
        var worker = new Dictionary<string, byte[]>();
        var files = new BrowserFiles(project, [project], [project], project)
        {
            Container = new(project, (_, _) => throw new AssertFailedException(), (path, root, bytes, _) =>
            {
                Assert.AreEqual(project, root);
                if (bytes is not null) worker[path] = bytes;
                return Task.FromResult(worker[path]);
            }),
            UploadDirectory = uploads,
        };
        var file = files.ResolveWrite("sample.js", "filePath");
        await files.WriteAsync(file, "worker only", default);
        Assert.IsFalse(Directory.Exists(project));
        Assert.AreEqual("worker only", await files.ReadTextAsync("sample.js", "sourcePath", default));
        var copy = await files.StageReadAsync(file, "filePaths", default);
        Assert.IsTrue(BrowserFiles.IsWithin(copy, uploads));
        Assert.AreEqual("sample.js", Path.GetFileName(copy));
        Assert.AreEqual("worker only", File.ReadAllText(copy));
        await Assert.ThrowsExactlyAsync<BrowserToolException>(() => files.StageReadAsync(".env", "filePaths", default));
        await Assert.ThrowsExactlyAsync<BrowserToolException>(() => files.WriteAsync(Path.Combine(folder.Path, "outside"), "no", default));
    }

    [TestMethod]
    public void PathsStayInTheirFoldersAndSecretsNeverGoToAPage()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-files", "work");
        var other = Path.Combine(Path.GetTempPath(), "codealta-files", "out");
        var files = new BrowserFiles(root, [root], [root, other], Path.Combine(root, "tmp"));
        Assert.AreEqual(Path.Combine(root, "a", "b.png"), files.ResolveWrite("a/b.png", "filePath"));
        Assert.AreEqual(Path.Combine(other, "c.png"), files.ResolveWrite(Path.Combine(other, "c.png"), "filePath"));
        StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveRead(Path.Combine(other, "c.png"), "filePaths")).Message, "outside the folders");
        StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveRead("../work2/x", "filePaths")).Message, "outside the folders");
        foreach (var secret in new[] { ".env", ".env.local", "deploy.pem", "id_ed25519", ".ssh/config", "certs/site.pfx" })
        {
            StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveRead(secret, "filePaths")).Message, "holds secrets", secret);
        }

        Assert.AreEqual(Path.Combine(root, "photo.jpg"), files.ResolveRead("photo.jpg", "filePaths"));
        Assert.IsTrue(files.CanRead(Path.Combine(root, "photo.jpg")));
        Assert.IsFalse(files.CanRead(Path.Combine(root, ".env")));
        if (OperatingSystem.IsWindows())
        {
            // Refused by its text alone, before anything asks the network for it.
            var started = System.Diagnostics.Stopwatch.StartNew();
            StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveRead(@"\\codealta-test.invalid\share\x.txt", "filePaths")).Message, "outside the folders");
            Assert.IsFalse(files.CanRead(@"\\codealta-test.invalid\share\x.txt"));
            Assert.IsTrue(started.Elapsed < TestTime.Seconds(1), "no lookup of the server");
        }
    }

    [TestMethod]
    public void AWorktreeOfCodeAlta_IsTheFolderOfItsProject_NotAFolderOfSecrets()
    {
        // A session that works in a worktree CodeAlta keeps under ~/.alta/worktrees/<repository>/<name> reads its project
        // there; the rest of ~/.alta, a .alta folder of the project and the files of secrets by name stay refused.
        var home = Path.Combine(Path.GetTempPath(), "codealta-files", "home");
        var worktree = Path.Combine(home, ".alta", "worktrees", "codealta", "sparkling-kayak");
        Assert.IsFalse(BrowserFiles.IsSecret(Path.Combine(worktree, "site", "index.html")));
        Assert.IsFalse(BrowserFiles.IsSecret(worktree));
        Assert.IsTrue(BrowserFiles.IsSecret(Path.Combine(worktree, ".env")));
        Assert.IsTrue(BrowserFiles.IsSecret(Path.Combine(worktree, ".alta", "mcp.json")), "the .alta folder of the project");
        Assert.IsTrue(BrowserFiles.IsSecret(Path.Combine(worktree, ".ssh", "config")));
        Assert.IsTrue(BrowserFiles.IsSecret(Path.Combine(home, ".alta", "worktrees", "codealta")), "the folder of the worktrees of a repository");
        Assert.IsTrue(BrowserFiles.IsSecret(Path.Combine(home, ".alta", "auth", "codex.json")));
        Assert.IsTrue(BrowserFiles.IsSecret(Path.Combine(home, ".alta", "config.toml")));

        var files = new BrowserFiles(worktree, [worktree], [worktree], Path.Combine(worktree, "tmp"));
        Assert.AreEqual(Path.Combine(worktree, "site", "index.html"), files.ResolveRead("site/index.html", "filePaths"));
    }

    [TestMethod]
    public void AProfileInAFolderOfAnyName_KeepsItsFilesFromAPage_AsTheFolderOfCodeAltaDoes()
    {
        // A global chat of a separate profile works in the folder of the profile, which a page may read from.
        var profile = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-files", "work-profile-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(profile, "auth"));
            File.WriteAllText(Path.Combine(profile, "auth", "provider.json"), "{\"key\":\"secret\"}");
            File.WriteAllText(Path.Combine(profile, "config.toml"), "[x]");
            var worktree = Directory.CreateDirectory(Path.Combine(profile, "worktrees", "repo", "airy")).FullName;
            File.WriteAllText(Path.Combine(worktree, "page.png"), "png");
            var before = new BrowserFiles(profile, [profile], [profile], Path.Combine(profile, "tmp"));
            Assert.AreEqual(Path.Combine(profile, "config.toml"), before.ResolveRead("config.toml", "filePaths"), "by its name, the folder holds no secret");

            var files = new BrowserFiles(profile, [profile], [profile], Path.Combine(profile, "tmp")) { SecretRoots = [profile] };
            foreach (var secret in new[] { "config.toml", Path.Combine("auth", "provider.json") })
            {
                StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveRead(secret, "filePaths")).Message, "holds secrets", secret);
                Assert.IsFalse(files.CanRead(Path.Combine(profile, secret)), secret);
            }

            // Through a link of another name, too.
            var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-files", "link-" + Guid.NewGuid().ToString("N")[..8])).FullName;
            try
            {
                if (TestLinks.CanCreateSymbolicLinks)
                {
                    var link = Path.Combine(outside, "profile");
                    Directory.CreateSymbolicLink(link, profile);
                    var linked = new BrowserFiles(outside, [outside], [outside], Path.Combine(outside, "tmp")) { SecretRoots = [link] };
                    Assert.ThrowsExactly<BrowserToolException>(() => linked.ResolveRead(Path.Combine(profile, "config.toml"), "filePaths"));
                    Assert.IsFalse(BrowserFiles.IsInSecretRoot(Path.Combine(outside, "other.txt"), [link]));
                    Assert.IsTrue(BrowserFiles.IsInSecretRoot(Path.Combine(BrowserFiles.RealPath(profile), "config.toml"), [link]));
                }
            }
            finally
            {
                Directory.Delete(outside, recursive: true);
            }

            // A session in a worktree CodeAlta keeps there gives a page the files of its project.
            var inWorktree = new BrowserFiles(worktree, [worktree], [worktree], Path.Combine(profile, "tmp")) { SecretRoots = [profile] };
            Assert.AreEqual(Path.Combine(worktree, "page.png"), inWorktree.ResolveRead("page.png", "filePaths"));
            Assert.IsTrue(BrowserFiles.IsInSecretRoot(Path.Combine(profile, "worktrees", "repo"), [profile]), "the folder of the worktrees itself is not a worktree");
        }
        finally
        {
            Directory.Delete(profile, recursive: true);
        }
    }

    [TestMethod]
    public async Task AFolderReplacedByALinkAfterTheCheck_IsRefusedWhenTheFileIsOpened()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-files", Guid.NewGuid().ToString("N")[..8])).FullName;
        var work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(folder, "outside")).FullName;
        var sub = Path.Combine(work, "sub");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "outside");
            await File.WriteAllTextAsync(Path.Combine(outside, "keep.txt"), "kept");
            Directory.CreateDirectory(sub);
            await File.WriteAllTextAsync(Path.Combine(sub, "secret.txt"), "inside");
            var files = new BrowserFiles(work, [work], [work], Path.Combine(folder, "tmp"));
            var written = files.ResolveWrite("sub/keep.txt", "filePath");
            files.ResolveRead("sub/secret.txt", "filePaths");

            // Between the check and the use, the folder becomes a link out of the folders.
            Directory.Delete(sub, recursive: true);
            if (OperatingSystem.IsWindows())
            {
                await System.Diagnostics.Process.RunAsync(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{sub}\" \"{outside}\"") { CreateNoWindow = true, InheritedHandles = [] });
            }
            else
            {
                Directory.CreateSymbolicLink(sub, outside);
            }

            StringAssert.Contains((await Assert.ThrowsExactlyAsync<BrowserToolException>(() => files.WriteAsync(written, "replaced", CancellationToken.None))).Message, "moved outside");
            Assert.AreEqual("kept", await File.ReadAllTextAsync(Path.Combine(outside, "keep.txt")), "nothing was truncated or written outside");
            await Assert.ThrowsExactlyAsync<BrowserToolException>(() => files.StageReadAsync("sub/secret.txt", "filePaths", CancellationToken.None));
        }
        finally
        {
            try
            {
                if (Directory.Exists(sub)) Directory.Delete(sub);
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public async Task ANewOutputCannotFollowALinkInsertedJustBeforeOpen()
    {
        if (!TestLinks.CanCreateSymbolicLinks) Assert.Inconclusive("Symbolic links unavailable.");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var work = folder.CreateSubdirectory("work").FullName;
            var outside = Path.Combine(folder.FullName, "keep.txt");
            await File.WriteAllTextAsync(outside, "kept");
            var files = new BrowserFiles(work, [work], [work], folder.FullName);
            var output = files.ResolveWrite("new.txt", "filePath");
            File.CreateSymbolicLink(output, outside);
            await Assert.ThrowsExactlyAsync<BrowserToolException>(() => files.WriteAsync(output, "replacement", default));
            Assert.AreEqual("kept", await File.ReadAllTextAsync(outside));
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    public async Task ALinkInsertedBeforeParentCreationCannotCreateAnOutsideDirectory()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var work = folder.CreateSubdirectory("work").FullName;
            var outside = folder.CreateSubdirectory("outside").FullName;
            var files = new BrowserFiles(work, [work], [work], folder.FullName);
            var output = files.ResolveWrite("sub/missing/new.txt", "filePath");
            var sub = Path.Combine(work, "sub");
            Assert.IsFalse(Directory.Exists(sub));
            if (OperatingSystem.IsWindows())
            {
                await System.Diagnostics.Process.RunAsync(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{sub}\" \"{outside}\"") { CreateNoWindow = true, InheritedHandles = [] });
            }
            else Directory.CreateSymbolicLink(sub, outside);

            await Assert.ThrowsExactlyAsync<BrowserToolException>(() => files.WriteAsync(output, "new", default));
            Assert.IsFalse(Directory.Exists(Path.Combine(outside, "missing")));
            Directory.Delete(sub);
            await files.WriteAsync(output, "new", default);
            Assert.AreEqual("new", await File.ReadAllTextAsync(output));
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    public async Task OnlyRegularFilesAreReadForScriptsUploadsAndSources()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var root = folder.FullName;
            var files = new BrowserFiles(root, [root], [root], Path.Combine(root, "tmp"));
            var paths = new List<string> { folder.CreateSubdirectory("directory.js").FullName };
            if (TestLinks.CanCreateSymbolicLinks)
            {
                var target = Path.Combine(root, "target.js");
                await File.WriteAllTextAsync(target, "inside");
                paths.Add(File.CreateSymbolicLink(Path.Combine(root, "alias.js"), target).FullName);
            }
            if (!OperatingSystem.IsWindows())
            {
                var pipe = Path.Combine(root, "pipe.js");
                await System.Diagnostics.Process.RunAsync(new System.Diagnostics.ProcessStartInfo("mkfifo") { ArgumentList = { pipe }, InheritedHandles = [] });
                Assert.IsTrue(File.Exists(pipe));
                paths.Add(pipe);
            }
            foreach (var path in paths)
            {
                await Assert.ThrowsExactlyAsync<BrowserToolException>(() => files.ReadTextAsync(path, "script", default));
                await Assert.ThrowsExactlyAsync<BrowserToolException>(() => files.StageReadAsync(path, "upload", default));
                Assert.IsNull(new SourceLocator.FileGate(files).Read(path));
            }
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    public async Task TheSystemTellsThePathOfAnOpenedFile_AsTheLinksOfItsPathLed()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-files", Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(folder, "target")).FullName;
            await File.WriteAllTextAsync(Path.Combine(target, "file.txt"), "text");
            var link = Path.Combine(folder, "link");
            if (OperatingSystem.IsWindows())
            {
                await System.Diagnostics.Process.RunAsync(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, InheritedHandles = [] });
            }
            else
            {
                Directory.CreateSymbolicLink(link, target);
            }

            using var stream = File.OpenRead(Path.Combine(link, "file.txt"));
            var opened = CodeAlta.Core.IO.RegularFileHandles.PathOf(stream.SafeFileHandle);
            Assert.IsNotNull(opened, "Windows, Linux and macOS tell the path of an opened file");
            Assert.AreEqual(BrowserFiles.RealPath(Path.Combine(target, "file.txt")), opened, ignoreCase: !OperatingSystem.IsLinux());
        }
        finally
        {
            try
            {
                if (Directory.Exists(Path.Combine(folder, "link"))) Directory.Delete(Path.Combine(folder, "link"));
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public async Task AnUploadIsACopyThePageGets_AndAScriptIsReadAsItWasChecked()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-files", Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "photo.txt"), "photo");
            await File.WriteAllTextAsync(Path.Combine(folder, "script.js"), "() => 1");
            var temporary = Path.Combine(Path.GetTempPath(), "codealta-files-tmp", Guid.NewGuid().ToString("N")[..8]);
            var files = new BrowserFiles(folder, [folder], [folder], temporary);
            var staged = await files.StageReadAsync("photo.txt", "filePaths", CancellationToken.None);
            Assert.IsTrue(BrowserFiles.IsWithin(staged, temporary), staged);
            Assert.AreEqual("photo.txt", Path.GetFileName(staged));
            Assert.AreEqual("photo", await File.ReadAllTextAsync(staged));
            Assert.AreEqual("() => 1", await files.ReadTextAsync("script.js", "sourcePath", CancellationToken.None));
            await files.WriteAsync(Path.Combine(folder, "out.txt"), "longer text", CancellationToken.None);
            await files.WriteAsync(Path.Combine(folder, "out.txt"), "short", CancellationToken.None);
            Assert.AreEqual("short", await File.ReadAllTextAsync(Path.Combine(folder, "out.txt")), "a write replaces what was there");
            Directory.Delete(temporary, recursive: true);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void SafariBeforeVersion27_IsNotChosen()
    {
        var old = new CodeAlta.Browser.Discovery.InstalledBrowser("safari", "Safari", CodeAlta.Browser.Discovery.BrowserEngine.Safari, "/usr/bin/safaridriver", "26.2", null, []);
        StringAssert.Contains(old.Refusal(CodeAlta.Browser.Discovery.BrowserProfileKind.Isolated), "Safari 27");
        Assert.IsNull((old with { Version = "27.0" }).Refusal(CodeAlta.Browser.Discovery.BrowserProfileKind.Isolated));
    }

    [TestMethod]
    public void ALinkedFolderLeadsNowhereOutsideTheFolders_AndASandboxKeepsItsDeniedAndProtectedPaths()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-files", Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;
            var outside = Directory.CreateDirectory(Path.Combine(folder, "outside")).FullName;
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "outside");
            var files = new BrowserFiles(work, [work], [work], Path.Combine(work, "tmp"))
            {
                Denied = [Path.Combine(work, "private")],
                ReadOnly = [Path.Combine(work, ".git", "hooks")],
            };
            // A junction on Windows needs no privilege; a symbolic link elsewhere.
            var link = Path.Combine(work, "link");
            if (OperatingSystem.IsWindows())
            {
                System.Diagnostics.Process.Run(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"") { CreateNoWindow = true, InheritedHandles = [] });
            }
            else
            {
                Directory.CreateSymbolicLink(link, outside);
            }

            Assert.IsTrue(Directory.Exists(link), "the link was made");
            StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveRead("link/secret.txt", "filePaths")).Message, "outside the folders");
            StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveWrite("link/new.png", "filePath")).Message, "outside the folders");
            Assert.IsFalse(files.CanRead(Path.Combine(link, "secret.txt")), "a file: address follows the link too");
            Assert.IsTrue(files.CanRead(Path.Combine(work, "page.html")));

            StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveRead("private/a.txt", "filePaths")).Message, "outside the folders");
            Assert.IsFalse(files.CanRead(Path.Combine(work, "private", "a.txt")));
            StringAssert.Contains(Assert.ThrowsExactly<BrowserToolException>(() => files.ResolveWrite(".git/hooks/pre-commit", "filePath")).Message, "read-only");
            Assert.AreEqual(Path.Combine(work, ".git", "hooks", "pre-commit"), files.ResolveRead(".git/hooks/pre-commit", "filePaths"), "a protected path is read");
        }
        finally
        {
            // The link first, alone: its target is not deleted through it.
            try
            {
                var link = Path.Combine(folder, "work", "link");
                if (Directory.Exists(link)) Directory.Delete(link);
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [TestMethod]
    public void TheTraceSummaryReadsPaintsShiftsTasksAndRequests()
    {
        var trace = """
            {"traceEvents":[
              {"name":"thread_name","ph":"M","pid":1,"tid":7,"ts":0,"args":{"name":"CrRendererMain"}},
              {"name":"navigationStart","ph":"R","pid":1,"tid":7,"ts":1000000,"args":{"data":{"isLoadingMainFrame":true,"documentLoaderURL":"https://example.com/"}}},
              {"name":"ResourceSendRequest","ph":"I","pid":1,"tid":7,"ts":1000100,"args":{"data":{"requestId":"r1","url":"https://example.com/app.js"}}},
              {"name":"RunTask","ph":"X","pid":1,"tid":7,"ts":1010000,"dur":120000},
              {"name":"EvaluateScript","ph":"X","pid":1,"tid":7,"ts":1010000,"dur":100000},
              {"name":"FunctionCall","ph":"X","pid":1,"tid":7,"ts":1020000,"dur":50000},
              {"name":"Layout","ph":"X","pid":1,"tid":7,"ts":1110000,"dur":10000},
              {"name":"RunTask","ph":"X","pid":1,"tid":99,"ts":1010000,"dur":900000},
              {"name":"firstContentfulPaint","ph":"R","pid":1,"tid":7,"ts":1300000},
              {"name":"largestContentfulPaint::Candidate","ph":"R","pid":1,"tid":7,"ts":1400000},
              {"name":"largestContentfulPaint::Candidate","ph":"R","pid":1,"tid":7,"ts":1800000},
              {"name":"LayoutShift","ph":"I","pid":1,"tid":7,"ts":1500000,"args":{"data":{"weighted_score_delta":0.05,"had_recent_input":false}}},
              {"name":"LayoutShift","ph":"I","pid":1,"tid":7,"ts":1600000,"args":{"data":{"weighted_score_delta":0.5,"had_recent_input":true}}},
              {"name":"ResourceFinish","ph":"I","pid":1,"tid":7,"ts":1250100,"args":{"data":{"requestId":"r1","encodedDataLength":20480}}},
              {"name":"MarkLoad","ph":"I","pid":1,"tid":7,"ts":1900000,"args":{"data":{"isMainFrame":true}}}
            ]}
            """;
        var summary = TraceSummary.Summarize(new MemoryStream(Encoding.UTF8.GetBytes(trace)), "about:blank");
        Assert.AreEqual("https://example.com/", summary.Url);
        Assert.AreEqual(300, summary.FirstContentfulPaintMs);
        Assert.AreEqual(800, summary.LargestContentfulPaintMs, "The last candidate is the largest paint.");
        Assert.AreEqual(0.05, summary.LayoutShift, 1e-9, "A shift after an input does not count.");
        Assert.AreEqual(900, summary.LoadMs);
        Assert.AreEqual(910, summary.DurationMs, "from the first timed event to the end of the last one: the metadata events at 0 have no time");
        Assert.AreEqual(1, summary.LongTasks.Count, "Only the tasks of the main thread of the renderer.");
        Assert.AreEqual(120, summary.LongTasks[0].DurationMs);
        Assert.AreEqual(100, summary.MainThreadMs["scripting"], "A call inside a script is part of it, not counted twice.");
        Assert.AreEqual(10, summary.MainThreadMs["rendering"]);
        Assert.AreEqual(("https://example.com/app.js", 250.0, 20480L), summary.SlowestRequests.Single());
        var text = summary.ToText();
        StringAssert.Contains(text, "Largest Contentful Paint: 800 ms");
        StringAssert.Contains(text, "Long tasks (over 50 ms): 1");
        StringAssert.Contains(text, "- 250 ms 20 kB https://example.com/app.js");
    }

    [TestMethod]
    public void KeysParseAsAKeyboardGivesThem()
    {
        var (key, modifiers) = BrowserKeys.ParseCombination("Control+A");
        Assert.AreEqual(("a", 1), (key.Key, modifiers.Count));
        var (shifted, _) = BrowserKeys.ParseCombination("Control+Shift+a");
        Assert.AreEqual("A", shifted.Key);
        var (plus, held) = BrowserKeys.ParseCombination("Control++");
        Assert.AreEqual(("+", "Control"), (plus.Key, held.Single().Key));
        Assert.AreEqual(2, BrowserKeys.Resolve("Control").ModifierBit);
        Assert.ThrowsExactly<BrowserToolException>(() => BrowserKeys.ParseCombination("Control+Nope"));
    }

    [TestMethod]
    public void ViewportsAndLocationsParse()
    {
        Assert.AreEqual((400, 700, 2.0, true, false, true), BrowserTools.ParseViewport("400x700x2,mobile,landscape"));
        Assert.AreEqual((1280, 720, 1.0, false, false, false), BrowserTools.ParseViewport("1280x720"));
        Assert.ThrowsExactly<BrowserToolException>(() => BrowserTools.ParseViewport("wide"));
        Assert.AreEqual((48.85, 2.35), BrowserTools.ParseGeolocation("48.85, 2.35"));
        Assert.ThrowsExactly<BrowserToolException>(() => BrowserTools.ParseGeolocation("91,0"));
    }
}
