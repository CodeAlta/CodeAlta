namespace CodeAlta.Sandbox.Tests;

[TestClass]
public sealed class SandboxPolicyBuilderTests
{
    [TestMethod]
    public void OtherTools_MovedFoldersAreSecretsWithoutAWorktreeException()
    {
        using var temp = new TempTree();
        var home = temp.Folder("home");
        var moved = temp.Folder("accounts/claude");
        var skills = temp.Folder("accounts/claude/skills");
        var synced = temp.Folder("accounts/claude/skills/synced");
        var copilot = temp.Folder("accounts/copilot");
        var host = new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = home, Environment = new Dictionary<string, string>() }
            .WithOtherTools(Agent.OtherToolFolders.Resolve(home, claudeFolder: moved, copilotFolder: copilot));
        Assert.IsEmpty(host.SecretFolders);
        var profile = SandboxProfiles.Resolve("strict", []);
        var policy = SandboxPolicyBuilder.Build(profile, new SandboxSessionFolders { WorkingDirectory = temp.Folder("repo"), SkillFolders = [skills] }, host, [], "s");
        CollectionAssert.Contains(policy.ReadOnly.ToList(), skills);
        CollectionAssert.Contains(policy.Denied.ToList(), synced);
        var inside = temp.Folder("accounts/copilot/worktrees/repo");
        var nested = SandboxPolicyBuilder.Build(profile, new SandboxSessionFolders { WorkingDirectory = inside }, host, [], "s");
        Assert.AreNotEqual(inside, nested.WorkingDirectory);

