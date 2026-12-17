using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using CodeAlta.Sandbox.Mxc;
using Microsoft.Mxc.Sdk.V1;
using Microsoft.Win32.SafeHandles;

namespace CodeAlta.Sandbox.Tests;

[TestClass]
public sealed class MxcRequestTests
{
    [TestMethod]
    public void ProtectedEntries_AreReadOnlyWhenTheyExist_AndDeniedWhenTheyDoNot()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var hooks = temp.Folder("project/.git/hooks");

        var request = MxcRequests.Create(Policy(temp, project, SandboxNetwork.Off), "cmd /c echo", null);

        CollectionAssert.Contains(request.Filesystem!.ReadonlyPaths, hooks);
        CollectionAssert.Contains(request.Filesystem.DeniedPaths, Path.Combine(project, ".vscode"));
        Assert.IsFalse(request.Ui!.Disable, "a disabled UI stops tools at start");
        Assert.AreEqual(ClipboardPolicy.None, request.Ui.Clipboard);
        Assert.IsNotNull(request.Environment, "the environment is the policy's, never the user's profile block");
    }

    [TestMethod]
    public void OnLinux_TheFoldersAboveAProtectedEntry_AreMountedOnThemselves()
    {
        // A mount point is neither moved nor removed: the sandbox cannot take .git/config out of its path with .git.
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var git = temp.Folder("project/.git");
        File.WriteAllText(Path.Combine(git, "config"), "[core]\n");

        var request = MxcRequests.Create(Policy(temp, project, SandboxNetwork.Off), "sh", null);

        Assert.AreEqual(OperatingSystem.IsLinux(), request.Filesystem!.ReadwritePaths.Contains(git));
        CollectionAssert.DoesNotContain(request.Filesystem.ReadwritePaths, Path.Combine(git, "config"), "the entry itself stays read-only");
        CollectionAssert.Contains(request.Filesystem.ReadonlyPaths, Path.Combine(git, "config"));
    }

    [TestMethod]
    public void AnEmptyFileOfThePolicy_IsMadeBeforeTheStart_AndIsReadOnlyRatherThanDenied()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var git = temp.Folder("project/.git");
        File.WriteAllText(Path.Combine(git, "config"), "[extensions]\n\tworktreeConfig = true\n");
        var worktreeConfig = Path.Combine(git, "config.worktree");
        var policy = Policy(temp, project, SandboxNetwork.Off);

        policy.PrepareFolders();
        var request = MxcRequests.Create(policy, "cmd /c echo", null);

        Assert.AreEqual(0, new FileInfo(worktreeConfig).Length);
        CollectionAssert.Contains(request.Filesystem!.ReadonlyPaths, worktreeConfig);
        CollectionAssert.DoesNotContain(request.Filesystem.DeniedPaths, worktreeConfig);

        // One the user writes meanwhile is kept as it is.
        File.WriteAllText(worktreeConfig, "[core]\n\tsparseCheckout = true\n");
        policy.PrepareFolders();
        Assert.AreEqual("[core]\n\tsparseCheckout = true\n", File.ReadAllText(worktreeConfig));
    }

    [TestMethod]
    public void TheParentsOfAGrant_AreReadOnlyWithTheirOtherEntriesDenied_AndTheVolumeRootIsOnlyListed()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The chain of parent folders is for Windows.");
        using var temp = new TempTree();
        var project = temp.Folder("parent/project");
        var sibling = temp.Folder("parent/other-project");
        File.WriteAllText(Path.Combine(temp.Root, "parent", "secret.txt"), "x");
        var parent = Path.Combine(temp.Root, "parent");

        var request = MxcRequests.Create(Policy(temp, project, SandboxNetwork.Off), "cmd /c echo", null);

        CollectionAssert.Contains(request.Filesystem!.ReadonlyPaths, parent);
        CollectionAssert.Contains(request.Filesystem.DeniedPaths, sibling);
        CollectionAssert.Contains(request.Filesystem.DeniedPaths, Path.Combine(parent, "secret.txt"));
        CollectionAssert.DoesNotContain(request.Filesystem.DeniedPaths, project);
        var root = Path.GetPathRoot(project)!;
        CollectionAssert.Contains(((Containment.ProcessContainer)request.Containment!).Filesystem!.EnumeratePaths, root);
        CollectionAssert.DoesNotContain(request.Filesystem.ReadwritePaths, root, "a read-write volume root lets the sandbox create folders on the disk, and write in them");
        CollectionAssert.DoesNotContain(request.Filesystem.ReadonlyPaths, root, "a read-only volume root opens the whole disk");
    }

    [TestMethod]
    public void AWindowsThatCannotOnlyListAVolumeRoot_GetsItInTheReadWriteList_AndNoEnumerationList()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The chain of parent folders is for Windows.");
        using var temp = new TempTree();
        var project = temp.Folder("parent/project");

        var request = MxcRequests.Create(Policy(temp, project, SandboxNetwork.Off), "cmd /c echo", null, listsVolumeRoots: false);

        CollectionAssert.Contains(request.Filesystem!.ReadwritePaths, Path.GetPathRoot(project)!);
        Assert.IsNull(((Containment.ProcessContainer)request.Containment!).Filesystem, "mxc refuses that policy on a Windows without the capability");
    }

    [TestMethod]
    public void WindowsToolFolders_KeepWorkingLinks_ButNotDanglingOnes()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows reports a dangling directory link as an existing folder.");
        using var temp = new TempTree();
        var target = temp.Folder("version");
        var link = Junction(Path.Combine(temp.Root, "nodejs"), target);
        var chained = Junction(Path.Combine(temp.Root, "nodejs-current"), link);
        try
        {
            var trailing = chained + Path.DirectorySeparatorChar;
            var environment = new Dictionary<string, string> { ["PATH"] = $"{link}{Path.PathSeparator}{trailing}" };
            var working = SandboxHostDiscovery.ToolFolders(environment);
            Assert.Contains(link, working);
            Assert.IsTrue(working.Any(folder => SandboxPolicyBuilder.PathComparer.Equals(Path.TrimEndingDirectorySeparator(folder), chained)));

            Directory.Delete(target);
            var dangling = SandboxHostDiscovery.ToolFolders(environment);
            Assert.DoesNotContain(link, dangling);
            Assert.IsFalse(dangling.Any(folder => SandboxPolicyBuilder.PathComparer.Equals(Path.TrimEndingDirectorySeparator(folder), chained)));
        }
        finally
        {
            Directory.Delete(chained);
            Directory.Delete(link);
        }
    }

    [TestMethod]
    public void AHiddenSystemJunctionToASiblingOfAParent_IsLeftOutOnlyWhenWindowsBlocksIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The chain of parent folders is for Windows.");
            return;
        }

        using var temp = new TempTree();
        var project = temp.Folder("Documents/project");
        var target = new DirectoryInfo(temp.Folder("Music"));
        var link = Junction(Path.Combine(temp.Root, "Documents", "My Music"), target.FullName);
        var outside = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var hop = Junction(Path.Combine(temp.Root, "Hop"), outside);
        var chainedOutside = Junction(Path.Combine(temp.Root, "Documents", "My Outside"), hop);
        var deny = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ListDirectory, AccessControlType.Deny);
        DirectorySecurity? access = null;
        try
        {
            access = target.GetAccessControl();
            const FileAttributes attributes = FileAttributes.Hidden | FileAttributes.System;
            File.SetAttributes(link, attributes);
            Assert.AreEqual(attributes, File.GetAttributes(link) & attributes);
            File.SetAttributes(chainedOutside, attributes);
            var policy = Policy(temp, project, SandboxNetwork.Off);
            var accessible = MxcRequests.Create(policy, "cmd", null);
            CollectionAssert.Contains(accessible.Filesystem!.DeniedPaths, link);

            access.AddAccessRule(deny);
            target.SetAccessControl(access);

            // Block listing the chained junction itself (as Windows does on compatibility junctions).
            // Its immediate target is inside the chain, but its final target is outside, so it must remain denied.
            Assert.AreEqual(0, RunIcacls(chainedOutside, "/L", "/deny", "*S-1-1-0:(RD)"));

            // Elevated Git Bash (MSYS2, used by Windows CI) enables SeBackupPrivilege on its token, which makes
            // directory opens (FILE_FLAG_BACKUP_SEMANTICS) bypass NTFS deny ACLs. Disable it on this thread only.
            using (WithoutBackupPrivilege())
            {
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(link));
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(chainedOutside));

                var blocked = MxcRequests.Create(policy, "cmd", null);
                CollectionAssert.DoesNotContain(blocked.Filesystem!.DeniedPaths, link);
                CollectionAssert.Contains(blocked.Filesystem.DeniedPaths, target.FullName);
                CollectionAssert.Contains(blocked.Filesystem.DeniedPaths, chainedOutside);
                var explicitDeny = MxcRequests.Create(policy with { Denied = [link] }, "cmd", null);
                CollectionAssert.Contains(explicitDeny.Filesystem!.DeniedPaths, link);
            }
        }
        finally
        {
            if (access is not null)
            {
                access.RemoveAccessRuleSpecific(deny);
                target.SetAccessControl(access);
            }

            _ = RunIcacls(chainedOutside, "/L", "/remove:d", "*S-1-1-0");
            Directory.Delete(chainedOutside);
            Directory.Delete(hop);
            Directory.Delete(link);
        }
    }

    private static int RunIcacls(params string[] arguments)
    {
        using SafeFileHandle nullHandle = File.OpenNullHandle();
        return Process.Run(new ProcessStartInfo("icacls.exe", arguments)
        {
            StandardOutputHandle = nullHandle,
            StandardErrorHandle = nullHandle,
            CreateNoWindow = true,
            InheritedHandles = [],
        }).ExitCode;
    }

    [SupportedOSPlatform("windows")]
    private static ThreadBackupPrivilegeScope WithoutBackupPrivilege() => new();

    [SupportedOSPlatform("windows")]
    private sealed class ThreadBackupPrivilegeScope : IDisposable
    {
        private readonly bool _impersonating;

        public ThreadBackupPrivilegeScope()
        {
            const int SecurityImpersonation = 2;
            const uint TokenAdjustPrivileges = 0x0020;
            const uint TokenQuery = 0x0008;

            if (!ImpersonateSelf(SecurityImpersonation)) return;
            _impersonating = true;
            try
            {
                if (!OpenThreadToken(GetCurrentThread(), TokenAdjustPrivileges | TokenQuery, openAsSelf: true, out var token))
                    return;
                using (token)
                {
                    if (!LookupPrivilegeValueW(null, "SeBackupPrivilege", out var luid)) return;
                    var privileges = new TokenPrivileges
                    {
                        PrivilegeCount = 1,
                        Privileges = new LuidAndAttributes { Luid = luid, Attributes = 0 },
                    };
                    _ = AdjustTokenPrivileges(token, disableAllPrivileges: false, ref privileges, 0, nint.Zero, nint.Zero);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_impersonating) _ = RevertToSelf();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LuidAndAttributes
        {
            public Luid Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            public uint PrivilegeCount;
            public LuidAndAttributes Privileges;
        }

        [DllImport("kernel32.dll")]
        private static extern nint GetCurrentThread();

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ImpersonateSelf(int impersonationLevel);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenThreadToken(nint threadHandle, uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out Luid lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges, ref TokenPrivileges newState, uint bufferLength, nint previousState, nint returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RevertToSelf();
    }

    [TestMethod]
    public void ALinkToAFolderTheSandboxNeeds_IsNotDenied_AndALinkToAnotherFolderIs()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The chain of parent folders is for Windows.");
        using var temp = new TempTree();
        var project = temp.Folder("parent/project");
        var parent = Path.Combine(temp.Root, "parent");
        // As the junctions of a Windows profile: `Local Settings` names AppData\Local. mxc denies what a denied link
        // names, so denying it would deny the parent folder, and the tools that walk through it could not reach the project.
        var toTheParent = Junction(Path.Combine(parent, "to-the-parent"), parent);
        var toTheProject = Junction(Path.Combine(parent, "to-the-project"), project);
        var toAnotherFolder = Junction(Path.Combine(parent, "to-another-folder"), temp.Folder("another-folder"));

        try
        {
            var request = MxcRequests.Create(Policy(temp, project, SandboxNetwork.Off), "cmd /c echo", null);

            CollectionAssert.DoesNotContain(request.Filesystem!.DeniedPaths, toTheParent);
            CollectionAssert.DoesNotContain(request.Filesystem.DeniedPaths, toTheProject);
            CollectionAssert.Contains(request.Filesystem.DeniedPaths, toAnotherFolder);
        }
        finally
        {
            // Alone first: a recursive delete refuses a junction without the rights of an administrator.
            foreach (var link in new[] { toTheParent, toTheProject, toAnotherFolder }) Directory.Delete(link);
        }
    }

    [TestMethod]
    public void AFileAnotherProgramHoldsDeleteOnClose_IsLeftOutOfTheChain()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The chain of parent folders is for Windows.");
        using var temp = new TempTree();
        var project = temp.Folder("parent/project");
        var parent = Path.Combine(temp.Root, "parent");
        var plain = Path.Combine(parent, "plain.txt");
        File.WriteAllText(plain, "x");
        // A temporary file of another program, as %TEMP% holds many: the container fails to start (0x80070020) with
        // it denied, because it opens a denied path without sharing its deletion.
        var held = Path.Combine(parent, "held.tmp");
        using var holder = new FileStream(held, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose);

        var request = MxcRequests.Create(Policy(temp, project, SandboxNetwork.Off), "cmd /c echo", null);

        CollectionAssert.Contains(request.Filesystem!.DeniedPaths, plain);
        CollectionAssert.DoesNotContain(request.Filesystem.DeniedPaths, held);
    }

    [TestMethod]
    public void AFileLockedAMomentAsTheSandboxStarts_IsDeniedOnceItIsFree()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The chain of parent folders is for Windows.");
        using var temp = new TempTree();
        var project = temp.Folder("parent/project");
        // A journal of another session writing its header (FileShare.None) as the sandbox starts: left out of the denied
        // entries, it would stay readable through the grant of its folder for the whole life of the container.
        var journal = Path.Combine(temp.Root, "parent", "other.journal");
        var holder = new FileStream(journal, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var filesystem = new FilesystemPolicy();
        filesystem.ReadwritePaths.Add(project);

        // The journal is written by the time the chain waits for it.
        MxcRequests.AddParentChain(filesystem, grantParents: true, wait: _ => holder.Dispose());

        holder.Dispose();
        CollectionAssert.Contains(filesystem.DeniedPaths, journal);
    }

    [TestMethod]
    public void AFileHeldAllTheWhileTheSandboxStarts_IsLeftOutAfterAShortWait()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The chain of parent folders is for Windows.");
        using var temp = new TempTree();
        var project = temp.Folder("parent/project");
        var held = Path.Combine(temp.Root, "parent", "held.lock");
        using var holder = new FileStream(held, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var filesystem = new FilesystemPolicy();
        filesystem.ReadwritePaths.Add(project);
        var waited = TimeSpan.Zero;

        MxcRequests.AddParentChain(filesystem, grantParents: true, wait: delay => waited += delay);

        // Nobody reads it while it is held, and the start waits for it a moment only.
        CollectionAssert.DoesNotContain(filesystem.DeniedPaths, held);
        Assert.IsGreaterThan(TimeSpan.Zero, waited);
        Assert.IsLessThanOrEqualTo(TimeSpan.FromMilliseconds(500), waited);
    }

    [TestMethod]
    public void TheNetwork_IsOffWithTheContainersOwnLoopback_ThroughTheProxy_OrOnWithoutTheHost()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");

        var off = MxcRequests.Create(Policy(temp, project, SandboxNetwork.Off), "cmd", null).Network!;
        var hosts = MxcRequests.Create(Policy(temp, project, SandboxNetwork.Hosts), "cmd", "http://127.0.0.1:50000").Network!;
        var onPolicy = Policy(temp, project, SandboxNetwork.On);
        var on = MxcRequests.Create(onPolicy, "cmd", onPolicy.ThroughProxy ? "http://127.0.0.1:50001" : null).Network!;

        Assert.AreEqual(NetworkAction.Deny, off.Egress!.Default);
        if (OperatingSystem.IsWindows())
        {
            Assert.AreEqual("127.0.0.0/8", off.Egress.Allow!.Single().To!.Single().Cidr);
            Assert.AreEqual(NetworkAction.Deny, off.Ingress!.HostLoopback);
        }

        Assert.AreEqual(NetworkAction.Deny, hosts.Egress!.Default);
        Assert.AreEqual("http://127.0.0.1:50000", hosts.RuntimeConfig!.NetworkProxy);
        Assert.AreEqual(NetworkAction.Deny, on.Ingress!.HostLoopback, "the internet, never the services of this computer");
        if (OperatingSystem.IsWindows())
        {
            // The container itself keeps the networks of this computer out.
            Assert.IsFalse(onPolicy.ThroughProxy);
            Assert.AreEqual(NetworkAction.Allow, on.Egress!.Default);
            CollectionAssert.IsSubsetOf(new[] { "10.0.0.0/8", "169.254.0.0/16", "192.168.0.0/16", "fe80::/10" }, on.Egress.Deny!.Single().To!.Select(static peer => peer.Cidr).ToArray());
        }
        else
        {
            // Seatbelt and Bubblewrap do not: every host of the internet goes through the proxy, which refuses them.
            Assert.IsTrue(onPolicy.ThroughProxy);
            Assert.IsNull(onPolicy.ProxyHosts);
            Assert.AreEqual(NetworkAction.Deny, on.Egress!.Default);
            Assert.AreEqual("http://127.0.0.1:50001", on.RuntimeConfig!.NetworkProxy);
        }
    }

    [TestMethod]
    public void WithoutGrantingTheParents_TheirOtherEntriesAreDenied_ButNotWhatLeadsToAGrantNorWhatIsOutsideTheHome()
    {
        using var temp = new TempTree();
        var home = temp.Folder("home");
        var project = temp.Folder("home/code/project");
        var sibling = temp.Folder("home/code/other-project");
        var editorConfig = Path.Combine(home, "code", ".editorconfig");
        File.WriteAllText(editorConfig, "root = true");
        var dataTemp = temp.Folder("home/Library/Caches/sandbox/sessions/s/temp");
        var tools = temp.Folder("home/.dotnet/tools");
        var dotnetSecrets = temp.Folder("home/.dotnet/secrets");
        var outside = temp.Folder("outside-the-home");
        var filesystem = new FilesystemPolicy();
        foreach (var path in new[] { project, dataTemp }) filesystem.ReadwritePaths.Add(path);
        filesystem.ReadonlyPaths.Add(tools);

        MxcRequests.AddParentChain(filesystem, grantParents: false, unchained: Path.Combine(home, "Library", "Caches", "sandbox"), within: home);

        CollectionAssert.Contains(filesystem.DeniedPaths, editorConfig, "a file a build looks for above the project is not there, rather than unreadable");
        CollectionAssert.Contains(filesystem.DeniedPaths, sibling);
        CollectionAssert.Contains(filesystem.DeniedPaths, dotnetSecrets, "beside a tool folder");
        foreach (var kept in new[] { project, Path.Combine(home, "code"), Path.Combine(home, "Library"), Path.Combine(home, ".dotnet"), tools })
            CollectionAssert.DoesNotContain(filesystem.DeniedPaths, kept, "it leads to a grant");
        CollectionAssert.DoesNotContain(filesystem.DeniedPaths, outside, "the entries of folders outside the home are the system's");
        Assert.IsFalse(filesystem.DeniedPaths.Any(path => SandboxPolicyBuilder.IsInside(Path.Combine(home, "Library"), path)), "the parents of the data folder are not chained");
        Assert.AreEqual(2, filesystem.ReadwritePaths.Count, "no volume root is granted");
        Assert.AreEqual(1, filesystem.ReadonlyPaths.Count, "nor a parent folder, which would open what it holds");
    }

    [TestMethod]
    public void OnMacOsParentChain_RealSessionDeniesApplicationsAndIntegration_WhileBaseDirectoryApphostStaysReachable()
    {
        using var temp = new TempTree();
        var home = temp.Folder("home");
        var project = temp.Folder("home/code/project");
        var applications = temp.Folder("home/Applications");
        var bundleExe = Path.Combine(temp.Folder("home/Applications/CodeAlta.app/Contents/MacOS"), "CodeAlta");
        File.WriteAllText(bundleExe, "");
        var integration = temp.Folder("home/.alta/integration");
        var scratchpad = temp.Folder("home/.alta/scratchpad/sandbox/s1");
        var baseDir = temp.Folder("home/.dotnet/tools/.store/codealta/5.2.0/codealta.osx-arm64/5.2.0/tools/net11.0/osx-arm64");
        var apphost = Path.Combine(baseDir, OperatingSystem.IsWindows() ? "alta.exe" : "alta");
        File.WriteAllText(apphost, "");
        var dataRoot = temp.Folder("home/Library/Caches/CodeAlta/sandbox");
        var tempDir = temp.Folder("home/Library/Caches/CodeAlta/sandbox/sessions/s1/temp");

        var filesystem = new FilesystemPolicy();
        filesystem.ReadwritePaths.Add(tempDir);
        filesystem.ReadonlyPaths.Add(baseDir);

        // A check confined to DataRoot used to miss both denies. Its scratchpad alone must reproduce them.
        MxcRequests.AddParentChain(filesystem, grantParents: false, unchained: dataRoot, within: home);
        Assert.IsEmpty(filesystem.DeniedPaths);
        filesystem.ReadwritePaths.Add(scratchpad);
        MxcRequests.AddParentChain(filesystem, grantParents: false, unchained: dataRoot, within: home);
        CollectionAssert.Contains(filesystem.DeniedPaths, applications);
        CollectionAssert.Contains(filesystem.DeniedPaths, integration);

        filesystem.DeniedPaths.Clear();
        filesystem.ReadwritePaths.Add(project);
        MxcRequests.AddParentChain(filesystem, grantParents: false, unchained: dataRoot, within: home);

        // Both paths a macOS CodeAlta.app bundle apphost depends on are denied in a real session.
        CollectionAssert.Contains(filesystem.DeniedPaths, applications);
        CollectionAssert.Contains(filesystem.DeniedPaths, integration);

        // Resolving the worker executable picks the unpatched apphost inside baseDir, which stays reachable.
        var command = SandboxCommandLine.ForWorker(bundleExe, baseDir, "alta", null);
        Assert.AreEqual(SandboxCommandLine.Create(apphost, [Worker.SandboxWorker.Option]), command);
        Assert.IsFalse(filesystem.DeniedPaths.Any(denied => SandboxPolicyBuilder.IsInside(denied, apphost)),
            "the resolved worker apphost must not fall under any denied parent-chain entry");
    }

    [TestMethod]
    public void OnMacOS_TheSandboxReachesTheServicesThatCheckCertificates_NotTheKeychains()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Inconclusive("Seatbelt is the container of macOS.");
        using var temp = new TempTree();
        var project = temp.Folder("project");

        var seatbelt = (Containment.Seatbelt)MxcRequests.Create(Policy(temp, project, SandboxNetwork.Off), "sh", null).Containment!;

        CollectionAssert.IsSubsetOf(new[] { "com.apple.SecurityServer", "com.apple.trustd.agent", "com.apple.system.opendirectoryd.libinfo" }, seatbelt.ExtraMachLookups,
            "TLS of .NET and the names of users and groups");
        Assert.IsFalse(seatbelt.KeychainAccess, "the keychains stay out of reach");
    }

    [TestMethod]
    public async Task SeatbeltCustomJson_IsEmittedOnlyForBrowserPoliciesWithMachRegisters_AndMatchesMxcSchema()
    {
        using var temp = new TempTree();
        var project = temp.Folder("project");
        var normal = Policy(temp, project, SandboxNetwork.Off);
        Assert.IsNull(MxcRequests.CreateSeatbeltCustomJson(normal, "sh", null), "normal session sandboxes must not emit custom mach-register JSON");

        var runtime = temp.Folder("runtime");
        var appBundle = temp.Folder("Google Chrome for Testing.app");
        var contents = temp.Folder(Path.Combine("Google Chrome for Testing.app", "Contents"));
        var macOsDir = temp.Folder(Path.Combine("Google Chrome for Testing.app", "Contents", "MacOS"));
        var exe = Path.Combine(macOsDir, "Google Chrome for Testing");
        File.WriteAllText(exe, "");
        File.WriteAllText(Path.Combine(contents, "Info.plist"),
            "<plist><dict><key>CFBundleIdentifier</key><string>com.google.chrome.for.testing</string></dict></plist>");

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
        var launch = new Core.Processes.BrowserContainerLaunch(exe, [], false, temp.Folder("profile"), temp.Folder("uploads"), "127.0.0.1:43210")
        {
            TempDirectory = macTemp.DirectoryPath,
        };
        var macPolicy = SandboxPolicyBuilder.Browser(profile, folders, host, launch, SandboxPolicyBuilder.SandboxPlatform.MacOS);

        const string command = "\"/path to/rélay\" --arg=\"a\\b\"";
        var denied = temp.Folder("not readable");
        macPolicy = macPolicy with
        {
            Environment = new Dictionary<string, string>(macPolicy.Environment) { ["EXTRA"] = "a=b\"\\\n雪" },
            Denied = [denied],
        };
        var json = MxcRequests.CreateSeatbeltCustomJson(macPolicy, command, "http://127.0.0.1:43210");
        Assert.IsNotNull(json);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.AreEqual("1.1.0-alpha", root.GetProperty("version").GetString());
        Assert.AreEqual("seatbelt", root.GetProperty("containment").GetString());
        var containerId = root.GetProperty("containerId").GetString();
        Assert.IsNotNull(containerId);
        StringAssert.StartsWith(containerId, "codealta-");
        Assert.IsTrue(Guid.TryParseExact(containerId["codealta-".Length..], "N", out _));
        Assert.IsTrue(root.GetProperty("lifecycle").GetProperty("destroyOnExit").GetBoolean());
        Assert.IsFalse(root.GetProperty("lifecycle").GetProperty("preservePolicy").GetBoolean());
        var process = root.GetProperty("process");
        Assert.AreEqual(command, process.GetProperty("commandLine").GetString());
        Assert.AreEqual(0, process.GetProperty("timeout").GetInt32());
        Assert.IsFalse(process.TryGetProperty("inheritDefaultEnv", out _));
        CollectionAssert.AreEquivalent(macPolicy.Environment.Select(pair => $"{pair.Key}={pair.Value}").ToArray(),
            process.GetProperty("env").EnumerateArray().Select(static e => e.GetString()).ToArray());
        Assert.AreEqual(launch.Profile, root.GetProperty("process").GetProperty("cwd").GetString());
        Assert.AreEqual("http://127.0.0.1:43210", root.GetProperty("runtimeConfig").GetProperty("networkProxy").GetString());
        Assert.AreEqual("deny", root.GetProperty("network").GetProperty("egress").GetProperty("default").GetString());
        Assert.AreEqual("deny", root.GetProperty("network").GetProperty("ingress").GetProperty("default").GetString());
        Assert.AreEqual("deny", root.GetProperty("network").GetProperty("ingress").GetProperty("hostLoopback").GetString());
        Assert.IsFalse(root.GetProperty("ui").GetProperty("disable").GetBoolean());
        Assert.AreEqual("none", root.GetProperty("ui").GetProperty("clipboard").GetString());
        Assert.IsFalse(root.GetProperty("ui").GetProperty("injection").GetBoolean());

        var readOnly = root.GetProperty("filesystem").GetProperty("readonlyPaths").EnumerateArray().Select(static e => e.GetString()).ToArray();
        var readWrite = root.GetProperty("filesystem").GetProperty("readwritePaths").EnumerateArray().Select(static e => e.GetString()).ToArray();
        CollectionAssert.AreEquivalent(new[] { appBundle, runtime }, readOnly);
        CollectionAssert.AreEquivalent(new[] { launch.Profile, launch.Uploads, macTemp.DirectoryPath }, readWrite);
        var deniedPaths = root.GetProperty("filesystem").GetProperty("deniedPaths").EnumerateArray().Select(static e => e.GetString()).ToArray();
        CollectionAssert.Contains(deniedPaths, denied);

        var seatbelt = root.GetProperty("seatbelt");
        Assert.IsFalse(seatbelt.TryGetProperty("extraMachLookups", out _), "mxc rejects combining extraMachLookups with customMachLookups");
        Assert.IsFalse(seatbelt.TryGetProperty("guiAccess", out _), "guiAccess must stay off");
        Assert.IsFalse(seatbelt.TryGetProperty("keychainAccess", out _), "keychainAccess must stay off");
        Assert.IsFalse(seatbelt.TryGetProperty("profileOverride", out _));

        var customLookups = seatbelt.GetProperty("customMachLookups");
        Assert.AreEqual("deny", customLookups.GetProperty("default").GetString());
        var lookupAllow = customLookups.GetProperty("allow").EnumerateArray().Select(static e => e.GetString()).ToArray();
        CollectionAssert.AreEquivalent(
            new[]
            {
                "com.apple.system.opendirectoryd.libinfo",
                "com.apple.trustd",
                "com.apple.trustd.agent",
                ".MachPortRendezvousServer.*",
                "com.google.chrome.for.testing.MachPortRendezvousServer.*",
            },
            lookupAllow);
        CollectionAssert.DoesNotContain(lookupAllow, "com.apple.SecurityServer", "mxc rejects SecurityServer in customMachLookups without keychainAccess");

        var customRegisters = seatbelt.GetProperty("customMachRegisters");
        Assert.IsFalse(customRegisters.TryGetProperty("local", out _));
        var globalRegisters = customRegisters.GetProperty("global");
        Assert.AreEqual("deny", globalRegisters.GetProperty("default").GetString());
        var registerAllow = globalRegisters.GetProperty("allow").EnumerateArray().Select(static e => e.GetString()).ToArray();
        CollectionAssert.AreEquivalent(
            new[] { ".MachPortRendezvousServer.*", "com.google.chrome.for.testing.MachPortRendezvousServer.*" },
            registerAllow);

        // Other platforms parse the wire format but cannot validate macOS-specific rules.
        if (!OperatingSystem.IsMacOS())
        {
            var error = Assert.ThrowsExactly<MxcException>(() => Microsoft.Mxc.Sdk.V1.Dev.MxcContainer.SpawnJson(json));
            Assert.AreEqual(ErrorCode.UnsupportedContainment, error.Code, error.Message);
            return;
        }

        // Exercise the real Seatbelt validator and the JSON spawn path on supported Macs.
        var backend = new MxcSandboxBackend();
        if (!backend.GetAvailability().IsAvailable) return;
        await using var child = await backend.StartAsync(macPolicy, "/usr/bin/printenv BREAKPAD_DUMP_LOCATION",
            "http://127.0.0.1:43210", CancellationToken.None);
        using var output = new StreamReader(child.StandardOutput);
        var text = output.ReadToEndAsync();
        Assert.AreEqual(0, await child.WaitForExitAsync(CancellationToken.None).WithinAsync(TestTime.Minutes(1)));
        Assert.AreEqual(Path.Combine(launch.Profile, "Crashpad"), (await text).TrimEnd());
    }

    private static string Junction(string link, string target)
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle nullHandle = File.OpenNullHandle();
        Assert.AreEqual(0, Process.Run(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { StandardOutputHandle = nullHandle, CreateNoWindow = true, InheritedHandles = [] }).ExitCode);
        return link;
    }

    private static SandboxPolicy Policy(TempTree temp, string project, SandboxNetwork network)
        => SandboxPolicyBuilder.Build(
            SandboxProfiles.Resolve("t", [new SandboxProfile { Name = "t", Network = network }]),
            new SandboxSessionFolders { WorkingDirectory = project },
            new SandboxHost { DataRoot = temp.Folder("data"), HomeDirectory = temp.Folder("home"), Environment = new Dictionary<string, string>() },
            [], "s");
}