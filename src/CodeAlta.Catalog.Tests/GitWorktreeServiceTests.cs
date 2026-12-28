using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using CodeAlta.Catalog.Worktrees;

namespace CodeAlta.Catalog.Tests;

/// <summary>
/// The worktrees of real repositories, made with the git on the path. Inconclusive on a machine without git.
/// </summary>
[TestClass]
public sealed partial class GitWorktreeServiceTests
{
    [GeneratedRegex("^[a-z]{3,11}$")]
    private static partial Regex Word();

    [TestMethod]
    public async Task AGitRefusedTheConfigurationAnotherGitReplaces_IsRunAgain()
    {
        // What git for Windows answers when it starts while another git renames its new configuration over the file.
        var refused = new GitRun(128, "", "warning: unable to access '.git/config': Permission denied\nfatal: unknown error occurred while reading the configuration files\n");
        var done = new GitRun(0, "main\n", "");

        var runs = 0;
        Assert.AreSame(done, await GitWorktreeService.AgainWhileConfigurationIsReplacedAsync(() => Task.FromResult(++runs < 3 ? refused : done), CancellationToken.None));
        Assert.AreEqual(3, runs);

        // A configuration that stays unreadable is the answer, after a bounded number of runs.
        runs = 0;
        Assert.AreSame(refused, await GitWorktreeService.AgainWhileConfigurationIsReplacedAsync(() => { runs++; return Task.FromResult(refused); }, CancellationToken.None));
        Assert.AreEqual(5, runs);

        // Any other failure is the answer at once: git may have done part of the work.
        var failed = new GitRun(128, "", "fatal: not a git repository (or any of the parent directories): .git\n");
        runs = 0;
        Assert.AreSame(failed, await GitWorktreeService.AgainWhileConfigurationIsReplacedAsync(() => { runs++; return Task.FromResult(failed); }, CancellationToken.None));
        Assert.AreEqual(1, runs);
    }

    [TestMethod]
    public async Task ListAsync_RefusedWorktreeMetadataAnotherGitWrites_IsRunAgain()
    {
        // On Windows, listing worktrees while another git adds or removes one can fail on a locked metadata file.
        var refused = new GitRun(128, "", "fatal: failed to read .git/worktrees/wt1/commondir: Permission denied\n");
        var folder = Path.GetTempPath();
        var listed = new GitRun(0, $"worktree {folder}\nHEAD 0123456789abcdef0123456789abcdef01234567\nbranch refs/heads/main\n\n", "");

        var runs = 0;
        var options = new CatalogOptions { GlobalRoot = folder };
        var service = new GitWorktreeService(options, new CodeAltaConfigStore(options),
            (_, _, _, _) => Task.FromResult(++runs < 3 ? refused : listed));
        var result = await service.ListAsync(folder, CancellationToken.None);
        Assert.IsNotNull(result);
        Assert.HasCount(1, result);
        Assert.AreEqual(3, runs);

        // A non-repository failure is returned at once without retrying.
        runs = 0;
        var notRepo = new GitRun(128, "", "fatal: not a git repository (or any of the parent directories): .git\n");
        var missing = new GitWorktreeService(options, new CodeAltaConfigStore(options),
            (_, _, _, _) => { runs++; return Task.FromResult(notRepo); });
        Assert.IsNull(await missing.ListAsync(folder, CancellationToken.None));
        Assert.AreEqual(1, runs);
    }

    [TestMethod]
    public void Names_AreLowerCaseWordsThatAppearOnce()
    {
        var adjectives = WorktreeNames.Adjectives.ToArray();
        var nouns = WorktreeNames.Nouns.ToArray();

        foreach (var word in adjectives.Concat(nouns)) Assert.IsTrue(Word().IsMatch(word), word);
        Assert.AreEqual(adjectives.Length, adjectives.Distinct(StringComparer.Ordinal).Count(), "An adjective appears twice.");
        Assert.AreEqual(nouns.Length, nouns.Distinct(StringComparer.Ordinal).Count(), "A noun appears twice.");
        Assert.AreEqual(0, adjectives.Intersect(nouns).Count(), "A word is in both lists.");
        Assert.AreEqual(adjectives.Length * nouns.Length, WorktreeNames.Count);
        Assert.IsTrue(WorktreeNames.Count > 100_000, "There are too few names.");
    }

    [TestMethod]
    public void Pick_IsAnAdjectiveANounAndAFewRandomCharacters()
    {
        var random = new Random(7);
        var suffixes = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < 200; index++)
        {
            var parts = WorktreeNames.Pick(random).Split('-');
            Assert.AreEqual(3, parts.Length);
            Assert.IsTrue(WorktreeNames.Adjectives.Contains(parts[0]));
            Assert.IsTrue(WorktreeNames.Nouns.Contains(parts[1]));
            // Digits and consonants: the end of a name is never a word, and is safe in a folder and a branch.
            Assert.IsTrue(Suffix().IsMatch(parts[2]), parts[2]);
            suffixes.Add(parts[2]);
        }