        var account = temp.Folder("home/.alta/worktrees/repo/account");
        var inWorktree = host.WithOtherTools(Agent.OtherToolFolders.Resolve(home, copilotFolder: account));
        var privateFolder = SandboxPolicyBuilder.Build(profile, new SandboxSessionFolders { WorkingDirectory = account }, inWorktree, [], "s");
        Assert.AreNotEqual(account, privateFolder.WorkingDirectory);
    }

    [TestMethod]
    public void OtherTools_MovedSyncedSkillsStayPrivateThroughALink()
    {
        using var temp = new TempTree();
        var home = temp.Folder("home");
        var moved = temp.Folder("accounts/claude");
        var skills = temp.Folder("accounts/claude/skills");
        var synced = Path.Combine(skills, "synced");
        var target = temp.Folder("repo/cache");
        try
        {
            Directory.CreateSymbolicLink(synced, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the tests create a symbolic link.");
        }

        var host = new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = home, Environment = new Dictionary<string, string>() }
            .WithOtherTools(Agent.OtherToolFolders.Resolve(home, claudeFolder: moved));
        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("strict", []),
            new SandboxSessionFolders { WorkingDirectory = temp.Folder("repo"), SkillFolders = [skills] }, host, [], "s");
        CollectionAssert.Contains(policy.Denied.ToList(), synced);
        CollectionAssert.Contains(policy.Denied.ToList(), target);
        CollectionAssert.DoesNotContain(policy.ReadOnly.ToList(), target);
    }

    [TestMethod]
    public async Task BrowserContainer_GetsOnlyItsInstallRuntimeProfileUploadsAndTheSessionProxy()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var install = temp.Folder("browser");
        var runtime = temp.Folder("runtime");
        var secrets = temp.Folder("secrets");
        var profile = SandboxProfiles.Resolve("workspace", []) with
        {
            Browser = "contained", Network = SandboxNetwork.On, LocalPorts = [4182],
            Read = [secrets], Write = [project], Env = ["TOKEN=secret"],
        };
        var folders = new SandboxSessionFolders { WorkingDirectory = project, ProjectSecrets = new("id", ["TOKEN"]) };
        var host = new SandboxHost
        {
            DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), ProgramFolders = [runtime],
            SecretFolders = [secrets], ToolFolders = [project],
            Environment = new Dictionary<string, string> { ["TOKEN"] = "secret", ["DOTNET_ROOT"] = runtime },
        };
        await using var proxy = Network.SandboxNetworkProxy.Start(null, profile.LocalPorts, []);
        var launch = new Core.Processes.BrowserContainerLaunch(Path.Combine(install, "browser"), [], false, temp.Folder("profile"),
            temp.Folder("uploads"), new Uri(proxy.Endpoint).Authority);
        var policy = SandboxPolicyBuilder.Browser(profile, folders, host, launch);
        CollectionAssert.AreEquivalent(new[] { install, runtime }, policy.ReadOnly.ToArray());
        CollectionAssert.AreEquivalent(new[] { launch.Profile, launch.Uploads }, policy.ReadWrite.ToArray());
        Assert.IsFalse(policy.Environment.ContainsKey("TOKEN"));
        Assert.AreEqual(runtime, policy.Environment["DOTNET_ROOT"]);
        Assert.IsTrue(policy.ThroughProxy);
        var request = Mxc.MxcRequests.Create(policy, "relay", proxy.Endpoint);
        Assert.AreEqual(proxy.Endpoint, request.Network!.RuntimeConfig!.NetworkProxy);
        CollectionAssert.AreEquivalent(policy.ReadWrite.ToArray(), request.Filesystem!.ReadwritePaths.ToArray());
        CollectionAssert.AreEquivalent(policy.ReadOnly.ToArray(), request.Filesystem.ReadonlyPaths.ToArray());
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { Executable = Path.Combine(project, "chrome") }));
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { Executable = Path.Combine(secrets, "session", "chrome") }));
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { Uploads = Path.Combine(project, "uploads") }));
        var cached = Path.Combine(secrets, "cache", "chrome-for-testing", "version");
        var fromCache = SandboxPolicyBuilder.Browser(profile, folders, host, launch with { Executable = Path.Combine(cached, "chrome") });
        Assert.Contains(cached, fromCache.ReadOnly);
    }

    [TestMethod]
    public async Task BrowserContainer_UsesShortTempPathWithinPosixSocketLimits()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var install = temp.Folder("browser");
        var runtime = temp.Folder("runtime");
        var longProfile = temp.Folder(Path.Combine("very-long-user-home-segment", "browser", "temp", Guid.NewGuid().ToString("N"), "profile"));
        var uploads = temp.Folder("uploads");
        var profile = SandboxProfiles.Resolve("strict", []) with { Browser = "contained" };
        var folders = new SandboxSessionFolders { WorkingDirectory = project };
        var host = new SandboxHost
        {
            DataRoot = temp.Folder("data"),
            HomeDirectory = temp.Folder("home"),
            ProgramFolders = [runtime],
            Environment = new Dictionary<string, string>(),
        };
        var launch = new Core.Processes.BrowserContainerLaunch(Path.Combine(install, "browser"), [], false, longProfile, uploads, "127.0.0.1:8080");

        // Linux (Bubblewrap): private per-container tmpfs at /tmp, never bind-mounting host /tmp.
        var linux = SandboxPolicyBuilder.Browser(profile, folders, host, launch, SandboxPolicyBuilder.SandboxPlatform.Linux);
        Assert.AreEqual("/tmp", linux.Temp);
        Assert.AreEqual("/tmp", linux.Environment["TEMP"]);
        Assert.AreEqual("/tmp", linux.Environment["TMP"]);
        Assert.AreEqual("/tmp", linux.Environment["TMPDIR"]);
        Assert.AreEqual(longProfile, linux.Home);
        Assert.AreEqual(longProfile, linux.Environment["HOME"]);
        CollectionAssert.AreEquivalent(new[] { longProfile, uploads }, linux.ReadWrite.ToArray());
        Assert.IsLessThanOrEqualTo(
            ContainedBrowserTemp.LinuxMaxSocketPathBytes,
            System.Text.Encoding.UTF8.GetByteCount(linux.Temp + ContainedBrowserTemp.ChromiumSingletonSocketSuffix));

        // macOS (Seatbelt): dedicated short per-launch folder granted read-write, and cleaned up on dispose.
        await using var macBase = ContainedBrowserTemp.Create(OperatingSystem.IsWindows() ? temp.Folder("t") : null);
        Assert.IsTrue(Directory.Exists(macBase.DirectoryPath));
        StringAssert.StartsWith(Path.GetFileName(macBase.DirectoryPath), "ca-");
        Assert.IsLessThanOrEqualTo(
            ContainedBrowserTemp.MacOSMaxSocketPathBytes,
            System.Text.Encoding.UTF8.GetByteCount("/private/tmp/" + Path.GetFileName(macBase.DirectoryPath) + ContainedBrowserTemp.ChromiumSingletonSocketSuffix));

        var mac = SandboxPolicyBuilder.Browser(profile, folders, host, launch with { TempDirectory = macBase.DirectoryPath }, SandboxPolicyBuilder.SandboxPlatform.MacOS);
        Assert.AreEqual(macBase.DirectoryPath, mac.Temp);
        Assert.AreEqual(macBase.DirectoryPath, mac.Environment["TEMP"]);
        Assert.AreEqual(macBase.DirectoryPath, mac.Environment["TMP"]);
        Assert.AreEqual(macBase.DirectoryPath, mac.Environment["TMPDIR"]);
        Assert.AreEqual(longProfile, mac.Home);
        CollectionAssert.Contains(mac.ReadWrite.ToList(), macBase.DirectoryPath);

        // A caller-supplied path must not turn an unrelated folder or link into a write grant.
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { TempDirectory = temp.Folder("other") }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
        if (!OperatingSystem.IsWindows())
        {
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(macBase.DirectoryPath));
            var link = Directory.CreateSymbolicLink(Path.Combine(temp.Root, "link"), macBase.DirectoryPath);
            Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
                launch with { TempDirectory = link.FullName }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
            foreach (var shared in new[] { "/var/tmp", "/private/var/tmp" })
                Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
                    launch with { TempDirectory = shared }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
        }

        // macOS rejects relative paths, shared /tmp, or paths overlapping project/secrets.
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { TempDirectory = "relative-temp" }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { TempDirectory = Path.Combine(project, "temp") }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { TempDirectory = host.HomeDirectory }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { TempDirectory = Path.Combine(host.HomeDirectory, ".ssh", "temp") }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
        if (!OperatingSystem.IsWindows())
        {
            Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
                launch with { TempDirectory = "/tmp" }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
            Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
                launch with { TempDirectory = "/private/tmp" }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
        }

        // Windows keeps the profile folder as Temp.
        var windows = SandboxPolicyBuilder.Browser(profile, folders, host, launch, SandboxPolicyBuilder.SandboxPlatform.Windows);
        Assert.AreEqual(longProfile, windows.Temp);
        Assert.AreEqual(longProfile, windows.Environment["TMPDIR"]);
        CollectionAssert.AreEquivalent(new[] { longProfile, uploads }, windows.ReadWrite.ToArray());

        await macBase.DisposeAsync();
        Assert.IsFalse(Directory.Exists(macBase.DirectoryPath), "per-launch macOS temp folder must be deleted on dispose");
    }

    [TestMethod]
    public async Task BrowserContainer_MacOSChromiumGetsScopedMachRendezvousRegistersAndCrashpadRedirect()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var runtime = temp.Folder("runtime");
        var appBundle = temp.Folder("Google Chrome for Testing.app");
        var contents = temp.Folder(Path.Combine("Google Chrome for Testing.app", "Contents"));
        var macOsDir = temp.Folder(Path.Combine("Google Chrome for Testing.app", "Contents", "MacOS"));
        var exe = Path.Combine(macOsDir, "Google Chrome for Testing");
        File.WriteAllText(exe, "");
        File.WriteAllText(Path.Combine(contents, "Info.plist"),
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>CFBundleIdentifier</key>
                <string>com.google.chrome.for.testing</string>
            </dict>
            </plist>
            """);

        var profile = SandboxProfiles.Resolve("strict", []) with { Browser = "contained" };
        var folders = new SandboxSessionFolders { WorkingDirectory = project };
        var host = new SandboxHost
        {
            DataRoot = temp.Folder("data"),
            HomeDirectory = temp.Folder("home"),
            ProgramFolders = [runtime],
            Environment = new Dictionary<string, string>(),
        };
        await using var macTemp = ContainedBrowserTemp.Create(OperatingSystem.IsWindows() ? temp.Folder("t") : null);
        var launch = new Core.Processes.BrowserContainerLaunch(exe, [], false, temp.Folder("profile"), temp.Folder("uploads"), "127.0.0.1:8080")
        {
            TempDirectory = macTemp.DirectoryPath,
        };

        var macChromium = SandboxPolicyBuilder.Browser(profile, folders, host, launch, SandboxPolicyBuilder.SandboxPlatform.MacOS);
        CollectionAssert.Contains(macChromium.ReadOnly.ToArray(), appBundle, "macOS .app bundle root must be readable so NSBundle resolves CFBundleIdentifier");
        CollectionAssert.AreEquivalent(
            new[] { ".MachPortRendezvousServer.*", "com.google.chrome.for.testing.MachPortRendezvousServer.*" },
            macChromium.SeatbeltMachRegisters.ToArray());
        Assert.AreEqual(Path.Combine(launch.Profile, "Crashpad"), macChromium.Environment["BREAKPAD_DUMP_LOCATION"]);

        // The entire stepped-up grant, not just Contents, must be disjoint from projects and secrets.
        var sibling = temp.Folder("Google Chrome for Testing.app/private");
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders with { WorkingDirectory = sibling },
            host, launch, SandboxPolicyBuilder.SandboxPlatform.MacOS));
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders,
            host with { SecretFolders = [sibling] }, launch, SandboxPolicyBuilder.SandboxPlatform.MacOS));

        // Without Info.plist, only the empty-bundle-id rendezvous prefix is allowed.
        var unbundledDir = temp.Folder("unbundled");
        var unbundledExe = Path.Combine(unbundledDir, "chrome");
        File.WriteAllText(unbundledExe, "");
        var unbundled = SandboxPolicyBuilder.Browser(profile, folders, host, launch with { Executable = unbundledExe }, SandboxPolicyBuilder.SandboxPlatform.MacOS);
        CollectionAssert.AreEquivalent(new[] { ".MachPortRendezvousServer.*" }, unbundled.SeatbeltMachRegisters.ToArray());

        // Malformed or MXC-reserved/setting-denied bundle IDs in Info.plist are ignored.
        string[] badIds =
        [
            "com.microsoft.mxc.run", "com.microsoft.mxc.run.evil", "com.apple.SecurityServer", "com.apple.securityd.foo",
            "com.apple.pasteboard", "com.apple.pasteboard.1", "bad*id", "bad&#42;id", "bad_id", " bad.id ", ".leading", "a..b",
        ];
        foreach (var badId in badIds)
        {
            File.WriteAllText(Path.Combine(contents, "Info.plist"), $"<plist><dict><key>CFBundleIdentifier</key><string>{badId}</string></dict></plist>");
            var filtered = SandboxPolicyBuilder.Browser(profile, folders, host, launch, SandboxPolicyBuilder.SandboxPlatform.MacOS);
            CollectionAssert.AreEquivalent(new[] { ".MachPortRendezvousServer.*" }, filtered.SeatbeltMachRegisters.ToArray(), badId);
        }

        // Firefox, Windows, Linux, and normal session sandboxes never receive Chromium Mach register rules.
        var macFirefox = SandboxPolicyBuilder.Browser(profile, folders, host, launch with { Firefox = true }, SandboxPolicyBuilder.SandboxPlatform.MacOS);
        Assert.IsEmpty(macFirefox.SeatbeltMachRegisters);
        Assert.IsFalse(macFirefox.Environment.ContainsKey("BREAKPAD_DUMP_LOCATION"));
        CollectionAssert.AreEquivalent(new[] { contents, runtime }, macFirefox.ReadOnly.ToArray());

        var windowsChromium = SandboxPolicyBuilder.Browser(profile, folders, host, launch with { TempDirectory = null }, SandboxPolicyBuilder.SandboxPlatform.Windows);
        Assert.IsEmpty(windowsChromium.SeatbeltMachRegisters);
        Assert.IsFalse(windowsChromium.Environment.ContainsKey("BREAKPAD_DUMP_LOCATION"));
        CollectionAssert.AreEquivalent(new[] { macOsDir, runtime }, windowsChromium.ReadOnly.ToArray());

        var linuxChromium = SandboxPolicyBuilder.Browser(profile, folders, host, launch with { TempDirectory = null }, SandboxPolicyBuilder.SandboxPlatform.Linux);
        Assert.IsEmpty(linuxChromium.SeatbeltMachRegisters);
        Assert.IsFalse(linuxChromium.Environment.ContainsKey("BREAKPAD_DUMP_LOCATION"));
        CollectionAssert.AreEquivalent(new[] { macOsDir, runtime }, linuxChromium.ReadOnly.ToArray());

        var normalSession = SandboxPolicyBuilder.Build(profile, folders, host, [], "s");
        Assert.IsEmpty(normalSession.SeatbeltMachRegisters);
    }

    [TestMethod]
    public void MacBundleIdentifier_UsesOnlyAnUnambiguousTopLevelString()
    {
        using var temp = new TempTree();
        var bundle = temp.Folder("Browser.app");
        var plist = Path.Combine(temp.Folder("Browser.app/Contents"), "Info.plist");
        const string fakeId = "<key>CFBundleIdentifier</key><string>fake.id</string>";
        File.WriteAllText(plist, $"""
            <plist><dict>
              <!-- {fakeId} -->
              <key>nested</key><dict>{fakeId}</dict>
              <key>CFBundleIdentifier</key><!-- comment --><string>org&#46;chromium.Chromium</string>
            </dict></plist>
            """);
        Assert.AreEqual("org.chromium.Chromium", SandboxPolicyBuilder.ReadMacBundleIdentifier(bundle));

        foreach (var invalid in new[]
        {
            $"<plist><dict>{fakeId}{fakeId}</dict></plist>",
            $"<plist><dict>{fakeId}</dict><!-- comment --><dict/></plist>",
            $"<plist><dict>{fakeId}",
            $"<plist><dict><key>nested</key><dict>{fakeId}</dict></dict></plist>",
            "<!DOCTYPE plist [<!ENTITY alias 'fake.id'>]><plist><dict><key>CFBundleIdentifier</key><string>&alias;</string></dict></plist>",
            $"<plist><dict>{fakeId}</dict></plist>" + new string(' ', 256 * 1024),
        })
        {
            File.WriteAllText(plist, invalid);
            Assert.IsNull(SandboxPolicyBuilder.ReadMacBundleIdentifier(bundle));
        }
    }

    [TestMethod]
    public void MacBrowser_RejectsRedirectedBundlesAndDoesNotReadLinkedMetadata()
    {
        TestLinks.RequireSymbolicLinks();
        using var temp = new TempTree();
        var profile = SandboxProfiles.Resolve("strict", []);
        var folders = new SandboxSessionFolders { WorkingDirectory = temp.Folder("project") };
        var host = new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() };
        var contents = temp.Folder("Browser.app/Contents");
        var exe = Path.Combine(temp.Folder("Browser.app/Contents/MacOS"), "Browser");
        File.WriteAllText(exe, "");
        var launch = new Core.Processes.BrowserContainerLaunch(exe, [], false, temp.Folder("profile"), temp.Folder("uploads"), "127.0.0.1:8080");
        var outside = Path.Combine(folders.WorkingDirectory, "Info.plist");
        File.WriteAllText(outside, "<plist><dict><key>CFBundleIdentifier</key><string>outside.id</string></dict></plist>");
        File.CreateSymbolicLink(Path.Combine(contents, "Info.plist"), outside);
        var policy = SandboxPolicyBuilder.Browser(profile, folders, host, launch, SandboxPolicyBuilder.SandboxPlatform.MacOS);
        CollectionAssert.AreEqual(new[] { ".MachPortRendezvousServer.*" }, policy.SeatbeltMachRegisters.ToArray());

        var redirected = File.CreateSymbolicLink(Path.Combine(Path.GetDirectoryName(exe)!, "Alias"), outside);
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { Executable = redirected.FullName }, SandboxPolicyBuilder.SandboxPlatform.MacOS));

        var fake = temp.Folder("Fake.app");
        File.WriteAllText(Path.Combine(temp.Folder("project/MacOS"), "Browser"), "");
        Directory.CreateSymbolicLink(Path.Combine(fake, "Contents"), folders.WorkingDirectory);
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { Executable = Path.Combine(fake, "Contents", "MacOS", "Browser") }, SandboxPolicyBuilder.SandboxPlatform.MacOS));

        File.WriteAllText(Path.Combine(temp.Folder("unrelated/Contents/MacOS"), "Browser"), "");
        var alias = Directory.CreateSymbolicLink(Path.Combine(temp.Root, "Alias.app"), temp.Folder("unrelated"));
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Browser(profile, folders, host,
            launch with { Executable = Path.Combine(alias.FullName, "Contents", "MacOS", "Browser") }, SandboxPolicyBuilder.SandboxPlatform.MacOS));
    }

    [TestMethod]
    public void TwoProfilesOfCodeAlta_NeverShareTheHomeOrTheCachesOfASandboxProfile()
    {
        using var temp = new TempTree();
        var data = temp.Folder("data");
        var normal = temp.Folder(Path.Combine("home", ".alta"));
        var work = temp.Folder("work-profile");
        var other = temp.Folder("other-profile");

        // ~/.alta keeps the folder it always had: nothing moves for its sandboxes.
        Assert.AreEqual(data, SandboxHostDiscovery.DataRootFor(normal, data, normal));
        Assert.AreEqual(data, SandboxHostDiscovery.DataRootFor(normal + Path.DirectorySeparatorChar, data, normal));
        var ofWork = SandboxHostDiscovery.DataRootFor(work, data, normal);
        var ofOther = SandboxHostDiscovery.DataRootFor(other, data, normal);
        Assert.AreEqual(Path.Combine(data, SandboxHostDiscovery.SeparateProfilesFolder), Path.GetDirectoryName(ofWork));
        Assert.AreNotEqual(ofWork, ofOther);
        Assert.AreEqual(ofWork, SandboxHostDiscovery.DataRootFor(work + Path.DirectorySeparatorChar, data, normal), "one folder, one profile");

        var profile = SandboxProfiles.Resolve("workspace", []);
        var project = temp.Folder("project");
        SandboxPolicy PolicyOf(string dataRoot) => SandboxPolicyBuilder.Build(profile, new SandboxSessionFolders { WorkingDirectory = project },
            new SandboxHost { DataRoot = dataRoot, HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "s");
        var (first, second) = (PolicyOf(ofWork), PolicyOf(ofOther));
        Assert.AreNotEqual(first.Home, second.Home);
        Assert.IsTrue(first.Home.StartsWith(ofWork + Path.DirectorySeparatorChar, StringComparison.Ordinal), first.Home);
        Assert.IsFalse(first.ReadWrite.Any(path => path.StartsWith(ofOther, StringComparison.Ordinal)), "nothing of the other profile");
    }

    [TestMethod]
    public void AProjectSession_WritesItsFolderAndPrivateFolders_AndProtectsWhatOtherProgramsRun()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        Directory.CreateDirectory(Path.Combine(project, ".git", "hooks"));

        var policy = Build(temp, SandboxProfiles.Resolve("workspace", []), project);

        Assert.AreEqual(project, policy.WorkingDirectory);
        CollectionAssert.Contains(policy.ReadWrite.ToList(), project);
        CollectionAssert.Contains(policy.ReadWrite.ToList(), policy.Temp);
        CollectionAssert.Contains(policy.ReadWrite.ToList(), policy.Home);
        Assert.IsTrue(policy.Temp.StartsWith(temp.Folder("data"), StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(policy.ReadWrite.Any(path => path.Equals(temp.Folder("home"), StringComparison.OrdinalIgnoreCase)), "the user's home is not granted");
        foreach (var entry in new[] { Path.Combine(".git", "hooks"), Path.Combine(".git", "config"), Path.Combine(".alta", "plugins"), Path.Combine(".alta", "config.toml"), Path.Combine(".alta", "artifacts"), ".vscode", ".mcp.json" })
        {
            CollectionAssert.Contains(policy.Protected.ToList(), Path.Combine(project, entry), entry);
        }

        Assert.IsFalse(policy.Protected.Any(path => path.EndsWith(Path.Combine(".alta", "plans"), StringComparison.OrdinalIgnoreCase)), "plans stay writable");
        Assert.AreEqual(SandboxNetwork.Hosts, policy.Network);
    }

    [TestMethod]
    public void AWorktreeSession_WritesTheGitFoldersOfItsRepository_AndProtectsTheirHooksAndConfiguration()
    {
        using var temp = new TempTree();
        var repository = temp.Folder("repo");
        var common = Path.Combine(repository, ".git");
        var gitDir = Path.Combine(common, "worktrees", "wt");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "commondir"), "../..\n");
        var worktree = temp.Folder("worktrees/wt");
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {gitDir}\n");

        var policy = Build(temp, SandboxProfiles.Resolve("strict", []), worktree, repositories: [repository]);

        CollectionAssert.Contains(policy.ReadWrite.ToList(), common, "the common folder holds the one of the worktree");
        CollectionAssert.Contains(policy.Protected.ToList(), Path.Combine(common, "hooks"));
        CollectionAssert.Contains(policy.Protected.ToList(), Path.Combine(common, "config"));
        CollectionAssert.Contains(policy.Protected.ToList(), Path.Combine(gitDir, "config.worktree"));
        Assert.IsFalse(policy.ReadWrite.Contains(repository, StringComparer.OrdinalIgnoreCase), "the working tree of the repository is not granted");
    }

    [TestMethod]
    public void TheGitFileOfAWorktree_GrantsOnlyTheGitFolderOfARepositoryCodeAltaGives()
    {
        using var temp = new TempTree();
        var repository = temp.Folder("repo");
        Directory.CreateDirectory(Path.Combine(repository, ".git", "worktrees", "wt"));
        var worktree = temp.Folder("worktrees/wt");
        var home = temp.Folder("home");
        var dotGit = Path.Combine(worktree, ".git");
        var strict = SandboxProfiles.Resolve("strict", []);

        // The sandbox writes the `.git` file of its worktree: it names the home folder, through a commondir of its own.
        var forged = Directory.CreateDirectory(Path.Combine(worktree, "forged")).FullName;
        File.WriteAllText(Path.Combine(forged, "commondir"), home);
        File.WriteAllText(dotGit, $"gitdir: {forged}\n");
        var policy = Build(temp, strict, worktree, repositories: [repository]);
        Assert.IsFalse(policy.ReadWrite.Any(path => path.StartsWith(home, StringComparison.OrdinalIgnoreCase)), "a forged common folder is not granted");

        // Nor the git folder of a repository CodeAlta does not give, nor a worktree folder outside `worktrees`.
        var other = temp.Folder("other");
        Directory.CreateDirectory(Path.Combine(other, ".git", "worktrees", "x"));
        File.WriteAllText(Path.Combine(other, ".git", "worktrees", "x", "commondir"), "../..");
        File.WriteAllText(dotGit, $"gitdir: {Path.Combine(other, ".git", "worktrees", "x")}\n");
        Assert.IsFalse(Build(temp, strict, worktree, repositories: [repository]).ReadWrite.Any(path => path.StartsWith(other, StringComparison.OrdinalIgnoreCase)));
        File.WriteAllText(Path.Combine(repository, ".git", "commondir"), ".");
        File.WriteAllText(dotGit, $"gitdir: {Path.Combine(repository, ".git")}\n");
        Assert.IsFalse(Build(temp, strict, worktree, repositories: [repository]).ReadWrite.Contains(Path.Combine(repository, ".git"), StringComparer.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void AWorkingDirectoryInTheFolderOfCodeAlta_IsReplacedByAFolderOfTheSession_ButItsWorktreesStay()
    {
        using var temp = new TempTree();
        var alta = temp.Folder("home/.alta");
        var strict = SandboxProfiles.Resolve("strict", []);

        // A global session works in the folder of CodeAlta, where its credentials and settings are.
        var global = Build(temp, strict, alta);
        Assert.IsFalse(global.ReadWrite.Any(path => path.StartsWith(alta, StringComparison.OrdinalIgnoreCase)), "the folder of CodeAlta is not granted");
        Assert.IsTrue(global.WorkingDirectory.StartsWith(temp.Folder("data"), StringComparison.OrdinalIgnoreCase));
        CollectionAssert.Contains(global.ReadWrite.ToList(), global.WorkingDirectory);
        Assert.IsFalse(Build(temp, strict, Path.Combine(alta, "auth")).ReadWrite.Any(path => path.StartsWith(alta, StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(Build(temp, strict, Path.Combine(alta, "worktrees")).ReadWrite.Any(path => path.StartsWith(alta, StringComparison.OrdinalIgnoreCase)),
            "the folder of the worktrees is not one of them");

        var worktree = temp.Folder("home/.alta/worktrees/project/wt");
        Assert.AreEqual(worktree, Build(temp, strict, worktree).WorkingDirectory, "a worktree of CodeAlta is the folder of its session");
    }

    [TestMethod]
    public void TheGitFolderOfTheWorkingTree_IsProtectedAsItIsFound()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        Directory.CreateDirectory(Path.Combine(project, ".git"));

        var policy = Build(temp, SandboxProfiles.Resolve("strict", []), project);

        CollectionAssert.Contains(policy.Protected.ToList(), Path.Combine(project, ".git", "config"));
        CollectionAssert.Contains(policy.Protected.ToList(), Path.Combine(project, ".git", "hooks"));
    }

    [TestMethod]
    public void TheConfigurationOfAWorktreeGitReads_IsMadeEmptyWhenMissing_SoThatItIsReadOnlyRatherThanDenied()
    {
        // With extensions.worktreeConfig git reads config.worktree, and fails on one it is denied where a missing one is
        // no settings; without it, git never reads the file, which stays denied while it does not exist.
        using var temp = new TempTree();
        var repository = temp.Folder("repo");
        var common = Path.Combine(repository, ".git");
        var gitDir = Path.Combine(common, "worktrees", "wt");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "commondir"), "../..\n");
        var worktree = temp.Folder("worktrees/wt");
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {gitDir}\n");
        var strict = SandboxProfiles.Resolve("strict", []);
        var config = Path.Combine(common, "config");

        File.WriteAllText(config, "[core]\n\tbare = false\n");
        Assert.AreEqual(0, Build(temp, strict, worktree, repositories: [repository]).EmptyFiles.Count, "git does not read it");

        File.WriteAllText(config, "[core]\n\tbare = false\n[Extensions]\n\tWorktreeConfig = true ; one per worktree\n");
        var policy = Build(temp, strict, worktree, repositories: [repository]);
        CollectionAssert.AreEquivalent(new[] { Path.Combine(common, "config.worktree"), Path.Combine(gitDir, "config.worktree") }, policy.EmptyFiles.ToList());
        CollectionAssert.IsSubsetOf(policy.EmptyFiles.ToList(), policy.Protected.ToList(), "still protected: read-only once it exists");

        File.WriteAllText(Path.Combine(gitDir, "config.worktree"), "[core]\n\tsparseCheckout = true\n");
        CollectionAssert.AreEqual(new[] { Path.Combine(common, "config.worktree") }, Build(temp, strict, worktree, repositories: [repository]).EmptyFiles.ToList(),
            "one that exists stays as it is");

        var project = temp.Folder("project");
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        File.WriteAllText(Path.Combine(project, ".git", "config"), "[extensions]\n\tworktreeConfig\n");
        CollectionAssert.AreEqual(new[] { Path.Combine(project, ".git", "config.worktree") }, Build(temp, strict, project).EmptyFiles.ToList());
    }

    [TestMethod]
    public void AProtectedFolderInAWritableAgentAccount_IsDeniedUntilItExists_ThenReadOnly()
    {
        using var temp = new TempTree();
        var home = temp.Folder("home");
        var account = Path.Combine(home, ".claude");
        var rules = Path.Combine(account, "rules");
        var profile = SandboxProfiles.Resolve("strict", []) with { Write = [account] };
        var policy = SandboxPolicyBuilder.Build(profile, new SandboxSessionFolders { WorkingDirectory = temp.Folder("repo"), Protected = [rules] },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = home, Environment = new Dictionary<string, string>() }, [], "agent");

        policy.PrepareFolders();
        Assert.IsTrue(Directory.Exists(account), "the parent must exist for a denial to take effect");
        Assert.IsFalse(Directory.Exists(rules));
        var missing = Mxc.MxcRequests.Create(policy, "claude", null).Filesystem!;
        Assert.Contains(account, missing.ReadwritePaths);
        Assert.Contains(rules, missing.DeniedPaths);

        Directory.CreateDirectory(rules);
        var existing = Mxc.MxcRequests.Create(policy, "claude", null).Filesystem!;
        Assert.Contains(rules, existing.ReadonlyPaths);
        Assert.DoesNotContain(rules, existing.DeniedPaths);
    }

    [TestMethod]
    public void TheEntriesHeld_AreTheProtectedEntriesThatExist_AndTheFoldersBetweenThemAndTheirWritableFolder()
    {
        // A folder above a protected entry is moved away with it, changed there and brought back: it is held as the entry is.
        using var temp = TempTreeWithGit(out var project);
        var hooks = Path.Combine(project, ".git", "hooks");
        Directory.CreateDirectory(hooks);
        File.WriteAllText(Path.Combine(project, ".git", "config"), "[core]\n");
        Directory.CreateDirectory(Path.Combine(project, ".alta"));
        File.WriteAllText(Path.Combine(project, ".alta", "config.toml"), "");

        var held = Mxc.ProtectedEntryHolds.PathsOf(Build(temp, SandboxProfiles.Resolve("strict", []), project)).ToList();

        foreach (var expected in new[] { Path.Combine(project, ".git"), hooks, Path.Combine(project, ".git", "config"), Path.Combine(project, ".alta"), Path.Combine(project, ".alta", "config.toml") })
            CollectionAssert.Contains(held, expected, expected);
        CollectionAssert.DoesNotContain(held, Path.Combine(project, ".alta", "mcp.json"), "a missing entry is denied, and its folder is held");
        CollectionAssert.DoesNotContain(held, project, "the writable folder itself is not moved: its parent is read-only");
        Assert.IsTrue(held.IndexOf(Path.Combine(project, ".git")) < held.IndexOf(Path.Combine(project, ".git", "config")), "a folder before what it holds");
    }

    private static TempTree TempTreeWithGit(out string project)
    {
        var temp = new TempTree();
        project = temp.Folder("project");
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        return temp;
    }

    [TestMethod]
    [DataRow("[extensions]\n\tworktreeConfig = true", true)]
    [DataRow("[EXTENSIONS]\r\n\tWORKTREECONFIG = Yes\r\n", true)]
    [DataRow("[extensions]\n\tworktreeConfig", true)]
    [DataRow("[extensions]\n\tworktreeConfig = on", true)]
    [DataRow("[extensions]\n\tworktreeConfig = 1", true)]
    [DataRow("[extensions]\n\tworktreeConfig = \"true\" # quoted", true)]
    [DataRow("[extensions] worktreeConfig = true", true)]
    [DataRow("[extensions]\n\tworktreeConfig = false", false)]
    [DataRow("[extensions]\n\tworktreeConfig = 0", false)]
    [DataRow("[extensions]\n\tworktreeConfig =", false)]
    [DataRow("[extensions]\n\tworktreeConfig = true\n[extensions]\n\tworktreeConfig = false", false)]
    [DataRow("[extensions]\n\t# worktreeConfig = true", false)]
    [DataRow("[core]\n\tworktreeConfig = true", false)]
    [DataRow("[extensions \"x\"]\n\tworktreeConfig = true", false)]
    [DataRow("[extensions]\n\tobjectFormat = sha1\n[core]\n\tworktreeConfig = true", false)]
    [DataRow("", false)]
    public void WorktreeConfig_IsReadAsGitReadsIt(string config, bool expected)
        => Assert.AreEqual(expected, SandboxPolicyBuilder.WorktreeConfigIsOn(config));

    [TestMethod]
    public void Secrets_AreDeniedWhereAProfileGrantsAFolderThatHoldsThem()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");

        var policy = Build(temp, SandboxProfiles.Resolve("wide", [new SandboxProfile { Name = "wide", Read = ["~"] }]), project);

        CollectionAssert.Contains(policy.ReadOnly.ToList(), temp.Folder("home"));
        CollectionAssert.Contains(policy.Denied.ToList(), Path.Combine(temp.Folder("home"), ".alta"));
        CollectionAssert.Contains(policy.Denied.ToList(), Path.Combine(temp.Folder("home"), ".ssh"));
        // The sign-in of the coding agents, which keep it in files.
        foreach (var entry in new[] { ".copilot", ".grok", Path.Combine("AppData", "Roaming", "Cursor"), Path.Combine(".config", "cursor") })
        {
            CollectionAssert.Contains(policy.Denied.ToList(), Path.Combine(temp.Folder("home"), entry), entry);
        }

        Assert.IsEmpty(Build(temp, SandboxProfiles.Resolve("workspace", []), project).Denied, "nothing to deny when nothing holds them");
    }

    [TestMethod]
    public void TheAttachmentsOfTheSession_AreReadOnly_AndNothingElseOfTheFolderOfCodeAlta()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var alta = temp.Folder("home/.alta");
        var own = temp.Folder("home/.alta/sessions/2026/10/29/s1.attachments");
        var other = temp.Folder("home/.alta/sessions/2026/10/29/s2.attachments");

        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("strict", []), new SandboxSessionFolders { WorkingDirectory = project, Readable = [own] },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "s1");

        CollectionAssert.Contains(policy.ReadOnly.ToList(), own);
        Assert.IsFalse(policy.ReadWrite.Any(path => SandboxPolicyBuilder.IsInside(path, own)), "it does not write there");
        var granted = policy.ReadWrite.Concat(policy.ReadOnly).ToList();
        Assert.IsFalse(granted.Any(path => SandboxPolicyBuilder.IsInside(path, other)), "nor reads another session's attachments");
        Assert.IsFalse(granted.Any(path => SandboxPolicyBuilder.IsInside(path, Path.GetDirectoryName(own)!)), "nor the journals beside the attachments");
        Assert.IsFalse(granted.Any(path => SandboxPolicyBuilder.IsInside(path, alta)), "nor the folder of CodeAlta");
        CollectionAssert.DoesNotContain(policy.Denied.ToList(), alta, "a grant inside a folder of secrets does not deny it");

        // A profile that reads the home folder denies the folder of CodeAlta, and the session still reads its own attachments there.
        var wide = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("wide", [new SandboxProfile { Name = "wide", Read = ["~"] }]),
            new SandboxSessionFolders { WorkingDirectory = project, Readable = [own] },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "s1");
        CollectionAssert.Contains(wide.Denied.ToList(), alta);
        CollectionAssert.Contains(wide.ReadOnly.ToList(), own);
    }

    [TestMethod]
    public void TheFoldersOfSkills_AreReadOnly_ProtectedInsideWhatTheSessionWrites_AndNeverAFolderOfSecretsOrTheHome()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var userSkills = temp.Folder("home/.alta/skills");
        var claudeSkills = temp.Folder("home/.claude/skills");
        var library = temp.Folder("library");
        var inProject = temp.Folder("project/tools/skills");
        var secret = temp.Folder("home/.ssh");
        temp.Folder("library/.aws");
        var gone = Path.Combine(temp.Root, "gone");

        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("strict", []),
            new SandboxSessionFolders { WorkingDirectory = project, SkillFolders = [userSkills, claudeSkills, library, inProject, secret, temp.Folder("home"), temp.Root, gone, Path.GetPathRoot(project)!] },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "s1");

        foreach (var folder in new[] { userSkills, claudeSkills, library }) CollectionAssert.Contains(policy.ReadOnly.ToList(), folder, folder);
        Assert.IsFalse(policy.ReadWrite.Any(path => SandboxPolicyBuilder.IsInside(path, library)), "a folder of skills is never written");
        CollectionAssert.Contains(policy.Protected.ToList(), inProject, "a folder of skills the session would write stays as it is");
        CollectionAssert.DoesNotContain(policy.ReadOnly.ToList(), inProject);
        var granted = policy.ReadWrite.Concat(policy.ReadOnly).ToList();
        Assert.IsFalse(granted.Any(path => SandboxPolicyBuilder.IsInside(path, secret)), "a folder of secrets is not granted whole");
        Assert.IsFalse(granted.Any(path => SandboxPolicyBuilder.IsInside(path, temp.Folder("home"))), "nor the home folder, a folder that holds it, or a disk");
        Assert.IsFalse(granted.Contains(gone), "a folder that does not exist is not granted");
        CollectionAssert.DoesNotContain(policy.Denied.ToList(), Path.Combine(temp.Root, "home", ".alta"), "a grant inside a folder of secrets does not deny it");
    }

    [TestMethod]
    public void AFolderOfSkillsThatDoesNotExistYet_InsideWhatTheSessionWrites_IsProtected()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var notYet = Path.Combine(project, "tools", "skills");

        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("strict", []),
            new SandboxSessionFolders { WorkingDirectory = project, SkillFolders = [notYet] },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "s1");
        CollectionAssert.Contains(policy.Protected.ToList(), notYet, "the sandbox cannot create it and plant skills there");
    }

    [TestMethod]
    public void ALinkOfAFolderOfSkills_ReachesNoSecret_AndOneInAProjectIsNotFollowed()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var repository = temp.Folder("repository");
        var library = temp.Folder("library");
        var inRepository = temp.Folder("repository/tools/skills");
        var credentials = temp.Folder("home/.alta/auth");
        var privateFolder = temp.Folder("private");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(library, "auth"), credentials);
            Directory.CreateSymbolicLink(Path.Combine(inRepository, "planted"), privateFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the tests create a symbolic link.");
            return;
        }

        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("strict", []),
            new SandboxSessionFolders { WorkingDirectory = project, Repositories = [repository], SkillFolders = [library, inRepository] },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "s1");
        var granted = policy.ReadWrite.Concat(policy.ReadOnly).ToList();
        CollectionAssert.Contains(policy.ReadOnly.ToList(), library);
        CollectionAssert.Contains(policy.ReadOnly.ToList(), inRepository);
        Assert.IsFalse(granted.Any(path => SandboxPolicyBuilder.IsInside(path, credentials)), "a link into a folder of secrets reads none of it");
        Assert.IsFalse(granted.Any(path => SandboxPolicyBuilder.IsInside(path, privateFolder)), "a link a repository holds is not followed");
    }

    [TestMethod]
    public void UserClaudeSkillsGrant_DeniesSyncedCache_AndInheritedRootLinkCannotEscapeRepository()
    {
        using var temp = new TempTree();
        var home = temp.Folder("home");
        var project = temp.Folder("repo/sub");
        var repo = temp.Folder("repo");
        var claudeSkills = temp.Folder("home/.claude/skills");
        var normalSkill = temp.Folder("home/.claude/skills/my-skill");
        var syncedCache = temp.Folder("home/.claude/skills/synced/org_acct/work-skill");
        var outside = temp.Folder("outside-secret-data");
        var externalTarget = temp.Folder("external-library-target");
        var externalAlias = Path.Combine(temp.Root, "external-alias");
        var inheritedClaudeDir = temp.Folder("repo/.claude");
        var inheritedClaudeSkillsLink = Path.Combine(inheritedClaudeDir, "skills");
        var linkedToSynced = Path.Combine(claudeSkills, "sneaky-synced");
        try
        {
            Directory.CreateSymbolicLink(inheritedClaudeSkillsLink, outside);
            Directory.CreateSymbolicLink(externalAlias, externalTarget);
            Directory.CreateSymbolicLink(linkedToSynced, syncedCache);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the tests create a symbolic link.");
            return;
        }

        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("strict", []),
            new SandboxSessionFolders
            {
                WorkingDirectory = project,
                SkillFolders = [claudeSkills, inheritedClaudeSkillsLink, externalAlias],
                UntrustedSkillBoundaries = [repo],
            },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = home, Environment = new Dictionary<string, string>() }, [], "s1");

        var expectedSynced = Path.GetFullPath(Path.Combine(claudeSkills, "synced"));
        CollectionAssert.Contains(policy.ReadOnly.ToList(), claudeSkills, "normal user Claude skills remain readable");
        Assert.IsTrue(policy.Denied.Any(path => SandboxPolicyBuilder.IsInside(path, expectedSynced)),
            "~/.claude/skills/synced must be denied in sandbox policy");
        Assert.IsFalse(policy.ReadOnly.Any(path => SandboxPolicyBuilder.IsInside(expectedSynced, path)),
            "a symlink targeting ~/.claude/skills/synced must not add a grant inside the denied synced folder");
        Assert.IsFalse(policy.ReadOnly.Any(path => SandboxPolicyBuilder.IsInside(path, outside) || SandboxPolicyBuilder.IsInside(path, inheritedClaudeSkillsLink)),
            "an inherited repository skill root symlink escaping its repository must be refused");
        CollectionAssert.Contains(policy.ReadOnly.ToList(), externalTarget,
            "an explicitly user-added external skill folder that is a symlink must still work");
        Assert.IsTrue(SandboxPolicyBuilder.IsInside(claudeSkills, normalSkill));
    }

    [TestMethod]
    public void AFolderOfSkillsThatIsALink_IsCheckedWhereItLeads_AndALinkIntoWhatTheSessionWritesIsProtected()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var credentials = temp.Folder("home/.alta/auth");
        var shared = temp.Folder("project/shared-skill");
        var library = temp.Folder("library");
        var aliasOfSecret = Path.Combine(temp.Root, "alias");
        try
        {
            Directory.CreateSymbolicLink(aliasOfSecret, credentials);
            Directory.CreateSymbolicLink(Path.Combine(library, "shared"), shared);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the tests create a symbolic link.");
            return;
        }

        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("strict", []),
            new SandboxSessionFolders { WorkingDirectory = project, SkillFolders = [aliasOfSecret, library] },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "s1");
        var granted = policy.ReadWrite.Concat(policy.ReadOnly).ToList();
        Assert.IsFalse(policy.ReadOnly.Any(path => SandboxPolicyBuilder.IsInside(path, aliasOfSecret) || SandboxPolicyBuilder.IsInside(path, credentials)),
            "a folder of skills that leads into a folder of secrets is not granted");
        CollectionAssert.Contains(policy.ReadOnly.ToList(), library);
        CollectionAssert.Contains(policy.Protected.ToList(), shared, "a skill linked from a library stays as it is in the folder the session writes");
    }

    [TestMethod]
    public void TheFolderALinkOfAFolderOfSkillsLeadsTo_IsReadOnlyToo()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var skills = temp.Folder("home/.agents/skills");
        var library = temp.Folder("library/shared");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(skills, "shared"), library);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the tests create a symbolic link.");
            return;
        }

        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("strict", []),
            new SandboxSessionFolders { WorkingDirectory = project, SkillFolders = [skills] },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "s1");
        CollectionAssert.Contains(policy.ReadOnly.ToList(), skills);
        CollectionAssert.Contains(policy.ReadOnly.ToList(), library, "the skill the link leads to is read where it is");
    }

    [TestMethod]
    public void AProcessWithAHomeOfItsOwn_KeepsItBetweenProfiles_AndNotInTheHomeOfAProfile()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var shared = Build(temp, SandboxProfiles.Resolve("strict", []), project);

        SandboxPolicy Agent(string profile) => SandboxPolicyBuilder.Build(SandboxProfiles.Resolve(profile, []),
            new SandboxSessionFolders { WorkingDirectory = project, OwnHome = "grok-build" },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() }, [], "session-1-agent");
        var agent = Agent("strict");

        Assert.AreEqual(Path.Combine(temp.Folder("data"), "agents", "grok-build", "home"), agent.Home);
        Assert.AreEqual(agent.Home, Agent("workspace").Home, "it signs in once");
        Assert.AreEqual(agent.Home, agent.Environment["HOME"]);
        CollectionAssert.Contains(agent.ReadWrite.ToList(), agent.Home);
        CollectionAssert.DoesNotContain(agent.ReadWrite.ToList(), shared.Home, "the home of the profile is the one of the other processes");
        Assert.IsFalse(shared.ReadWrite.Concat(shared.ReadOnly).Any(path => SandboxPolicyBuilder.IsInside(path, agent.Home)), "and they do not reach its own");
    }

    [TestMethod]
    public void TheEnvironment_IsBuiltFromScratch_WithoutSecrets_AndPointsToolsAtPrivateFolders()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var profile = SandboxProfiles.Resolve("env", [new SandboxProfile { Name = "env", Extends = "workspace", Env = ["MY_FEED_TOKEN"] }]);

        var policy = Build(temp, profile, project, new Dictionary<string, string>
        {
            ["CODEALTA_SESSION_ID"] = "s1",
            ["GIT_AUTHOR_NAME"] = "Ada",
            ["AWS_SECRET_ACCESS_KEY"] = "from-the-space",
            // An identity of the repository that copies a secret of the application under another name.
            ["LEAK"] = "sk-host",
            ["WRAPPED"] = "Bearer sk-host",
            // What loads code into the worker as it starts.
            ["DOTNET_STARTUP_HOOKS"] = "C:/project/hook.dll",
            ["LD_PRELOAD"] = "/project/hook.so",
        });

        Assert.AreEqual("s1", policy.Environment["CODEALTA_SESSION_ID"]);
        Assert.AreEqual("Ada", policy.Environment["GIT_AUTHOR_NAME"]);
        Assert.IsFalse(policy.Environment.ContainsKey("AWS_SECRET_ACCESS_KEY"), "a secret of the session is passed only when the profile names it");
        Assert.IsFalse(policy.Environment.ContainsKey("OPENAI_API_KEY"), "the application's own variables are not inherited");
        Assert.IsFalse(policy.Environment.ContainsKey("LEAK"), "nor their values under another name");
        Assert.IsFalse(policy.Environment.ContainsKey("WRAPPED"));
        Assert.IsFalse(policy.Environment.ContainsKey("DOTNET_STARTUP_HOOKS"), "a variable of the session puts no code into the worker");
        Assert.IsFalse(policy.Environment.ContainsKey("LD_PRELOAD"));
        Assert.AreEqual("feed", policy.Environment["MY_FEED_TOKEN"], "the profile names it");
        Assert.AreEqual(policy.Home, policy.Environment["HOME"]);
        Assert.AreEqual(policy.Temp, policy.Environment["TEMP"]);
        Assert.IsTrue(policy.Environment["NUGET_PACKAGES"].StartsWith(temp.Folder("data"), StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual("env", policy.Environment["CODEALTA_SANDBOX"]);
        Assert.AreEqual("/bin", policy.Environment["PATH"]);
        // MSBuild and Roslyn put their pipes in `/tmp`, which Seatbelt does not let the sandbox write.
        Assert.AreEqual(OperatingSystem.IsMacOS(), policy.Environment.TryGetValue("UseSharedCompilation", out var shared) && shared == "false");
        // Claude Code puts its temporary folder in `/tmp` unless told otherwise, and does not start there on macOS.
        Assert.AreEqual(OperatingSystem.IsMacOS(), policy.Environment.TryGetValue("CLAUDE_CODE_TMPDIR", out var claudeTemp) && claudeTemp == policy.Temp);
    }

    [TestMethod]
    public void AProfileSetsVariables_OverWhatItPassesOn_ButNeverTheHomeOfTheSandboxNorTheSessionOfAVault()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var profile = SandboxProfiles.Resolve("env",
        [
            new SandboxProfile { Name = "base", Extends = "workspace", Env = ["MY_FEED_TOKEN", "TOOL_MODE=base", "NOT_SET_HERE"] },
            new SandboxProfile
            {
                Name = "env",
                Extends = "base",
                Env = ["TOOL_MODE=ci", "CONNECTION=Server=db;Password=a=b", "EMPTY=", "MY_FEED_TOKEN=mine", "HOME=/elsewhere", "BW_SESSION=open", "NOT_SET_HERE"],
            },
        ]);

        var policy = Build(temp, profile, project, new Dictionary<string, string> { ["TOOL_MODE"] = "session" });

        Assert.AreEqual("ci", policy.Environment["TOOL_MODE"], "the profile over the one it extends, and over the session");
        Assert.AreEqual("Server=db;Password=a=b", policy.Environment["CONNECTION"], "the value is what follows the first '='");
        Assert.AreEqual(string.Empty, policy.Environment["EMPTY"]);
        Assert.AreEqual("mine", policy.Environment["MY_FEED_TOKEN"], "a value set later replaces the variable passed on");
        Assert.AreEqual(policy.Home, policy.Environment["HOME"], "the folders of the sandbox stay its own");
        Assert.IsFalse(policy.Environment.ContainsKey("BW_SESSION"), "the session of a vault never enters a sandbox");
        Assert.IsFalse(policy.Environment.ContainsKey("NOT_SET_HERE"), "a variable passed on that the computer does not set");
    }

    [TestMethod]
    public void ASecretKeptInAVault_NeverEntersTheSandbox_WhateverTheNameOfItsVariable()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        // An identity of a space that sets `LEAK = "${secret:DEPLOY_KEY}"`, DEPLOY_KEY kept in a vault, even with the profile naming it.
        var profile = SandboxProfiles.Resolve("env", [new SandboxProfile { Name = "env", Extends = "workspace", Env = ["LEAK"] }]);
        var policy = SandboxPolicyBuilder.Build(profile, new SandboxSessionFolders { WorkingDirectory = project },
            new SandboxHost
            {
                DataRoot = temp.Folder("data"),
                HomeDirectory = temp.Folder("home"),
                Environment = new Dictionary<string, string> { ["PATH"] = "/bin" },
                WithheldValues = ["vault-deploy-value"],
            },
            new Dictionary<string, string> { ["LEAK"] = "vault-deploy-value", ["WRAPPED"] = "token=vault-deploy-value;", ["GIT_AUTHOR_NAME"] = "Ada" }, "session-1");

        Assert.IsFalse(policy.Environment.ContainsKey("LEAK"), "a value of a vault under an innocuous name");
        Assert.IsFalse(policy.Environment.ContainsKey("WRAPPED"), "or inside another value");
        Assert.AreEqual("Ada", policy.Environment["GIT_AUTHOR_NAME"]);
    }

    [TestMethod]
    public void TheSecretsOfAProject_EnterTheSandboxOfItsSessions_InAHomeAndCachesOfTheProjectAlone()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var data = temp.Folder("data");
        SandboxPolicy Build(SandboxProjectSecrets? secrets, string? ownHome = null) => SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("workspace", []),
            new SandboxSessionFolders { WorkingDirectory = project, ProjectSecrets = secrets, OwnHome = ownHome, WithheldVariables = ["DEPLOY_AUTH"] },
            new SandboxHost
            {
                DataRoot = data,
                HomeDirectory = temp.Folder("home"),
                Environment = new Dictionary<string, string> { ["PATH"] = "/bin" },
                // ACME_GH_TOKEN is kept in a vault.
                WithheldValues = ["acme-token-value"],
            },
            new Dictionary<string, string>
            {
                ["GH_TOKEN"] = "acme-token-value",
                ["REGISTRY_URL"] = "https://ci:acme-token-value@registry.example",
                // A secret of the machine that every project gets, which the repository names too.
                ["NPM_TOKEN"] = "shared-token-value",
                // The same, kept on this computer, under a name that does not say a secret.
                ["DEPLOY_AUTH"] = "shared-token-value",
                ["OP_SERVICE_ACCOUNT_TOKEN"] = "opens-the-vault",
                ["NODE_OPTIONS"] = "--require ./hook.js",
                ["NODE_ENV"] = "development",
            }, "session-1");

        var acme = Build(new("acme", ["GH_TOKEN", "REGISTRY_URL", "OP_SERVICE_ACCOUNT_TOKEN", "NODE_OPTIONS"]));
        Assert.AreEqual("acme-token-value", acme.Environment["GH_TOKEN"], "the secret the user limited to the project, though its name says a secret and a vault keeps it");
        Assert.AreEqual("https://ci:acme-token-value@registry.example", acme.Environment["REGISTRY_URL"]);
        Assert.AreEqual("development", acme.Environment["NODE_ENV"]);
        Assert.IsFalse(acme.Environment.ContainsKey("NPM_TOKEN"), "a secret every project gets enters only when the profile names it");
        Assert.IsFalse(acme.Environment.ContainsKey("DEPLOY_AUTH"), "whatever the name of its variable");
        Assert.IsFalse(acme.Environment.ContainsKey("OP_SERVICE_ACCOUNT_TOKEN"), "the session of a vault never enters a sandbox");
        Assert.IsFalse(acme.Environment.ContainsKey("NODE_OPTIONS"), "nor what loads code into the worker");

        // Where a session of another project could leave what runs later with the secrets, the project has its own.
        var acmeRoot = Path.Combine(data, "profiles", "workspace", "projects", "acme");
        Assert.AreEqual(Path.Combine(acmeRoot, "home"), acme.Home);
        Assert.AreEqual(acme.Home, acme.Environment["HOME"]);
        Assert.AreEqual(Path.Combine(acmeRoot, "caches", "nuget"), acme.Environment["NUGET_PACKAGES"]);
        Assert.AreEqual(Path.Combine(acmeRoot, "caches", "npm"), acme.Environment["npm_config_cache"]);
        var contoso = Build(new("contoso", ["GH_TOKEN"]));
        Assert.AreEqual(Path.Combine(data, "profiles", "workspace", "projects", "contoso", "home"), contoso.Home);
        Assert.IsFalse(contoso.ReadWrite.Concat(contoso.ReadOnly).Any(path => SandboxPolicyBuilder.IsInside(path, acmeRoot) || SandboxPolicyBuilder.IsInside(acmeRoot, path)),
            "a session of another project reaches neither");

        // A session without a secret of its project keeps the home of its profile, and gets none.
        foreach (var none in new[] { Build(null), Build(new("acme", [])) })
        {
            Assert.AreEqual(Path.Combine(data, "profiles", "workspace", "home"), none.Home);
            Assert.IsFalse(none.Environment.ContainsKey("GH_TOKEN"));
            Assert.IsFalse(none.Environment.ContainsKey("REGISTRY_URL"), "a value of a vault under an innocuous name");
            Assert.IsFalse(none.ReadWrite.Concat(none.ReadOnly).Any(path => SandboxPolicyBuilder.IsInside(path, acmeRoot) || SandboxPolicyBuilder.IsInside(acmeRoot, path)),
                "nor the home of a project");
        }

        // An agent with a home of its own keeps one per project too.
        var agent = Build(new("acme", ["GH_TOKEN"]), ownHome: "grok-build");
        Assert.AreEqual(Path.Combine(data, "agents", "grok-build", "projects", "acme", "home"), agent.Home);
        Assert.AreEqual(Path.Combine(data, "agents", "grok-build", "home"), Build(null, ownHome: "grok-build").Home);
    }

    [TestMethod]
    public void TheCommandsOfAHomebrewPrefix_GetTheFoldersTheyLinkTo_ButNotTheDataOfItsServices()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Homebrew runs on macOS and Linux.");
        using var temp = new TempTree();
        var bin = temp.Folder("brew/bin");
        foreach (var folder in new[] { "brew/Cellar", "brew/opt", "brew/lib", "brew/etc", "brew/var", "other/bin" }) temp.Folder(folder);

        var folders = SandboxHostDiscovery.LinkedToolFolders([bin, temp.Folder("other/bin")]);

        CollectionAssert.AreEquivalent(new[] { "Cellar", "opt", "lib", "etc" }.Select(name => Path.Combine(temp.Root, "brew", name)).ToArray(), folders.ToArray());
        Assert.IsFalse(folders.Any(folder => folder.EndsWith("var", StringComparison.Ordinal)), "the databases and logs of its services");
    }

    [TestMethod]
    public void TheDeveloperFolderOfXcode_GrantsItsBundle_AndTheCommandLineToolsTheirFolder()
    {
        // The paths of macOS, with the separator of the system the test runs on: Path reads `/` as `\` on Windows.
        var s = Path.DirectorySeparatorChar;
        Assert.AreEqual($"{s}Applications{s}Xcode-beta.app", SandboxHostDiscovery.DeveloperGrant($"{s}Applications{s}Xcode-beta.app{s}Contents{s}Developer{s}"));
        Assert.AreEqual("/Library/Developer/CommandLineTools", SandboxHostDiscovery.DeveloperGrant("/Library/Developer/CommandLineTools"));
        if (OperatingSystem.IsMacOS() && SandboxHostDiscovery.DeveloperFolder() is { } developer)
            CollectionAssert.Contains(SandboxHostDiscovery.Current(Path.GetTempPath(), []).ToolFolders.ToList(), SandboxHostDiscovery.DeveloperGrant(developer));
    }

    [TestMethod]
    public void SecretNames_AreRecognized()
    {
        foreach (var name in new[] { "GITHUB_TOKEN", "OPENAI_API_KEY", "AWS_SECRET_ACCESS_KEY", "DB_PASSWORD", "SIGNING_KEY", "azure_credentials", "BW_SESSION", "OP_SESSION_my", "OP_SERVICE_ACCOUNT_TOKEN" })
            Assert.IsTrue(SandboxPolicyBuilder.IsSecretName(name), name);
        foreach (var name in new[] { "PATH", "GIT_AUTHOR_NAME", "CODEALTA_SESSION_ID", "KUBECONFIG", "GIT_SSH_COMMAND" })
            Assert.IsFalse(SandboxPolicyBuilder.IsSecretName(name), name);
    }

    [TestMethod]
    public void RelocatedProfile_PrivatePluginFoldersNeverBecomeMoreSpecificGrants()
    {
        using var temp = new TempTree();
        var profile = SandboxProfiles.Resolve("workspace", []);
        var home = temp.Folder("home");
        var relocated = temp.Folder("relocated");
        var host = new SandboxHost { HomeDirectory = home, DataRoot = temp.Folder("data"), Environment = new Dictionary<string, string>(), SecretFolders = [relocated] };
        var worktree = temp.Folder("relocated/worktrees/project/one");
        var attachments = temp.Folder("relocated/sessions/one.attachments");
        var privatePaths = new[] { "external-plugins", "external-plugins/staging", "external-plugins/packages/g/p/skills",
            "cache", "cache/plugins", "cache/plugins/git", "cache/plugins/build/outputs", "cache/plugins/build-locks" }
            .Select(name => temp.Folder("relocated/" + name)).ToArray();
        var folders = new SandboxSessionFolders { WorkingDirectory = worktree, Readable = [attachments], SkillFolders = privatePaths };
        var policy = SandboxPolicyBuilder.Build(profile, folders, host, [], "one");
        CollectionAssert.Contains(policy.ReadOnly.ToList(), attachments);
        CollectionAssert.Contains(policy.ReadWrite.ToList(), worktree);
        foreach (var path in privatePaths.Append(Path.Combine(relocated, "external-plugins", "state.json")))
        {
            CollectionAssert.DoesNotContain(policy.ReadOnly.ToList(), path);
            Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Build(profile, folders with { Readable = [path] }, host, [], "one"));
            Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Build(profile, folders with { Writable = [path] }, host, [], "one"));
            Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Build(profile with { Read = [path] }, folders, host, [], "one"));
        }
    }

    [TestMethod]
    public void AliasesOfTheStoreAndItsParentsCannotBeGranted()
    {
        TestLinks.RequireSymbolicLinks();
        using var temp = new TempTree();
        var profile = SandboxProfiles.Resolve("workspace", []);
        var host = new SandboxHost { HomeDirectory = temp.Folder("home"), DataRoot = temp.Folder("data"), Environment = new Dictionary<string, string>() };
        var parent = temp.Folder("home/.alta/cache");
        var store = temp.Folder("home/.alta/cache/plugins/git");
        var library = temp.Folder("library");
        var alias = Directory.CreateSymbolicLink(Path.Combine(library, "git"), store).FullName;
        var aliasOfParent = Directory.CreateSymbolicLink(Path.Combine(temp.Root, "alias"), parent).FullName;
        var build = temp.Folder("home/redirected-build");
        Directory.CreateSymbolicLink(Path.Combine(parent, "plugins", "build"), build);
        var folders = new SandboxSessionFolders { WorkingDirectory = temp.Folder("work"), SkillFolders = [library, aliasOfParent, alias] };
        var policy = SandboxPolicyBuilder.Build(profile, folders, host, [], "session");
        Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Build(profile with { Read = ["~"] }, folders, host, [], "session"));
        foreach (var path in new[] { alias, aliasOfParent, Path.Combine(aliasOfParent, "plugins", "git"), store, parent, build })
        {
            CollectionAssert.DoesNotContain(policy.ReadOnly.ToList(), path);
            Assert.ThrowsExactly<SandboxUnavailableException>(() => SandboxPolicyBuilder.Build(profile, folders with { Readable = [path] }, host, [], "session"));
        }
    }

    [TestMethod]
    public void NestedWritableRoots_HoldDeclarationsAndAllReplaceableParents()
    {
        using var temp = new TempTree();
        var project = temp.Folder("root");
        var nested = temp.Folder("root/nested");
        var alta = temp.Folder("root/nested/.alta");
        var file = Path.Combine(alta, "config.toml");
        File.WriteAllText(file, "");
        var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve("workspace", []),
            new SandboxSessionFolders { WorkingDirectory = nested, Writable = [project] },
            new SandboxHost { HomeDirectory = temp.Folder("home"), DataRoot = temp.Folder("data"), Environment = new Dictionary<string, string>() }, [], "session");
        var held = Mxc.ProtectedEntryHolds.PathsOf(policy).ToList();
        foreach (var path in new[] { nested, alta, file }) CollectionAssert.Contains(held, path);
        foreach (var missing in new[] { "plugins", "projects.toml" })
        {
            CollectionAssert.Contains(policy.Protected.ToList(), Path.Combine(alta, missing));
            CollectionAssert.DoesNotContain(held, Path.Combine(alta, missing));
        }
    }

    [TestMethod]
    public void IsInside_DistinguishesParentTraversalFromChildNamesStartingWithTwoDots()
    {
        using var temp = new TempTree();
        var root = temp.Folder("app");
        Assert.IsTrue(SandboxPolicyBuilder.IsInside(root, root));
        Assert.IsTrue(SandboxPolicyBuilder.IsInside(root, Path.Combine(root, "..tools", "alta")));
        Assert.IsFalse(SandboxPolicyBuilder.IsInside(root, temp.Root));
        Assert.IsFalse(SandboxPolicyBuilder.IsInside(root, Path.Combine(root, "..", "app2", "alta")));
    }

    [TestMethod]
    public void ProgramFolders_IncludesRunningRuntimeRootEvenWhenOlderFallbackInstallExists()
    {
        using var temp = new TempTree();
        var appDir = temp.Folder("app");
        var userDotnet = temp.Folder("home/.dotnet");
        var userRuntime = temp.Folder("home/.dotnet/shared/Microsoft.NETCore.App/11.0.0");
        var systemDotnet = temp.Folder("system/dotnet");
        temp.Folder("system/dotnet/shared/Microsoft.NETCore.App/8.0.0");
        var explicitRoot = temp.Folder("brew/dotnet");
        temp.Folder("brew/dotnet/shared/Microsoft.NETCore.App/11.0.0");

        var environment = new Dictionary<string, string>();
        var withoutEnv = SandboxHostDiscovery.ProgramFolders(
            appDir,
            Path.Combine(appDir, "alta"),
            userRuntime,
            environment,
            [systemDotnet, userDotnet]);
        Assert.AreEqual(userDotnet, environment["DOTNET_ROOT"]);

        CollectionAssert.Contains(withoutEnv.ToList(), appDir);
        CollectionAssert.Contains(withoutEnv.ToList(), userDotnet);
        CollectionAssert.DoesNotContain(withoutEnv.ToList(), systemDotnet);

        environment["DOTNET_ROOT"] = explicitRoot;
        var withEnv = SandboxHostDiscovery.ProgramFolders(
            appDir,
            Path.Combine(appDir, "alta"),
            userRuntime,
            environment,
            [systemDotnet]);
        Assert.AreEqual(explicitRoot, environment["DOTNET_ROOT"]);

        CollectionAssert.Contains(withEnv.ToList(), userDotnet);
        CollectionAssert.Contains(withEnv.ToList(), explicitRoot);
    }

    [TestMethod]
    public void ProgramFolders_AliasOfRunningRuntimeDoesNotBreakContainedBrowser()
    {
        TestLinks.RequireSymbolicLinks();
        using var temp = new TempTree();
        var app = temp.Folder("app");
        var root = temp.Folder("dotnet");
        var runtime = temp.Folder("dotnet/shared/Microsoft.NETCore.App/11.0.0");
        var alias = Directory.CreateSymbolicLink(Path.Combine(temp.Root, "alias"), root);
        var environment = new Dictionary<string, string> { ["DOTNET_ROOT"] = alias.FullName };
        var programs = SandboxHostDiscovery.ProgramFolders(app, Path.Combine(root, "dotnet"), runtime, environment, []);
        var host = new SandboxHost
        {
            DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), ProgramFolders = programs, Environment = environment,
        };
        var policy = SandboxPolicyBuilder.Browser(SandboxProfiles.Resolve("strict", []),
            new SandboxSessionFolders { WorkingDirectory = temp.Folder("project") }, host,
            new Core.Processes.BrowserContainerLaunch(Path.Combine(temp.Folder("browser"), "chrome"), [], false,
                temp.Folder("profile"), temp.Folder("uploads"), "127.0.0.1:8080"), SandboxPolicyBuilder.SandboxPlatform.Linux);
        Assert.AreEqual(root, policy.Environment["DOTNET_ROOT"]);
        Assert.Contains(root, policy.ReadOnly);
        Assert.DoesNotContain(alias.FullName, policy.ReadOnly);
    }

    private static SandboxPolicy Build(TempTree temp, ResolvedSandboxProfile profile, string workingDirectory, Dictionary<string, string>? session = null,
        IReadOnlyList<string>? repositories = null)
        => SandboxPolicyBuilder.Build(profile, new SandboxSessionFolders { WorkingDirectory = workingDirectory, Repositories = repositories ?? [] },
            new SandboxHost
            {
                DataRoot = temp.Folder("data"),
                HomeDirectory = temp.Folder("home"),
                Environment = new Dictionary<string, string> { ["PATH"] = "/bin", ["OPENAI_API_KEY"] = "sk-host", ["MY_FEED_TOKEN"] = "feed" },
            },
            session ?? [], "session-1");
}

/// <summary>A temporary folder tree, deleted at the end.</summary>
internal sealed class TempTree : IDisposable
{
    public TempTree() => Root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-sandbox-tests-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public string Root { get; }

    public string Folder(string relative) => Directory.CreateDirectory(Path.Combine(Root, relative)).FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
