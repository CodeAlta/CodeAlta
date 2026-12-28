using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Desktop.Rpc;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The worktrees of a project as the window uses them, on real repositories made with the git on the path: a
/// session created in a new worktree, the checkouts of a repository listed and removed, a checkout moved to
/// another branch, and where new worktrees go. Inconclusive on a machine without git.
/// </summary>
[TestClass]
public sealed class DesktopWorktreeTests
{
    private const string Epoch = "11111111-1111-4111-8111-111111111111";

    [TestMethod]
    public async Task WorkStartedOnANamedBranch_InTheProjectFolder_MovesTheFolderToANewBranch()
    {
        using var repository = await Repository.CreateAsync();
        await repository.GitAsync("branch", "Fix/7-Crash");
        var provider = new FixtureProvider();
        await using var host = await repository.HostAsync(provider);
        var project = await host.ProjectCatalog.UpsertFromPathAsync(repository.Root);
        var starter = new CodeAlta.Desktop.WorkItems.SessionStarter(host, new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions)), () => null);
        var service = new WorkspaceService(host, Epoch);
        try
        {
            // A branch that is there, also in another case, is not taken: nothing starts, and the folder stays where it is.
            var taken = await starter.StartAsync(project, "#7 Crash", _ => "Work on it.", false, null, "issue", new() { Branch = "fix/7-crash" });
            Assert.AreEqual(((string?)null, "branch_exists"), (taken.SessionId, taken.Reason), taken.Problem);
            Assert.AreEqual("main", (await repository.GitAsync("branch", "--show-current")).Trim());

            // A new one: the folder moves to it before the session starts, with what is not committed.
            File.WriteAllText(Path.Combine(repository.Root, "notes.txt"), "not committed");
            var started = await starter.StartAsync(project, "#8 Export", _ => "Work on it.", false, null, "issue", new() { Branch = "feature/8-export" });

            Assert.IsNull(started.Problem, started.Problem);
            Assert.AreEqual("feature/8-export", (await repository.GitAsync("branch", "--show-current")).Trim());
            Assert.AreEqual("not committed", File.ReadAllText(Path.Combine(repository.Root, "notes.txt")));
            Assert.IsNull((await service.SnapshotAsync(new(), CancellationToken.None)).Sessions.Single(session => session.Id == started.SessionId).WorktreePath,
                "The session works in the folder of the project.");
        }
        finally
        {
            await service.CloseSessionsAsync();
        }
    }

    [TestMethod]
    public async Task WorkStartedOnATier_RunsOnIt_AndASessionOnATierGivesItsTier()
    {
        using var repository = await Repository.CreateAsync();
        File.WriteAllText(repository.Options.ConfigPath, """
            [models.tiers]
            quick = ["worktree-fixture:fixture-model@low"]

            [models.adaptive]
            level = "medium"

            [models.adaptive.high]
            model = "worktree-fixture:fixture-model@high"
            """);
        var provider = new FixtureProvider();
        await using var host = await repository.HostAsync(provider);
        var project = await host.ProjectCatalog.UpsertFromPathAsync(repository.Root);
        var starter = new CodeAlta.Desktop.WorkItems.SessionStarter(host, null, () => null);
        var service = new WorkspaceService(host, Epoch);
        try
        {
            // A tier chosen: the session starts on its model and runs on it, as one the composer puts there.
            var quick = await starter.StartAsync(project, "Quick", _ => "Work on it.", false, null, "workitem", new() { Tier = new(ModelTier.Quick, false, null) });
            Assert.IsNull(quick.Problem, quick.Problem);
            Assert.AreEqual(((ModelTier?)ModelTier.Quick, false), await host.RuntimeService.GetSessionModelChoiceAsync(quick.SessionId!));

            // Adaptive at a level.
            var adaptive = await starter.StartAsync(project, "Adaptive", _ => "Work on it.", false, null, "workitem", new() { Tier = new(null, true, AdaptiveLevel.High) });
            Assert.IsNull(adaptive.Problem, adaptive.Problem);
            Assert.AreEqual(((ModelTier?)null, true), await host.RuntimeService.GetSessionModelChoiceAsync(adaptive.SessionId!));
            Assert.AreEqual(AdaptiveLevel.High, await host.RuntimeService.GetSessionAdaptiveLevelAsync(adaptive.SessionId!));

            // Nothing chosen: the session that shows the work gives its tier with its model.
            var like = await starter.StartAsync(project, "Like", _ => "Work on it.", false, quick.SessionId, "workitem", null);
            Assert.IsNull(like.Problem, like.Problem);
            Assert.AreEqual(((ModelTier?)ModelTier.Quick, false), await host.RuntimeService.GetSessionModelChoiceAsync(like.SessionId!));
            // A model chosen by hand is not a tier, whatever the showing session runs on.
            var named = await starter.StartAsync(project, "Named", _ => "Work on it.", false, quick.SessionId, "workitem", new(new WorkItemSelection("worktree-fixture", "fixture-model")));
            Assert.IsNull(named.Problem, named.Problem);
            Assert.AreEqual(((ModelTier?)null, false), await host.RuntimeService.GetSessionModelChoiceAsync(named.SessionId!));

            // A tier without a model starts nothing.
            var sessions = (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions.Length;
            var empty = await starter.StartAsync(project, "Complex", _ => "Work on it.", false, null, "workitem", new() { Tier = new(ModelTier.Complex, false, null) });
            Assert.AreEqual(((string?)null, "The complex tier has no model: set the tiers in Settings > Models."), (empty.SessionId, empty.Problem));
            Assert.HasCount(sessions, (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions);
        }
        finally
        {
            await service.CloseSessionsAsync();
        }
    }

    [TestMethod]
    public async Task CreateSession_InANewWorktree_MakesTheCheckoutAndListsWhereTheSessionWorks()
    {
        using var repository = await Repository.CreateAsync();
        await repository.GitAsync("branch", "feature");
        var provider = new FixtureProvider();
        await using var host = await repository.HostAsync(provider);
        var project = await host.ProjectCatalog.UpsertFromPathAsync(repository.Root);
        var plain = await host.ProjectCatalog.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(repository.Home, "plain")).FullName);
        var worktrees = new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions));
        var service = new WorkspaceService(host, Epoch, worktrees);
        try
        {
            var request = new WorkspaceCreateSessionRequest(Epoch, "project", project.Id, project.ProjectPath, "In a worktree", null, Worktree: true);
            Assert.AreEqual(request with { BaseBranch = "feature" }, JsonSerializer.Deserialize(
                JsonSerializer.Serialize(request with { BaseBranch = "feature" }, DesktopJsonContext.Default.WorkspaceCreateSessionRequest), DesktopJsonContext.Default.WorkspaceCreateSessionRequest));

            var created = await service.CreateSessionAsync(request, CancellationToken.None);

            Assert.AreEqual("ok", created.Status, created.Reason + " " + created.Message);
            Assert.AreEqual(created, JsonSerializer.Deserialize(JsonSerializer.Serialize(created, DesktopJsonContext.Default.WorkspaceCreateSessionResponse), DesktopJsonContext.Default.WorkspaceCreateSessionResponse));
            // The session is one of its project, and works in a checkout of its own under the folder of the catalog.
            Assert.AreEqual(project.ProjectPath, created.WorkspacePath);
            var worktree = created.WorktreePath!;
            Assert.AreEqual(Path.Combine(host.CatalogOptions.WorktreesRoot, project.Slug), Path.GetDirectoryName(worktree));
            Assert.IsTrue(File.Exists(Path.Combine(worktree, "readme.md")));
            StringAssert.Contains(await repository.GitAsync("branch", "--list", GitWorktreeService.BranchPrefix + Path.GetFileName(worktree)), Path.GetFileName(worktree));

            var listed = (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions.Single(session => session.Id == created.SessionId);
            Assert.AreEqual(("project", project.Id, project.ProjectPath), (listed.ScopeKind, listed.ProjectId, listed.WorkspacePath));
            Assert.AreEqual((worktree, worktree, Path.GetFileName(worktree), false), (listed.WorktreePath, listed.WorktreeRoot, listed.WorktreeName, listed.WorktreeMissing));
            Assert.AreEqual(listed, JsonSerializer.Deserialize(JsonSerializer.Serialize(listed, DesktopJsonContext.Default.WorkspaceSession), DesktopJsonContext.Default.WorkspaceSession));

            // A worktree starts from the commit the folder of the project is on, or from the branch that is named.
            var based = await service.CreateSessionAsync(request with { BaseBranch = "feature" }, CancellationToken.None);
            Assert.AreEqual("ok", based.Status, based.Reason + " " + based.Message);
            Assert.AreNotEqual(worktree, based.WorktreePath);
            Assert.HasCount(3, (await worktrees.ListAsync(repository.Root))!);

            // A session without one works in the folder of its project, as before.
            var ordinary = await service.CreateSessionAsync(request with { Worktree = false }, CancellationToken.None);
            Assert.AreEqual(("ok", null), (ordinary.Status, ordinary.WorktreePath));
            Assert.IsNull((await service.SnapshotAsync(new(), CancellationToken.None)).Sessions.Single(session => session.Id == ordinary.SessionId).WorktreePath);

            // No checkout, no session: git says why, and nothing is created.
            var sessions = (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions.Length;
            var outside = await service.CreateSessionAsync(request with { ProjectId = plain.Id, ProjectPath = plain.ProjectPath }, CancellationToken.None);
            Assert.AreEqual(("worktree_failed", "not_repository", null), (outside.Status, outside.Reason, outside.SessionId));
            var unknown = await service.CreateSessionAsync(request with { BaseBranch = "no-such-branch" }, CancellationToken.None);
            Assert.AreEqual(("worktree_failed", "invalid", null), (unknown.Status, unknown.Reason, unknown.SessionId));
            Assert.HasCount(sessions, (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions);
            Assert.HasCount(3, (await worktrees.ListAsync(repository.Root))!);
            // A worktree is a checkout of a project; a base is a name, and only that of a worktree.
            foreach (var invalid in new[]
                     {
                         new WorkspaceCreateSessionRequest(Epoch, "global", null, null, null, null, Worktree: true),
                         request with { BaseBranch = "--force" },
                         request with { Worktree = false, BaseBranch = "feature" },
                     })
                Assert.AreEqual("invalid_scope", (await service.CreateSessionAsync(invalid, CancellationToken.None)).Status);
            // A window that was given no worktrees creates none.
            Assert.AreEqual("unconfigured", (await new WorkspaceService(host.WorkspaceReads, host.ProjectCatalog, Epoch, host.ModelProviderRegistry,
                (target, descriptor, title) => host.Commands.CreateDraftSessionAsync(target, descriptor, title)).CreateSessionAsync(request, CancellationToken.None)).Status);

            // The folder is removed behind the window: the session still names its worktree, and says that it is gone.
            Repository.Delete(worktree);
            var gone = (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions.Single(session => session.Id == created.SessionId);
            Assert.AreEqual((worktree, worktree, Path.GetFileName(worktree), true), (gone.WorktreePath, gone.WorktreeRoot, gone.WorktreeName, gone.WorktreeMissing));
        }
        finally
        {
            await service.CloseSessionsAsync();
            await service.CloseImportsAsync();
        }
    }

    [TestMethod]
    public async Task CreateSession_InAWorktreeThatExists_WorksThereBesideItsSessions_AndMakesNone()
    {
        using var repository = await Repository.CreateAsync();
        var provider = new FixtureProvider();
        await using var host = await repository.HostAsync(provider);
        var project = await host.ProjectCatalog.UpsertFromPathAsync(repository.Root);
        var plain = Directory.CreateDirectory(Path.Combine(repository.Home, "plain")).FullName;
        var worktrees = new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions));
        var service = new WorkspaceService(host, Epoch, worktrees);
        try
        {
            var request = new WorkspaceCreateSessionRequest(Epoch, "project", project.Id, project.ProjectPath, "First", null, Worktree: true);
            var first = await service.CreateSessionAsync(request, CancellationToken.None);
            Assert.AreEqual("ok", first.Status, first.Reason + " " + first.Message);
            var worktree = first.WorktreePath!;
            var id = Guid.NewGuid().ToString("D");
            var beside = request with { Title = "Beside", WorktreeFolder = worktree, RequestId = id };
            Assert.AreEqual(beside, JsonSerializer.Deserialize(JsonSerializer.Serialize(beside, DesktopJsonContext.Default.WorkspaceCreateSessionRequest),
                DesktopJsonContext.Default.WorkspaceCreateSessionRequest));

            var second = await service.CreateSessionAsync(beside, CancellationToken.None);

            // Another session of the project, at the same level, in the same checkout: git made no other one.
            Assert.AreEqual(("ok", worktree, project.ProjectPath), (second.Status, second.WorktreePath, second.WorkspacePath));
            Assert.AreNotEqual(first.SessionId, second.SessionId);
            Assert.HasCount(2, (await worktrees.ListAsync(repository.Root))!);
            var listed = (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions.Single(session => session.Id == second.SessionId);
            Assert.AreEqual((worktree, worktree, null), (listed.WorktreePath, listed.WorktreeRoot, listed.ParentSessionId));
            // No step of a worktree is shown: none is made.
            CollectionAssert.AreEqual(new[] { SessionCreationSteps.Session, SessionCreationSteps.Ready },
                service.CreateSessionProgress(new(Epoch, id)).Steps.Select(static step => step.Kind).ToArray());

            // A folder that is no other checkout of the repository of the project is no worktree to work in: nothing is created.
            var sessions = (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions.Length;
            foreach (var (folder, reason) in new[]
                     {
                         (worktree + "-none", "existing_not_found"), (plain, "existing_not_repository"), (project.ProjectPath, "existing_invalid"),
                     })
            {
                var refused = await service.CreateSessionAsync(request with { WorktreeFolder = folder }, CancellationToken.None);
                Assert.AreEqual(("worktree_failed", reason, null), (refused.Status, refused.Reason, refused.SessionId), folder);
            }

            Assert.HasCount(sessions, (await service.SnapshotAsync(new(), CancellationToken.None)).Sessions);
            Assert.HasCount(2, (await worktrees.ListAsync(repository.Root))!);
            Assert.IsTrue(Directory.Exists(worktree));
            // A worktree that exists has no branch to start from and none made ahead, and is the place of a worktree.
            foreach (var invalid in new[]
                     {
                         beside with { RequestId = null, BaseBranch = "main" },
                         beside with { RequestId = null, PreparedWorktreeId = Guid.NewGuid().ToString("D") },
                         beside with { RequestId = null, Worktree = false },
                         beside with { RequestId = null, WorktreeFolder = " " },
                     })
                Assert.AreEqual("invalid_scope", (await service.CreateSessionAsync(invalid, CancellationToken.None)).Status);
        }
        finally
        {
            await service.CloseSessionsAsync();
            await service.CloseImportsAsync();
        }
    }

    [TestMethod]
    public async Task CreateSession_InANewWorktree_SaysItsStepsByTheIdentifierOfItsRequest()
    {
        using var repository = await Repository.CreateAsync();
        var provider = new FixtureProvider();
        await using var host = await repository.HostAsync(provider);
        var project = await host.ProjectCatalog.UpsertFromPathAsync(repository.Root);
        var service = new WorkspaceService(host, Epoch, new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions)));
        try
        {
            var id = Guid.NewGuid().ToString("D");
            var request = new WorkspaceCreateSessionRequest(Epoch, "project", project.Id, project.ProjectPath, "Steps", null, Worktree: true, RequestId: id);
            var created = await service.CreateSessionAsync(request, CancellationToken.None);
            Assert.AreEqual("ok", created.Status, created.Reason + " " + created.Message);

            // The worktree on its branch, its files, the session, then ready: each done, with how long it took.
            var progress = service.CreateSessionProgress(new(Epoch, id));
            Assert.AreEqual("ok", progress.Status);
            CollectionAssert.AreEqual(new[] { "worktree", "checkout", "session", "ready" }, progress.Steps.Select(static step => step.Kind).ToArray());
            Assert.IsTrue(progress.Steps.All(static step => step.State == "done" && step.ElapsedMilliseconds >= 0 && step.Message is null));
            var branch = GitWorktreeService.BranchPrefix + Path.GetFileName(created.WorktreePath!);
            Assert.AreEqual(branch, progress.Steps[0].Detail);
            var json = JsonSerializer.Serialize(progress, DesktopJsonContext.Default.WorkspaceCreateSessionProgressResponse);
            Assert.AreEqual(json, JsonSerializer.Serialize(JsonSerializer.Deserialize(json, DesktopJsonContext.Default.WorkspaceCreateSessionProgressResponse)!,
                DesktopJsonContext.Default.WorkspaceCreateSessionProgressResponse));

            // A step that fails says what git said, and no other step follows it.
            var failedId = Guid.NewGuid().ToString("D");
            var failed = await service.CreateSessionAsync(request with { BaseBranch = "no-such-branch", RequestId = failedId }, CancellationToken.None);
            Assert.AreEqual(("worktree_failed", "invalid"), (failed.Status, failed.Reason));
            var steps = service.CreateSessionProgress(new(Epoch, failedId)).Steps;
            Assert.HasCount(1, steps);
            Assert.AreEqual(("worktree", "failed", failed.Message), (steps[0].Kind, steps[0].State, steps[0].Message));

            // A session without a worktree has the session alone; what the host never admitted has no steps.
            var plainId = Guid.NewGuid().ToString("D");
            Assert.AreEqual("ok", (await service.CreateSessionAsync(request with { Worktree = false, RequestId = plainId }, CancellationToken.None)).Status);
            CollectionAssert.AreEqual(new[] { "session", "ready" }, service.CreateSessionProgress(new(Epoch, plainId)).Steps.Select(static step => step.Kind).ToArray());
            Assert.AreEqual("unknown", service.CreateSessionProgress(new(Epoch, Guid.NewGuid().ToString("D"))).Status);
            Assert.AreEqual("stale_epoch", service.CreateSessionProgress(new(Guid.NewGuid().ToString("D"), id)).Status);
        }
        finally
        {
            await service.CloseSessionsAsync();
            await service.CloseImportsAsync();
        }
    }

    [TestMethod]
    public async Task PrepareWorktree_MakesItWithoutWaiting_AndTheSessionWorksThere()
    {
        using var repository = await Repository.CreateAsync();
        var provider = new FixtureProvider();
        await using var host = await repository.HostAsync(provider);
        var project = await host.ProjectCatalog.UpsertFromPathAsync(repository.Root);
        var worktrees = new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions));
        var service = new WorkspaceService(host, Epoch, worktrees);
        try
        {
            var id = Guid.NewGuid().ToString("D");
            var prepare = new WorkspacePrepareWorktreeRequest(Epoch, project.Id, project.ProjectPath, null, id);
            var started = await service.PrepareWorktreeAsync(prepare, CancellationToken.None);
            Assert.IsTrue(started.Status is "preparing" or "ready", started.Status);
            Assert.AreEqual(project.Id, started.ProjectId);
            // The same identifier again is the same worktree.
            Assert.AreEqual(project.Id, (await service.PrepareWorktreeAsync(prepare, CancellationToken.None)).ProjectId);

            var ready = await ReadyAsync(service, id);
            Assert.AreEqual("ready", ready.Status, ready.Reason + " " + ready.Message);
            CollectionAssert.AreEqual(new[] { "worktree", "checkout" }, ready.Steps.Select(static step => step.Kind).ToArray());
            Assert.IsTrue(ready.Steps.All(static step => step.State == "done"));
            Assert.AreEqual(ready, JsonSerializer.Deserialize(JsonSerializer.Serialize(ready, DesktopJsonContext.Default.WorkspacePreparedWorktreeResponse),
                DesktopJsonContext.Default.WorkspacePreparedWorktreeResponse)! with { Steps = ready.Steps });
            Assert.HasCount(2, (await worktrees.ListAsync(repository.Root))!);

            // A worktree made ahead that no session took yet is not one to join: it goes when its page gives it up.
            var prepared = Path.Combine(host.CatalogOptions.WorktreesRoot, project.Slug, ready.Branch![GitWorktreeService.BranchPrefix.Length..]);
            Assert.IsTrue(Directory.Exists(prepared));
            // Its folder is given with it: a terminal and the code editor open there before the session starts.
            Assert.AreEqual(prepared, ready.Root);
            var join = new WorkspaceCreateSessionRequest(Epoch, "project", project.Id, project.ProjectPath, "Joined", null, Worktree: true, WorktreeFolder: prepared);
            var tooEarly = await service.CreateSessionAsync(join, CancellationToken.None);
            Assert.AreEqual(("worktree_failed", "existing_not_found", null), (tooEarly.Status, tooEarly.Reason, tooEarly.SessionId));

            // The session works in that worktree, and no other one is made.
            var request = new WorkspaceCreateSessionRequest(Epoch, "project", project.Id, project.ProjectPath, "Prepared", null, Worktree: true, PreparedWorktreeId: id);
            var created = await service.CreateSessionAsync(request, CancellationToken.None);
            Assert.AreEqual("ok", created.Status, created.Reason + " " + created.Message);
            // Once a session took it, it is a worktree like another: a second session joins it.
            Assert.AreEqual(prepared, created.WorktreePath);
            var joined = await service.CreateSessionAsync(join, CancellationToken.None);
            Assert.AreEqual(("ok", prepared), (joined.Status, joined.WorktreePath));
            Assert.AreEqual(ready.Branch, GitWorktreeService.BranchPrefix + Path.GetFileName(created.WorktreePath!));
            Assert.HasCount(2, (await worktrees.ListAsync(repository.Root))!);
            Assert.AreEqual("used", service.PreparedWorktreeState(new(Epoch, id)).Status);
            // A worktree is taken once: the next session gets one of its own.
            var next = await service.CreateSessionAsync(request with { Title = "Next" }, CancellationToken.None);
            Assert.AreEqual("ok", next.Status, next.Reason + " " + next.Message);
            Assert.AreNotEqual(created.WorktreePath, next.WorktreePath);
            Assert.HasCount(3, (await worktrees.ListAsync(repository.Root))!);
            Assert.AreEqual("used", service.DiscardWorktree(new(Epoch, id)).Status);

            // A worktree no session takes goes with its branch once it is discarded, also while git still makes it.
            var unused = Guid.NewGuid().ToString("D");
            await service.PrepareWorktreeAsync(prepare with { RequestId = unused }, CancellationToken.None);
            var early = Guid.NewGuid().ToString("D");
            await service.PrepareWorktreeAsync(prepare with { RequestId = early }, CancellationToken.None);
            Assert.AreEqual("discarded", service.DiscardWorktree(new(Epoch, early)).Status);
            var branch = (await ReadyAsync(service, unused)).Branch!;
            Assert.AreEqual("discarded", service.DiscardWorktree(new(Epoch, unused)).Status);
            // The worktree goes first and its branch after it: both are waited for.
            await WaitUntilAsync(async () => (await worktrees.ListAsync(repository.Root))?.Count == 3 && (await repository.GitAsync("branch", "--list", branch)).Trim().Length == 0);
            Assert.AreEqual("", (await repository.GitAsync("branch", "--list", branch)).Trim());
            // Neither a discarded worktree nor an unknown one is used: the session gets a new one.
            var instead = await service.CreateSessionAsync(request with { PreparedWorktreeId = unused }, CancellationToken.None);
            Assert.AreEqual("ok", instead.Status, instead.Reason + " " + instead.Message);
            Assert.AreNotEqual(branch, GitWorktreeService.BranchPrefix + Path.GetFileName(instead.WorktreePath!));

            // A discard that comes before its preparation is registered is kept: the worktree is never made.
            var gaveUp = Guid.NewGuid().ToString("D");
            var before = (await worktrees.ListAsync(repository.Root))!.Count;
            Assert.AreEqual("unknown", service.DiscardWorktree(new(Epoch, gaveUp)).Status);
            Assert.AreEqual("discarded", (await service.PrepareWorktreeAsync(prepare with { RequestId = gaveUp }, CancellationToken.None)).Status);
            Assert.AreEqual("discarded", service.PreparedWorktreeState(new(Epoch, gaveUp)).Status);
            Assert.HasCount(before, (await worktrees.ListAsync(repository.Root))!);

            // What a worktree is made for is checked as the creation of a session checks it.
            Assert.AreEqual("unknown", service.PreparedWorktreeState(new(Epoch, Guid.NewGuid().ToString("D"))).Status);
            Assert.AreEqual("stale_epoch", (await service.PrepareWorktreeAsync(prepare with { ExpectedHostEpoch = Guid.NewGuid().ToString("D") }, CancellationToken.None)).Status);
            Assert.AreEqual("invalid_scope", (await service.PrepareWorktreeAsync(prepare with { BaseBranch = "--force" }, CancellationToken.None)).Status);
            Assert.AreEqual("project_missing", (await service.PrepareWorktreeAsync(prepare with { RequestId = Guid.NewGuid().ToString("D"), ProjectPath = repository.Home }, CancellationToken.None)).Status);
            Assert.AreEqual("invalid_scope", (await service.CreateSessionAsync(request with { Worktree = false }, CancellationToken.None)).Status);
        }
        finally
        {
            await service.CloseSessionsAsync();
            await service.CloseImportsAsync();
        }

        static async Task<WorkspacePreparedWorktreeResponse> ReadyAsync(WorkspaceService service, string id)
        {
            WorkspacePreparedWorktreeResponse state = service.PreparedWorktreeState(new(Epoch, id));
            await WaitUntilAsync(() => Task.FromResult((state = service.PreparedWorktreeState(new(Epoch, id))).Status != "preparing"));
            return state;
        }

        static async Task WaitUntilAsync(Func<Task<bool>> done)
        {
            var until = Stopwatch.StartNew();
            while (!await done())
            {
                Assert.IsLessThan(60, until.Elapsed.TotalSeconds, "The worktree was not made in time.");
                await Task.Delay(50);
            }
        }
    }

    [TestMethod]
    public async Task PrepareWorktree_NoSessionTook_IsRemovedWhenTheWindowCloses()
    {
        using var repository = await Repository.CreateAsync();
        var provider = new FixtureProvider();
        await using var host = await repository.HostAsync(provider);
        var project = await host.ProjectCatalog.UpsertFromPathAsync(repository.Root);
        var worktrees = new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions));
        var service = new WorkspaceService(host, Epoch, worktrees);
        string? branch = null;
        try
        {
            var id = Guid.NewGuid().ToString("D");
            await service.PrepareWorktreeAsync(new(Epoch, project.Id, project.ProjectPath, null, id), CancellationToken.None);
            var until = Stopwatch.StartNew();
            WorkspacePreparedWorktreeResponse state;
            while ((state = service.PreparedWorktreeState(new(Epoch, id))).Status == "preparing")
            {
                Assert.IsLessThan(60, until.Elapsed.TotalSeconds, "The worktree was not made in time.");
                await Task.Delay(50);
            }

            Assert.AreEqual("ready", state.Status, state.Message);
            branch = state.Branch;
            Assert.HasCount(2, (await worktrees.ListAsync(repository.Root))!);
        }
        finally
        {
            await service.CloseSessionsAsync();
            await service.CloseImportsAsync();
        }

        // The window closed: the worktree no session took went with its branch, and nothing is prepared any more.
        Assert.HasCount(1, (await worktrees.ListAsync(repository.Root))!);
        Assert.AreEqual("", (await repository.GitAsync("branch", "--list", branch!)).Trim());
        Assert.AreEqual("closed", (await service.PrepareWorktreeAsync(new(Epoch, project.Id, project.ProjectPath, null, Guid.NewGuid().ToString("D")), CancellationToken.None)).Status);
    }

    [TestMethod]
    public async Task CreateSession_InANewWorktree_WhoseSubmoduleCannotBeCheckedOut_StartsWithAWarning()
    {
        using var repository = await Repository.CreateAsync();
        // A submodule whose repository is not where `.gitmodules` says: a commit of this repository stands for its own.
        repository.Write(".gitmodules", $"[submodule \"lib\"]\n\tpath = lib\n\turl = {Path.Combine(repository.Home, "no-such-repository").Replace('\\', '/')}\n");
        await repository.GitAsync("update-index", "--add", "--cacheinfo", "160000," + (await repository.GitAsync("rev-parse", "HEAD")).Trim() + ",lib");
        await repository.GitAsync("add", ".gitmodules");
        await repository.GitAsync("commit", "-q", "-m", "submodule");
        var provider = new FixtureProvider();
        await using var host = await repository.HostAsync(provider);
        var project = await host.ProjectCatalog.UpsertFromPathAsync(repository.Root);
        var service = new WorkspaceService(host, Epoch, new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions)));
        try
        {
            var id = Guid.NewGuid().ToString("D");
            var created = await service.CreateSessionAsync(new(Epoch, "project", project.Id, project.ProjectPath, "Submodules", null, Worktree: true, RequestId: id), CancellationToken.None);

            // The session works in the worktree, and the answer says what git said of the submodule.
            Assert.AreEqual("ok", created.Status, created.Reason + " " + created.Message);
            Assert.IsTrue(File.Exists(Path.Combine(created.WorktreePath!, "readme.md")));
            Assert.IsFalse(string.IsNullOrWhiteSpace(created.Warning));
            Assert.AreEqual(created, JsonSerializer.Deserialize(JsonSerializer.Serialize(created, DesktopJsonContext.Default.WorkspaceCreateSessionResponse), DesktopJsonContext.Default.WorkspaceCreateSessionResponse));
            var steps = service.CreateSessionProgress(new(Epoch, id)).Steps;
            CollectionAssert.AreEqual(new[] { "worktree", "checkout", "submodules", "session", "ready" }, steps.Select(static step => step.Kind).ToArray());
            Assert.IsTrue(steps.All(static step => step.State == "done"));
        }
        finally
        {
            await service.CloseSessionsAsync();
            await service.CloseImportsAsync();
        }
    }

    [TestMethod]
    public async Task Worktrees_OfAProjectReachedThroughALink_HaveTheOneTheProjectLivesIn()
    {
        using var repository = await Repository.CreateAsync();
        var main = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var tree = await repository.Worktrees.CreateAsync(main);
        Assert.AreEqual(GitWorktreeService.Ok, tree.Status, tree.Message);
        var link = tree.Root + "-link";
        try
        {
            Directory.CreateSymbolicLink(link, tree.Root!);
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() && exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("Links cannot be made here.");
        }

        var project = await repository.Projects.UpsertFromPathAsync(link);
        var service = repository.Service(() => []);

        var list = await service.ListAsync(new(Epoch, project.Id), default);

        Assert.AreEqual(tree.Root, list.Worktrees.Single(static worktree => worktree.Project).Path);
        Assert.AreEqual("main", (await service.RemoveAsync(new(Epoch, project.Id, tree.Root), default)).Status, "The folder of the project is not removed.");
        Assert.IsTrue(Directory.Exists(tree.Root));
    }

    [TestMethod]
    public async Task Worktrees_AreListedAndRemoved_UnlessASessionIsAtWorkInThem()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var busy = new List<SessionWorkFolder>();
        var service = repository.Service(() => [.. busy]);
        var first = await repository.Worktrees.CreateAsync(project);
        var second = await repository.Worktrees.CreateAsync(project);
        Assert.AreEqual((GitWorktreeService.Ok, GitWorktreeService.Ok), (first.Status, second.Status));

        var list = await service.ListAsync(new(Epoch, project.Id), default);

        Assert.AreEqual(("ok", project.Id, Path.Combine(repository.Options.WorktreesRoot, project.Slug)), (list.Status, list.ProjectId, list.NewFolder));
        Assert.AreEqual(list.Worktrees.Length, JsonSerializer.Deserialize(JsonSerializer.Serialize(list, DesktopJsonContext.Default.WorktreesListResponse), DesktopJsonContext.Default.WorktreesListResponse)!.Worktrees.Length);
        // The folder of the project first: it is the one that is not removed.
        Assert.AreEqual(new WorktreeItem(repository.Root, Path.GetFileName(repository.Root), "main", list.Worktrees[0].Head, true, false, false, repository.Root, false, Project: true), list.Worktrees[0]);
        Assert.AreEqual(7, list.Worktrees[0].Head!.Length);
        // The worktrees follow, in the order of git: by their folders.
        Assert.AreEqual(new WorktreeItem(first.Root!, first.Name!, first.Branch, list.Worktrees[0].Head, false, false, false, first.Root!, false),
            list.Worktrees.Single(worktree => worktree.Path == first.Root));
        CollectionAssert.AreEqual(new[] { first.Root, second.Root }.Order(StringComparer.Ordinal).ToArray(), list.Worktrees.Skip(1).Select(static worktree => worktree.Path).ToArray());

        // A session at work in a worktree keeps it: neither removed nor moved to another branch.
        busy.Add(new("session-1", Path.Combine(first.Root!, "src"), true));
        var working = await service.ListAsync(new(Epoch, project.Id), default);
        CollectionAssert.AreEqual(new[] { first.Root }, working.Worktrees.Where(static worktree => worktree.Busy).Select(static worktree => worktree.Path).ToArray());
        Assert.AreEqual(new WorktreeChangeResponse("in_use"), await service.RemoveAsync(new(Epoch, project.Id, first.Root, Force: true), default));
        Assert.AreEqual(new WorktreeChangeResponse("in_use"), await service.SwitchAsync(new(Epoch, project.Id, first.Root, "main-2", Create: true), default));
        Assert.IsTrue((await service.BranchesAsync(new(Epoch, project.Id, first.Root), default)).Busy);
        Assert.IsFalse((await service.BranchesAsync(new(Epoch, project.Id), default)).Busy);
        Assert.IsTrue(Directory.Exists(first.Root));
        busy.Clear();

        // What is not committed is not thrown away without being asked for.
        File.WriteAllText(Path.Combine(first.Root!, "draft.txt"), "not committed");
        Assert.AreEqual(new WorktreeChangeResponse("dirty"), await service.RemoveAsync(new(Epoch, project.Id, first.Root), default));
        Assert.IsTrue(Directory.Exists(first.Root));
        var removed = await service.RemoveAsync(new(Epoch, project.Id, first.Root, Force: true), default);
        Assert.AreEqual(new WorktreeChangeResponse("ok"), removed);
        Assert.AreEqual(removed, JsonSerializer.Deserialize(JsonSerializer.Serialize(removed, DesktopJsonContext.Default.WorktreeChangeResponse), DesktopJsonContext.Default.WorktreeChangeResponse));
        Assert.IsFalse(Directory.Exists(first.Root));

        // A branch that holds commits of its own stays when its worktree goes.
        File.WriteAllText(Path.Combine(second.Root!, "work.txt"), "work");
        await repository.GitInAsync(second.Root!, "add", "-A");
        await repository.GitInAsync(second.Root!, "commit", "-q", "-m", "work");
        Assert.AreEqual(new WorktreeChangeResponse("ok", null, second.Branch), await service.RemoveAsync(new(Epoch, project.Id, second.Root), default));
        Assert.HasCount(1, (await service.ListAsync(new(Epoch, project.Id), default)).Worktrees);

        // Only a worktree of the project's repository is removed, and never the folder of the project.
        Assert.AreEqual("main", (await service.RemoveAsync(new(Epoch, project.Id, repository.Root, Force: true), default)).Status);
        Assert.AreEqual("not_worktree", (await service.RemoveAsync(new(Epoch, project.Id, repository.Home, Force: true), default)).Status);
        Assert.AreEqual("invalid_request", (await service.RemoveAsync(new(Epoch, project.Id, "relative/folder"), default)).Status);
        Assert.AreEqual("stale_epoch", (await service.RemoveAsync(new("other", project.Id, repository.Root), default)).Status);
        Assert.AreEqual("unknown_project", (await service.ListAsync(new(Epoch, "missing"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.ListAsync(new(Epoch, null), default)).Status);
        Assert.AreEqual("unavailable", (await new WorktreesService().ListAsync(new(Epoch, project.Id), default)).Status);
        var plain = await repository.Projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(repository.Home, "plain")).FullName);
        Assert.AreEqual("not_repository", (await service.ListAsync(new(Epoch, plain.Id), default)).Status);
        Assert.IsTrue(Directory.Exists(repository.Root));
    }

    [TestMethod]
    public async Task Worktrees_SayWhenTheFolderOfASubProjectIsNotInThem()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var tree = await repository.Worktrees.CreateAsync(project);
        Assert.AreEqual(GitWorktreeService.Ok, tree.Status);
        // A folder of the project folder that no commit holds: the worktree, made from a commit, does not have it.
        var sub = await repository.Projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(repository.Root, "tools")).FullName);
        var service = repository.Service(static () => []);

        var list = await service.ListAsync(new(Epoch, sub.Id), default);

        Assert.AreEqual("ok", list.Status);
        var item = list.Worktrees.Single(worktree => worktree.Path == tree.Root);
        Assert.AreEqual((Path.Combine(tree.Root!, "tools"), true), (item.Folder, item.FolderMissing));
        Assert.IsFalse(list.Worktrees.Single(static worktree => worktree.Project).FolderMissing);
        Assert.IsTrue(JsonSerializer.Deserialize(JsonSerializer.Serialize(list, DesktopJsonContext.Default.WorktreesListResponse), DesktopJsonContext.Default.WorktreesListResponse)!
            .Worktrees.Single(worktree => worktree.Path == tree.Root).FolderMissing);
        // Once the folder is there, the checkout is a place to work in; for the project of the whole repository it always is.
        Directory.CreateDirectory(item.Folder);
        Assert.IsFalse((await service.ListAsync(new(Epoch, sub.Id), default)).Worktrees.Any(static worktree => worktree.FolderMissing));
        Assert.IsFalse((await service.ListAsync(new(Epoch, project.Id), default)).Worktrees.Any(static worktree => worktree.FolderMissing));
    }

    [TestMethod]
    public async Task WorktreeInsideTheRepository_IsACheckoutOfItsOwn()
    {
        using var repository = await Repository.CreateAsync();
        repository.Config.SaveGlobalWorktreeSettings(WorktreeSettings.ProjectName, null);
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var busy = new List<SessionWorkFolder>();
        var service = repository.Service(() => [.. busy]);
        var nested = await repository.Worktrees.CreateAsync(project);
        Assert.AreEqual(Path.Combine(repository.Root, ".alta", "worktrees", nested.Name!), nested.Root);

        // A session at work in the worktree is not at work in the folder of the project that holds it, nor the other way round.
        busy.Add(new("session-1", nested.Folder!, true));
        CollectionAssert.AreEqual(new[] { false, true }, (await service.ListAsync(new(Epoch, project.Id), default)).Worktrees.Select(static worktree => worktree.Busy).ToArray());
        Assert.AreEqual("ok", (await service.SwitchAsync(new(Epoch, project.Id, null, "topic", Create: true), default)).Status);
        busy[0] = new("session-2", repository.Root, false);
        CollectionAssert.AreEqual(new[] { true, false }, (await service.ListAsync(new(Epoch, project.Id), default)).Worktrees.Select(static worktree => worktree.Busy).ToArray());
        Assert.AreEqual("in_use", (await service.SwitchAsync(new(Epoch, project.Id, null, "main"), default)).Status);
        Assert.AreEqual("ok", (await service.RemoveAsync(new(Epoch, project.Id, nested.Root), default)).Status);
    }

    [TestMethod]
    public async Task ProjectBelowTheRepositoryRoot_NamesItsOwnFolderInEachCheckout()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("src/app/main.txt", "app");
        await repository.CommitAsync("app");
        var project = await repository.Projects.UpsertFromPathAsync(Path.Combine(repository.Root, "src", "app"));
        var service = repository.Service(static () => []);
        var created = await repository.Worktrees.CreateAsync(project);

        var list = await service.ListAsync(new(Epoch, project.Id), default);

        // What a request names to read a checkout is the folder of the project in it.
        Assert.AreEqual((repository.Root, true, project.ProjectPath), (list.Worktrees[0].Path, list.Worktrees[0].Main, list.Worktrees[0].Folder));
        Assert.AreEqual((created.Root, false, Path.Combine(created.Root!, "src", "app")), (list.Worktrees[1].Path, list.Worktrees[1].Main, list.Worktrees[1].Folder));
        Assert.AreEqual(created.Folder, list.Worktrees[1].Folder);
        Assert.AreEqual("ok", (await service.BranchesAsync(new(Epoch, project.Id, created.Folder), default)).Status);
        Assert.AreEqual("ok", (await service.RemoveAsync(new(Epoch, project.Id, created.Folder), default)).Status);
    }

    [TestMethod]
    public async Task Branches_AreListedAndACheckoutMovesToOne()
    {
        using var repository = await Repository.CreateAsync();
        await repository.GitAsync("branch", "feature");
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var service = repository.Service(static () => []);
        var created = await repository.Worktrees.CreateAsync(project);

        var branches = await service.BranchesAsync(new(Epoch, project.Id), default);

        Assert.AreEqual("ok", branches.Status);
        Assert.AreEqual(branches.Branches.Length, JsonSerializer.Deserialize(JsonSerializer.Serialize(branches, DesktopJsonContext.Default.WorktreeBranchesResponse), DesktopJsonContext.Default.WorktreeBranchesResponse)!.Branches.Length);
        Assert.AreEqual(new WorktreeBranch("main", true, false, repository.Root, Path.GetFileName(repository.Root)), branches.Branches.Single(static branch => branch.Name == "main"));
        Assert.AreEqual(new WorktreeBranch("feature", false, false, null, null), branches.Branches.Single(static branch => branch.Name == "feature"));
        // A branch is used by one checkout at a time: the one that has it is named.
        Assert.AreEqual(new WorktreeBranch(created.Branch!, false, false, created.Root, created.Name), branches.Branches.Single(branch => branch.Name == created.Branch));
        Assert.AreEqual(created.Branch, (await service.BranchesAsync(new(Epoch, project.Id, created.Root), default)).Branches.Single(static branch => branch.Current).Name);

        Assert.AreEqual(new WorktreeChangeResponse("ok"), await service.SwitchAsync(new(Epoch, project.Id, created.Root, "feature"), default));
        Assert.AreEqual("feature", (await service.ListAsync(new(Epoch, project.Id), default)).Worktrees[1].Branch);
        Assert.AreEqual("ok", (await service.SwitchAsync(new(Epoch, project.Id, null, "topic/new", Create: true), default)).Status);
        Assert.AreEqual("topic/new", (await service.ListAsync(new(Epoch, project.Id), default)).Worktrees[0].Branch);

        // What git refuses comes back with what it said; what is no name is never handed to it.
        var taken = await service.SwitchAsync(new(Epoch, project.Id, null, "feature"), default);
        Assert.AreEqual("failed", taken.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(taken.Message));
        Assert.AreEqual("not_found", (await service.SwitchAsync(new(Epoch, project.Id, null, "nowhere"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.SwitchAsync(new(Epoch, project.Id, null, "--force"), default)).Status);
        // Only a checkout of the project's repository is moved.
        using var other = await Repository.CreateAsync();
        Assert.AreEqual("not_worktree", (await service.SwitchAsync(new(Epoch, project.Id, other.Root, "main"), default)).Status);
        Assert.AreEqual("not_worktree", (await service.BranchesAsync(new(Epoch, project.Id, Path.Combine(repository.Home, "nowhere")), default)).Status);
    }

    [TestMethod]
    public async Task BranchesAndDiffShow_UseTheSelectedRepositoryBelowAProject()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Home);
        var busy = new List<SessionWorkFolder> { new("session", repository.Home, false) };
        var service = repository.Service(() => busy);
        var branches = await service.BranchesAsync(new(Epoch, project.Id, repository.Root), default);
        Assert.IsTrue(branches.Busy);
        Assert.AreEqual("main", branches.Branches.Single(branch => branch.Current).Name);
        Assert.AreEqual("in_use", (await service.SwitchAsync(new(Epoch, project.Id, repository.Root, "topic", Create: true), default)).Status);
        busy.Clear();
        Assert.AreEqual("ok", (await service.SwitchAsync(new(Epoch, project.Id, repository.Root, "topic", Create: true), default)).Status);

        var changes = new DesktopChangesView();
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, new AltaServiceCollection().Add(registry).Add(repository.Projects).Add<IAltaChangesView>(changes));
        var shown = new List<ProjectGitShowEvent>();
        using var watching = changes.Watch(shown.Add);
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "s", SourceProjectId = project.Id };
        var result = await dispatcher.InvokeAsync(["diff", "show", "--file", "repository/readme.md"], caller: session, cwd: repository.Home);
        Assert.AreEqual(AltaExitCodes.Success, result.ExitCode, result.Stdout);
        Assert.AreEqual(new ProjectGitShowEvent(project.Id, "readme.md", repository.Root), shown.Single());
    }

    [TestMethod]
    public async Task AltaCommands_OfASessionInAWorktree_ShowItsChanges_AndLeaveTheEditorToTheProject()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var created = await repository.Worktrees.CreateAsync(project);
        var changes = new DesktopChangesView();
        var editor = new DesktopEditorView();
        var services = new AltaServiceCollection().Add(repository.Projects).Add<IAltaChangesView>(changes).Add<IAltaEditorView>(editor);
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, services);
        services.Add(registry).Add(dispatcher);
        var session = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "s", SourceProjectId = project.Id };
        var shown = new List<ProjectGitShowEvent>();
        using var watching = changes.Watch(shown.Add);
        var opened = 0;
        using var editing = editor.Watch(_ => opened++);

        // The commands of a session run where the session works: in its worktree, its changes are those of the worktree.
        Assert.AreEqual(AltaExitCodes.Success, (await dispatcher.InvokeAsync(["diff", "show", "--file", "readme.md"], caller: session, cwd: created.Folder)).ExitCode);
        Assert.AreEqual(AltaExitCodes.Success, (await dispatcher.InvokeAsync(["diff", "show"], caller: session, cwd: repository.Root)).ExitCode);
        // A project that is named is shown as it is, and a folder that is no checkout of the repository is not a worktree.
        Assert.AreEqual(AltaExitCodes.Success, (await dispatcher.InvokeAsync(["diff", "show", "--project", project.Id], caller: session, cwd: created.Folder)).ExitCode);
        Assert.AreEqual(AltaExitCodes.Success, (await dispatcher.InvokeAsync(["diff", "show"], caller: session, cwd: repository.Home)).ExitCode);
        CollectionAssert.AreEqual(new ProjectGitShowEvent[] { new(project.Id, "readme.md", created.Folder), new(project.Id, null), new(project.Id, null), new(project.Id, null) }, shown);

        // The code editor shows the folder of the project: the files of a worktree are not shown under its names.
        var refused = await dispatcher.InvokeAsync(["editor", "open", "--file", "readme.md"], caller: session, cwd: created.Folder);
        Assert.AreEqual(AltaExitCodes.Unsupported, refused.ExitCode);
        StringAssert.Contains(refused.Stdout + refused.Stderr, "editor.worktree");
        Assert.AreEqual(0, opened);
        Assert.AreEqual(AltaExitCodes.Success, (await dispatcher.InvokeAsync(["editor", "open", "--file", "readme.md"], caller: session, cwd: repository.Root)).ExitCode);
        Assert.AreEqual(AltaExitCodes.Success, (await dispatcher.InvokeAsync(["editor", "open", "--file", "readme.md", "--project", project.Id], caller: session, cwd: created.Folder)).ExitCode);
        Assert.AreEqual(2, opened);
    }

    [TestMethod]
    public async Task Settings_ChooseWhereNewWorktreesGo()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var service = repository.Service(static () => []);
        var custom = Path.Combine(repository.Home, "trees");
        File.WriteAllText(repository.Options.ConfigPath, "[chat]\ndefault_provider = \"codex\"\n");

        Assert.AreEqual(new WorktreeSettingsResponse("ok", "global", null, repository.Options.WorktreesRoot), await service.SettingsAsync(new(Epoch), default));

        var saved = await service.SaveSettingsAsync(new(Epoch, "custom", custom), default);
        Assert.AreEqual(new WorktreeSettingsResponse("ok", "custom", custom, repository.Options.WorktreesRoot), saved);
        Assert.AreEqual(saved, JsonSerializer.Deserialize(JsonSerializer.Serialize(saved, DesktopJsonContext.Default.WorktreeSettingsResponse), DesktopJsonContext.Default.WorktreeSettingsResponse));
        Assert.AreEqual(Path.Combine(custom, project.Slug), (await service.ListAsync(new(Epoch, project.Id), default)).NewFolder);
        StringAssert.Contains(File.ReadAllText(repository.Options.ConfigPath), "default_provider = \"codex\"");

        // Inside each project, where git ignores them; the folder that was chosen is kept for the next time.
        Assert.AreEqual(new WorktreeSettingsResponse("ok", "project", custom, repository.Options.WorktreesRoot), await service.SaveSettingsAsync(new(Epoch, "project", custom), default));
        Assert.AreEqual(Path.Combine(repository.Root, ".alta", "worktrees"), (await service.ListAsync(new(Epoch, project.Id), default)).NewFolder);
        Assert.AreEqual("global", (await service.SaveSettingsAsync(new(Epoch, "global", null), default)).Location);

        // A place of the user's own needs a folder, an absolute one.
        foreach (var (location, folder) in new (string?, string?)[] { ("custom", null), ("custom", "relative/trees"), ("elsewhere", custom), (null, custom) })
            Assert.AreEqual(("invalid_request", "global"), await Save(location, folder), $"{location} {folder}");
        Assert.AreEqual("stale_epoch", (await service.SaveSettingsAsync(new("other", "project", null), default)).Status);
        Assert.AreEqual("unavailable", (await new WorktreesService().SettingsAsync(new(Epoch), default)).Status);

        async Task<(string, string?)> Save(string? location, string? folder)
        {
            var reply = await service.SaveSettingsAsync(new(Epoch, location, folder), default);
            return (reply.Status, reply.Location);
        }
    }

    [TestMethod]
    public void Snapshot_DescribesEachWorktreeOnce_AndTheNextSnapshotAgain()
    {
        var created = new DateTimeOffset(2026, 10, 7, 9, 0, 0, TimeSpan.Zero);
        AgentSessionMetadata Session(string id, string worktree) => new(id, created, created, id, WorkspacePath: "/work/app", ProviderKey: "codex", WorktreePath: worktree);
        var sessions = new[] { Session("a", "/trees/app/heron"), Session("b", "/trees/app/heron"), Session("c", "/trees/app/denali") };
        var seen = new List<string>();
        (string, string, bool) Describe(string folder) { seen.Add(folder); return (folder, Path.GetFileName(folder), false); }

        var first = WorkspaceService.ProjectSnapshot([], sessions, worktree: WorkspaceService.DescribeWorktreesOnce(Describe));
        CollectionAssert.AreEquivalent(new[] { "/trees/app/heron", "/trees/app/denali" }, seen);
        Assert.IsTrue(first.Sessions.Where(static session => session.WorktreePath == "/trees/app/heron").All(static session => session.WorktreeName == "heron"));
        // Nothing is kept from one snapshot to the next: a folder removed in between is seen at once.
        WorkspaceService.ProjectSnapshot([], sessions, worktree: WorkspaceService.DescribeWorktreesOnce(Describe));
        Assert.HasCount(4, seen);
    }

    [TestMethod]
    public void Snapshot_NamesTheWorktreeASessionRecords()
    {
        var created = new DateTimeOffset(2026, 10, 7, 9, 0, 0, TimeSpan.Zero);
        AgentSessionMetadata Session(string id, string? worktree) => new(id, created, created, id, WorkspacePath: "/work/app", ProviderKey: "codex", WorktreePath: worktree);
        var projects = new[] { new ProjectDescriptor { Id = "p", Slug = "app", Name = "App", DisplayName = "App", ProjectPath = "/work/app" } };
        var seen = new List<string>();

        var snapshot = WorkspaceService.ProjectSnapshot(projects,
            [Session("plain", null), Session("blank", " "), Session("tree", "/trees/app/quiet-heron/src"), Session("gone", "/trees/app/amber-denali"), Session("odd", "/trees/\u0001")],
            worktree: folder => { seen.Add(folder); return folder.EndsWith("src", StringComparison.Ordinal) ? ("/trees/app/quiet-heron", "quiet-heron", false) : (folder, "amber-denali", true); });

        WorkspaceSession Row(string id) => snapshot.Sessions.Single(session => session.Id == id);
        Assert.AreEqual((null, null, null, false), (Row("plain").WorktreePath, Row("plain").WorktreeRoot, Row("plain").WorktreeName, Row("plain").WorktreeMissing));
        Assert.IsNull(Row("blank").WorktreePath);
        Assert.AreEqual(("/trees/app/quiet-heron/src", "/trees/app/quiet-heron", "quiet-heron", false), (Row("tree").WorktreePath, Row("tree").WorktreeRoot, Row("tree").WorktreeName, Row("tree").WorktreeMissing));
        Assert.AreEqual(("/trees/app/amber-denali", "/trees/app/amber-denali", "amber-denali", true), (Row("gone").WorktreePath, Row("gone").WorktreeRoot, Row("gone").WorktreeName, Row("gone").WorktreeMissing));
        // The session belongs to the folder it records, whatever checkout it works in.
        Assert.IsTrue(snapshot.Sessions.All(static session => session.WorkspacePath == "/work/app"));
        // A folder with a character that is none of a path is not looked at.
        Assert.IsNull(Row("odd").WorktreePath);
        CollectionAssert.AreEquivalent(new[] { "/trees/app/quiet-heron/src", "/trees/app/amber-denali" }, seen);
    }

    [TestMethod]
    public async Task DescribeWorktree_FindsTheCheckoutOfAFolder_AndSaysWhenItIsGone()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("src/app/main.txt", "app");
        await repository.CommitAsync("app");
        var project = await repository.Projects.UpsertFromPathAsync(Path.Combine(repository.Root, "src", "app"));
        var created = await repository.Worktrees.CreateAsync(project);

        // The session of a project below the root works below the root of its worktree: the worktree is named, not that folder.
        Assert.AreEqual((created.Root!, created.Name!, false), WorkspaceService.DescribeWorktree(created.Folder!));
        Repository.Delete(created.Root!);
        // A folder that is gone is in no checkout: it is not taken for one of another.
        Assert.AreEqual((created.Folder!, "app", true), WorkspaceService.DescribeWorktree(created.Folder!));
    }

    [TestMethod]
    public async Task Inventory_ListsEveryCheckoutGitKnows_WhetherASessionRecordsItOrNot()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var used = await repository.Worktrees.CreateAsync(project);
        // The session that made this one was deleted: nothing of the catalog records it, and it is on the disk all the same.
        var orphan = await repository.Worktrees.CreateAsync(project);
        var stale = await repository.Worktrees.CreateAsync(project);
        Repository.Delete(stale.Root!);
        var inside = Directory.CreateDirectory(Path.Combine(used.Root!, "src")).FullName;
        var day = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        var sessions = new List<AgentSessionMetadata>
        {
            Recorded("in-project", day, repository.Root),
            Recorded("older", day.AddDays(1), repository.Root, used.Root),
            Recorded("newer", day.AddDays(2), repository.Root, inside),
            Recorded("of-stale", day.AddDays(3), repository.Root, stale.Root),
            // Neither a folder outside the repository nor a worktree that is gone from inside it is taken for a checkout that is there.
            Recorded("elsewhere", day.AddDays(4), repository.Home),
            Recorded("removed-inside", day.AddDays(5), repository.Root, Path.Combine(repository.Root, ".alta", "worktrees", "gone")),
            Recorded("odd", day.AddDays(6), repository.Root, "relative\u0001folder"),
        };
        var busy = new List<SessionWorkFolder>();
        var service = repository.Manager(() => [.. busy], () => sessions);

        var inventory = await service.InventoryAsync(new(Epoch, project.Id), default);

        Assert.AreEqual(("ok", project.Id, true, false), (inventory.Status, inventory.ProjectId, inventory.SessionsKnown, inventory.Truncated));
        WorktreeInventoryItem Item(WorktreeInventoryResponse response, string path) => response.Worktrees.Single(worktree => worktree.Path == path);
        string[] Ids(WorktreeInventoryItem item) => [.. item.Sessions.Select(static session => session.Id)];
        Assert.AreEqual(repository.Root, inventory.Worktrees[0].Path);
        CollectionAssert.AreEquivalent(new[] { repository.Root, used.Root, orphan.Root, stale.Root }, inventory.Worktrees.Select(static worktree => worktree.Path).ToArray());
        // The folder of the project is the checkout that is never removed.
        var main = inventory.Worktrees[0];
        Assert.AreEqual((true, true, "main", false, false, "main", repository.Root), (main.Main, main.Project, main.Protection, main.Missing, main.Busy, main.Branch, main.Folder));
        CollectionAssert.AreEqual(new[] { "in-project" }, Ids(main));
        Assert.AreEqual((1, (DateTimeOffset?)day), (main.SessionCount, main.LastUsedAt));
        // A worktree is last used when the most recent session that records it was: the one in a folder inside it counts.
        var first = Item(inventory, used.Root!);
        Assert.AreEqual((false, false, false, false, used.Branch, used.Root, 7), (first.Main, first.Project, first.Locked, first.Missing, first.Branch, first.Folder, first.Head!.Length));
        CollectionAssert.AreEqual(new[] { "newer", "older" }, Ids(first));
        Assert.AreEqual((2, (DateTimeOffset?)day.AddDays(2), "newer", false), (first.SessionCount, first.LastUsedAt, first.Sessions[0].Title, first.Sessions[0].Running));
        // What sessions recorded in the past does not say that a checkout is in use: nothing protects it.
        Assert.AreEqual((false, null), (first.Busy, first.Protection));
        // A worktree no session records is listed like the others, and when it was last used is not known.
        var second = Item(inventory, orphan.Root!);
        Assert.AreEqual((false, false, null, 0, null, 0), (second.Missing, second.Busy, second.Protection, second.SessionCount, second.LastUsedAt, second.Sessions.Length));
        // One whose folder is gone is still what git lists: it is shown as such, with the session that records it.
        var third = Item(inventory, stale.Root!);
        Assert.AreEqual((true, false, null, 1, (DateTimeOffset?)day.AddDays(3)), (third.Missing, third.Busy, third.Protection, third.SessionCount, third.LastUsedAt));
        CollectionAssert.AreEqual(new[] { "of-stale" }, Ids(third));
        var wire = JsonSerializer.Deserialize(JsonSerializer.Serialize(inventory, DesktopJsonContext.Default.WorktreeInventoryResponse), DesktopJsonContext.Default.WorktreeInventoryResponse)!;
        Assert.AreEqual((inventory.Status, inventory.SessionsKnown, inventory.Worktrees.Length), (wire.Status, wire.SessionsKnown, wire.Worktrees.Length));
        Assert.AreEqual(first.Sessions[0], Item(wire, used.Root!).Sessions[0]);
        Assert.AreEqual((first.Protection, first.LastUsedAt, first.SessionCount), (Item(wire, used.Root!).Protection, Item(wire, used.Root!).LastUsedAt, Item(wire, used.Root!).SessionCount));

        // A session at work protects its checkout, also one the catalog does not list yet; the session that runs is named first.
        busy.Add(new("older", used.Root!, true));
        busy.Add(new("not-listed", Path.Combine(orphan.Root!, "anywhere"), true));
        var working = await service.InventoryAsync(new(Epoch, project.Id), default);
        Assert.AreEqual((true, "in_use"), (Item(working, used.Root!).Busy, Item(working, used.Root!).Protection));
        CollectionAssert.AreEqual(new[] { ("older", true), ("newer", false) }, Item(working, used.Root!).Sessions.Select(static session => (session.Id, session.Running)).ToArray());
        Assert.AreEqual((true, "in_use", 0), (Item(working, orphan.Root!).Busy, Item(working, orphan.Root!).Protection, Item(working, orphan.Root!).SessionCount));
        Assert.AreEqual((false, "main"), (working.Worktrees[0].Busy, working.Worktrees[0].Protection));
        busy.Clear();

        // What git keeps locked is not removed here.
        await repository.GitAsync("worktree", "lock", orphan.Root!);
        var locked = Item(await service.InventoryAsync(new(Epoch, project.Id), default), orphan.Root!);
        Assert.AreEqual((true, "locked"), (locked.Locked, locked.Protection));
        await repository.GitAsync("worktree", "unlock", orphan.Root!);

        // A few sessions are named for a checkout; how many record it is said.
        sessions.AddRange(Enumerable.Range(0, 7).Select(index => Recorded("more-" + index, day.AddDays(10 + index), repository.Root, used.Root)));
        var many = Item(await service.InventoryAsync(new(Epoch, project.Id), default), used.Root!);
        Assert.AreEqual((WorktreesService.MaximumSessionsPerCheckout, 9, (DateTimeOffset?)day.AddDays(16), "more-6"), (many.Sessions.Length, many.SessionCount, many.LastUsedAt, many.Sessions[0].Id));

        // A catalog that cannot be read hides no checkout: only who used them is not known.
        var unread = await repository.Manager(static () => [], static () => throw new IOException("The catalog is locked.")).InventoryAsync(new(Epoch, project.Id), default);
        Assert.AreEqual(("ok", false, 4), (unread.Status, unread.SessionsKnown, unread.Worktrees.Length));
        Assert.IsTrue(unread.Worktrees.All(static worktree => worktree.SessionCount == 0 && worktree.LastUsedAt is null));
        var unnamed = await repository.Service(static () => []).InventoryAsync(new(Epoch, project.Id), default);
        Assert.AreEqual(("ok", false, 4), (unnamed.Status, unnamed.SessionsKnown, unnamed.Worktrees.Length));

        Assert.AreEqual("stale_epoch", (await service.InventoryAsync(new("other", project.Id), default)).Status);
        Assert.AreEqual("unknown_project", (await service.InventoryAsync(new(Epoch, "missing"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.InventoryAsync(new(Epoch, null), default)).Status);
        Assert.AreEqual("unavailable", (await new WorktreesService().InventoryAsync(new(Epoch, project.Id), default)).Status);
        var plain = await repository.Projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(repository.Home, "plain")).FullName);
        Assert.AreEqual("not_repository", (await service.InventoryAsync(new(Epoch, plain.Id), default)).Status);
    }

    [TestMethod]
    public async Task AWorktreeThatHoldsAnotherWorktree_IsNotRemoved_AndTheWindowSaysWhy()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var outer = Path.Combine(repository.Home, "outer");
        await repository.GitAsync("worktree", "add", "-q", "-b", "outer", outer);
        // A worktree inside its folder, which git ignores there: the outer one looks clean.
        Directory.CreateDirectory(Path.Combine(outer, "nested"));
        File.AppendAllText(Path.Combine(repository.Root, ".git", "info", "exclude"), "nested/\n");
        var inner = Path.Combine(outer, "nested", "inner");
        await repository.GitAsync("worktree", "add", "-q", "-b", "inner", inner);
        File.WriteAllText(Path.Combine(inner, "work.txt"), "not committed");
        var service = repository.Manager(static () => [], static () => []);

        var listed = await service.ListAsync(new(Epoch, project.Id), default);
        var inventory = await service.InventoryAsync(new(Epoch, project.Id), default);
        var removed = await service.RemoveAsync(new(Epoch, project.Id, outer), default);
        var many = await service.RemoveManyAsync(new(Epoch, project.Id, [outer]), default);

        Assert.AreEqual((true, false), (listed.Worktrees.Single(item => item.Path == outer).HoldsWorktree, listed.Worktrees.Single(item => item.Path == inner).HoldsWorktree));
        Assert.AreEqual(("holds_worktree", null as string), (inventory.Worktrees.Single(item => item.Path == outer).Protection, inventory.Worktrees.Single(item => item.Path == inner).Protection));
        Assert.AreEqual("holds_worktree", removed.Status);
        Assert.AreEqual("holds_worktree", many.Results.Single().Status);
        Assert.IsTrue(File.Exists(Path.Combine(inner, "work.txt")));
    }

    [TestMethod]
    public async Task Inventory_TakesTheSessionsAtWork_BeforeItReadsTheCatalog()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var used = await repository.Worktrees.CreateAsync(project);
        var busy = new List<SessionWorkFolder>();
        // A session starts while the catalog is read: the inventory says what was at work when it was asked.
        var service = repository.Manager(() => [.. busy], () =>
        {
            busy.Add(new("late", used.Root!, true));
            return [];
        });

        var inventory = await service.InventoryAsync(new(Epoch, project.Id), default);

        var item = inventory.Worktrees.Single(worktree => worktree.Path == used.Root);
        Assert.AreEqual((false, null as string), (item.Busy, item.Protection));
    }

    [TestMethod]
    public async Task Inventory_FindsTheCheckoutsAtWork_BeforeItReadsTheCatalog()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var worktree = (await repository.Worktrees.CreateAsync(project)).Root!;
        var sub = Directory.CreateDirectory(Path.Combine(worktree, "sub")).FullName;
        var busy = new List<SessionWorkFolder> { new("working", sub, true) };
        // While the catalog is read, a repository of its own appears in the folder the session works in.
        var service = repository.Manager(() => [.. busy], () =>
        {
            Directory.CreateDirectory(Path.Combine(sub, ".git"));
            return [];
        });

        var item = (await service.InventoryAsync(new(Epoch, project.Id), default)).Worktrees.Single(listed => listed.Path == worktree);

        Assert.AreEqual((true, "in_use"), (item.Busy, item.Protection));
    }

    [TestMethod]
    public async Task ASessionAtWorkInAFolderThatBecameALink_KeepsItsWorktreeBusy_AndTheWorktreeStays()
    {
        TestLinks.RequireSymbolicLinks();
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var worktree = (await repository.Worktrees.CreateAsync(project)).Root!;
        var sub = Directory.CreateDirectory(Path.Combine(worktree, "sub")).FullName;
        var busy = new List<SessionWorkFolder> { new("working", sub, true) };
        // The folder the session works in is renamed, and a link to a folder outside the repository takes its name.
        Directory.Move(sub, Path.Combine(worktree, "sub-moved"));
        Directory.CreateSymbolicLink(sub, Directory.CreateDirectory(Path.Combine(repository.Home, "outside")).FullName);
        var service = repository.Manager(() => [.. busy], static () => []);

        var item = (await service.InventoryAsync(new(Epoch, project.Id), default)).Worktrees.Single(listed => listed.Path == worktree);
        var removed = await service.RemoveAsync(new(Epoch, project.Id, worktree, Force: true), default);
        var many = await service.RemoveManyAsync(new(Epoch, project.Id, [worktree], Discard: [worktree]), default);

        Assert.AreEqual((true, "in_use"), (item.Busy, item.Protection));
        Assert.AreEqual("in_use", removed.Status);
        Assert.AreEqual("in_use", many.Results.Single().Status);
        Assert.IsTrue(Directory.Exists(worktree));
    }

    [TestMethod]
    public async Task AWorktreeReplacedByALinkToAnother_DoesNotTakeTheSessionsOfTheOther_WhichKeepUsedKeeps()
    {
        TestLinks.RequireSymbolicLinks();
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var first = (await repository.Worktrees.CreateAsync(project)).Root!;
        var second = (await repository.Worktrees.CreateAsync(project)).Root!;
        Repository.Delete(first);
        Directory.CreateSymbolicLink(first, second);
        var sessions = new List<AgentSessionMetadata> { Recorded("in-second", new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero), repository.Root, second) };
        var service = repository.Manager(static () => [], () => sessions);

        var inventory = await service.InventoryAsync(new(Epoch, project.Id), default);
        var removal = await service.RemoveManyAsync(new(Epoch, project.Id, [second], KeepUsed: true), default);

        Assert.AreEqual((0, 1), (inventory.Worktrees.Single(item => item.Path == first).SessionCount, inventory.Worktrees.Single(item => item.Path == second).SessionCount));
        Assert.AreEqual("used", removal.Results.Single().Status);
        Assert.IsTrue(File.Exists(Path.Combine(second, "readme.md")));
    }

    [TestMethod]
    public async Task WorktreesWhoseNamesDifferOnlyInCase_AreToldApartAsTheWindowAlwaysDid()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Windows compares the paths of the worktrees without case.");
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        // Two worktrees git records on another volume, whose folders are not there: tree and TREE.
        var volume = Path.Combine(repository.Home, "other-volume");
        string lower = Path.Combine(volume, "tree"), upper = Path.Combine(volume, "TREE");
        foreach (var (name, path) in new[] { ("w1", lower), ("w2", upper) })
        {
            var made = Path.Combine(repository.Home, name);
            await repository.GitAsync("worktree", "add", "-q", "-b", name, made);
            File.WriteAllText(Path.Combine(repository.Root, ".git", "worktrees", name, "gitdir"), Path.Combine(path, ".git") + "\n");
            Repository.Delete(made);
        }

        // One session in each: whichever git lists first, neither takes the session of the other.
        var day = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        var sessions = new List<AgentSessionMetadata> { Recorded("in-lower", day, repository.Root, lower), Recorded("in-upper", day, repository.Root, upper) };
        var inventory = await repository.Manager(static () => [], () => sessions).InventoryAsync(new(Epoch, project.Id), default);

        string[] Ids(string path) => [.. inventory.Worktrees.Single(item => item.Path == path).Sessions.Select(static session => session.Id)];
        CollectionAssert.AreEqual(new[] { "in-lower" }, Ids(lower));
        CollectionAssert.AreEqual(new[] { "in-upper" }, Ids(upper));
    }

    [TestMethod]
    public async Task Inventory_HoldsABoundedNumberOfCheckouts_AndSaysWhenGitListsMore()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        // A repository git lists more checkouts for than a window shows: what git would print, without making them.
        var porcelain = new System.Text.StringBuilder($"worktree {repository.Root}\nHEAD 1234567890abcdef\nbranch refs/heads/main\n\n");
        for (var index = 0; index < WorktreesService.MaximumCheckouts + 40; index++)
            porcelain.Append($"worktree {Path.Combine(repository.Home, "none", "tree-" + index)}\nHEAD 1234567890abcdef\nbranch refs/heads/alta/tree-{index}\n\n");
        var listing = new GitWorktreeService(repository.Options, repository.Config, (_, _, _, _) => Task.FromResult(new GitRun(0, porcelain.ToString(), string.Empty)));
        var sessions = new[]
        {
            new AgentSessionMetadata("titled", default, DateTimeOffset.UnixEpoch, new string('t', 5000), WorkspacePath: repository.Root),
            new AgentSessionMetadata(new string('i', 300), default, DateTimeOffset.UnixEpoch, "id", WorkspacePath: repository.Root),
        };
        var service = new WorktreesService(listing, repository.Projects, repository.Config, static () => [], Epoch, _ => Task.FromResult<IReadOnlyList<AgentSessionMetadata>>(sessions), new DiskFolders(), new DesktopEditorView());

        var inventory = await service.InventoryAsync(new(Epoch, project.Id), default);

        Assert.AreEqual(("ok", WorktreesService.MaximumCheckouts, true), (inventory.Status, inventory.Worktrees.Length, inventory.Truncated));
        Assert.AreEqual((repository.Root, "main"), (inventory.Worktrees[0].Path, inventory.Worktrees[0].Protection));
        // What a row shows of a session is short, and a session with an identity no list accepts is left out.
        var named = inventory.Worktrees[0].Sessions.Single();
        Assert.AreEqual(("titled", true), (named.Id, named.Title.Length is > 0 and <= 200));
        Assert.AreEqual(1, inventory.Worktrees[0].SessionCount);
        var wire = JsonSerializer.Deserialize(JsonSerializer.Serialize(inventory, DesktopJsonContext.Default.WorktreeInventoryResponse), DesktopJsonContext.Default.WorktreeInventoryResponse)!;
        Assert.IsTrue(wire.Truncated);
    }

    [TestMethod]
    public async Task Inventory_OfAProjectThatLivesInAWorktree_ProtectsItsCheckoutAndTheMainOne()
    {
        using var repository = await Repository.CreateAsync();
        var whole = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var home = await repository.Worktrees.CreateAsync(whole);
        var other = await repository.Worktrees.CreateAsync(whole);
        var project = await repository.Projects.UpsertFromPathAsync(home.Root!);
        var service = repository.Manager(static () => [], static () => []);

        var inventory = await service.InventoryAsync(new(Epoch, project.Id), default);

        WorktreeInventoryItem Item(string path) => inventory.Worktrees.Single(worktree => worktree.Path == path);
        Assert.AreEqual((true, false, "main"), (Item(repository.Root).Main, Item(repository.Root).Project, Item(repository.Root).Protection));
        Assert.AreEqual((true, true, "main"), (Item(home.Root!).Main, Item(home.Root!).Project, Item(home.Root!).Protection));
        Assert.AreEqual((false, false, null), (Item(other.Root!).Main, Item(other.Root!).Project, Item(other.Root!).Protection));
        // The list of the Changes tab tells the three apart: neither the main checkout nor the one of the project is
        // removed (`Main`), and only one of them is where the project lives (`Project`).
        var list = await service.ListAsync(new(Epoch, project.Id), default);
        WorktreeItem Listed(string path) => list.Worktrees.Single(worktree => worktree.Path == path);
        Assert.AreEqual((true, false), (Listed(repository.Root).Main, Listed(repository.Root).Project));
        Assert.AreEqual((true, true), (Listed(home.Root!).Main, Listed(home.Root!).Project));
        Assert.AreEqual((false, false), (Listed(other.Root!).Main, Listed(other.Root!).Project));
        var wire = JsonSerializer.Deserialize(JsonSerializer.Serialize(list, DesktopJsonContext.Default.WorktreesListResponse), DesktopJsonContext.Default.WorktreesListResponse)!;
        CollectionAssert.AreEqual(list.Worktrees, wire.Worktrees);
        // Each has a folder of its own, and the changes that are read for it are those of that checkout: the main
        // checkout of the repository is read like any other one, and no folder is read as another.
        var changes = new ProjectGitService(repository.Projects, Epoch);
        foreach (var checkout in new[] { repository.Root, home.Root!, other.Root! })
        {
            var read = await changes.ChangesAsync(new(Epoch, project.Id, "head", null, Worktree: Listed(checkout).Folder), default);
            Assert.AreEqual(("ok", checkout), (read.Status, read.Root));
            Assert.AreEqual(Item(checkout).Folder, Listed(checkout).Folder);
        }

        Assert.AreEqual(home.Root, (await changes.ChangesAsync(new(Epoch, project.Id, "head", null), default)).Root);
        // Both protected checkouts stay, however they are asked to go: from the row of the Changes tab, with or
        // without their changes, and from the window of the worktrees.
        foreach (var kept in new[] { repository.Root, home.Root! })
        {
            Assert.AreEqual(new WorktreeChangeResponse("main"), await service.RemoveAsync(new(Epoch, project.Id, kept), default));
            Assert.AreEqual(new WorktreeChangeResponse("main"), await service.RemoveAsync(new(Epoch, project.Id, kept, Force: true), default));
        }

        var forced = await service.RemoveManyAsync(new(Epoch, project.Id, [repository.Root, home.Root!], [repository.Root, home.Root!], DeleteMergedBranches: true), default);
        CollectionAssert.AreEqual(new[] { "main", "main" }, forced.Results.Select(static result => result.Status).ToArray());
        Assert.IsTrue(Directory.Exists(repository.Root) && Directory.Exists(home.Root));
        StringAssert.Contains(await repository.GitAsync("branch", "--list", home.Branch!), home.Name!);
        var removed = await service.RemoveManyAsync(new(Epoch, project.Id, [repository.Root, home.Root!, other.Root!]), default);
        CollectionAssert.AreEqual(new[] { "main", "main", "ok" }, removed.Results.Select(static result => result.Status).ToArray());
        Assert.IsTrue(Directory.Exists(repository.Root) && Directory.Exists(home.Root) && !Directory.Exists(other.Root));
    }

    [TestMethod]
    public async Task RemoveMany_KeepUsed_KeepsAWorktreeASessionOfTheCatalogStillWorksIn()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var recorded = await repository.Worktrees.CreateAsync(project);
        var created = await repository.Worktrees.CreateAsync(project);
        var free = await repository.Worktrees.CreateAsync(project);
        // One session records the worktree it works in; another was created in the folder of a worktree (a project
        // registered there) and records none: both keep theirs. No session is at work.
        var sessions = new List<AgentSessionMetadata>
        {
            Recorded("idle", DateTimeOffset.UnixEpoch, repository.Root, recorded.Root),
            Recorded("there", DateTimeOffset.UnixEpoch, created.Root!),
        };
        var service = repository.Manager(static () => [], () => sessions);

        var kept = await service.RemoveManyAsync(new(Epoch, project.Id, [recorded.Root!, created.Root!, free.Root!], KeepUsed: true), default);
        Assert.AreEqual("ok", kept.Status);
        CollectionAssert.AreEqual(new[] { "used", "used", "ok" }, kept.Results.Select(static result => result.Status).ToArray());
        Assert.IsTrue(Directory.Exists(recorded.Root) && Directory.Exists(created.Root) && !Directory.Exists(free.Root));

        // Without it, the window of the worktrees removes one an idle session works in, as it always did.
        var removed = await service.RemoveManyAsync(new(Epoch, project.Id, [recorded.Root!]), default);
        Assert.AreEqual("ok", removed.Results.Single().Status);
        Assert.IsFalse(Directory.Exists(recorded.Root));

        // A session that comes to a worktree while an earlier one of the request is removed keeps it: the catalog is read
        // again for each worktree.
        var first = await repository.Worktrees.CreateAsync(project);
        var second = await repository.Worktrees.CreateAsync(project);
        var reads = 0;
        var arriving = repository.Manager(static () => [], () => ++reads < 2 ? [] : [Recorded("late", DateTimeOffset.UnixEpoch, repository.Root, second.Root)]);
        var late = await arriving.RemoveManyAsync(new(Epoch, project.Id, [first.Root!, second.Root!], KeepUsed: true), default);
        CollectionAssert.AreEqual(new[] { "ok", "used" }, late.Results.Select(static result => result.Status).ToArray());
        Assert.IsTrue(!Directory.Exists(first.Root) && Directory.Exists(second.Root));

        // Sessions that cannot be read keep every worktree.
        var unknown = await repository.Service(static () => []).RemoveManyAsync(new(Epoch, project.Id, [created.Root!], KeepUsed: true), default);
        Assert.AreEqual(("sessions_unavailable", 0), (unknown.Status, unknown.Results.Length));
        Assert.IsTrue(Directory.Exists(created.Root));
    }

    [TestMethod]
    public async Task RemoveMany_RemovesWhatCanGo_AndSaysWhyEachOtherStays()
    {
        using var repository = await Repository.CreateAsync();
        // The last removal forgets a worktree whose folder and the folder above it are gone. Before 2.46, git for Windows
        // does not find it by the path it is given, written with backslashes: "is not a working tree".
        if (OperatingSystem.IsWindows() && await repository.GitVersionAsync() is var git && git < new Version(2, 46))
            Assert.Inconclusive($"On Windows, git {git} cannot forget a worktree whose folder and the folder above it are gone; git 2.46 or later can.");
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var clean = await repository.Worktrees.CreateAsync(project);
        var dirty = await repository.Worktrees.CreateAsync(project);
        var working = await repository.Worktrees.CreateAsync(project);
        var locked = await repository.Worktrees.CreateAsync(project);
        var stale = await repository.Worktrees.CreateAsync(project);
        var forgotten = await repository.Worktrees.CreateAsync(project);
        var ahead = await repository.Worktrees.CreateAsync(project);
        File.WriteAllText(Path.Combine(dirty.Root!, "draft.txt"), "not committed");
        await repository.GitAsync("worktree", "lock", locked.Root!);
        Repository.Delete(stale.Root!);
        Repository.Delete(forgotten.Root!);
        File.WriteAllText(Path.Combine(ahead.Root!, "work.txt"), "work");
        await repository.GitInAsync(ahead.Root!, "add", "-A");
        await repository.GitInAsync(ahead.Root!, "commit", "-q", "-m", "work");
        var busy = new List<SessionWorkFolder> { new("session-1", Path.Combine(working.Root!, "src"), true) };
        var service = repository.Manager(() => [.. busy], static () => []);
        var asked = new[] { clean.Root!, dirty.Root!, working.Root!, locked.Root!, stale.Root!, repository.Root, repository.Home, Path.Combine(ahead.Root!, "src") };

        var removed = await service.RemoveManyAsync(new(Epoch, project.Id, asked), default);

        // One answer for each folder, in the order they were asked: what could go went, and each other says why it stays.
        Assert.AreEqual("ok", removed.Status);
        CollectionAssert.AreEqual(asked, removed.Results.Select(static result => result.Path).ToArray());
        CollectionAssert.AreEqual(new[] { "ok", "dirty", "in_use", "locked", "ok", "main", "not_worktree", "not_worktree" }, removed.Results.Select(static result => result.Status).ToArray());
        Assert.IsFalse(Directory.Exists(clean.Root));
        Assert.IsTrue(File.Exists(Path.Combine(dirty.Root!, "draft.txt")) && Directory.Exists(working.Root) && Directory.Exists(locked.Root) && Directory.Exists(ahead.Root) && Directory.Exists(repository.Root));
        // The trash button of the Changes tab is refused the same way: a locked worktree stays, also when it is asked with its changes.
        Assert.AreEqual(new WorktreeChangeResponse("locked"), await service.RemoveAsync(new(Epoch, project.Id, locked.Root, Force: true), default));
        Assert.IsTrue(Directory.Exists(locked.Root));
        // No branch goes unless it is asked for.
        Assert.IsTrue(removed.Results.All(static result => result.BranchDeleted is null && result.BranchKept is null));
        StringAssert.Contains(await repository.GitAsync("branch", "--list", clean.Branch!), clean.Name!);
        // Only the worktree that was asked is forgotten: the other one whose folder is gone is still listed.
        var left = (await service.InventoryAsync(new(Epoch, project.Id), default)).Worktrees;
        CollectionAssert.AreEquivalent(new[] { repository.Root, dirty.Root, working.Root, locked.Root, forgotten.Root, ahead.Root }, left.Select(static worktree => worktree.Path).ToArray());
        Assert.IsTrue(left.Single(worktree => worktree.Path == forgotten.Root).Missing);
        var wire = JsonSerializer.Deserialize(JsonSerializer.Serialize(removed, DesktopJsonContext.Default.WorktreeRemoveManyResponse), DesktopJsonContext.Default.WorktreeRemoveManyResponse)!;
        CollectionAssert.AreEqual(removed.Results, wire.Results);
        var request = new WorktreeRemoveManyRequest(Epoch, project.Id, [dirty.Root!], [dirty.Root!], DeleteMergedBranches: true);
        var sent = JsonSerializer.Deserialize(JsonSerializer.Serialize(request, DesktopJsonContext.Default.WorktreeRemoveManyRequest), DesktopJsonContext.Default.WorktreeRemoveManyRequest)!;
        Assert.AreEqual((request.ProjectId, request.DeleteMergedBranches, dirty.Root, dirty.Root), (sent.ProjectId, sent.DeleteMergedBranches, sent.Paths!.Single(), sent.Discard!.Single()));

        // A request that is not whole removes nothing: no folder, a folder twice, a folder that is no full path, more
        // folders than a request holds, and changes to throw away for a folder that was not asked to go.
        foreach (var invalid in new WorktreeRemoveManyRequest[]
                 {
                     new(Epoch, project.Id, null),
                     new(Epoch, project.Id, []),
                     new(Epoch, project.Id, ["relative/folder"]),
                     new(Epoch, project.Id, [dirty.Root!, dirty.Root! + Path.DirectorySeparatorChar]),
                     new(Epoch, project.Id, [ahead.Root!], [dirty.Root!]),
                     new(Epoch, project.Id, [ahead.Root!], ["relative/folder"]),
                     new(Epoch, project.Id, [.. Enumerable.Range(0, WorktreesService.MaximumRemovals + 1).Select(index => Path.Combine(repository.Home, "none-" + index))]),
                 })
        {
            var refused = await service.RemoveManyAsync(invalid, default);
            Assert.AreEqual(("invalid_request", 0), (refused.Status, refused.Results.Length));
        }

        Assert.AreEqual("stale_epoch", (await service.RemoveManyAsync(new("other", project.Id, [dirty.Root!], [dirty.Root!]), default)).Status);
        Assert.AreEqual("unknown_project", (await service.RemoveManyAsync(new(Epoch, "missing", [dirty.Root!]), default)).Status);
        Assert.AreEqual("unavailable", (await new WorktreesService().RemoveManyAsync(new(Epoch, project.Id, [dirty.Root!]), default)).Status);
        Assert.IsTrue(File.Exists(Path.Combine(dirty.Root!, "draft.txt")) && Directory.Exists(ahead.Root));

        // Changes that are not committed are thrown away only for the folder that is named for it, whatever else is asked.
        var kept = await service.RemoveManyAsync(new(Epoch, project.Id, [dirty.Root!], [], DeleteMergedBranches: true), default);
        Assert.AreEqual(new WorktreeRemoval(dirty.Root!, "dirty"), kept.Results.Single());
        Assert.IsTrue(File.Exists(Path.Combine(dirty.Root!, "draft.txt")));
        // A branch that was asked to go goes when all its commits are elsewhere, and stays when it holds commits of its own.
        var discarded = await service.RemoveManyAsync(new(Epoch, project.Id, [dirty.Root!, ahead.Root!], [dirty.Root!], DeleteMergedBranches: true), default);
        CollectionAssert.AreEqual(new[] { new WorktreeRemoval(dirty.Root!, "ok", null, null, dirty.Branch), new WorktreeRemoval(ahead.Root!, "ok", null, ahead.Branch, null) },
            discarded.Results.Select(static result => result with { Bytes = 0 }).ToArray());
        // Each says what its folder held: its files, the one not committed among them; a worktree that stays freed nothing.
        Assert.IsTrue(discarded.Results.All(static result => result.Bytes > 0), "a removed worktree says its size");
        Assert.AreEqual(0L, kept.Results.Single().Bytes);
        Assert.IsFalse(Directory.Exists(dirty.Root) || Directory.Exists(ahead.Root));
        Assert.AreEqual(string.Empty, (await repository.GitAsync("branch", "--list", dirty.Branch!)).Trim());
        StringAssert.Contains(await repository.GitAsync("branch", "--list", ahead.Branch!), ahead.Name!);

        // The session finished and git let go: what stayed can go now, and the folder of the project is what is left.
        busy.Clear();
        await repository.GitAsync("worktree", "unlock", locked.Root!);
        var remaining = new[] { working.Root!, locked.Root!, forgotten.Root! };
        var rest = await service.RemoveManyAsync(new(Epoch, project.Id, remaining), default);
        Assert.AreEqual("ok", rest.Status);
        CollectionAssert.AreEqual(remaining, rest.Results.Select(static result => result.Path).ToArray());
        for (var index = 0; index < rest.Results.Length; index++)
        {
            var result = rest.Results[index];
            Assert.AreEqual("ok", result.Status, $"Removal {index}: {result.Path}: {result.Message}");
        }

        CollectionAssert.AreEqual(new[] { repository.Root }, (await service.InventoryAsync(new(Epoch, project.Id), default)).Worktrees.Select(static worktree => worktree.Path).ToArray());
        // What the window still showed is gone by now: it is said, and nothing else is touched.
        Assert.AreEqual("not_worktree", (await service.RemoveManyAsync(new(Epoch, project.Id, [working.Root!]), default)).Results.Single().Status);
        Assert.IsTrue(Directory.Exists(repository.Root));
    }

    [TestMethod]
    public async Task RemoveMany_OfAWorktreeGitCannotForget_LeavesEveryOtherRegistration()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var refusedByGit = await repository.Worktrees.CreateAsync(project);
        var stale = await repository.Worktrees.CreateAsync(project);
        var clean = await repository.Worktrees.CreateAsync(project);
        // Git lists two worktrees as ones to prune: one whose folder lost its `.git`, which git does not remove
        // by its name, and one whose folder is gone, which was not asked to go.
        File.Delete(Path.Combine(refusedByGit.Root!, ".git"));
        Repository.Delete(stale.Root!);
        var service = repository.Manager(static () => [], static () => []);
        var before = (await service.InventoryAsync(new(Epoch, project.Id), default)).Worktrees;
        Assert.IsTrue(before.Single(worktree => worktree.Path == refusedByGit.Root).Missing && before.Single(worktree => worktree.Path == stale.Root).Missing);

        // Asked alone, asked with its changes, and asked through the trash button of the Changes tab.
        var alone = await service.RemoveManyAsync(new(Epoch, project.Id, [refusedByGit.Root!, clean.Root!]), default);
        var forced = await service.RemoveManyAsync(new(Epoch, project.Id, [refusedByGit.Root!], [refusedByGit.Root!], DeleteMergedBranches: true), default);
        var single = await service.RemoveAsync(new(Epoch, project.Id, refusedByGit.Root, Force: true), default);

        // The failure is the answer for that worktree, with what git said, and the batch goes on.
        CollectionAssert.AreEqual(new[] { "failed", "ok" }, alone.Results.Select(static result => result.Status).ToArray());
        StringAssert.Contains(alone.Results[0].Message, ".git");
        Assert.AreEqual(("failed", null, null), (forced.Results.Single().Status, forced.Results.Single().BranchKept, forced.Results.Single().BranchDeleted));
        Assert.AreEqual("failed", single.Status);
        // No registration that was not asked is forgotten, and nothing of the folder git refused is touched.
        var left = (await service.InventoryAsync(new(Epoch, project.Id), default)).Worktrees;
        CollectionAssert.AreEquivalent(new[] { repository.Root, refusedByGit.Root, stale.Root }, left.Select(static worktree => worktree.Path).ToArray());
        Assert.IsTrue(left.Single(worktree => worktree.Path == stale.Root).Missing);
        Assert.IsTrue(File.Exists(Path.Combine(refusedByGit.Root!, "readme.md")));
        StringAssert.Contains(await repository.GitAsync("branch", "--list", refusedByGit.Branch!), refusedByGit.Name!);
        StringAssert.Contains(await repository.GitAsync("branch", "--list", stale.Branch!), stale.Name!);
    }

    [TestMethod]
    public async Task RemoveMany_StopsBetweenTwoWorktrees_WhenTheWindowIsGone()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var first = await repository.Worktrees.CreateAsync(project);
        var second = await repository.Worktrees.CreateAsync(project);
        using var gone = new CancellationTokenSource();
        var asked = 0;
        // The window goes away while the first worktree is being removed.
        var service = repository.Manager(() => { if (++asked == 1) gone.Cancel(); return []; }, static () => []);

        var removed = await service.RemoveManyAsync(new(Epoch, project.Id, [first.Root!, second.Root!]), gone.Token);

        // What started is finished, and what did not start is left as it is.
        CollectionAssert.AreEqual(new[] { new WorktreeRemoval(first.Root!, "ok"), new WorktreeRemoval(second.Root!, "canceled") }, removed.Results.Select(static result => result with { Bytes = 0 }).ToArray());
        Assert.IsTrue(!Directory.Exists(first.Root) && Directory.Exists(second.Root));
    }

    [TestMethod]
    public async Task OpenEditor_OpensTheCheckoutThatWasAsked_AndNeverAnotherFolder()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("src/app/main.txt", "app");
        await repository.CommitAsync("app");
        var whole = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var below = await repository.Projects.UpsertFromPathAsync(Path.Combine(repository.Root, "src", "app"));
        var created = await repository.Worktrees.CreateAsync(whole);
        var gone = await repository.Worktrees.CreateAsync(whole);
        Repository.Delete(gone.Root!);
        var folders = new DiskFolders();
        var editor = new DesktopEditorView();
        var service = repository.Manager(static () => [], static () => [], folders, editor);
        // Without a window nothing is shown, and it is said.
        Assert.AreEqual("no_window", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root), default)).Status);
        var opened = new List<ProjectFileShowEvent>();
        using var watching = editor.Watch(opened.Add);

        // A worktree opens as a folder of its own, named by the worktree: it is not the editor of the project, which shows the folder of the project.
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root), default)).Status);
        var tab = opened.Single();
        Assert.IsTrue(DiskFolders.IsId(tab.ProjectId) && !DiskFolders.IsFixed(tab.ProjectId));
        Assert.AreNotEqual(whole.Id, tab.ProjectId);
        Assert.AreEqual((created.Root, created.Name, null, null), (tab.Root, tab.Name, tab.Path, tab.Line));
        Assert.AreEqual(("ok", created.Root), folders.Resolve(tab.ProjectId));
        Assert.AreNotEqual(repository.Root, tab.Root);

        // The checkout the project lives in is the editor of the project itself.
        opened.Clear();
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, whole.Id, repository.Root), default)).Status);
        Assert.AreEqual(new ProjectFileShowEvent(whole.Id, null, null, null), opened.Single());

        // A project below the root of its repository is shown in its own folder of the worktree.
        opened.Clear();
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, below.Id, created.Root), default)).Status);
        Assert.AreEqual((Path.Combine(created.Root!, "src", "app"), created.Name), (opened.Single().Root, opened.Single().Name));
        Assert.AreNotEqual(below.ProjectPath, opened.Single().Root);

        // What is not a checkout that git lists with its folder opens nothing.
        opened.Clear();
        Assert.AreEqual("worktree_missing", (await service.OpenEditorAsync(new(Epoch, whole.Id, gone.Root), default)).Status);
        Assert.AreEqual("not_worktree", (await service.OpenEditorAsync(new(Epoch, whole.Id, repository.Home), default)).Status);
        Assert.AreEqual("not_worktree", (await service.OpenEditorAsync(new(Epoch, whole.Id, Path.Combine(created.Root!, "src")), default)).Status);
        Assert.AreEqual("invalid_request", (await service.OpenEditorAsync(new(Epoch, whole.Id, "relative/folder"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.OpenEditorAsync(new(Epoch, whole.Id, null), default)).Status);
        Assert.AreEqual("stale_epoch", (await service.OpenEditorAsync(new("other", whole.Id, created.Root), default)).Status);
        Assert.AreEqual("unknown_project", (await service.OpenEditorAsync(new(Epoch, "missing", created.Root), default)).Status);
        Assert.AreEqual("unavailable", (await repository.Service(static () => []).OpenEditorAsync(new(Epoch, whole.Id, created.Root), default)).Status);
        Assert.AreEqual("unavailable", (await new WorktreesService().OpenEditorAsync(new(Epoch, whole.Id, created.Root), default)).Status);
        Assert.IsEmpty(opened);
        var request = new WorktreeOpenRequest(Epoch, whole.Id, created.Root);
        Assert.AreEqual(request, JsonSerializer.Deserialize(JsonSerializer.Serialize(request, DesktopJsonContext.Default.WorktreeOpenRequest), DesktopJsonContext.Default.WorktreeOpenRequest));
    }

    [TestMethod]
    public async Task OpenEditor_OpensAFileOfTheCheckoutAtItsLine_AndNeverOneThatIsNotInIt()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("src/app/main.txt", "app");
        repository.Write("docs/readme.txt", "docs");
        await repository.CommitAsync("files");
        var whole = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var below = await repository.Projects.UpsertFromPathAsync(Path.Combine(repository.Root, "src", "app"));
        var created = await repository.Worktrees.CreateAsync(whole);
        var editor = new DesktopEditorView();
        var service = repository.Manager(static () => [], static () => [], new DiskFolders(), editor);
        var opened = new List<ProjectFileShowEvent>();
        using var watching = editor.Watch(opened.Add);

        // The file is named from the folder of the worktree, as the Changes tab lists it.
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, "src/app/main.txt", 12), default)).Status);
        var tab = opened.Single();
        Assert.AreEqual((created.Root, "src/app/main.txt", 12), (tab.Root, tab.Path, tab.Line));

        // The editor of a project below the root of its repository names it from that folder; a file beside it opens the whole worktree.
        opened.Clear();
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, below.Id, created.Root, "src/app/main.txt", 3), default)).Status);
        tab = opened.Single();
        Assert.AreEqual((Path.Combine(created.Root!, "src", "app"), "main.txt", 3), (tab.Root, tab.Path, tab.Line));
        opened.Clear();
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, below.Id, created.Root, "docs/readme.txt", 4), default)).Status);
        tab = opened.Single();
        Assert.AreEqual((created.Root, "docs/readme.txt", 4), (tab.Root, tab.Path, tab.Line));

        // A line goes with a file only.
        opened.Clear();
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, Line: 9), default)).Status);
        Assert.AreEqual((null, null), (opened.Single().Path, opened.Single().Line));

        // The checkout the project lives in is the editor of the project, which names the file from the folder of the project.
        opened.Clear();
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, whole.Id, repository.Root, "src/app/main.txt", 5), default)).Status);
        Assert.AreEqual(new ProjectFileShowEvent(whole.Id, "src/app/main.txt", 5, null), opened.Single());
        opened.Clear();
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, below.Id, repository.Root, "src/app/main.txt", 5), default)).Status);
        Assert.AreEqual(new ProjectFileShowEvent(below.Id, "main.txt", 5, null), opened.Single());
        opened.Clear();
        Assert.AreEqual("invalid_request", (await service.OpenEditorAsync(new(Epoch, below.Id, repository.Root, "docs/readme.txt", 5), default)).Status);

        // What leaves the worktree, or is not a file in it, opens nothing.
        Assert.AreEqual("invalid_request", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, "../outside.txt"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, "src/../../outside.txt"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, "/etc/passwd"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, ""), default)).Status);
        Assert.AreEqual("file_missing", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, "src/app/gone.txt"), default)).Status);
        Assert.AreEqual("file_missing", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, "src/app"), default)).Status);
        Assert.IsEmpty(opened);

        // A name that only starts with two dots is a name: it is opened like any other.
        repository.Write("src/app/..hidden.txt", "hidden");
        await repository.CommitAsync("hidden");
        var second = await repository.Worktrees.CreateAsync(whole);
        Assert.AreEqual("ok", (await service.OpenEditorAsync(new(Epoch, below.Id, second.Root, "src/app/..hidden.txt"), default)).Status);
        Assert.AreEqual("..hidden.txt", opened.Single().Path);
        opened.Clear();

        var request = new WorktreeOpenRequest(Epoch, whole.Id, created.Root, "src/app/main.txt", 12);
        Assert.AreEqual(request, JsonSerializer.Deserialize(JsonSerializer.Serialize(request, DesktopJsonContext.Default.WorktreeOpenRequest), DesktopJsonContext.Default.WorktreeOpenRequest));

        // A link is never followed, whatever it points at.
        try { File.CreateSymbolicLink(Path.Combine(created.Root!, "link.txt"), Path.Combine(created.Root!, "src", "app", "main.txt")); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }
        Assert.AreEqual("invalid_request", (await service.OpenEditorAsync(new(Epoch, whole.Id, created.Root, "link.txt"), default)).Status);
        Assert.IsEmpty(opened);
    }

    [TestMethod]
    public async Task OpenExternal_OpensAFileOfTheCheckoutAtItsLine_AndNeverOneThatIsNotInIt()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("src/app/main.txt", "app");
        await repository.CommitAsync("files");
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var created = await repository.Worktrees.CreateAsync(project);
        var program = Path.Combine(repository.Home, "editor.exe");
        File.WriteAllBytes(program, []);
        var started = new List<System.Diagnostics.ProcessStartInfo>();
        var shown = new List<string>();
        var service = new WorktreesService(repository.Worktrees, repository.Projects, repository.Config, static () => [], Epoch)
        {
            ExternalEditors = new ExternalEditors(() => new ExternalEditorChoice(ExternalEditors.CustomId, program, "{folder} \"{file}:{line}\""), ExternalEditorEnvironment.Current(),
                start => { started.Add(start); return true; }),
            OpenFolder = folder => { shown.Add(folder); return true; },
        };

        // The editor gets the worktree and the file in it at its line.
        Assert.AreEqual("ok", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "editor", "src/app/main.txt", 7), default)).Status);
        CollectionAssert.AreEqual(new[] { created.Root, Path.Combine(created.Root!, "src", "app", "main.txt") + ":7" }, started.Single().ArgumentList.ToArray());
        // Without a file it gets the folder only, whatever the line.
        started.Clear();
        Assert.AreEqual("ok", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "editor", Line: 7), default)).Status);
        CollectionAssert.AreEqual(new[] { created.Root }, started.Single().ArgumentList.ToArray());
        // The file manager opens the folder of the worktree, never a file.
        Assert.AreEqual("ok", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "explorer", "src/app/main.txt", 7), default)).Status);
        Assert.AreEqual(created.Root, shown.Single());

        // What leaves the worktree, or is not a file in it, starts nothing.
        started.Clear();
        Assert.AreEqual("invalid_request", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "editor", "../outside.txt"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "editor", "/etc/passwd"), default)).Status);
        Assert.AreEqual("file_missing", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "editor", "src/app/gone.txt"), default)).Status);
        Assert.AreEqual("file_missing", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "editor", "src/app"), default)).Status);
        Assert.IsEmpty(started);
        var request = new WorktreeOpenExternalRequest(Epoch, project.Id, created.Root, "editor", "src/app/main.txt", 7);
        Assert.AreEqual(request, JsonSerializer.Deserialize(JsonSerializer.Serialize(request, DesktopJsonContext.Default.WorktreeOpenExternalRequest), DesktopJsonContext.Default.WorktreeOpenExternalRequest));
    }

    [TestMethod]
    public async Task OpenExternal_OpensTheCheckoutThatWasAsked_InTheEditorOrTheFileManager()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var created = await repository.Worktrees.CreateAsync(project);
        var gone = await repository.Worktrees.CreateAsync(project);
        Repository.Delete(gone.Root!);
        // The external editor is a program of the test, which is never started.
        var program = Path.Combine(repository.Home, "editor.exe");
        File.WriteAllBytes(program, []);
        var started = new List<System.Diagnostics.ProcessStartInfo>();
        var shown = new List<string>();
        var service = new WorktreesService(repository.Worktrees, repository.Projects, repository.Config, static () => [], Epoch)
        {
            ExternalEditors = new ExternalEditors(() => new ExternalEditorChoice(ExternalEditors.CustomId, program, "{folder}"), ExternalEditorEnvironment.Current(),
                start => { started.Add(start); return true; }),
            OpenFolder = folder => { shown.Add(folder); return true; },
        };

        Assert.AreEqual("ok", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "editor"), default)).Status);
        Assert.AreEqual(created.Root, started.Single().ArgumentList.Single());
        Assert.AreEqual("ok", (await service.OpenExternalAsync(new(Epoch, project.Id, repository.Root, "explorer"), default)).Status);
        Assert.AreEqual(repository.Root, shown.Single());

        // What is not a checkout that git lists with its folder opens nothing.
        Assert.AreEqual("worktree_missing", (await service.OpenExternalAsync(new(Epoch, project.Id, gone.Root, "editor"), default)).Status);
        Assert.AreEqual("not_worktree", (await service.OpenExternalAsync(new(Epoch, project.Id, repository.Home, "explorer"), default)).Status);
        Assert.AreEqual("invalid_request", (await service.OpenExternalAsync(new(Epoch, project.Id, created.Root, "shell"), default)).Status);
        Assert.AreEqual("stale_epoch", (await service.OpenExternalAsync(new("other", project.Id, created.Root, "editor"), default)).Status);
        Assert.AreEqual("unavailable", (await repository.Service(static () => []).OpenExternalAsync(new(Epoch, project.Id, created.Root, "editor"), default)).Status);
        Assert.HasCount(1, started);
        Assert.HasCount(1, shown);
    }

    [TestMethod]
    public async Task Inventory_NamesTheFolderWhoseChangesAreThoseOfTheCheckout()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("src/app/main.txt", "app");
        await repository.CommitAsync("app");
        var project = await repository.Projects.UpsertFromPathAsync(Path.Combine(repository.Root, "src", "app"));
        var created = await repository.Worktrees.CreateAsync(project);
        File.WriteAllText(Path.Combine(created.Folder!, "draft.txt"), "only in the worktree");
        var changes = new ProjectGitService(repository.Projects, Epoch);

        var inventory = await repository.Manager(static () => [], static () => []).InventoryAsync(new(Epoch, project.Id), default);

        // What the window hands to the changes tab for a worktree is the folder of the project in that checkout.
        var item = inventory.Worktrees.Single(worktree => worktree.Path == created.Root);
        Assert.AreEqual(created.Folder, item.Folder);
        var there = await changes.ChangesAsync(new(Epoch, project.Id, "head", null, Worktree: item.Folder), default);
        Assert.AreEqual(("ok", created.Root), (there.Status, there.Root));
        CollectionAssert.AreEqual(new[] { "src/app/draft.txt" }, there.Files!.Select(static file => file.Path).ToArray());
        // The folder of the project has none of them: the two are never mistaken for each other.
        Assert.AreEqual(project.ProjectPath, inventory.Worktrees[0].Folder);
        var here = await changes.ChangesAsync(new(Epoch, project.Id, "head", null), default);
        Assert.AreEqual(("ok", repository.Root, 0), (here.Status, here.Root, here.Files!.Length));
    }

    private static AgentSessionMetadata Recorded(string id, DateTimeOffset updated, string workspace, string? worktree = null)
        => new(id, updated.AddHours(-1), updated, id, WorkspacePath: workspace, ProviderKey: "codex", WorktreePath: worktree);

    [TestMethod]
    public async Task Create_ChecksOutANewBranchOrOneThatExists()
    {
        using var repository = await Repository.CreateAsync();
        var project = await repository.Projects.UpsertFromPathAsync(repository.Root);
        var service = repository.Service(static () => []);
        await repository.GitAsync("branch", "topic");

        var made = await service.CreateAsync(new(Epoch, project.Id, "feature/new", Base: "topic"), default);
        Assert.AreEqual(("ok", "feature/new"), (made.Status, made.Branch), made.Message);
        Assert.AreEqual("feature/new", (await repository.GitInAsync(made.Folder!, "branch", "--show-current")).Trim());

        var existing = await service.CreateAsync(new(Epoch, project.Id, "topic", Existing: true), default);
        Assert.AreEqual(("ok", "topic"), (existing.Status, existing.Branch), existing.Message);
        Assert.IsTrue(File.Exists(Path.Combine(existing.Folder!, "readme.md")));

        Assert.AreEqual("branch_exists", (await service.CreateAsync(new(Epoch, project.Id, "feature/new"), default)).Status);
        Assert.AreNotEqual("ok", (await service.CreateAsync(new(Epoch, project.Id, "topic", Existing: true), default)).Status, "Another checkout is on it.");
        Assert.AreEqual("topic", (await repository.GitAsync("branch", "--list", "topic", "--format=%(refname:short)")).Trim(), "A branch that was there is never deleted.");
        Assert.AreNotEqual("ok", (await service.CreateAsync(new(Epoch, project.Id, "nowhere", Existing: true), default)).Status);
        Assert.AreEqual("invalid_request", (await service.CreateAsync(new(Epoch, project.Id, "--force", Existing: true), default)).Status);
        Assert.AreEqual("invalid_request", (await service.CreateAsync(new(Epoch, project.Id, null, Existing: true), default)).Status);
    }

    private sealed class Repository : IDisposable
    {
        private Repository(string home)
        {
            Home = home;
            Root = Directory.CreateDirectory(Path.Combine(home, "repository")).FullName;
            Options = new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(home, "global")).FullName };
            Projects = new ProjectCatalog(Options);
            Config = new CodeAltaConfigStore(Options);
            Worktrees = new GitWorktreeService(Options, Config, RunAsync);
        }

        public static async Task<Repository> CreateAsync()
        {
            // The real path: git answers with it, and a temporary folder may be reached through a link.
            var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-worktrees-" + Guid.NewGuid().ToString("N"))).FullName;
            if (Directory.ResolveLinkTarget(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), returnFinalTarget: true) is { } target)
                home = Path.Combine(target.FullName, Path.GetFileName(home));
            var repository = new Repository(home);
            if ((await repository.RunAsync(repository.Root, ["--version"], TimeSpan.FromMinutes(2), CancellationToken.None)).ExitCode == GitRun.NotStarted)
            {
                repository.Dispose();
                Assert.Inconclusive("git is not installed.");
            }

            await repository.GitAsync("init", "-q", "-b", "main");

            foreach (var (name, value) in new[] { ("user.name", "Test"), ("user.email", "test@example.invalid"), ("core.autocrlf", "false"), ("commit.gpgsign", "false") })
                await repository.GitAsync("config", name, value);
            repository.Write("readme.md", "one");
            await repository.CommitAsync("one");
            return repository;
        }

        public string Home { get; }
        public string Root { get; }
        public CatalogOptions Options { get; }
        public ProjectCatalog Projects { get; }
        public CodeAltaConfigStore Config { get; }
        public GitWorktreeService Worktrees { get; }

        public WorktreesService Service(Func<IReadOnlyList<SessionWorkFolder>> busy) => new(Worktrees, Projects, Config, busy, Epoch);

        /// <summary>The service as the window of the worktrees uses it: with the sessions of the catalog and the code editor.</summary>
        public WorktreesService Manager(Func<IReadOnlyList<SessionWorkFolder>> busy, Func<IReadOnlyList<AgentSessionMetadata>> sessions, DiskFolders? folders = null, DesktopEditorView? editor = null)
            => new(Worktrees, Projects, Config, busy, Epoch, _ => Task.FromResult(sessions()), folders ?? new DiskFolders(), editor ?? new DesktopEditorView());

        /// <summary>A host over the catalog of this repository, with a provider that answers at once.</summary>
        public Task<CodeAltaHost> HostAsync(FixtureProvider provider)
        {
            var home = Directory.CreateDirectory(Path.Combine(Home, "home")).FullName;
            var builtin = Directory.CreateDirectory(Path.Combine(Home, "builtin")).FullName;
            return CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                GlobalRoot = Options.GlobalRoot, CurrentProjectPath = Root, DiscoveryScope = new(home, Home), BuiltInSkillRoot = builtin,
                PluginEnvironment = FrozenDictionary<string, string?>.Empty, StartPlugins = false, IsHeadless = true, OwnsLogging = false,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
            });
        }

        public void Write(string relative, string content)
        {
            var path = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public async Task CommitAsync(string message)
        {
            await GitAsync("add", "-A");
            await GitAsync("commit", "-q", "-m", message);
        }

        public Task<string> GitAsync(params string[] arguments) => GitInAsync(Root, arguments);

        // The version of git, from `git version 2.39.0.windows.2`.
        public async Task<Version> GitVersionAsync()
            => System.Text.RegularExpressions.Regex.Match(await GitAsync("--version"), @"\d+\.\d+\.\d+") is { Success: true } match
                ? Version.Parse(match.Value)
                : throw new InvalidOperationException("git gave no version.");

        public async Task<string> GitInAsync(string folder, params string[] arguments)
        {
            var run = await RunAsync(folder, arguments, TimeSpan.FromMinutes(2), CancellationToken.None);
            Assert.AreEqual(0, run.ExitCode, $"git {string.Join(' ', arguments)}: {run.Error}");
            return run.Output;
        }

        // What the service runs, with nothing of the machine's or the user's configuration deciding the outcome. It is
        // the run of the application, which runs git again when another git was replacing the configuration: a test
        // reads a repository while the service still writes it.
        private Task<GitRun> RunAsync(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
            => GitWorktreeService.RunGitAsync(folder, arguments, timeout, new Dictionary<string, string>
            {
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_CONFIG_GLOBAL"] = Path.Combine(Home, "no-global-config"),
            }, cancellationToken);

        public static void Delete(string folder)
        {
            // Git marks its objects read-only.
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }

        public void Dispose()
        {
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

    private sealed class FixtureProvider : IAgentModelProviderRuntime, IModelProviderTurnExecutor
    {
        public ModelProviderDescriptor Descriptor { get; } = new(new ModelProviderId("worktree-fixture"), "Worktree fixture") { IsDefault = true, DefaultModelId = "fixture-model" };

        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "test", ProviderKey = "worktree-fixture", DisplayName = "Worktree fixture", TransportKind = AgentTransportKind.OpenAIResponses,
        };

        public IModelProviderModelCatalog? ModelCatalog => null;

        public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = this };

        public IModelProviderTurnExecutor CreateTurnExecutor() => this;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult
            {
                ProviderId = Descriptor.ProviderId,
                Availability = ModelProviderAvailability.Ready,
                Models = [new AgentModelInfo("fixture-model", DisplayName: "Fixture model")],
                SelectedModelId = "fixture-model",
            });

        public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("done")]),
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
