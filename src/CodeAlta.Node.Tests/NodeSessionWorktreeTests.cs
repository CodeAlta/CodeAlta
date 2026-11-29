using CodeAlta.Catalog.Worktrees;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.NodeApi;

namespace CodeAlta.Node.Tests;

/// <summary>
/// The folder a session started on a node works in (<c>doc/fleet/node.md</c>, "Workspaces"): a worktree of its own in a git
/// repository, so that two sessions of the machine never share a checkout; the folder of the project otherwise.
/// </summary>
[TestClass]
public sealed class NodeSessionWorktreeTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task TwoSessionsStartedOnTheSameProject_WorkInWorktreesOfTheirOwn_AndTheCheckoutStaysAsItIs()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await MoveFixture.StartAsync(token);
        await using var client = await fixture.ConnectAsync(DevicePermissions.View | DevicePermissions.Drive | DevicePermissions.Start, token);
        var runtime = fixture.Node.Host.RuntimeService;

        var first = await client.CreateSessionAsync(new FleetCreateSessionParams(fixture.NodeProjectId, Title: "First"), cancellationToken: token);
        var second = await client.CreateSessionAsync(new FleetCreateSessionParams(fixture.NodeProjectId, Title: "Second"), cancellationToken: token);
        var chat = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "A chat"), cancellationToken: token);

        var firstFolder = (await runtime.TryGetRecoverableSessionAsync(first.SessionId, token))!.WorktreeDirectory;
        var secondFolder = (await runtime.TryGetRecoverableSessionAsync(second.SessionId, token))!.WorktreeDirectory;
        Assert.IsNotNull(firstFolder, "a session of a git project works in a worktree");
        Assert.IsNotNull(secondFolder);
        Assert.AreNotEqual(firstFolder, secondFolder, "two sessions never share their folder");
        foreach (var folder in new[] { firstFolder, secondFolder })
        {
            Assert.IsTrue(Directory.Exists(folder), folder);
            Assert.IsFalse(GitWorktreeService.IsWithin(folder, fixture.NodeProject), "the worktree is not inside the checkout");
            Assert.IsTrue(GitWorktreeService.SameRepository(fixture.NodeProject, folder), "it is a checkout of the same repository");
            StringAssert.StartsWith(await GitAsync(folder, "rev-parse", "--abbrev-ref", "HEAD"), GitWorktreeService.BranchPrefix, "on a branch of its own");
        }

        Assert.AreEqual("main", await GitAsync(fixture.NodeProject, "rev-parse", "--abbrev-ref", "HEAD"), "the checkout of the project keeps its branch");
        Assert.IsNull((await runtime.TryGetRecoverableSessionAsync(chat.SessionId, token))!.WorktreeDirectory, "a chat has no project to check out");
    }

    [TestMethod]
    public async Task AProjectInNoRepository_IsWorkedInWhereItIs()
    {
        using var root = new NodeTestRoot();
        await using var node = await NodeHost.StartAsync(root.Options(), TestContext.CancellationToken);
        var worktrees = new FleetSessionWorktrees(node.Host.CatalogOptions);

        Assert.AreEqual(FleetSessionWorktree.None, await worktrees.PrepareAsync(node.Host.CurrentProject, TestContext.CancellationToken));
        Assert.AreEqual(FleetSessionWorktree.None, await worktrees.PrepareAsync(null, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task TheWorktreesOfIdleSessions_Go_ButNotWhatIsUncommitted_NorACommitOnlyTheirBranchHas()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await MoveFixture.StartAsync(token);
        await using var client = await fixture.ConnectAsync(DevicePermissions.View | DevicePermissions.Drive | DevicePermissions.Start, token);
        var runtime = fixture.Node.Host.RuntimeService;
        async Task<(string Id, string Folder, string Branch)> StartAsync(string title)
        {
            var created = await client.CreateSessionAsync(new FleetCreateSessionParams(fixture.NodeProjectId, Title: title), cancellationToken: token);
            var folder = (await runtime.TryGetRecoverableSessionAsync(created.SessionId, token))!.WorktreeDirectory!;
            return (created.SessionId, folder, await GitAsync(folder, "rev-parse", "--abbrev-ref", "HEAD"));
        }

        var clean = await StartAsync("Clean");
        var dirty = await StartAsync("Dirty");
        var committed = await StartAsync("Committed");
        File.WriteAllText(Path.Combine(dirty.Folder, "draft.md"), "not committed\n");
        File.WriteAllText(Path.Combine(committed.Folder, "work.md"), "done\n");
        await GitAsync(committed.Folder, "add", "-A");
        await GitAsync(committed.Folder, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", "Work");

        // A week later, nobody touched them.
        await using (var cleanup = new FleetSessionWorktreeCleanup(fixture.Node.Host, new Later(FleetSessionWorktreeCleanup.IdleTime + TimeSpan.FromHours(1))))
        {
            var usage = (await cleanup.RunOnceAsync(token))!;
            Assert.AreEqual((1, 2), (usage.Count, usage.Removed), "the clean and the committed ones go; the one with a draft stays");
            Assert.IsGreaterThan(0L, usage.Bytes);
            Assert.AreEqual(FleetSessionWorktreeCleanup.IdleTime.Days, usage.IdleDays);
        }

        Assert.IsFalse(Directory.Exists(clean.Folder));
        Assert.AreEqual("", await GitAsync(fixture.NodeProject, "branch", "--list", clean.Branch), "a branch with nothing of its own goes with its worktree");
        Assert.IsTrue(File.Exists(Path.Combine(dirty.Folder, "draft.md")), "what is not committed is never removed");
        Assert.IsFalse(Directory.Exists(committed.Folder));
        StringAssert.Contains(await GitAsync(fixture.NodeProject, "branch", "--list", committed.Branch), committed.Branch, "a commit only its branch has keeps the branch");

        // Given a prompt again, a session works in a new worktree, from the branch that kept its commits.
        Assert.AreEqual("accepted", (await client.SendAsync(committed.Id, "Go on.", cancellationToken: token)).Status);
        await fixture.WaitIdleOnNodeAsync(client, committed.Id, token);
        var revived = (await runtime.TryGetRecoverableSessionAsync(committed.Id, token))!.WorktreeDirectory!;
        Assert.AreNotEqual(committed.Folder, revived);
        Assert.AreEqual("done\n", File.ReadAllText(Path.Combine(revived, "work.md")).ReplaceLineEndings("\n"), "its work is there");
        Assert.AreEqual(revived, fixture.NodeProvider.LastWorkingDirectory);
        Assert.IsNull(fixture.Fleet.Service.WorktreeCleanup.KeptBranch(committed.Id), "the session is not taken for one whose worktree is gone");
    }

    [TestMethod]
    public async Task ASharedWorktree_StaysWhileOneSessionWorks_ThenGoesOnceForBothSessions()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await MoveFixture.StartAsync(token);
        await using var client = await fixture.ConnectAsync(DevicePermissions.View | DevicePermissions.Drive | DevicePermissions.Start, token);
        var host = fixture.Node.Host;
        var parent = await client.CreateSessionAsync(new FleetCreateSessionParams(fixture.NodeProjectId, Title: "Parent"), cancellationToken: token);
        var folder = (await host.RuntimeService.TryGetRecoverableSessionAsync(parent.SessionId, token))!.WorktreeDirectory!;
        var child = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, fixture.NodeProvider.Descriptor, "Child", worktreeDirectory: folder);
        var branch = await GitAsync(folder, "rev-parse", "--abbrev-ref", "HEAD");
        await GitAsync(folder, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-qm", "Shared work");

        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        fixture.NodeProvider.Turns.Enqueue(ScriptedNodeProvider.WaitThenReply(gate.Task, "Done.", started));
        await using var cleanup = new FleetSessionWorktreeCleanup(host, new Later(TimeSpan.FromDays(8)));
        try
        {
            Assert.AreEqual("accepted", (await client.SendAsync(parent.SessionId, "Start.", cancellationToken: token)).Status);
            await started.Task.WithinAsync(TestTime.Seconds(60), token);
            var busy = (await cleanup.RunOnceAsync(token))!;
            Assert.IsTrue(File.Exists(Path.Combine(folder, ".git")), "an idle child must not remove a checkout from under a running turn");
            Assert.AreEqual((1, 0), (busy.Count, busy.Removed));
        }
        finally
        {
            gate.TrySetResult();
        }

        await fixture.WaitIdleOnNodeAsync(client, parent.SessionId, token);
        var idle = (await cleanup.RunOnceAsync(token))!;
        Assert.AreEqual((0, 1), (idle.Count, idle.Removed));
        Assert.IsFalse(Directory.Exists(folder));
        Assert.AreEqual(branch, cleanup.KeptBranch(parent.SessionId));
        Assert.AreEqual(branch, cleanup.KeptBranch(child.SessionId), "both sessions can resume from the shared commit");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AFailedRemoval_RecordsWhatRemains_AndResumesFromTheBranch(bool folderRemains)
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await MoveFixture.StartAsync(token);
        await using var client = await fixture.ConnectAsync(DevicePermissions.View | DevicePermissions.Drive | DevicePermissions.Start, token);
        var host = fixture.Node.Host;
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(fixture.NodeProjectId), cancellationToken: token);
        var folder = (await host.RuntimeService.TryGetRecoverableSessionAsync(created.SessionId, token))!.WorktreeDirectory!;
        var branch = await GitAsync(folder, "rev-parse", "--abbrev-ref", "HEAD");
        await GitAsync(folder, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-qm", "Before removal");
        var commit = await GitAsync(folder, "rev-parse", "HEAD");
        var removes = 0;
        async Task<GitRun> RunAsync(string cwd, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var result = await GitWorktreeService.RunGitAsync(cwd, args, timeout, cancellationToken);
            if (args is not ["worktree", "remove", ..]) return result;
            Assert.IsTrue(result.Succeeded, result.Error);
            removes++;
            if (folderRemains) Directory.CreateDirectory(folder);
            return new(1, "", "failed at the end of removal");
        }

        await using var cleanup = new FleetSessionWorktreeCleanup(host, new Later(TimeSpan.FromDays(8)), RunAsync);
        var usage = (await cleanup.RunOnceAsync(token))!;
        Assert.AreEqual((0, 1), (usage.Count, usage.Removed));
        Assert.AreEqual(branch, cleanup.KeptBranch(created.SessionId));
        Assert.AreEqual(folderRemains, cleanup.IsDamagedFolder(created.SessionId, folder));
        Assert.AreEqual(1, removes);

        Assert.AreEqual("accepted", (await client.SendAsync(created.SessionId, "Resume.", cancellationToken: token)).Status);
        await fixture.WaitIdleOnNodeAsync(client, created.SessionId, token);
        Assert.AreNotEqual(folder, fixture.NodeProvider.LastWorkingDirectory, "a leftover folder is not a checkout to resume in");
        Assert.AreEqual(commit, await GitAsync(fixture.NodeProvider.LastWorkingDirectory!, "rev-parse", "HEAD"));
        Assert.AreEqual(folderRemains, Directory.Exists(folder), "cleanup does not delete the leftovers");
    }

    [TestMethod]
    public async Task TheWorktreeOfADeletedSession_Goes_AtTheNextPass()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await MoveFixture.StartAsync(token);
        await using var client = await fixture.ConnectAsync(DevicePermissions.View | DevicePermissions.Drive | DevicePermissions.Start, token);
        var runtime = fixture.Node.Host.RuntimeService;
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(fixture.NodeProjectId, Title: "Short"), cancellationToken: token);
        var session = (await runtime.TryGetRecoverableSessionAsync(created.SessionId, token))!;
        var cleanup = fixture.Fleet.Service.WorktreeCleanup;

        var other = await fixture.Node.Host.Commands.CreateDraftSessionAsync(fixture.Node.Host.CurrentProject, fixture.NodeProvider.Descriptor,
            "Other", worktreeDirectory: session.WorktreeDirectory);
        Assert.AreEqual((1, 0), (await cleanup.RunOnceAsync(token)) is { } seen ? (seen.Count, seen.Removed) : default, "a shared worktree is counted once");
        Assert.IsTrue(await runtime.DeleteSessionAsync(session, token));
        var inUse = (await cleanup.RunOnceAsync(token))!;
        Assert.AreEqual((1, 0), (inUse.Count, inUse.Removed));
        Assert.IsTrue(Directory.Exists(session.WorktreeDirectory), "a deleted session cannot remove a listed session's checkout");

        Assert.IsTrue(await runtime.DeleteSessionAsync(other, token));
        var unused = (await cleanup.RunOnceAsync(token))!;
        Assert.AreEqual((0, 1), (unused.Count, unused.Removed));
        Assert.IsFalse(Directory.Exists(session.WorktreeDirectory));
    }

    // The clock of a later day.
    private sealed class Later(TimeSpan by) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + by;
    }

    private async Task<string> GitAsync(string folder, params string[] arguments)
    {
        var run = await GitWorktreeService.RunGitAsync(folder, arguments, GitWorktreeService.ReadTimeout, TestContext.CancellationToken);
        Assert.IsTrue(run.Succeeded, run.Error);
        return run.Output.Trim();
    }
}
