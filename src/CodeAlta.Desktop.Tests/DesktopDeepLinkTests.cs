using System.Text.Json;
using System.Xml.Linq;
using CodeAlta.Catalog;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Server;
using CodeAlta.LiveTool;
using NeoAstra;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopDeepLinkTests
{
    private const string WinRoot = @"C:\Code";

    [TestMethod]
    public void TryParse_AcceptsValidSessionNewUrls_WithFolderProjectRepoSpaceAndPrompt()
    {
        Assert.IsTrue(DesktopDeepLink.TryParse(
            "codealta://session/new?folder=C%3A%5CCode%5Cmy-repo&q=%2Freconcile-budget&space=work",
            isWindows: true, out var win, out var err, out var msg), msg);
        Assert.AreEqual(DesktopDeepLinkError.None, err);
        Assert.AreEqual(@"C:\Code\my-repo", win!.Folder);
        Assert.AreEqual("/reconcile-budget", win.Prompt);
        Assert.AreEqual("work", win.Space);
        Assert.IsFalse(win.PromptTruncated);

        Assert.IsTrue(DesktopDeepLink.TryParse(
            "CODEALTA://SESSION/NEW/?repo=Owner%2FMy-Repo.git&prompt=Review+the+PR%0Aline+2#ignored",
            isWindows: false, out var repoReq, out _, out msg), msg);
        Assert.AreEqual("Owner/My-Repo", repoReq!.Repo);
        Assert.AreEqual("Review the PR\nline 2", repoReq.Prompt);

        Assert.IsTrue(DesktopDeepLink.TryParse(
            "codealta://session/new?project=my-project&utm_source=docs",
            isWindows: false, out var projReq, out _, out msg), msg);
        Assert.AreEqual("my-project", projReq!.Project);
        Assert.IsNull(projReq.Prompt);

        // No target parameters: opens new global chat with prefilled prompt.
        Assert.IsTrue(DesktopDeepLink.TryParse(
            "codealta://session/new?q=Hello",
            isWindows: false, out var globalReq, out _, out msg), msg);
        Assert.IsNull(globalReq!.Folder);
        Assert.IsNull(globalReq.Project);
        Assert.IsNull(globalReq.Repo);
        Assert.AreEqual("Hello", globalReq.Prompt);
    }

    [TestMethod]
    public void TryParse_RejectsUnsupportedRoutesAmbiguousTargetsAndMalformedEncoding()
    {
        Assert.IsFalse(DesktopDeepLink.TryParse("https://example.com/session/new", true, out _, out var err, out _));
        Assert.AreEqual(DesktopDeepLinkError.UnsupportedScheme, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/delete?project=a", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.UnsupportedAction, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://user@session/new?project=a", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.UnsupportedAction, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session:8080/new?project=a", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.UnsupportedAction, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/../session/new", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.UnsupportedAction, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?folder=C%3A%5CCode%5Ca&project=a", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.AmbiguousTarget, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?project=a&repo=o/r", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.AmbiguousTarget, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?q=one&prompt=two", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.InvalidPrompt, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?q=%ZZ", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.InvalidUrl, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?q=" + new string('a', DesktopDeepLink.MaxUrlLength + 1), true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.TooLong, err);

        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?q=ok\nnewline", true, out _, out err, out _));
        Assert.AreEqual(DesktopDeepLinkError.InvalidUrl, err);
    }

    [TestMethod]
    public void TryValidateFolderPath_RejectsUncDeviceTraversalBidiControlAndRelativePaths()
    {
        string[] unsafeWindows =
        [
            @"\\server\share\repo",
            @"//server/share/repo",
            @"\\?\C:\Code\repo",
            @"\\.\C:\Code\repo",
            @"\??\C:\Code\repo",
            @"C:relative\repo",
            @"relative\repo",
            @"C:\Code\..\Windows",
            @"C:\Code\.\repo",
            @"C:\Code\repo:ads",
            @"C:\Code\repo ",
            @"C:\Code\repo.",
            "C:\\Code\\repo\u202Etxt",
            "C:\\Code\\repo\u200B",
            "C:\\Code\\repo\0null",
            "C:\\Code\\repo\U000E0041",
        ];

        foreach (var bad in unsafeWindows)
        {
            Assert.IsFalse(DesktopDeepLink.TryValidateFolderPath(bad, isWindows: true, out _, out _), $"Expected Windows path to be rejected: {bad}");
        }

        string[] unsafePosix =
        [
            "//server/share/repo",
            "relative/repo",
            "/home/user/../etc",
            "/home/user/./repo",
            "/home/user/repo ",
            "/home/user/repo /",
            @"/home/user\evil",
            "/home/user/repo\u2066",
            "/home/user/repo\uFEFF",
            "/home/user/repo\n",
        ];

        foreach (var bad in unsafePosix)
        {
            Assert.IsFalse(DesktopDeepLink.TryValidateFolderPath(bad, isWindows: false, out _, out _), $"Expected POSIX path to be rejected: {bad}");
        }

        Assert.IsTrue(DesktopDeepLink.TryValidateFolderPath(@"C:\Code\my-repo\", isWindows: true, out var winOk, out _));
        Assert.AreEqual(@"C:\Code\my-repo", winOk);

        Assert.IsTrue(DesktopDeepLink.TryValidateFolderPath("/home/user/my-repo/", isWindows: false, out var posixOk, out _));
        Assert.AreEqual("/home/user/my-repo", posixOk);
    }

    [TestMethod]
    public void SanitizePrompt_StripsControlBidiAndUnicodeTags_PreservesUtf8AndCapsWithoutSplittingSurrogates()
    {
        var input = "/reconcile-budget\r\n日本語とFrançais\t🚀\u200D🔥\0\x1B[31m\u202Eevil\u2066\u200B\uFEFF\U000E0041ok";
        var cleaned = DesktopDeepLink.SanitizePrompt(input, out var truncated, out var originalLength);
        Assert.IsFalse(truncated);
        Assert.AreEqual(0, originalLength);
        Assert.AreEqual("/reconcile-budget\n日本語とFrançais\t🚀\u200D🔥[31mevilok", cleaned);

        // Surrogate pair right at the 5,000-char boundary must not be split into a lone high surrogate.
        var longPrompt = new string('a', DesktopDeepLink.MaxPromptLength - 1) + "🚀tail";
        var capped = DesktopDeepLink.SanitizePrompt(longPrompt, out truncated, out originalLength);
        Assert.IsTrue(truncated);
        Assert.AreEqual(DesktopDeepLink.MaxPromptLength - 1, capped.Length);
        Assert.AreEqual(DesktopDeepLink.MaxPromptLength - 1 + 2 + 4, originalLength);
        Assert.IsFalse(char.IsHighSurrogate(capped[^1]));
    }

    [TestMethod]
    public void MatchesRepositoryKey_MatchesOwnerNameAndHostOwnerName()
    {
        Assert.IsTrue(DesktopDeepLink.MatchesRepositoryKey("xoofx/codealta", "github.com/xoofx/codealta"));
        Assert.IsTrue(DesktopDeepLink.MatchesRepositoryKey("github.com/xoofx/codealta", "github.com/xoofx/codealta"));
        Assert.IsFalse(DesktopDeepLink.MatchesRepositoryKey("gitlab.com/xoofx/codealta", "github.com/xoofx/codealta"));
        Assert.IsFalse(DesktopDeepLink.MatchesRepositoryKey("other/codealta", "github.com/xoofx/codealta"));
        Assert.IsTrue(DesktopDeepLink.MatchesRepositoryKey("proj/repo", "dev.azure.com/org/proj/repo"));
        Assert.IsTrue(DesktopDeepLink.MatchesRepositoryKey("OWNER/Repo", "github.com/owner/repo"));
        Assert.IsFalse(DesktopDeepLink.MatchesRepositoryKey("owner/repo", "internal/Owner/Repo"));
        Assert.IsFalse(DesktopDeepLink.MatchesRepositoryKey("owner/repo", "/local/owner/repo"));
    }

    [TestMethod]
    public void IpcEncoding_RoundTripsLongMultilinePromptAndSatisfiesNeoLaunchEventBounds()
    {
        var multiline = string.Join("\n", Enumerable.Range(0, 120).Select(i => $"Line {i}: 日本語 /review {new string('x', 30)}"));
        var payload = new DesktopDeepLinkLaunchPayload(
            DesktopDeepLinkLaunchPayload.KindCliPrompt,
            Folders: [OperatingSystem.IsWindows() ? @"C:\Code\my-repo" : "/code/my-repo"],
            Spaces: ["work"],
            Prompt: multiline);

        var args = DesktopDeepLinkIpc.FormatArguments(payload);
        // Must pass NeoLaunchEvent validation (no control chars, <= 4096 chars per arg, <= 256 args).
        var launch = new NeoLaunchEvent(NeoLaunchReason.SecondInstance, args);
        Assert.IsTrue(DesktopDeepLinkIpc.TryRead(launch.Arguments, out var decoded));
        Assert.IsNotNull(decoded);
        Assert.AreEqual(DesktopDeepLinkLaunchPayload.KindCliPrompt, decoded.Kind);
        Assert.AreEqual(multiline, decoded.Prompt);
        CollectionAssert.AreEqual(payload.Folders, decoded.Folders);

        // Deep link payload round-trip.
        var urlPayload = new DesktopDeepLinkLaunchPayload(DesktopDeepLinkLaunchPayload.KindDeepLink, Url: "codealta://session/new?project=codealta&q=hello");
        var urlArgs = DesktopDeepLinkIpc.FormatArguments(urlPayload);
        Assert.IsTrue(DesktopDeepLinkIpc.TryRead(urlArgs, out var decodedUrl));
        Assert.AreEqual(urlPayload.Url, decodedUrl!.Url);

        // Tampered or unrelated arguments are rejected.
        Assert.IsFalse(DesktopDeepLinkIpc.TryRead(["--project", @"C:\Code\a"], out _));
        Assert.IsFalse(DesktopDeepLinkIpc.TryRead([DesktopDeepLinkIpc.Marker, "!!!not-base64!!!"], out _));
    }

    [TestMethod]
    public void CommandLine_ParsesDeepLinkAndPrompt_AndTerminalStartPreservesThem()
    {
        var root = OperatingSystem.IsWindows() ? @"Q:\code" : "/code";
        var repo = Path.Combine(root, "repo");
        bool DirExists(string path) => path.StartsWith(root, StringComparison.Ordinal);

        Assert.IsTrue(DesktopCommandLine.TryParse(["codealta://session/new?project=demo&q=hi"], DirExists, _ => false, out var urlOpts, out var err), err);
        Assert.AreEqual("codealta://session/new?project=demo&q=hi", urlOpts!.DeepLinkUrl);
        Assert.AreEqual(0, urlOpts.Projects.Count);

        var handedUrl = DesktopTerminalStart.Arguments(urlOpts);
        CollectionAssert.AreEqual(new[] { DesktopCommandLine.OpenUrlOption, "codealta://session/new?project=demo&q=hi" }, handedUrl.ToArray());
        Assert.IsTrue(DesktopCommandLine.TryParse([.. handedUrl], DirExists, _ => false, out var reparsedUrl, out err), err);
        Assert.AreEqual(urlOpts.DeepLinkUrl, reparsedUrl!.DeepLinkUrl);

        // CLI --prompt supports leading dash text and combines with folder + --space.
        Assert.IsTrue(DesktopCommandLine.TryParse([repo, "--space", "work", "--prompt", "- fix the bug"], DirExists, _ => false, out var promptOpts, out err), err);
        Assert.AreEqual("- fix the bug", promptOpts!.Prompt);
        CollectionAssert.AreEqual(new[] { repo }, promptOpts.Projects.ToArray());
        CollectionAssert.AreEqual(new[] { "work" }, promptOpts.Spaces.ToArray());

        var handedPrompt = DesktopTerminalStart.Arguments(promptOpts);
        Assert.IsTrue(DesktopCommandLine.TryParse([.. handedPrompt], DirExists, _ => false, out var reparsedPrompt, out err), err);
        Assert.AreEqual("- fix the bug", reparsedPrompt!.Prompt);

        // A prompt longer than what a start passes on in one piece is refused with a reason.
        Assert.IsFalse(DesktopCommandLine.TryParse(["--prompt", new string('p', DesktopCommandLine.MaximumPromptLength + 1)], DirExists, _ => false, out _, out err));
        StringAssert.Contains(err, "--prompt takes at most");

        // Disallowed combinations.
        Assert.IsFalse(DesktopCommandLine.TryParse(["--open-url", "https://example.com"], DirExists, _ => false, out _, out _));
        Assert.IsFalse(DesktopCommandLine.TryParse(["codealta://session/new", repo], DirExists, _ => false, out _, out _));
        Assert.IsFalse(DesktopCommandLine.TryParse(["codealta://session/new", "--exit"], DirExists, _ => false, out _, out _));
        Assert.IsFalse(DesktopCommandLine.TryParse(["codealta://session/new", "--prompt", "hi"], DirExists, _ => false, out _, out _));
    }

    [TestMethod]
    public async Task Coordinator_EnforcesSettingPolicy_ConfirmsUnknownFolder_AndResolvesRepoByMru()
    {
        var opened = new List<DesktopShellNewSession>();
        var confirms = new List<DesktopShellDeepLinkConfirm>();
        var rejected = new List<DesktopShellDeepLinkRejected>();
        var warnings = new List<string>();
        var addedCommands = new List<string>();

        var enabled = true;
        var clock = new AutomationClock { Now = DateTimeOffset.UtcNow };
        string? policyServer = null;
        var repoA = WinRoot + @"\clone-old";
        var repoB = WinRoot + @"\clone-recent";
        var unknownFolder = WinRoot + @"\new-folder";
        var symlinkToUnc = WinRoot + @"\sneaky-link";
        var caseVariant = WinRoot + @"\CLONE-OLD";
        var reportedPath = unknownFolder;

        var alias = WinRoot + @"\alias";
        var target = WinRoot;
        var projects = new List<ProjectDescriptor>
        {
            new() { Id = "proj-old", Slug = "clone-old", Name = "clone-old", DisplayName = "Old Clone", ProjectPath = repoA, Spaces = [] },
            new() { Id = "proj-recent", Slug = "clone-recent", Name = "clone-recent", DisplayName = "Recent Clone", ProjectPath = repoB, Spaces = ["work"] },
        };
        var spaces = new List<SpaceDescriptor>
        {
            SpaceDescriptor.CreateDefault(),
            new() { Id = "work", Name = "Work" },
        };

        var coordinator = new DesktopDeepLinkCoordinator(opened.Add, confirms.Add, rejected.Add, warnings.Add);

        // Queue before Attach to test cold-start queuing.
        coordinator.RequestUrl($"codealta://session/new?repo=xoofx%2Fcodealta&q=%2Freview");
        Assert.AreEqual(0, opened.Count);

        coordinator.Attach(new DesktopDeepLinkHost
        {
            Time = clock,
            IsEnabled = () => enabled,
            PolicyBlockedBy = () => policyServer,
            IsWindows = true,
            IsLocalDrive = _ => true,
            StoredPath = path => path,
            LoadProjects = _ => Task.FromResult<IReadOnlyList<ProjectDescriptor>>(projects),
            LoadSpaces = _ => Task.FromResult<IReadOnlyList<SpaceDescriptor>>(spaces),
            ProjectLastUsedUtc = _ => Task.FromResult<IReadOnlyDictionary<string, DateTimeOffset>>(new Dictionary<string, DateTimeOffset>
            {
                ["proj-old"] = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                ["proj-recent"] = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            }),
            ReadRepositoryKey = (folder, _) => Task.FromResult<string?>(folder is var f && (f == repoA || f == repoB) ? "github.com/xoofx/codealta" : null),
            DirectoryExists = path => path == repoA || path == repoB || path == unknownFolder || path == symlinkToUnc || path == caseVariant,
            ResolveLinkTarget = path => path == symlinkToUnc ? @"\\evil-server\share" : path == alias ? target : null,
            InvokeAlta = args =>
            {
                addedCommands.Add(string.Join(' ', args));
                return Task.FromResult(new AltaCommandResult
                {
                    Duration = TimeSpan.Zero,
                    CorrelationId = "c",
                    ExitCode = 0,
                    Stdout = $$"""{"type":"alta.project.added","projectId":"proj-new","spaces":["work"],"projectPath":"{{JsonEncodedText.Encode(reportedPath)}}"}""",
                    Stderr = string.Empty,
                });
            },
        });
        await coordinator.Completion;

        // MRU clone wins for repo=xoofx/codealta.
        Assert.AreEqual(1, opened.Count);
        Assert.AreEqual("proj-recent", opened[0].ProjectId);
        Assert.AreEqual("/review", opened[0].Prompt);
        Assert.IsTrue(opened[0].ExternalLink);

        // Two existing directories on a case-sensitive volume can collide in the catalog.
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(caseVariant)}");
        await coordinator.Completion;
        Assert.AreEqual("project_not_found", rejected[^1].Reason);
        Assert.AreEqual(0, confirms.Count);
        Assert.AreEqual(1, opened.Count);

        // Unknown folder NEVER adds silently; asks confirmation first.
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(unknownFolder)}&space=work&q=Check+status");
        await coordinator.Completion;
        Assert.AreEqual(0, addedCommands.Count, "Unknown folder must not be added before user confirmation.");
        Assert.AreEqual(1, confirms.Count);
        Assert.AreEqual(unknownFolder, confirms[0].Folder);
        Assert.AreEqual("Work", confirms[0].SpaceName);
        Assert.AreEqual("Check status", confirms[0].Prompt);

        // User approves confirmation -> project added and new session opened with externalLink = true.
        var (status, _) = await coordinator.ResolveFolderConfirmationAsync(confirms[0].RequestId, approve: true, CancellationToken.None);
        Assert.AreEqual("ok", status);
        Assert.AreEqual(1, addedCommands.Count);
        Assert.AreEqual($"project add {unknownFolder} --space work", addedCommands[0]);
        Assert.AreEqual(2, opened.Count);
        Assert.AreEqual("proj-new", opened[1].ProjectId);
        Assert.AreEqual("work", opened[1].SpaceId);
        Assert.IsTrue(opened[1].ExternalLink);

        // Symlink pointing to UNC share is rejected before confirmation.
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(symlinkToUnc)}");
        await coordinator.Completion;
        Assert.AreEqual(1, confirms.Count);
        Assert.AreEqual("invalid_folder", rejected[^1].Reason);

        Assert.AreEqual("not_found", (await coordinator.ResolveFolderConfirmationAsync(confirms[0].RequestId, true, CancellationToken.None)).Status);
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(symlinkToUnc + @"\child")}");
        await coordinator.Completion;
        Assert.AreEqual(1, confirms.Count);
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(alias + @"\new-folder")}");
        await coordinator.Completion;
        Assert.AreEqual(unknownFolder, confirms[^1].Folder);
        target = repoA;
        Assert.AreEqual("invalid_folder", (await coordinator.ResolveFolderConfirmationAsync(confirms[^1].RequestId, true, CancellationToken.None)).Status);
        Assert.AreEqual(1, addedCommands.Count);
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(unknownFolder)}");
        await coordinator.Completion;
        policyServer = "fleet";
        Assert.AreEqual("blocked_by_policy", (await coordinator.ResolveFolderConfirmationAsync(confirms[^1].RequestId, true, CancellationToken.None)).Status);
        Assert.AreEqual(1, addedCommands.Count);
        policyServer = null;
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(unknownFolder)}");
        await coordinator.Completion;
        clock.Now += DesktopDeepLinkCoordinator.ConfirmationTtl;
        Assert.AreEqual("not_found", (await coordinator.ResolveFolderConfirmationAsync(confirms[^1].RequestId, true, CancellationToken.None)).Status);
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(unknownFolder)}");
        await coordinator.Completion;
        coordinator.InvalidateExternalRequests();
        Assert.AreEqual("not_found", (await coordinator.ResolveFolderConfirmationAsync(confirms[^1].RequestId, true, CancellationToken.None)).Status);
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(unknownFolder)}");
        await coordinator.Completion;
        reportedPath = repoA;
        Assert.AreEqual("invalid_folder", (await coordinator.ResolveFolderConfirmationAsync(confirms[^1].RequestId, true, CancellationToken.None)).Status);
        Assert.AreEqual(2, opened.Count);
        projects.Add(new() { Id = "archived", ProjectPath = unknownFolder, Archived = true });
        coordinator.RequestUrl($"codealta://session/new?folder={Uri.EscapeDataString(unknownFolder)}");
        await coordinator.Completion;
        Assert.AreEqual("project_not_found", rejected[^1].Reason);
        Assert.AreEqual(6, confirms.Count);

        // Disabled by setting -> rejected.
        enabled = false;
        coordinator.RequestUrl("codealta://session/new?project=proj-recent");
        await coordinator.Completion;
        Assert.AreEqual("disabled", rejected[^1].Reason);

        // Blocked by Fleet organization policy -> rejected even when user setting is enabled.
        enabled = true;
        policyServer = "https://fleet.example";
        coordinator.RequestUrl("codealta://session/new?project=proj-recent");
        await coordinator.Completion;
        Assert.AreEqual("policy", rejected[^1].Reason);

        // CLI --prompt is local (ExternalLink = false) and still works even if external deep links are blocked.
        coordinator.RequestCliPrompt([repoB], [], "Local CLI prompt");
        await coordinator.Completion;
        Assert.AreEqual(3, opened.Count);
        Assert.IsFalse(opened[2].ExternalLink);
        Assert.AreEqual("Local CLI prompt", opened[2].Prompt);
    }

    [TestMethod]
    public async Task ExistingProject_OnNetworkShareOpensByIdAndRepo_ButNeverByFolder()
    {
        const string share = @"\\nas\code\shared";
        var opened = new List<DesktopShellNewSession>();
        var rejected = new List<DesktopShellDeepLinkRejected>();
        var coordinator = new DesktopDeepLinkCoordinator(opened.Add, _ => throw new AssertFailedException(), rejected.Add, _ => { });
        coordinator.Attach(new DesktopDeepLinkHost
        {
            IsEnabled = () => true,
            PolicyBlockedBy = () => null,
            IsWindows = true,
            IsLocalDrive = _ => true,
            StoredPath = path => path,
            DirectoryExists = path => path == share,
            ResolveLinkTarget = _ => null,
            LoadProjects = _ => Task.FromResult<IReadOnlyList<ProjectDescriptor>>(
                [new() { Id = "shared", Slug = "shared", Name = "shared", DisplayName = "Shared", ProjectPath = share, Spaces = [] }]),
            LoadSpaces = _ => throw new AssertFailedException(),
            ProjectLastUsedUtc = _ => throw new AssertFailedException(),
            ReadRepositoryKey = (folder, _) => Task.FromResult<string?>(folder == share ? "github.com/acme/shared" : null),
            InvokeAlta = _ => throw new AssertFailedException(),
        });

        // The user keeps this project on a share: a link to the project, by name or by remote, opens it there.
        coordinator.RequestUrl("codealta://session/new?project=shared");
        coordinator.RequestUrl("codealta://session/new?repo=acme%2Fshared");
        // A folder a link names is never a network path, whatever the catalog holds.
        coordinator.RequestUrl("codealta://session/new?folder=" + Uri.EscapeDataString(share));
        await coordinator.Completion;
        Assert.AreEqual(2, opened.Count);
        Assert.IsTrue(opened.All(request => request.ProjectId == "shared" && request.ExternalLink));
        Assert.AreEqual("invalid_folder", rejected.Single().Reason);
    }

    [TestMethod]
    public async Task Folder_ResolvesParentsAndRejectsChangedPolicyDuringLookup()
    {
        var root = Directory.CreateTempSubdirectory("codealta-deep-link-");
        try
        {
            var parent = root.CreateSubdirectory("parent");
            var child = parent.CreateSubdirectory("child");
            var opened = new List<DesktopShellNewSession>();
            var confirmations = new List<DesktopShellDeepLinkConfirm>();
            var rejected = new List<DesktopShellDeepLinkRejected>();
            var coordinator = new DesktopDeepLinkCoordinator(opened.Add, confirmations.Add, rejected.Add, _ => { });
            var blocked = false;
            var projects = new TaskCompletionSource<IReadOnlyList<ProjectDescriptor>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new DesktopDeepLinkHost
            {
                IsEnabled = () => true,
                PolicyBlockedBy = () => blocked ? "Fleet" : null,
                LoadProjects = _ => { loading.TrySetResult(); return projects.Task; },
                LoadSpaces = _ => throw new AssertFailedException(),
                ProjectLastUsedUtc = _ => throw new AssertFailedException(),
                ReadRepositoryKey = (_, _) => throw new AssertFailedException(),
                InvokeAlta = _ => throw new AssertFailedException(),
            };
            coordinator.Attach(host);
            coordinator.RequestUrl("codealta://session/new?project=known");
            await loading.Task.WithinAsync(TestTime.Seconds(10));
            blocked = true;
            projects.SetResult([new() { Id = "known", ProjectPath = child.FullName }]);
            await coordinator.Completion;
            Assert.AreEqual("policy", rejected.Single().Reason);
            Assert.AreEqual(0, opened.Count);
            blocked = false;
            coordinator.RequestUrl("codealta://session/new?folder=" + Uri.EscapeDataString(child.FullName));
            await coordinator.Completion;
            Assert.AreEqual("known", opened.Single().ProjectId);

            // Where allowed, exercise the native resolver as well as the fake link targets above.
            if (!TestLinks.CanCreateSymbolicLinks) return;
            var alias = Path.Combine(root.FullName, "alias");
            Directory.CreateSymbolicLink(alias, parent.FullName);
            coordinator.RequestUrl("codealta://session/new?folder=" + Uri.EscapeDataString(Path.Combine(alias, "child")));
            await coordinator.Completion;
            Assert.AreEqual(2, opened.Count);
            Assert.AreEqual(0, confirmations.Count);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void ProtocolRegistration_UsesIsolatedFakeBackends_NeverTouchesRealRegistry()
    {
        var fakeRegistry = new FakeWindowsRegistry();
        Assert.IsTrue(DesktopProtocolRegistration.SyncWindows(true, @"C:\Tools\alta.exe", @"C:\Data\alta.ico", fakeRegistry));
        Assert.AreEqual("codealta", fakeRegistry.WrittenScheme);
        Assert.AreEqual("\"C:\\Tools\\alta.exe\" --open-url \"%1\"", fakeRegistry.WrittenCommand);
        Assert.AreEqual("\"C:\\Data\\alta.ico\",0", fakeRegistry.WrittenIcon);

        Assert.IsTrue(DesktopProtocolRegistration.SyncWindows(false, @"C:\Tools\alta.exe", null, fakeRegistry));
        Assert.AreEqual("codealta", fakeRegistry.DeletedScheme);

        // Executable path with quotes is refused.
        Assert.Throws<ArgumentException>(() => DesktopProtocolRegistration.WindowsOpenCommand("C:\\bad\"path\\alta.exe"));

        var fakeLinux = new FakeLinuxIntegration();
        Assert.IsTrue(DesktopProtocolRegistration.SyncLinux(true, "/home/me/.local/share/applications/codealta.desktop", "/home/me/.dotnet/tools/alta", null, null, fakeLinux));
        StringAssert.Contains(fakeLinux.WrittenContent, "Exec=\"/home/me/.dotnet/tools/alta\" --open-url %u\n");
        StringAssert.Contains(fakeLinux.WrittenContent, "MimeType=x-scheme-handler/codealta;\n");
        Assert.AreEqual(("codealta-url.desktop", "x-scheme-handler/codealta"), fakeLinux.XdgDefault);

        // The handler is claimed again only when its entry changes, not at every start.
        fakeLinux.XdgDefault = null;
        Assert.IsTrue(DesktopProtocolRegistration.SyncLinux(true, "/home/me/.local/share/applications/codealta.desktop", "/home/me/.dotnet/tools/alta", null, null, fakeLinux));
        Assert.IsNull(fakeLinux.XdgDefault, "An unchanged handler is not claimed again.");
        Assert.IsTrue(DesktopProtocolRegistration.SyncLinux(true, "/home/me/.local/share/applications/codealta.desktop", "/home/me/.dotnet/tools/alta", "/home/me/alta.png", null, fakeLinux));
        Assert.IsNotNull(fakeLinux.XdgDefault, "A changed handler is claimed.");
        StringAssert.Contains(fakeLinux.WrittenContent, "Icon=/home/me/alta.png\n");

        fakeLinux.XdgDefault = null;
        Assert.IsTrue(DesktopProtocolRegistration.SyncLinux(false, "/home/me/.local/share/applications/codealta.desktop", "/home/me/.dotnet/tools/alta", null, null, fakeLinux));
        Assert.IsNull(fakeLinux.WrittenContent);
        Assert.IsTrue(fakeLinux.Deleted);
        Assert.IsFalse(DesktopProtocolRegistration.SyncLinux(true, "/tmp/test.desktop", "/tmp/bad\nExec=other", null, null, fakeLinux));
        Assert.IsFalse(DesktopProtocolRegistration.SyncLinux(true, "/tmp/test.desktop", "/tmp/alta", "icon\nExec=other", null, fakeLinux));
        Assert.Throws<ArgumentException>(() => DesktopProtocolRegistration.WindowsOpenCommand(@"C:\%1\alta.exe"));
        Assert.Throws<ArgumentException>(() => DesktopProtocolRegistration.WindowsOpenCommand(@"C:\tools\"));
        Assert.IsNull(fakeLinux.XdgDefault);

        // macOS Info.plist declares CFBundleURLTypes for codealta and parses as valid XML.
        var plist = DesktopIntegration.MacInfoPlist(null);
        StringAssert.Contains(plist, "<key>CFBundleURLTypes</key>");
        StringAssert.Contains(plist, "<string>codealta</string>");
        _ = XDocument.Parse(plist);
    }

    [TestMethod]
    public void PreferencesAndFleetPolicy_PersistDeepLinksSettingAndEnforceOrganizationRule()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-deeplink-pref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert.IsTrue(DesktopPreferences.Load(root).DeepLinks, "Default is enabled.");
            Assert.IsTrue((DesktopPreferences.Default with { DeepLinks = false }).Save(root));
            Assert.IsFalse(DesktopPreferences.Load(root).DeepLinks);
            File.WriteAllText(Path.Combine(root, "preferences.json"), "{not json");
            Assert.IsFalse(DesktopPreferences.Load(root).DeepLinks);

            // FleetPolicyGuard blocks deep links when any verified policy sets DeepLinks = false.
            var blocked = FleetPolicyState.Empty with { Number = 1, LastHash = "h1", Rules = new FleetPolicyRules(DeepLinks: false) };
            var guard = new FleetPolicyGuard("dev-1", () => [new FleetPolicySource("https://fleet.example", blocked, null, static _ => false)]);
            Assert.AreEqual("https://fleet.example", guard.DeepLinksBlockedBy());

            var allowed = FleetPolicyState.Empty with { Number = 2, LastHash = "h2", Rules = FleetPolicyRules.None };
            var openGuard = new FleetPolicyGuard("dev-1", () => [new FleetPolicySource("https://fleet.example", allowed, null, static _ => true)]);
            Assert.IsNull(openGuard.DeepLinksBlockedBy());

            // Cold-start persisted policy.json reader: missing -> false, deepLinks:false -> true, corrupt -> fail-closed true.
            var policyFile = Path.Combine(root, "policy.json");
            Assert.IsFalse(FleetOrganizationPolicy.IsKeptDeepLinksBlocked(policyFile));
            File.WriteAllText(policyFile, "{\"root\":\"r1\",\"number\":1,\"tip\":\"h1\",\"list\":1,\"access\":0,\"rules\":{\"deepLinks\":false}}");
            Assert.IsTrue(FleetOrganizationPolicy.IsKeptDeepLinksBlocked(policyFile));
            var link = new FleetServerLink("test", "https://fleet.example", null, null, "dev", "controller", FleetServerLinkStates.Approved, default, default);
            Assert.AreEqual(link.Url, Fleet.DesktopFleetServers.DeepLinksBlockedBy([new(link, null)], _ => root));
            Assert.IsNull(Fleet.DesktopFleetServers.DeepLinksBlockedBy([new(link with { State = FleetServerLinkStates.Revoked }, null)], _ => root));
            File.WriteAllText(policyFile, "{\"root\":\"r1\",\"number\":1,\"tip\":\"h1\",\"list\":1,\"access\":0,\"rules\":{}}");
            Assert.IsFalse(FleetOrganizationPolicy.IsKeptDeepLinksBlocked(policyFile));
            File.WriteAllText(policyFile, "{\"root\":\"r1\",\"rules\":{}}");
            Assert.IsTrue(FleetOrganizationPolicy.IsKeptDeepLinksBlocked(policyFile));
            Assert.IsTrue(FleetOrganizationPolicy.IsKeptDeepLinksBlocked(root), "A directory in place of a policy must fail closed.");
            File.WriteAllText(policyFile, "{not valid json");
            Assert.IsTrue(FleetOrganizationPolicy.IsKeptDeepLinksBlocked(policyFile));

            // Describe reports the deepLinks policy rule change.
            var described = FleetPolicyDocuments.Describe(FleetPolicyState.Empty,
                new FleetPolicyDocument(1, "org", 1, null, 1, 0, new FleetPolicyRules(DeepLinks: false), null, "dev-1", DateTimeOffset.UtcNow),
                static _ => null);
            Assert.IsTrue(described.Any(line => line.Contains("codealta://", StringComparison.Ordinal)));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Launch_DoesNotReinterpretUntrustedArguments()
    {
        const string url = "codealta://session/new?q=hello";
        foreach (var extra in new[] { "--automated", "--dev", "--wait", "--profile", "--mcp-port", "--", @"\\host\share" })
        {
            string[] tail = extra is "--profile" or "--mcp-port" ? [extra, "1234"] : [extra];
            Assert.IsFalse(DesktopCommandLine.TryParse(["--open-url", url, .. tail], _ => throw new AssertFailedException(), _ => false, out _, out _), extra);
        }

        Assert.IsFalse(DesktopCommandLine.TryParse(["--open-url", url + "\""], _ => false, _ => false, out _, out _));
        Assert.IsFalse(DesktopCommandLine.TryParse([url, "--automated"], _ => false, _ => false, out _, out _));
        foreach (var text in new[] { "--automated", "--mcp-port", "--mcp-host", "--exit", "--open-url", "--", url, "quoted\"text\\\n" })
        {
            Assert.IsTrue(DesktopCommandLine.TryParse(["--prompt", text], _ => false, _ => false, out var options, out var error), error);
            Assert.AreEqual(text, options!.Prompt);
            Assert.IsFalse(DesktopApplication.ApplicationOptions(options).QueueInitialLaunchEvent);
            Assert.IsFalse(options.Automated);
            Assert.IsFalse(options.ExitRunning);
            Assert.IsTrue(DesktopCommandLine.TryParse([.. DesktopTerminalStart.Arguments(options)], _ => false, _ => false, out var again, out error), error);
            Assert.AreEqual(text, again!.Prompt);
        }

        Assert.IsTrue(DesktopCommandLine.TryParse(["--", "--mcp-host", "--prompt"], _ => true, _ => false, out var folders, out _));
        Assert.AreEqual(2, folders!.Projects.Count);
    }

    [TestMethod]
    public void Ipc_RejectsMixedOrIncompletePayloadsAndHandlesWorstCaseUrl()
    {
        const string prefix = "codealta://session/new?q=";
        var url = prefix + new string('日', DesktopDeepLink.MaxUrlLength - prefix.Length);
        var arguments = DesktopDeepLinkIpc.FormatArguments(new("deep-link", Url: url));
        var launch = new NeoLaunchEvent(NeoLaunchReason.SecondInstance, arguments);
        Assert.IsTrue(DesktopDeepLinkIpc.TryRead(launch.Arguments, out var result));
        Assert.AreEqual(url, result!.Url);
        foreach (var payload in new DesktopDeepLinkLaunchPayload[]
        {
            new("cli-prompt"), new("cli-prompt", Url: url, Prompt: "x"), new("cli-prompt", Spaces: ["work"], Prompt: "test"),
            new("deep-link", Url: prefix, Prompt: "test"), new("deep-link", Url: "file:///tmp"), new("unknown"),
        })
        {
            Assert.IsFalse(DesktopDeepLinkIpc.TryRead(DesktopDeepLinkIpc.FormatArguments(payload), out _));
        }
        Assert.IsFalse(DesktopDeepLinkIpc.TryRead([DesktopDeepLinkIpc.Marker, new string('A', DesktopDeepLinkIpc.ChunkSize + 1)], out _));
        Assert.IsFalse(DesktopDeepLinkIpc.TryRead([DesktopDeepLinkIpc.Marker, .. Enumerable.Repeat("x", DesktopDeepLinkIpc.MaxChunks + 1)], out _));
    }

    [TestMethod]
    public void Validation_RejectsHiddenIdentifiersAndDeviceNames()
    {
        foreach (var hidden in new[] { "\u0085", "\u2028", "\u2029", "\u034f", "\u2063", "\uFE00", "\U000E0100", "\U000E007F" })
        {
            foreach (var target in new[] { "project=test", "space=test", "repo=owner/test", "folder=/tmp/test" })
                Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?" + target + Uri.EscapeDataString(hidden), false, out _, out _, out _), target);
            Assert.AreEqual("ab", DesktopDeepLink.SanitizePrompt("a" + hidden + "b", out _, out _));
        }
        foreach (var bad in new[] { @"C:\foo\CON.txt", @"C:\AUX\repo", @"C:\foo\com¹", @"C:\PRN", @"C:\a?b", @"C:\LPT9.abc" })
            Assert.IsFalse(DesktopDeepLink.TryValidateFolderPath(bad, true, out _, out _), bad);
        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?folder=C:/foo ", true, out _, out _, out _));
        Assert.IsFalse(DesktopDeepLink.TryParse("codealta://session/new?q=%C0%AF", true, out _, out _, out _));
        Assert.AreEqual("ab", DesktopDeepLink.SanitizePrompt("a\u200Db", out _, out _));
    }

    private sealed class FakeWindowsRegistry : IWindowsProtocolRegistry
    {
        public string? WrittenScheme { get; private set; }
        public string? WrittenCommand { get; private set; }
        public string? WrittenIcon { get; private set; }
        public string? DeletedScheme { get; private set; }

        public void WriteScheme(string scheme, string displayName, string command, string? iconLocation)
        {
            WrittenScheme = scheme;
            WrittenCommand = command;
            WrittenIcon = iconLocation;
        }

        public void DeleteScheme(string scheme) => DeletedScheme = scheme;
    }

    private sealed class FakeLinuxIntegration : ILinuxProtocolIntegration
    {
        public bool Deleted { get; private set; }
        public string? WrittenPath { get; private set; }

        public void DeleteDesktopEntry(string path)
        {
            Assert.AreEqual(WrittenPath, path);
            Deleted = true;
            WrittenContent = null;
        }
        public string? WrittenContent { get; private set; }
        public (string DesktopFile, string MimeType)? XdgDefault { get; set; }

        public string? ReadDesktopEntry(string path) => path == WrittenPath ? WrittenContent : null;

        public void WriteDesktopEntry(string path, string content)
        {
            WrittenPath = path;
            WrittenContent = content;
        }

        public void SetDefaultHandler(string desktopFileName, string mimeType)
            => XdgDefault = (desktopFileName, mimeType);
    }
}