        Assert.IsTrue(suffixes.Count > 190, "The characters at the end of a name repeat too often.");
    }

    [GeneratedRegex("^[2-9bcdfghjkmnpqrstvwxz]{4}$")]
    private static partial Regex Suffix();

    [TestMethod]
    public void PickFree_TakesAnotherNameAndThenANumber()
    {
        var first = WorktreeNames.Pick(new Random(11));
        var another = WorktreeNames.PickFree(new Random(11), name => name == first);
        Assert.AreNotEqual(first, another);
        Assert.AreEqual(3, another.Split('-').Length);

        // When every name is taken the last one gets a number.
        var numbered = WorktreeNames.PickFree(new Random(11), static name => name.Split('-').Length == 3);
        Assert.AreEqual(4, numbered.Split('-').Length);
        StringAssert.EndsWith(numbered, "-2");
        Assert.ThrowsExactly<InvalidOperationException>(() => WorktreeNames.PickFree(new Random(11), static _ => true));
    }

    [TestMethod]
    public void Settings_ReadTheKnownLocations()
    {
        var home = OperatingSystem.IsWindows() ? @"C:\Users\someone" : "/home/someone";
        var absolute = OperatingSystem.IsWindows() ? @"D:\trees" : "/srv/trees";

        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Global, null), WorktreeSettings.Read(null));
        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Global, null), WorktreeSettings.Read(new() { Location = "elsewhere" }));
        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Project, null), WorktreeSettings.Read(new() { Location = " Project ", Folder = absolute }));
        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Custom, absolute), WorktreeSettings.Read(new() { Location = "custom", Folder = absolute }));
        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Custom, Path.Combine(home, "trees")), WorktreeSettings.Read(new() { Location = "custom", Folder = "~/trees" }, home));
        // A custom location needs an absolute folder.
        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Global, null), WorktreeSettings.Read(new() { Location = "custom" }));
        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Global, null), WorktreeSettings.Read(new() { Location = "custom", Folder = "trees" }));
        Assert.AreEqual("custom", WorktreeSettings.NameOf(WorktreeLocation.Custom));
        Assert.AreEqual("global", WorktreeSettings.NameOf(WorktreeLocation.Global));
    }

    [TestMethod]
    public void Configuration_KeepsTheLocationAndTheRestOfTheFile()
    {
        using var repository = Repository.Create(commit: false);
        var path = repository.Options.ConfigPath;
        File.WriteAllText(path, "[chat]\ndefault_provider = \"codex\"\n\n[automations.one]\nname = \"Kept\"\n");
        var folder = OperatingSystem.IsWindows() ? @"D:\trees" : "/srv/trees";

        repository.Config.SaveGlobalWorktreeSettings("custom", folder);

        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Custom, folder), repository.Service.ReadSettings());
        var text = File.ReadAllText(path);
        StringAssert.Contains(text, "[worktrees]");
        StringAssert.Contains(text, "default_provider = \"codex\"");
        StringAssert.Contains(text, "name = \"Kept\"");

        // The default location is not written; the folder stays for the next time.
        repository.Config.SaveGlobalWorktreeSettings("global", folder);
        Assert.AreEqual(new WorktreeSettings(WorktreeLocation.Global, null), repository.Service.ReadSettings());
        Assert.IsFalse(File.ReadAllText(path).Contains("location", StringComparison.Ordinal));
        Assert.AreEqual(folder, repository.Config.LoadGlobal().Worktrees?.Folder);

        repository.Config.SaveGlobalWorktreeSettings(null, null);
        Assert.IsFalse(File.ReadAllText(path).Contains("[worktrees]", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Create_ForASessionWithoutTheShell_RunsNoHookOfTheRepository()
    {
        using var repository = Repository.Create();
        // A folder of hooks in the files of the repository, as husky has: what a session wrote there would run.
        repository.Write("hooks/post-checkout", "#!/bin/sh\necho ran > hook-ran\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(repository.At("hooks/post-checkout"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        repository.Commit("hooks");
        repository.Git("config", "core.hooksPath", "hooks");

        var without = await repository.Service.CreateAsync(repository.Project, null, null, withoutHooks: true);
        Assert.AreEqual(GitWorktreeService.Ok, without.Status, without.Message);
        Assert.IsFalse(File.Exists(Path.Combine(without.Root!, "hook-ran")));

        var with = await repository.Service.CreateAsync(repository.Project, null, null, withoutHooks: false);
        Assert.AreEqual(GitWorktreeService.Ok, with.Status, with.Message);
        Assert.IsTrue(File.Exists(Path.Combine(with.Root!, "hook-ran")), "The hooks run for the other sessions, as before.");
    }

    [TestMethod]
    public async Task Create_AddsACheckoutOnABranchOfItsOwn()
    {
        using var repository = Repository.Create();
        repository.Write("notes.txt", "not committed");

        var created = await repository.Service.CreateAsync(repository.Project);

        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.AreEqual(GitWorktreeService.BranchPrefix + created.Name, created.Branch);
        Assert.AreEqual(Path.Combine(repository.Options.WorktreesRoot, "repository", created.Name!), created.Root);
        Assert.AreEqual(created.Root, created.Folder);
        Assert.AreEqual("one", File.ReadAllText(Path.Combine(created.Root!, "readme.md")));
        // A worktree starts from a commit: what is not committed stays in the folder of the project.
        Assert.IsFalse(File.Exists(Path.Combine(created.Root!, "notes.txt")));

        var worktrees = await repository.Service.ListAsync(repository.Root);
        Assert.IsNotNull(worktrees);
        Assert.AreEqual(2, worktrees.Count);
        Assert.IsTrue(worktrees[0].Main);
        Assert.AreEqual("main", worktrees[0].Branch);
        Assert.AreEqual(new GitWorktree(created.Root!, created.Name!, created.Branch, worktrees[1].Head, false, false, false), worktrees[1]);
        Assert.IsTrue(GitWorktreeService.SameRepository(repository.Root, created.Root));
        Assert.AreEqual(created.Root, GitWorktreeService.FindCheckoutRoot(Path.Combine(created.Root!, "missing", "below")));
        Assert.AreEqual(worktrees[1], GitWorktreeService.Find(worktrees, Path.Combine(created.Root!, "src")));
    }

    [TestMethod]
    public async Task Create_SaysItsStepsAndTheProgressOfTheCheckout()
    {
        using var repository = Repository.Create();
        for (var index = 0; index < 50; index++) repository.Write($"files/{index}.txt", index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        repository.Commit("files");
        var steps = new List<GitWorktreeProgress>();
        // The git of the path, which streams what it writes.
        var service = new GitWorktreeService(repository.Options, repository.Config);

        var created = await service.CreateAsync(repository.Project, null, step => { lock (steps) steps.Add(step); });

        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.AreEqual(new GitWorktreeProgress(GitWorktreeProgress.Add, created.Branch!), steps[0]);
        Assert.AreEqual(new GitWorktreeProgress(GitWorktreeProgress.Checkout, created.Branch!), steps[1]);
        Assert.IsTrue(steps.Skip(2).All(step => step.Step == GitWorktreeProgress.Checkout && step.Detail is { Length: > 0 }), "what git says of its checkout");
        // The files are all there, and the checkout is clean.
        Assert.AreEqual("49", File.ReadAllText(Path.Combine(created.Root!, "files", "49.txt")));
        Assert.AreEqual("", repository.GitIn(created.Root!, "status", "--porcelain").Trim());
        Assert.AreEqual(created.Branch, repository.GitIn(created.Root!, "rev-parse", "--abbrev-ref", "HEAD").Trim());
    }

    [TestMethod]
    public async Task Create_ForAProjectBelowTheRoot_ReturnsTheSameFolderOfTheNewCheckout()
    {
        using var repository = Repository.Create();
        repository.Write("src/app/main.txt", "app");
        repository.Commit("app");
        var project = new ProjectDescriptor { Id = "app", Slug = "app", Name = "App", DisplayName = "App", ProjectPath = Path.Combine(repository.Root, "src", "app") };

        var created = await repository.Service.CreateAsync(project);

        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.AreEqual(Path.Combine(repository.Options.WorktreesRoot, "app", created.Name!), created.Root);
        Assert.AreEqual(Path.Combine(created.Root!, "src", "app"), created.Folder);
        Assert.IsTrue(File.Exists(Path.Combine(created.Folder!, "main.txt")));
    }

    [TestMethod]
    public async Task Create_InsideTheRepository_IsIgnoredByGit()
    {
        using var repository = Repository.Create();
        repository.Config.SaveGlobalWorktreeSettings("project", null);

        var created = await repository.Service.CreateAsync(repository.Project);

        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.AreEqual(Path.Combine(repository.Root, ".alta", "worktrees", created.Name!), created.Root);
        Assert.AreEqual("", repository.Git("status", "--porcelain").Trim(), "The worktree shows up as a change of the repository.");

        // The folder that held the worktrees goes with the last one.
        Assert.AreEqual(GitWorktreeService.Ok, (await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false)).Status);
        Assert.IsFalse(Directory.Exists(Path.Combine(repository.Root, ".alta", "worktrees")));
    }

    [TestMethod]
    public async Task Create_UnderACustomFolder_AndFromAnotherBranch()
    {
        using var repository = Repository.Create();
        repository.Git("switch", "-q", "-c", "feature");
        repository.Write("feature.txt", "feature");
        repository.Commit("feature");
        repository.Git("switch", "-q", "main");
        var custom = Path.Combine(repository.Home, "trees");
        repository.Config.SaveGlobalWorktreeSettings("custom", custom);

        var created = await repository.Service.CreateAsync(repository.Project, "feature");

        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.AreEqual(Path.Combine(custom, "repository", created.Name!), created.Root);
        Assert.IsTrue(File.Exists(Path.Combine(created.Root!, "feature.txt")));
        // A folder the user chose stays when its last worktree goes; the folder of the project in it does not.
        Assert.AreEqual(GitWorktreeService.Ok, (await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false)).Status);
        Assert.IsTrue(Directory.Exists(custom));
        Assert.IsFalse(Directory.Exists(Path.Combine(custom, "repository")));
        Assert.AreEqual("invalid", (await repository.Service.CreateAsync(repository.Project, "no-such-branch")).Status);
        Assert.AreEqual("invalid", (await repository.Service.CreateAsync(repository.Project, "--force")).Status);
    }

    [TestMethod]
    public async Task Create_NeedsARepositoryWithACommit()
    {
        using var empty = Repository.Create(commit: false);
        Assert.AreEqual("no_commit", (await empty.Service.CreateAsync(empty.Project)).Status);

        var outside = new ProjectDescriptor { Id = "x", Slug = "x", Name = "x", DisplayName = "x", ProjectPath = Directory.CreateDirectory(Path.Combine(empty.Home, "plain")).FullName };
        Assert.AreEqual("not_repository", (await empty.Service.CreateAsync(outside)).Status);
        Assert.IsNull(await empty.Service.ListAsync(outside.ProjectPath));
        Assert.IsNull(GitWorktreeService.FindCommonDirectory(outside.ProjectPath));
    }

    [TestMethod]
    public async Task Create_NeverGivesTwoWorktreesTheSameName()
    {
        using var repository = Repository.Create(random: new Random(3));
        var first = await repository.Service.CreateAsync(repository.Project);
        // The same choices again: the folder and the branch of the first one are taken.
        using var again = repository.WithRandom(new Random(3));
        var second = await again.Service.CreateAsync(repository.Project);

        Assert.AreEqual(GitWorktreeService.Ok, second.Status, second.Message);
        Assert.AreNotEqual(first.Name, second.Name);
    }

    [TestMethod]
    public async Task Create_ChecksTheFilesOutBesideAnotherCreation()
    {
        using var repository = Repository.Create();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 1;
        // The checkout of the first creation waits until the second one is done.
        var service = repository.Before(arguments =>
        {
            if (arguments[0] != "checkout" || Interlocked.Exchange(ref first, 0) == 0) return Task.CompletedTask;
            reached.SetResult();
            return held.Task;
        });

        var slow = service.CreateAsync(repository.Project);
        await reached.Task.WithinAsync(TestTime.Seconds(60));
        var quick = await service.CreateAsync(repository.Project).WithinAsync(TestTime.Seconds(60));

        Assert.AreEqual(GitWorktreeService.Ok, quick.Status, quick.Message);
        Assert.IsFalse(slow.IsCompleted);
        held.SetResult();
        var late = await slow.WithinAsync(TestTime.Seconds(60));
        Assert.AreEqual(GitWorktreeService.Ok, late.Status, late.Message);
        Assert.AreNotEqual(quick.Name, late.Name);
        Assert.AreEqual("one", File.ReadAllText(Path.Combine(late.Root!, "readme.md")));
        Assert.AreEqual(3, (await repository.Service.ListAsync(repository.Root))!.Count);
    }

    [TestMethod]
    public async Task Create_StoppedOnceTheWorktreeIsAdded_TakesItAwayWithItsBranch()
    {
        using var repository = Repository.Create();
        using var stop = new CancellationTokenSource();
        // The window closes while git is about to check the files out.
        var service = repository.Before(arguments =>
        {
            if (arguments[0] != "checkout") return Task.CompletedTask;
            stop.Cancel();
            return Task.FromCanceled(stop.Token);
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.CreateAsync(repository.Project, null, null, stop.Token));

        Assert.AreEqual(1, (await repository.Service.ListAsync(repository.Root))!.Count, "no worktree is left");
        Assert.AreEqual("", repository.Git("branch", "--list", GitWorktreeService.BranchPrefix + "*").Trim(), "no branch is left");
    }

    [TestMethod]
    public async Task Create_ChecksTheSubmodulesOut_AndAWorktreeWithThemIsRemovedWhenClean()
    {
        using var repository = Repository.Create();
        repository.AddSubmodule("library", "lib");
        var steps = new List<GitWorktreeProgress>();

        var created = await repository.Service.CreateAsync(repository.Project, null, step => { lock (steps) steps.Add(step); });

        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.IsNull(created.Warning);
        Assert.AreEqual("library", File.ReadAllText(Path.Combine(created.Root!, "lib", "library.txt")));
        CollectionAssert.AreEqual(new[] { GitWorktreeProgress.Add, GitWorktreeProgress.Checkout, GitWorktreeProgress.Submodules },
            steps.Select(static step => step.Step).ToArray());
        Assert.AreEqual("", repository.GitIn(created.Root!, "status", "--porcelain", "--ignore-submodules=none").Trim());

        // Git refuses a worktree with submodules without force: a clean one goes all the same.
        var removed = await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false);
        Assert.AreEqual(GitWorktreeService.Ok, removed.Status, removed.Message);
        Assert.IsFalse(Directory.Exists(created.Root));
        Assert.AreEqual(1, (await repository.Service.ListAsync(repository.Root))!.Count);
    }

    [TestMethod]
    public async Task Remove_LeavesAWorktreeWithChangesInASubmodule()
    {
        using var repository = Repository.Create();
        repository.AddSubmodule("library", "lib");
        var edited = await repository.Service.CreateAsync(repository.Project);
        var untracked = await repository.Service.CreateAsync(repository.Project);
        File.WriteAllText(Path.Combine(edited.Root!, "lib", "library.txt"), "changed");
        File.WriteAllText(Path.Combine(untracked.Root!, "lib", "draft.txt"), "not committed");

        foreach (var created in new[] { edited, untracked })
        {
            Assert.AreEqual("dirty", (await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false)).Status);
            Assert.IsTrue(Directory.Exists(Path.Combine(created.Root!, "lib")));
        }

        Assert.AreEqual(GitWorktreeService.Ok, (await repository.Service.RemoveAsync(repository.Root, edited.Root!, force: true)).Status);
        Assert.IsFalse(Directory.Exists(edited.Root));
    }

    [TestMethod]
    public async Task Create_WithoutGitmodules_RunsNoSubmoduleCommand()
    {
        using var repository = Repository.Create();
        var commands = new List<string>();

        var created = await repository.Watched(commands).CreateAsync(repository.Project);

        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.IsNull(created.Warning);
        Assert.IsFalse(commands.Any(static command => command.StartsWith("submodule", StringComparison.Ordinal)), string.Join(" | ", commands));
    }

    [TestMethod]
    public async Task Create_KeepsTheWorktree_WhenASubmoduleCannotBeCheckedOut()
    {
        using var repository = Repository.Create();
        repository.AddBrokenSubmodule("lib", Path.Combine(repository.Home, "no-such-repository"));
        var steps = new List<GitWorktreeProgress>();

        var created = await repository.Service.CreateAsync(repository.Project, null, step => { lock (steps) steps.Add(step); });

        // The worktree is there with its files, without the submodule, and git's answer is the warning.
        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.IsFalse(string.IsNullOrWhiteSpace(created.Warning));
        StringAssert.Contains(created.Warning, "lib");
        Assert.AreEqual("one", File.ReadAllText(Path.Combine(created.Root!, "readme.md")));
        Assert.AreEqual(GitWorktreeProgress.Submodules, steps[^1].Step);
        Assert.AreEqual(2, (await repository.Service.ListAsync(repository.Root))!.Count);
        StringAssert.Contains(repository.Git("branch", "--list", created.Branch!), created.Name!);
        Assert.AreEqual(GitWorktreeService.Ok, (await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false)).Status);
    }

    [TestMethod]
    public async Task Remove_LeavesAWorktreeWithChanges_UnlessItIsForced()
    {
        using var repository = Repository.Create();
        var created = await repository.Service.CreateAsync(repository.Project);
        File.WriteAllText(Path.Combine(created.Root!, "draft.txt"), "not committed");

        var refused = await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false);
        Assert.AreEqual("dirty", refused.Status);
        Assert.IsTrue(Directory.Exists(created.Root));

        var removed = await repository.Service.RemoveAsync(repository.Root, created.Root!, force: true);
        Assert.AreEqual(GitWorktreeService.Ok, removed.Status, removed.Message);
        Assert.IsNull(removed.BranchKept);
        Assert.IsFalse(Directory.Exists(created.Root));
        Assert.AreEqual(1, (await repository.Service.ListAsync(repository.Root))!.Count);
        Assert.AreEqual("", repository.Git("branch", "--list", created.Branch!).Trim(), "The branch of the worktree is still there.");
        // The folders that only held it are gone with it.
        Assert.IsFalse(Directory.Exists(repository.Options.WorktreesRoot));
    }

    [TestMethod]
    public async Task Remove_KeepsABranchThatHoldsCommitsOfItsOwn()
    {
        using var repository = Repository.Create();
        var created = await repository.Service.CreateAsync(repository.Project);
        File.WriteAllText(Path.Combine(created.Root!, "work.txt"), "work");
        repository.GitIn(created.Root!, "add", "-A");
        repository.GitIn(created.Root!, "commit", "-q", "-m", "work");

        var removed = await repository.Service.RemoveAsync(repository.Root, Path.Combine(created.Root!, "below"), force: false);

        Assert.AreEqual(GitWorktreeService.Ok, removed.Status, removed.Message);
        Assert.AreEqual(created.Branch, removed.BranchKept);
        StringAssert.Contains(repository.Git("branch", "--list", created.Branch!), created.Name!);
    }

    [TestMethod]
    public async Task Create_OnABranchTheUserNamed_NamesTheFolderAfterIt_AndTheBranchGoesWithTheWorktree()
    {
        using var repository = Repository.Create();

        var created = await repository.Service.CreateAsync(repository.Project, null, "feature/12345-export-csv", progress: null, withoutHooks: false);

        Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
        Assert.AreEqual("feature/12345-export-csv", created.Branch);
        Assert.AreEqual("12345-export-csv", created.Name);
        Assert.AreEqual(Path.Combine(repository.Options.WorktreesRoot, "repository", "12345-export-csv"), created.Root);
        Assert.AreEqual("feature/12345-export-csv", repository.GitIn(created.Root!, "branch", "--show-current").Trim());
        Assert.AreEqual("true", repository.Git("config", "--get", "branch.feature/12345-export-csv." + GitWorktreeService.CreatedBranchKey).Trim());

        // Another type of the same work item gets a folder of its own.
        var other = await repository.Service.CreateAsync(repository.Project, null, "hotfix/12345-export-csv", progress: null, withoutHooks: false);
        Assert.AreEqual(GitWorktreeService.Ok, other.Status, other.Message);
        Assert.AreEqual("12345-export-csv-2", other.Name);

        var removed = await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false);

        Assert.AreEqual((GitWorktreeService.Ok, null, "feature/12345-export-csv"), (removed.Status, removed.BranchKept, removed.BranchDeleted));
        Assert.AreEqual(string.Empty, repository.Git("branch", "--list", "feature/12345-export-csv").Trim());
        // Git deletes the mark with the branch: a branch of that name made later by someone else is not taken for one of CodeAlta.
        Assert.IsFalse(repository.Git("config", "--list", "--local").Contains("branch.feature/12345-export-csv.", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Remove_DeletesABranchUnderAlta_OnlyWhenItWasCreatedHere()
    {
        using var repository = Repository.Create();
        repository.Git("branch", "alta/mine");
        var folder = Path.Combine(Path.GetDirectoryName(repository.Root)!, "mine");
        repository.Git("worktree", "add", "-q", folder, "alta/mine");
        var created = await repository.Service.CreateAsync(repository.Project);
        StringAssert.StartsWith(created.Branch, "alta/");

        var mine = await repository.Service.RemoveAsync(repository.Root, folder, force: false);
        var own = await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false);

        Assert.AreEqual((GitWorktreeService.Ok, (string?)null), (mine.Status, mine.BranchDeleted));
        Assert.AreEqual((GitWorktreeService.Ok, created.Branch), (own.Status, own.BranchDeleted));
        Assert.AreEqual("alta/mine", repository.Git("branch", "--list", "alta/*", "--format=%(refname:short)").Trim());
    }

    [TestMethod]
    public async Task Mutations_OfARepositoryTakeTurns_ThroughAnyOfItsFolders()
    {
        using var repository = Repository.Create();
        var created = await repository.Service.CreateAsync(repository.Project);
        var below = Directory.CreateDirectory(Path.Combine(repository.Root, "src", "deep")).FullName;
        List<string> folders = [repository.Root, created.Root!, below];
        if (TestLinks.CanCreateSymbolicLinks)
        {
            var link = repository.Root + "-link";
            Directory.CreateSymbolicLink(link, repository.Root);
            folders.Add(link);
        }

        // Another case names the same folder where the volume does not tell case apart.
        if (Directory.Exists(repository.Root.ToUpperInvariant())) folders.Add(repository.Root.ToUpperInvariant());
        Assert.HasCount(1, folders.Select(RepositoryMutations.KeyOf).Distinct(StringComparer.Ordinal).ToArray());

        var turn = RepositoryMutations.TryEnter(repository.Root);
        Assert.IsNotNull(turn);
        foreach (var folder in folders) Assert.IsNull(RepositoryMutations.TryEnter(folder), folder);
        using var other = RepositoryMutations.TryEnter(Path.GetTempPath());
        Assert.IsNotNull(other, "Another repository has its own turn.");
        using var stop = new CancellationTokenSource();
        var stopped = RepositoryMutations.EnterAsync(created.Root!, stop.Token);
        var waiting = RepositoryMutations.EnterAsync(below, CancellationToken.None);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await stopped);
        Assert.IsFalse(waiting.IsCompleted);
        turn.Dispose();
        turn.Dispose();
        using (await waiting.WithinAsync(TestTime.Seconds(30))) Assert.IsNull(RepositoryMutations.TryEnter(repository.Root), "A turn is given back once.");
        using var last = RepositoryMutations.TryEnter(repository.Root);
        Assert.IsNotNull(last);
    }

    [TestMethod]
    public async Task Create_OnABranchTheUserNamed_KeepsItWithCommitsOfItsOwn()
    {
        using var repository = Repository.Create();
        var created = await repository.Service.CreateAsync(repository.Project, null, "fix/7-crash", progress: null, withoutHooks: false);
        File.WriteAllText(Path.Combine(created.Root!, "work.txt"), "work");
        repository.GitIn(created.Root!, "add", "-A");
        repository.GitIn(created.Root!, "commit", "-q", "-m", "work");

        var removed = await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false);

        Assert.AreEqual((GitWorktreeService.Ok, "fix/7-crash", null), (removed.Status, removed.BranchKept, removed.BranchDeleted));
        StringAssert.Contains(repository.Git("branch", "--list", "fix/7-crash"), "fix/7-crash");
    }

    [TestMethod]
    public async Task Create_RefusesABranchThatExists_OrThatGitRefuses_AndLeavesNothing()
    {
        using var repository = Repository.Create();
        repository.Git("branch", "feature/taken");

        var taken = await repository.Service.CreateAsync(repository.Project, null, "feature/taken", progress: null, withoutHooks: false);
        var invalid = await repository.Service.CreateAsync(repository.Project, null, "feature/a b", progress: null, withoutHooks: false);
        // Only git's own check refuses a part of the name that ends with .lock.
        var lockName = await repository.Service.CreateAsync(repository.Project, null, "feature/x.lock/y", progress: null, withoutHooks: false);

        Assert.AreEqual(("branch_exists", "invalid_branch", "invalid_branch"), (taken.Status, invalid.Status, lockName.Status));
        Assert.AreEqual(1, (await repository.Service.ListAsync(repository.Root))!.Count, "no worktree is added");
        Assert.IsFalse(repository.Git("config", "--list", "--local").Contains(GitWorktreeService.CreatedBranchKey, StringComparison.Ordinal), "no branch is marked");
    }

    [TestMethod]
    public async Task Create_RefusesABranchThatDiffersOnlyInCase_AlsoWhenItIsPacked()
    {
        using var repository = Repository.Create();
        repository.Git("branch", "feature/Foo");
        // Packed, git itself does not see it when it creates feature/foo on a file system that ignores case.
        repository.Git("pack-refs", "--all");

        var created = await repository.Service.CreateAsync(repository.Project, null, "feature/foo", progress: null, withoutHooks: false);

        Assert.AreEqual("branch_exists", created.Status);
        StringAssert.Contains(created.Message, "feature/Foo");
        Assert.AreEqual(1, (await repository.Service.ListAsync(repository.Root))!.Count, "no worktree is added");
    }

    [TestMethod]
    public async Task Create_SaysWhenTheBranchCannotBeMarked_AndStillCreatesTheWorktree()
    {
        using var repository = Repository.Create();
        // Another git command holds the configuration of the repository.
        var lockFile = Path.Combine(repository.Root, ".git", "config.lock");
        File.WriteAllText(lockFile, string.Empty);
        try
        {
            var created = await repository.Service.CreateAsync(repository.Project, null, "feature/7-locked", progress: null, withoutHooks: false);

            Assert.AreEqual(GitWorktreeService.Ok, created.Status, created.Message);
            StringAssert.Contains(created.Warning, "could not be marked");
        }
        finally
        {
            File.Delete(lockFile);
        }
    }

    [TestMethod]
    public async Task Remove_LeavesABranchTheWorktreeWasNotCreatedOn()
    {
        using var repository = Repository.Create();
        var created = await repository.Service.CreateAsync(repository.Project);
        // The user moved the worktree to a branch of theirs.
        repository.GitIn(created.Root!, "switch", "-q", "-c", "feature/mine");

        var removed = await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false);

        Assert.AreEqual((GitWorktreeService.Ok, null, null), (removed.Status, removed.BranchKept, removed.BranchDeleted));
        StringAssert.Contains(repository.Git("branch", "--list", "feature/mine"), "feature/mine");
    }

    [TestMethod]
    public async Task Remove_RefusesTheMainCheckoutAndWhatIsNoWorktree()
    {
        using var repository = Repository.Create();
        Assert.AreEqual("main", (await repository.Service.RemoveAsync(repository.Root, repository.Root, force: true)).Status);
        Assert.AreEqual("not_worktree", (await repository.Service.RemoveAsync(repository.Root, repository.Home, force: true)).Status);
        Assert.IsTrue(Directory.Exists(repository.Root));
    }

    [TestMethod]
    public async Task Remove_ForgetsAWorktreeWhoseFolderIsGone()
    {
        using var repository = Repository.Create();
        var created = await repository.Service.CreateAsync(repository.Project);
        Repository.Delete(created.Root!);

        var listed = (await repository.Service.ListAsync(repository.Root))!;
        Assert.AreEqual(2, listed.Count);
        Assert.IsTrue(listed[1].Missing);

        Assert.AreEqual(GitWorktreeService.Ok, (await repository.Service.RemoveAsync(repository.Root, created.Root!, force: false)).Status);
        Assert.AreEqual(1, (await repository.Service.ListAsync(repository.Root))!.Count);
    }

    [TestMethod]
    public async Task Remove_ForgetsOnlyTheWorktreeThatWasAsked_AmongThoseWhoseFolderIsGone()
    {
        using var repository = Repository.Create();
        var asked = await repository.Service.CreateAsync(repository.Project);
        var other = await repository.Service.CreateAsync(repository.Project);
        // The parent folders can be gone too, as after removing the last checkout still on disk.
        Repository.Delete(repository.Options.WorktreesRoot);

        var removed = await repository.Service.RemoveAsync(repository.Root, asked.Root!, force: false);
        Assert.AreEqual(GitWorktreeService.Ok, removed.Status, removed.Message);

        // The other one was not asked to go: git still lists it, without its folder.
        var listed = (await repository.Service.ListAsync(repository.Root))!;
        CollectionAssert.AreEqual(new[] { repository.Root, other.Root }, listed.Select(static worktree => worktree.Path).ToArray());
        Assert.IsTrue(listed[1].Missing);
    }

    [TestMethod]
    public async Task Remove_OfAWorktreeGitCannotForget_Fails_AndLeavesTheOtherRegistrations()
    {
        using var repository = Repository.Create();
        var asked = await repository.Service.CreateAsync(repository.Project);
        var other = await repository.Service.CreateAsync(repository.Project);
        // The folder that is asked is there and no longer says which repository it belongs to: git lists it
        // as one to prune, and refuses to remove it by its name. The folder of the other one is gone.
        File.Delete(Path.Combine(asked.Root!, ".git"));
        Repository.Delete(other.Root!);
        Assert.IsTrue((await repository.Service.ListAsync(repository.Root))!.Skip(1).All(static worktree => worktree.Missing));

        foreach (var force in new[] { false, true })
        {
            var refused = await repository.Service.RemoveAsync(repository.Root, asked.Root!, force, deleteBranch: true);

            // It is said, with what git said. Nothing is pruned: neither registration is forgotten, no folder
            // and no branch is touched.
            Assert.AreEqual("failed", refused.Status);
            StringAssert.Contains(refused.Message, ".git");
            Assert.AreEqual((null, null), (refused.BranchKept, refused.BranchDeleted));
            var listed = (await repository.Service.ListAsync(repository.Root))!;
            CollectionAssert.AreEquivalent(new[] { repository.Root, asked.Root, other.Root }, listed.Select(static worktree => worktree.Path).ToArray());
            Assert.IsTrue(listed.Single(worktree => worktree.Path == other.Root).Missing);
            Assert.IsTrue(File.Exists(Path.Combine(asked.Root!, "readme.md")));
            StringAssert.Contains(repository.Git("branch", "--list", asked.Branch!), asked.Name!);
            StringAssert.Contains(repository.Git("branch", "--list", other.Branch!), other.Name!);
        }

        // The one whose folder is gone is still forgotten by its name, and the one git refuses stays.
        Assert.AreEqual(GitWorktreeService.Ok, (await repository.Service.RemoveAsync(repository.Root, other.Root!, force: false)).Status);
        CollectionAssert.AreEquivalent(new[] { repository.Root, asked.Root }, (await repository.Service.ListAsync(repository.Root))!.Select(static worktree => worktree.Path).ToArray());
    }

    [TestMethod]
    public async Task Remove_NeverAsksGitToPrune()
    {
        using var repository = Repository.Create();
        var asked = await repository.Service.CreateAsync(repository.Project);
        var gone = await repository.Service.CreateAsync(repository.Project);
        var clean = await repository.Service.CreateAsync(repository.Project);
        File.Delete(Path.Combine(asked.Root!, ".git"));
        Repository.Delete(gone.Root!);
        // The same git, with every command it is given written down.
        var commands = new List<string>();
        var watched = repository.Watched(commands);

        Assert.AreEqual("failed", (await watched.RemoveAsync(repository.Root, asked.Root!, force: true)).Status);
        Assert.AreEqual(GitWorktreeService.Ok, (await watched.RemoveAsync(repository.Root, gone.Root!, force: false, deleteBranch: false)).Status);
        Assert.AreEqual(GitWorktreeService.Ok, (await watched.RemoveAsync(repository.Root, clean.Root!, force: false)).Status);

        Assert.IsFalse(commands.Any(static command => command.Contains("prune", StringComparison.Ordinal)), string.Join(" | ", commands));
        Assert.AreEqual(3, commands.Count(static command => command.StartsWith("worktree remove ", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Remove_LeavesTheBranch_UnlessItIsAskedToGo()
    {
        using var repository = Repository.Create();
        var kept = await repository.Service.CreateAsync(repository.Project);
        var gone = await repository.Service.CreateAsync(repository.Project);

        var left = await repository.Service.RemoveAsync(repository.Root, kept.Root!, force: false, deleteBranch: false);
        var deleted = await repository.Service.RemoveAsync(repository.Root, gone.Root!, force: false, deleteBranch: true);

        Assert.AreEqual((GitWorktreeService.Ok, null, null), (left.Status, left.BranchKept, left.BranchDeleted));
        StringAssert.Contains(repository.Git("branch", "--list", kept.Branch!), kept.Name!);
        Assert.IsFalse(Directory.Exists(kept.Root));
        Assert.AreEqual((GitWorktreeService.Ok, null, gone.Branch), (deleted.Status, deleted.BranchKept, deleted.BranchDeleted));
        Assert.AreEqual(string.Empty, repository.Git("branch", "--list", gone.Branch!).Trim());
    }

    [TestMethod]
    public async Task Branches_AreListedAndACheckoutMovesToOne()
    {
        using var repository = Repository.Create();
        repository.Git("branch", "feature");
        var created = await repository.Service.CreateAsync(repository.Project);

        var branches = (await repository.Service.ListBranchesAsync(repository.Root))!;
        CollectionAssert.AreEquivalent(new[] { "main", "feature", created.Branch }, branches.Select(static branch => branch.Name).ToArray());
        Assert.IsTrue(branches.Single(static branch => branch.Name == "main").Current);
        Assert.AreEqual(repository.Root, branches.Single(static branch => branch.Name == "main").Worktree);
        Assert.AreEqual(created.Root, branches.Single(branch => branch.Name == created.Branch).Worktree);
        Assert.IsNull(branches.Single(static branch => branch.Name == "feature").Worktree);
        // Seen from the worktree, its own branch is the current one.
        Assert.AreEqual(created.Branch, (await repository.Service.ListBranchesAsync(created.Root!))!.Single(static branch => branch.Current).Name);
        // A worktree never works on the branch of the project folder: git refuses a branch that another checkout has.
        Assert.AreEqual("failed", (await repository.Service.SwitchAsync(created.Root!, "main", create: false)).Status);
        Assert.AreEqual(created.Branch, (await repository.Service.ListBranchesAsync(created.Root!))!.Single(static branch => branch.Current).Name);

        Assert.AreEqual(GitWorktreeService.Ok, (await repository.Service.SwitchAsync(repository.Root, "feature", create: false)).Status);
        Assert.AreEqual("feature", (await repository.Service.ListAsync(repository.Root))![0].Branch);

        Assert.AreEqual(GitWorktreeService.Ok, (await repository.Service.SwitchAsync(repository.Root, "topic/new", create: true)).Status);
        Assert.AreEqual("topic/new", (await repository.Service.ListAsync(repository.Root))![0].Branch);

        // A branch is used by one checkout at a time: git says which one has it.
        var taken = await repository.Service.SwitchAsync(repository.Root, created.Branch!, create: false);
        Assert.AreEqual("failed", taken.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(taken.Message));
        Assert.AreEqual("not_found", (await repository.Service.SwitchAsync(repository.Root, "nowhere", create: false)).Status);
        Assert.AreEqual("invalid", (await repository.Service.SwitchAsync(repository.Root, "-f", create: false)).Status);
    }

    [TestMethod]
    public async Task Switch_IsRefusedWhenChangesWouldBeOverwritten()
    {
        using var repository = Repository.Create();
        repository.Git("switch", "-q", "-c", "feature");
        repository.Write("readme.md", "two");
        repository.Commit("two");
        repository.Git("switch", "-q", "main");
        repository.Write("readme.md", "mine");

        var outcome = await repository.Service.SwitchAsync(repository.Root, "feature", create: false);

        Assert.AreEqual("failed", outcome.Status);
        StringAssert.Contains(outcome.Message, "readme.md");
        Assert.AreEqual("mine", File.ReadAllText(repository.At("readme.md")));
    }

    [TestMethod]
    public void Branches_OfARemoteAreOfferedWhileNoLocalBranchHasTheirName()
    {
        var branches = GitWorktreeService.ParseBranches(string.Join('\n',
            "refs/heads/main\t*\t/work/repo",
            "refs/heads/alta/quiet-heron\t\t/trees/quiet-heron",
            "refs/remotes/origin/HEAD\t\t",
            "refs/remotes/origin/main\t\t",
            "refs/remotes/origin/release/2\t\t",
            ""));

        CollectionAssert.AreEqual(new[] { "main", "alta/quiet-heron", "origin/release/2" }, branches.Select(static branch => branch.Name).ToArray());
        Assert.IsTrue(branches[0].Current);
        Assert.IsFalse(branches[1].Remote);
        Assert.IsTrue(branches[2].Remote);
    }

    [TestMethod]
    public void Worktrees_AreReadFromWhatGitPrints()
    {
        var root = OperatingSystem.IsWindows() ? "C:/work" : "/work";
        var worktrees = GitWorktreeService.ParseWorktrees(string.Join('\n',
            $"worktree {root}/repo", "HEAD 1111111111111111111111111111111111111111", "branch refs/heads/main", "",
            $"worktree {root}/trees/quiet-heron", "HEAD 2222222222222222222222222222222222222222", "branch refs/heads/alta/quiet-heron", "locked in use", "",
            $"worktree {root}/trees/gone", "HEAD 3333333333333333333333333333333333333333", "detached", "prunable gitdir file points to non-existent location", ""));

        Assert.AreEqual(3, worktrees.Count);
        Assert.AreEqual(new GitWorktree(Path.GetFullPath(root + "/repo"), "repo", "main", "1111111111111111111111111111111111111111", true, false, false), worktrees[0]);
        Assert.AreEqual(new GitWorktree(Path.GetFullPath(root + "/trees/quiet-heron"), "quiet-heron", "alta/quiet-heron", "2222222222222222222222222222222222222222", false, true, false), worktrees[1]);
        Assert.AreEqual(new GitWorktree(Path.GetFullPath(root + "/trees/gone"), "gone", null, "3333333333333333333333333333333333333333", false, false, true), worktrees[2]);
    }

    [TestMethod]
    public void ReferenceNames_AreNeverOptions()
    {
        foreach (var name in new[] { "main", "alta/quiet-heron", "origin/release/2.0", "v1.2.3", "feature_x" })
            Assert.IsTrue(GitWorktreeService.IsReferenceName(name), name);
        foreach (var name in new string?[] { null, "", "-f", "--force", "a b", "a..b", "a~1", "a^", "a:b", "a?", "a*", "[a", "a\\b", "a@{1}", "/a", "a/", "a//b", "a/.b", "a.lock", "a.", ".a", "@", "a\tb", new string('a', 201) })
            Assert.IsFalse(GitWorktreeService.IsReferenceName(name), name);
    }

    [TestMethod]
    public void IsWithin_ComparesWholeFolders()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\trees\quiet-heron" : "/trees/quiet-heron";
        Assert.IsTrue(GitWorktreeService.IsWithin(root, root));
        Assert.IsTrue(GitWorktreeService.IsWithin(Path.Combine(root, "src", "app"), root));
        Assert.IsTrue(GitWorktreeService.IsWithin(root + Path.DirectorySeparatorChar, root));
        Assert.IsFalse(GitWorktreeService.IsWithin(root + "-2", root));
        Assert.IsFalse(GitWorktreeService.IsWithin(Path.GetDirectoryName(root), root));
        Assert.IsFalse(GitWorktreeService.IsWithin(null, root));
        Assert.IsFalse(GitWorktreeService.IsWithin(root, " "));
    }

    private sealed class Repository : IDisposable
    {
        private readonly bool _owner;

        private Repository(string home, CatalogOptions options, Random? random, bool owner)
        {
            Home = home;
            Root = Path.Combine(home, "repository");
            Options = options;
            Config = new CodeAltaConfigStore(options);
            Service = new GitWorktreeService(options, Config, RunAsync, random);
            Project = new ProjectDescriptor { Id = "repository", Slug = "repository", Name = "Repository", DisplayName = "Repository", ProjectPath = Root };
            _owner = owner;
        }

        public static Repository Create(bool commit = true, Random? random = null)
        {
            // The real path: git answers with it, and a temporary folder may be reached through a link.
            var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "CodeAlta-worktrees-" + Guid.NewGuid().ToString("N"))).FullName;
            if (Directory.ResolveLinkTarget(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), returnFinalTarget: true) is { } target)
                home = Path.Combine(target.FullName, Path.GetFileName(home));
            var options = new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(home, "global")).FullName };
            var repository = new Repository(home, options, random, owner: true);
            Directory.CreateDirectory(repository.Root);
            try
            {
                repository.Git("init", "-q", "-b", "main");
            }
            catch (Win32Exception)
            {
                repository.Dispose();
                Assert.Inconclusive("git is not installed.");
            }

            foreach (var (name, value) in new[] { ("user.name", "Test"), ("user.email", "test@example.invalid"), ("core.autocrlf", "false"), ("commit.gpgsign", "false") })
                repository.Git("config", name, value);
            if (commit)
            {
                repository.Write("readme.md", "one");
                repository.Commit("one");
            }

            return repository;
        }

        public string Home { get; }
        public string Root { get; }
        public CatalogOptions Options { get; }
        public CodeAltaConfigStore Config { get; }
        public GitWorktreeService Service { get; }
        public ProjectDescriptor Project { get; }

        // The same repository and configuration, with another source of names.
        public Repository WithRandom(Random random) => new(Home, Options, random, owner: false);

        /// <summary>A service over the same git, which writes down every command it is given.</summary>
        public GitWorktreeService Watched(List<string> commands)
            => new(Options, Config, (folder, arguments, timeout, token) =>
            {
                commands.Add(string.Join(' ', arguments));
                return RunAsync(folder, arguments, timeout, token);
            });

        /// <summary>A service over the same git, which waits for <paramref name="before"/> before it runs a command.</summary>
        public GitWorktreeService Before(Func<IReadOnlyList<string>, Task> before)
            => new(Options, Config, async (folder, arguments, timeout, token) =>
            {
                await before(arguments);
                return await RunAsync(folder, arguments, timeout, token);
            });

        public string At(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

        public void Write(string relative, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(relative))!);
            File.WriteAllText(At(relative), content);
        }

        public void Commit(string message)
        {
            Git("add", "-A");
            Git("commit", "-q", "-m", message);
        }

        /// <summary>Commits a submodule at <paramref name="path"/>: a repository of its own beside this one, with one file.</summary>
        public void AddSubmodule(string name, string path)
        {
            var source = Directory.CreateDirectory(Path.Combine(Home, name)).FullName;
            GitIn(source, "init", "-q", "-b", "main");
            foreach (var (key, value) in new[] { ("user.name", "Test"), ("user.email", "test@example.invalid"), ("core.autocrlf", "false"), ("commit.gpgsign", "false") })
                GitIn(source, "config", key, value);
            File.WriteAllText(Path.Combine(source, name + ".txt"), name);
            GitIn(source, "add", "-A");
            GitIn(source, "commit", "-q", "-m", name);
            Git("submodule", "add", "-q", source.Replace('\\', '/'), path);
            Commit("submodule " + name);
        }

        /// <summary>Commits a submodule at <paramref name="path"/> whose repository is not where <c>.gitmodules</c> says.</summary>
        public void AddBrokenSubmodule(string path, string url)
        {
            Write(".gitmodules", $"[submodule \"{path}\"]\n\tpath = {path}\n\turl = {url.Replace('\\', '/')}\n");
            var commit = Git("rev-parse", "HEAD").Trim();
            // A commit of this repository stands for the one of the submodule; its folder is never made here.
            Git("update-index", "--add", "--cacheinfo", "160000," + commit + "," + path);
            Git("add", ".gitmodules");
            Git("commit", "-q", "-m", "broken submodule");
        }

        public string Git(params string[] arguments) => GitIn(Root, arguments);

        public string GitIn(string folder, params string[] arguments)
        {
            ProcessTextOutput result = Process.RunAndCaptureText(Start(folder, arguments));
            Assert.AreEqual(0, result.ExitStatus.ExitCode, $"git {string.Join(' ', arguments)}: {result.StandardError}");
            return result.StandardOutput;
        }

        // What the service runs, with nothing of the machine's or the user's configuration deciding the outcome.
        private async Task<GitRun> RunAsync(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            ProcessTextOutput result = await Process.RunAndCaptureTextAsync(Start(folder, arguments), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new(result.ExitStatus.ExitCode, result.StandardOutput, result.StandardError);
        }

        private ProcessStartInfo Start(string folder, IReadOnlyList<string> arguments)
        {
            ProcessStartInfo start = new("git", arguments) { WorkingDirectory = folder, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true, InheritedHandles = [] };
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Home, "no-global-config");
            // The submodules of these tests are folders: git clones them only when that is allowed.
            start.Environment["GIT_CONFIG_COUNT"] = "1";
            start.Environment["GIT_CONFIG_KEY_0"] = "protocol.file.allow";
            start.Environment["GIT_CONFIG_VALUE_0"] = "always";
            start.Environment["LC_ALL"] = "C";
            foreach (var inherited in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE" }) start.Environment.Remove(inherited);
            return start;
        }

        public static void Delete(string folder)
        {
            // Git marks its objects read-only.
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }

        public void Dispose()
        {
            if (!_owner) return;
            try
            {
                Delete(Home);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of a temporary directory.
            }
        }
    }
}
