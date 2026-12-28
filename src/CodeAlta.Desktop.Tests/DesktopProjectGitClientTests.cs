using System.Diagnostics;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Testing;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The Git view over real repositories, made with the git on the path: branches, history, actions and the
/// interactive rebase. Inconclusive on a machine without git.
/// </summary>
[TestClass]
public sealed class DesktopProjectGitClientTests
{
    private const string Epoch = "epoch-1";
    private const string Id1 = "1111111111111111111111111111111111111111", Id2 = "2222222222222222222222222222222222222222", Id3 = "3333333333333333333333333333333333333333";

    [TestMethod]
    public void Refs_AreReadByKind_WithTheirUpstreamAndTheTagsOfCommitsOnly()
    {
        static string Line(params string[] fields) => string.Join('\u001f', fields) + "\n";
        var output = Line("refs/heads/main", Id1, "commit", "", "", "refs/remotes/origin/main", "1700000000", "", "/work")
            + Line("refs/heads/feature/a", Id2, "commit", "", "", "refs/remotes/origin/gone", "1700000001", "", "")
            + Line("refs/remotes/origin/HEAD", Id1, "commit", "", "", "", "1700000000", "refs/remotes/origin/main", "")
            + Line("refs/remotes/origin/main", Id1, "commit", "", "", "", "1700000000", "", "")
            + Line("refs/tags/v1", Id3, "tag", Id2, "commit", "", "1700000002", "", "")
            + Line("refs/tags/tree", Id3, "tree", "", "", "", "", "", "")
            + "not a line\n";
        var list = ProjectGitRefs.Parse(output, "refs/heads/main\u001fahead 2, behind 3\nrefs/heads/feature/a\u001fgone\n", "main");

        Assert.AreEqual("origin/main", list.DefaultBranch);
        Assert.AreEqual(new ProjectGitBranch("main", Id1, true, "origin/main", 2, 3, false, "/work", "2023-11-14T22:13:20.0000000Z"), list.Branches[0]);
        Assert.AreEqual(("feature/a", false, true), (list.Branches[1].Name, list.Branches[1].Current, list.Branches[1].Gone));
        CollectionAssert.AreEqual(new[] { "origin/main" }, list.RemoteBranches.Select(static branch => branch.Name).ToArray());
        CollectionAssert.AreEqual(new[] { $"v1 {Id2} True" }, list.Tags.Select(static tag => $"{tag.Name} {tag.Commit} {tag.Annotated}").ToArray());
        CollectionAssert.AreEquivalent(new[] { Id1, Id2 }, list.Tips);
        // Without the counts, a branch has none: that is not the same as zero.
        Assert.IsNull(ProjectGitRefs.Parse(output, null, null).Branches[0].Ahead);
    }

    [TestMethod]
    public void Addresses_NeverShowAPassword()
    {
        foreach (var (address, shown) in new[]
        {
            ("https://user:secret@example.invalid/a.git", "https://example.invalid/a.git"),
            ("https://token@example.invalid/a.git", "https://example.invalid/a.git"),
            ("ssh://git@example.invalid/a.git", "ssh://git@example.invalid/a.git"),
            ("git@example.invalid:a/b.git", "git@example.invalid:a/b.git"),
            ("fatal: unable to access 'https://user:secret@example.invalid/': no", "fatal: unable to access 'https://example.invalid/': no"),
        })
            Assert.AreEqual(shown, ProjectGitRefs.WithoutCredentials(address));

        var remotes = ProjectGitRefs.ParseRemotes("remote.origin.url\nhttps://user:secret@example.invalid/a.git\0remote.origin.pushurl\ngit@example.invalid:a.git\0remote.a.b.url\n/folder\0");
        CollectionAssert.AreEqual(new[] { new ProjectGitRemote("origin", "https://example.invalid/a.git", "git@example.invalid:a.git"), new ProjectGitRemote("a.b", "/folder", null) }, remotes);
        Assert.AreEqual("fatal: Authentication failed for 'https://example.invalid/'",
            ProjectGitActions.Message(new(128, "", "hint: a hint\nfatal: Authentication failed for 'https://user:secret@example.invalid/'\n")));
    }

    [TestMethod]
    [DataRow("push", "--force", null, "origin")]
    [DataRow("push", "a", null, "--upload-pack=x")]
    [DataRow("push", "a", null, null)]
    [DataRow("fetch", null, null, "--upload-pack=x")]
    [DataRow("branchCreate", "-D", null, null)]
    [DataRow("branchCreate", "a", "--orphan", null)]
    [DataRow("branchCreate", "a b", null, null)]
    [DataRow("branchCreate", "HEAD", null, null)]
    [DataRow("branchDelete", "a..b", null, null)]
    [DataRow("branchUpstream", "a", "-x", null)]
    [DataRow("merge", null, "--exec=x", null)]
    [DataRow("rebase", null, "--exec=x", null)]
    [DataRow("cherryPick", null, "main", null)]
    [DataRow("reset", null, "main", null)]
    [DataRow("checkoutCommit", null, "main", null)]
    [DataRow("tagCreate", "-d", null, null)]
    [DataRow("remoteRemove", "-x", null, null)]
    [DataRow("unknown", "a", null, null)]
    [DataRow(null, null, null, null)]
    public void Actions_RefuseWhatGitWouldReadAsAnOptionOrAnExpression(string? action, string? name, string? target, string? remote)
        => Assert.IsNull(ProjectGitActions.Plan(new(Epoch, "p", null, action) { Name = name, Target = target, Remote = remote, Mode = action == "reset" ? "hard" : null }));

    [TestMethod]
    public void Remotes_TakeAddressesButNoProgramToRun()
    {
        foreach (var url in new[] { "https://example.invalid/a.git", "git@example.invalid:a.git", "ssh://git@[::1]:22/a.git", "/folder/a.git", @"C:\a.git", "../a.git" }) Assert.IsTrue(ProjectGitActions.IsUrl(url), url);
        foreach (var url in new[] { null, "", " ", "-x", "--upload-pack=x", "ext::sh -c x", "fd::17", "a\nb" }) Assert.IsFalse(ProjectGitActions.IsUrl(url), url);
    }

    [TestMethod]
    [DataRow("fatal: could not read Username for 'https://x': terminal prompts disabled", "authentication")]
    [DataRow("git@x: Permission denied (publickey).\nfatal: Could not read from remote repository.", "authentication")]
    [DataRow("fatal: unable to access 'https://x/': Could not resolve host: x", "unreachable")]
    [DataRow("fatal: Not possible to fast-forward, aborting.", "diverged")]
    [DataRow(" ! [rejected]        main -> main (fetch first)", "rejected")]
    [DataRow("fatal: The current branch a has no upstream branch.", "no_upstream")]
    [DataRow("error: the branch 'a' is not fully merged.", "not_merged")]
    [DataRow("error: Your local changes to the following files would be overwritten by merge:", "dirty")]
    [DataRow("fatal: a branch named 'a' already exists", "exists")]
    [DataRow("fatal: something else", "failed")]
    public void WhatGitSaid_HasACode(string error, string status) => Assert.AreEqual(status, ProjectGitActions.StatusOf(new(1, "", error)));

    [TestMethod]
    public void RebaseSteps_AreCheckedAgainstTheCommits_AndMeltedIntoTheOneBefore()
    {
        ProjectGitRebaseStep Step(string commit, string action, string? message = null) => new(commit, action, message);
        Assert.AreEqual("changed", ProjectGitRebase.Check([Step(Id1, "pick")], [Id1, Id2]).Status, "A commit the page did not know of is never dropped in silence.");
        Assert.AreEqual("changed", ProjectGitRebase.Check([Step(Id1, "pick"), Step(Id1, "drop")], [Id1, Id2]).Status);
        Assert.AreEqual("invalid", ProjectGitRebase.Check([Step(Id1, "squash"), Step(Id2, "pick")], [Id1, Id2]).Status, "Nothing to melt into.");
        Assert.AreEqual("invalid", ProjectGitRebase.Check([Step(Id1, "drop"), Step(Id2, "fixup")], [Id1, Id2]).Status);
        Assert.AreEqual("invalid", ProjectGitRebase.Check([Step(Id1, "exec")], [Id1]).Status);
        Assert.AreEqual("invalid", ProjectGitRebase.Check([Step(Id1, "pick", " ")], [Id1]).Status);
        Assert.AreEqual("nothing", ProjectGitRebase.Check([Step(Id1, "drop")], [Id1]).Status);

        var (status, groups, dropped) = ProjectGitRebase.Check([Step(Id2, "pick"), Step(Id1, "squash"), Step(Id3, "drop")], [Id1, Id2, Id3]);
        Assert.AreEqual("ok", status);
        CollectionAssert.AreEqual(new[] { Id2, Id1 }, groups[0].Combined.ToArray());
        var message = new string('a', 40);
        Assert.AreEqual($"drop {Id3}\npick {Id2}\nfixup {Id1} # squash\nfixup -C {message} # message\n", ProjectGitRebase.Instructions(groups, dropped, new Dictionary<string, string> { [Id2] = message }));

        Assert.AreEqual(new Version(2, 54, 0), ProjectGitRebase.ParseVersion("git version 2.54.0 (Apple Git-157)\n"));
        Assert.AreEqual(new Version(2, 39, 0), ProjectGitRebase.ParseVersion("git version 2.39.0.windows.2"));
        Assert.IsNull(ProjectGitRebase.ParseVersion("nothing"));
    }

    [TestMethod]
    public async Task History_ComesInPagesThatStayOnTheCommitsTheFirstOneStartedFrom()
    {
        using var repository = await Repository.CreateAsync();
        for (var index = 1; index <= 7; index++) await repository.CommitFileAsync("a.txt", $"{index}\n", $"commit {index}");

        var first = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Limit: 3));
        Assert.AreEqual(("ok", true), (first.End.Status, first.End.More));
        CollectionAssert.AreEqual(new[] { "commit 7", "commit 6", "commit 5" }, first.Subjects);
        Assert.AreEqual(first.Commits[1].Id, first.Commits[0].Parents.Single());

        // What is committed meanwhile does not shift the next page.
        await repository.CommitFileAsync("a.txt", "8\n", "commit 8");
        var second = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Snapshot: first.End.Snapshot, Skip: 3, Limit: 5));
        CollectionAssert.AreEqual(new[] { "commit 4", "commit 3", "commit 2", "commit 1", "start" }, second.Subjects);
        Assert.IsFalse(second.End.More, "A page that is just full is the last one when there is nothing older.");

        Assert.AreEqual("stale_snapshot", (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Snapshot: "unknown"))).End.Status);
        Assert.AreEqual("invalid", (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Limit: 100_000))).End.Status);
        Assert.AreEqual("invalid", (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "ref", Reference: "--all"))).End.Status);
        Assert.AreEqual("not_found", (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "ref", Reference: "nowhere"))).End.Status);
    }

    [TestMethod]
    public async Task History_OfAnEmptyRepositoryIsEmpty()
    {
        using var repository = await Repository.CreateAsync(empty: true);
        foreach (var scope in new[] { "all", "head" })
        {
            var page = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, scope));
            Assert.AreEqual(("ok", 0, false), (page.End.Status, page.Commits.Length, page.End.More));
        }

        var overview = await repository.OverviewAsync();
        Assert.AreEqual(("ok", (string?)null, 0), (overview.Status, overview.Head, overview.Branches.Length));
    }

    [TestMethod]
    public async Task History_IsSearchedByMessageAuthorPathAndId()
    {
        using var repository = await Repository.CreateAsync();
        await repository.CommitFileAsync("src/Parser.cs", "1", "Fix the PARSER");
        await repository.CommitFileAsync("src/Lexer.cs", "1", "Fix [a-z]* in the lexer");
        await repository.CommitFileAsync("-odd name.txt", "1", "--all is a text here");
        await repository.GitAsync("commit", "-q", "--allow-empty", "--author", "Ada Example <ada@example.invalid>", "-m", "Fix by another author");
        async Task<string[]> Search(string[]? words = null, string? author = null, string? path = null)
        {
            var page = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Words: words, Author: author, Path: path));
            Assert.AreEqual("ok", page.End.Status);
            return page.Subjects;
        }

        CollectionAssert.AreEqual(new[] { "Fix the PARSER" }, await Search(["fix", "parser"]));
        CollectionAssert.AreEqual(new[] { "Fix [a-z]* in the lexer" }, await Search(["[a-z]*"]), "A search is a text, never an expression.");
        CollectionAssert.AreEqual(new[] { "--all is a text here" }, await Search(["--all"]));
        CollectionAssert.AreEqual(new[] { "Fix by another author" }, await Search(["fix"], author: "ADA@"));
        CollectionAssert.AreEqual(new[] { "Fix the PARSER" }, await Search(path: "src/Parser.cs"));
        CollectionAssert.AreEqual(new[] { "Fix [a-z]* in the lexer", "Fix the PARSER" }, await Search(path: "src"));
        CollectionAssert.AreEqual(new[] { "Fix the PARSER" }, await Search(path: "parser"), "A part of a path, in any case.");
        CollectionAssert.AreEqual(new[] { "--all is a text here" }, await Search(path: "-odd name.txt"));
        CollectionAssert.AreEqual(Array.Empty<string>(), await Search(["nothing like it"]));

        var lexer = (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Words: ["lexer"]))).Commits.Single();
        CollectionAssert.AreEqual(new[] { "Fix [a-z]* in the lexer" }, await Search([lexer.Id[..8]]), "The first digits of a commit find it.");
    }

    [TestMethod]
    public async Task History_OfOneBranchFollowsItsLineage()
    {
        using var repository = await Repository.CreateAsync();
        await repository.CommitFileAsync("main.txt", "1", "base");
        await repository.GitAsync("switch", "-q", "-c", "topic");
        await repository.CommitFileAsync("topic.txt", "1", "topic 1");
        await repository.CommitFileAsync("topic.txt", "2", "topic 2");
        await repository.GitAsync("switch", "-q", "main");
        await repository.CommitFileAsync("main.txt", "2", "main 2");
        await repository.GitAsync("merge", "-q", "--no-ff", "-m", "merge topic", "topic");
        await repository.GitAsync("branch", "other", "main~1");
        async Task<string[]> Walk(string scope, string? reference = null, string? exclude = null, bool firstParent = false)
            => [.. (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, scope, reference, exclude, firstParent))).Subjects.Order(StringComparer.Ordinal)];

        CollectionAssert.AreEqual(new[] { "base", "start", "topic 1", "topic 2" }, await Walk("ref", "topic"));
        CollectionAssert.AreEqual(new[] { "base", "main 2", "merge topic", "start", "topic 1", "topic 2" }, await Walk("head"));
        CollectionAssert.AreEqual(new[] { "base", "main 2", "merge topic", "start" }, await Walk("head", firstParent: true), "What happened on the branch itself.");
        CollectionAssert.AreEqual(new[] { "topic 1", "topic 2" }, await Walk("ref", "topic", exclude: "other"));
        CollectionAssert.AreEqual(await Walk("head"), await Walk("all"));
    }

    [TestMethod]
    public async Task History_OfCommitsOfOneSecondHasEachOneAboveItsParents()
    {
        using var repository = await Repository.CreateAsync();
        // A branch at each commit, all of one second, as a rebase that moves the branches in its middle leaves them.
        var input = new System.Text.StringBuilder();
        for (var index = 1; index <= 9; index++)
            input.Append("commit refs/heads/stack").Append(index).Append("\ncommitter Test <test@example.invalid> 1800000000 +0000\ndata 2\nc").Append(index).Append("\nfrom ").Append(index == 1 ? "refs/heads/main^0" : $"refs/heads/stack{index - 1}").Append("\n\n");
        await repository.ImportAsync(input.ToString());
        var whole = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all"));
        CollectionAssert.AreEqual(new[] { "c9", "c8", "c7", "c6", "c5", "c4", "c3", "c2", "c1", "start" }, whole.Subjects);

        // A page does not end among them: only together are they put in order. The next one goes on where it says.
        var first = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Limit: 4));
        var second = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Snapshot: first.End.Snapshot, Skip: first.End.Next, Limit: 4));
        Assert.AreEqual((9, 9, true), (first.Commits.Length, first.End.Next, first.End.More));
        Assert.AreEqual((10, false), (second.End.Next, second.End.More));
        CollectionAssert.AreEqual(whole.Subjects, first.Subjects.Concat(second.Subjects).ToArray());
    }

    [TestMethod]
    public async Task History_OfOneDateAltogether_IsCutNevertheless_AndLosesNoCommit()
    {
        using var repository = await Repository.CreateAsync();
        var input = new System.Text.StringBuilder();
        const int count = ProjectGitHistory.MaximumOverrun + 300;
        for (var index = 1; index <= count; index++)
            input.Append("commit refs/heads/main\ncommitter Test <test@example.invalid> 1800000000 +0000\ndata 5\n").Append(index.ToString("D5")).Append('\n').Append(index == 1 ? "from refs/heads/main^0\n" : "").Append('\n');
        await repository.ImportAsync(input.ToString());

        var first = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "head", Limit: 100));
        Assert.AreEqual((ProjectGitHistory.MaximumOverrun + 100, true), (first.Commits.Length, first.End.More));
        var second = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "head", Snapshot: first.End.Snapshot, Skip: first.End.Next, Limit: 1000));
        Assert.IsFalse(second.End.More);
        CollectionAssert.AreEqual(Enumerable.Range(1, count).Reverse().Select(static index => index.ToString("D5")).Append("start").ToArray(), first.Subjects.Concat(second.Subjects).ToArray());
    }

    [TestMethod]
    public async Task History_FindsACommitByItsId_OnlyInWhatIsSearched()
    {
        using var repository = await Repository.CreateAsync();
        await repository.CommitFileAsync("main.txt", "1", "base");
        await repository.GitAsync("switch", "-q", "-c", "topic");
        await repository.CommitFileAsync("topic.txt", "1", "topic 1");
        await repository.GitAsync("switch", "-q", "main");
        await repository.CommitFileAsync("main.txt", "2", "main 2");
        await repository.GitAsync("merge", "-q", "--no-ff", "-m", "merge topic", "topic");
        await repository.CommitFileAsync("main.txt", "3", "main 3");
        async Task<string> Id(string revision) => await repository.LineAsync("rev-parse", revision);
        async Task<string> Find(string id, string scope = "all", string? reference = null, string? exclude = null, bool firstParent = false, string? author = null, string? path = null)
            => string.Join(',', (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, scope, reference, exclude, firstParent, [id], author, path))).Subjects);
        var (start, topic, tip) = (await Id("main~4"), await Id("topic"), await Id("main"));

        Assert.AreEqual("topic 1", await Find(topic[..9]));
        Assert.AreEqual("topic 1", await Find(topic[..9].ToUpperInvariant(), "head"), "The merge brought it.");
        Assert.AreEqual("", await Find(topic, "head", firstParent: true), "It is not on the line of first parents.");
        Assert.AreEqual("base", await Find(await Id("main~3"), "head", firstParent: true));
        Assert.AreEqual("", await Find(tip, "ref", "refs/heads/topic"), "Another branch does not have it.");
        Assert.AreEqual("topic 1", await Find(topic, "ref", "refs/heads/topic", exclude: await Id("main~3")));
        Assert.AreEqual("", await Find(await Id("main~3"), "ref", "refs/heads/topic", exclude: await Id("main~3")), "It is left out.");
        Assert.AreEqual("topic 1", await Find(topic, author: "TEST@"));
        Assert.AreEqual("", await Find(topic, author: "somebody"));
        Assert.AreEqual("topic 1", await Find(topic, path: "topic.txt"));
        Assert.AreEqual("", await Find(topic, path: "main.txt"));
        Assert.AreEqual("start", await Find(start, path: "start.txt"), "The first commit has no parent.");
        // A branch whose name could be the first digits of a commit is none.
        await repository.GitAsync("branch", "beef", "topic");
        Assert.AreEqual("", await Find("beef"));
    }

    [TestMethod]
    public void CommitsOfOneDate_KeepTheirOrderWhereNoneIsAParent()
    {
        ProjectGitHistoryCommit Commit(string id, params string[] parents) => new(id, id[..7], parents, "Test", "", id[..1]);
        var ordered = ProjectGitHistory.ChildrenFirst([Commit(Id3), Commit(Id1), Commit(Id2, Id1, new string('9', 40))]);
        CollectionAssert.AreEqual(new[] { Id3, Id2, Id1 }, ordered.Select(static commit => commit.Id).ToArray());
        // What is no history of git is given as it came.
        Assert.HasCount(2, ProjectGitHistory.ChildrenFirst([Commit(Id1, Id2), Commit(Id2, Id1)]));
    }

    [TestMethod]
    public async Task History_StopsGitWhenThePageGoesAway()
    {
        using var repository = await Repository.CreateAsync();
        await repository.FillAsync(3000);
        using var stop = new CancellationTokenSource();
        var seen = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in repository.Service.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Limit: 1000), stop.Token))
            {
                seen += item.Commits?.Length ?? 0;
                await stop.CancelAsync();
            }
        }).WithinAsync(TestTime.Limit(TimeSpan.FromSeconds(30)));
        Assert.IsGreaterThan(0, seen);
        Assert.IsLessThan(1000, seen);
        // The rest is still read page by page, each from where the one before ended.
        var first = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Limit: 1000));
        var last = await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "all", Snapshot: first.End.Snapshot, Skip: 2900, Limit: 1000));
        Assert.AreEqual((1000, true, 101, false), (first.Commits.Length, first.End.More, last.Commits.Length, last.End.More));
        Assert.AreEqual("start", last.Subjects[^1]);
    }

    [TestMethod]
    public async Task Overview_ListsTheRepository_AndIsUnchangedUntilItIs()
    {
        using var repository = await Repository.CreateAsync();
        await repository.WithRemoteAsync();
        await repository.CommitFileAsync("a.txt", "1", "ahead");
        await repository.GitAsync("branch", "feature/a");
        await repository.GitAsync("tag", "-a", "v1", "-m", "one");
        repository.Write("a.txt", "set aside");
        await repository.GitAsync("stash", "push", "-q", "-m", "my changes");

        var overview = await repository.OverviewAsync();
        Assert.AreEqual(("ok", "main", false, false), (overview.Status, overview.Branch, overview.Detached, overview.Busy));
        Assert.AreEqual("feature/a False - -, main True origin/main 1", string.Join(", ", overview.Branches.Select(static branch => $"{branch.Name} {branch.Current} {branch.Upstream ?? "-"} {branch.Ahead?.ToString() ?? "-"}")));
        CollectionAssert.AreEqual(new[] { "origin/main" }, overview.RemoteBranches.Select(static branch => branch.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "v1" }, overview.Tags.Select(static tag => tag.Name).ToArray());
        Assert.AreEqual("origin", overview.Remotes.Single().Name);
        Assert.AreEqual("On main: my changes", overview.Stashes.Single().Message);

        var again = await repository.OverviewAsync(overview.Revision);
        Assert.AreEqual(("unchanged", overview.Revision), (again.Status, again.Revision));
        await repository.GitAsync("branch", "feature/b");
        var next = await repository.OverviewAsync(overview.Revision);
        Assert.AreEqual("ok", next.Status);
        Assert.AreEqual(overview.TipsRevision, next.TipsRevision, "Another name for a commit does not change the history.");

        var detail = await repository.Service.CommitAsync(new(Epoch, repository.ProjectId, null, overview.Head), default);
        Assert.AreEqual(("ok", "ahead", "Test", "test@example.invalid", 1), (detail.Status, detail.Message, detail.Author, detail.AuthorEmail, detail.Parents.Length));
        Assert.AreEqual("not_found", (await repository.Service.CommitAsync(new(Epoch, repository.ProjectId, null, Id1), default)).Status);
        Assert.AreEqual("invalid", (await repository.Service.CommitAsync(new(Epoch, repository.ProjectId, null, "HEAD"), default)).Status);
    }

    [TestMethod]
    public async Task Branches_AreMadeRenamedFollowedAndDeleted()
    {
        using var repository = await Repository.CreateAsync();
        await repository.WithRemoteAsync();
        await repository.ActAsync("ok", new("branchCreate") { Name = "topic", Checkout = true });
        Assert.AreEqual("topic", await repository.LineAsync("branch", "--show-current"));
        await repository.CommitFileAsync("topic.txt", "1", "topic");
        await repository.ActAsync("ok", new("push") { Name = "topic", Remote = "origin", SetUpstream = true });
        Assert.AreEqual("origin/topic", await repository.LineAsync("rev-parse", "--abbrev-ref", "topic@{upstream}"));
        await repository.ActAsync("ok", new("branchUpstream") { Name = "topic" });
        Assert.IsNull((await repository.OverviewAsync()).Branches.Single(static branch => branch.Name == "topic").Upstream);
        await repository.ActAsync("ok", new("branchUpstream") { Name = "topic", Target = "refs/remotes/origin/topic" });
        await repository.ActAsync("ok", new("branchRename") { Name = "topic", NewName = "theme" });
        await repository.ActAsync("ok", new("branchCreate") { Name = "copy", Target = "origin/topic", SetUpstream = true });
        await repository.ActAsync("exists", new("branchCreate") { Name = "copy" });

        // Its commit is on no other branch once the remote one is gone: only a forced deletion takes it.
        await repository.GitAsync("switch", "-q", "main");
        await repository.ActAsync("ok", new("remoteBranchDelete") { Name = "topic", Remote = "origin" });
        await repository.ActAsync("ok", new("branchDelete") { Name = "copy", Force = true });
        await repository.ActAsync("not_merged", new("branchDelete") { Name = "theme" });
        await repository.ActAsync("ok", new("branchDelete") { Name = "theme", Force = true });
        var overview = await repository.OverviewAsync();
        CollectionAssert.AreEqual(new[] { "main" }, overview.Branches.Select(static branch => branch.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "origin/main" }, overview.RemoteBranches.Select(static branch => branch.Name).ToArray());
    }

    [TestMethod]
    public async Task FetchPullAndPush_SayWhenTheBranchesWentDifferentWays()
    {
        using var repository = await Repository.CreateAsync();
        var other = await repository.WithRemoteAsync();
        await repository.CommitFileInAsync(other, "b.txt", "1", "theirs");
        await repository.GitInAsync(other, "push", "-q");

        await repository.ActAsync("ok", new("fetch") { Prune = true });
        var fetched = await repository.OverviewAsync();
        Assert.AreEqual((0, 1), (fetched.Branches.Single().Ahead, fetched.Branches.Single().Behind));
        Assert.IsNotNull(fetched.LastFetchedAt);
        await repository.ActAsync("ok", new("pull"));
        await repository.ActAsync("ok", new("fetch") { Remote = "origin" });

        await repository.CommitFileInAsync(other, "b.txt", "2", "theirs 2");
        await repository.GitInAsync(other, "push", "-q");
        await repository.CommitFileAsync("a.txt", "1", "mine");
        await repository.PushAsync("rejected", "main");
        await repository.ActAsync("diverged", new("pull") { Mode = "ff" });
        await repository.ActAsync("ok", new("pull") { Mode = "rebase", Autostash = true });
        Assert.AreEqual("mine", await repository.LineAsync("log", "-1", "--format=%s"));
        await repository.PushAsync("ok", "main");

        await repository.GitAsync("commit", "-q", "--amend", "-m", "mine again");
        await repository.PushAsync("rejected", "main");
        await repository.PushAsync("ok", "main", force: true);
        // A lease does not hold over what somebody else pushed since.
        await repository.GitInAsync(other, "fetch", "-q");
        await repository.GitInAsync(other, "reset", "-q", "--hard", "origin/main");
        await repository.CommitFileInAsync(other, "b.txt", "3", "theirs 3");
        await repository.GitInAsync(other, "push", "-q");
        await repository.GitAsync("commit", "-q", "--amend", "-m", "mine once more");
        await repository.PushAsync("rejected", "main", force: true);

        await repository.ActAsync("ok", new("branchCreate") { Name = "alone", Checkout = true });
        await repository.PushAsync("no_upstream", "alone");
        await repository.ActAsync("no_upstream", new("pull"));
    }

    [TestMethod]
    public async Task Push_ReplacesOnlyTheBranchThatIsFollowed_AndOnlyTheCommitThatWasShown()
    {
        using var repository = await Repository.CreateAsync();
        var other = await repository.WithRemoteAsync();
        // Every way the configuration of git has to send more than one branch along.
        await repository.GitAsync("config", "push.default", "matching");
        await repository.GitAsync("config", "remote.origin.push", "+refs/heads/*:refs/heads/*");
        async Task<string> There(string branch) => (await repository.LineAsync("ls-remote", "origin", "refs/heads/" + branch)).Split('\t')[0];
        foreach (var name in new[] { "side", "topic" })
        {
            await repository.GitAsync("switch", "-q", "-c", name, "main");
            await repository.CommitFileAsync(name + ".txt", "1", name);
        }

        // The branch follows one of another name, and the remote has one of its own name too.
        await repository.GitAsync("push", "-q", "origin", "side:side", "side:topic", "topic:review/topic");
        await repository.GitAsync("branch", "-q", "--set-upstream-to=origin/review/topic", "topic");
        await repository.GitAsync("branch", "-q", "--set-upstream-to=origin/side", "side");
        var (main, side) = (await There("main"), await There("side"));
        // Each of them has something else here: all of it would be pushed by a push without a branch.
        foreach (var name in new[] { "main", "side", "topic" })
        {
            await repository.GitAsync("switch", "-q", name);
            await repository.GitAsync("commit", "-q", "--amend", "-m", name + " again");
        }

        await repository.PushAsync("rejected", "topic");
        await repository.ActAsync("invalid", new("push") { Name = "topic", Target = "refs/remotes/origin/review/topic", Force = true });
        await repository.ActAsync("changed", new("push") { Name = "topic", Target = "refs/remotes/origin/topic", Force = true, Expected = side });
        await repository.ActAsync("rejected", new("push") { Name = "topic", Target = "refs/remotes/origin/review/topic", Force = true, Expected = main });
        await repository.PushAsync("ok", "topic", force: true);
        Assert.AreEqual(await repository.LineAsync("rev-parse", "topic"), await There("review/topic"));
        Assert.AreEqual((main, side, side), (await There("main"), await There("side"), await There("topic")));

        // One that is not checked out is pushed the same way.
        await repository.GitAsync("switch", "-q", "main");
        await repository.PushAsync("ok", "side", force: true);
        Assert.AreEqual((main, await repository.LineAsync("rev-parse", "side"), side), (await There("main"), await There("side"), await There("topic")));

        // What the page shows is what may be replaced, even when a fetch in between brought the commits of somebody else.
        var shown = (await repository.OverviewAsync()).RemoteBranches.Single(static branch => branch.Name == "origin/side").Commit;
        await repository.GitInAsync(other, "fetch", "-q");
        await repository.GitInAsync(other, "switch", "-q", "side");
        await repository.CommitFileInAsync(other, "side.txt", "2", "theirs");
        await repository.GitInAsync(other, "push", "-q", "origin", "side");
        await repository.GitAsync("fetch", "-q");
        await repository.ActAsync("rejected", new("push") { Name = "side", Target = "refs/remotes/origin/side", Force = true, Expected = shown });
        Assert.AreEqual(await repository.GitInAsync(other, "rev-parse", "side"), await There("side") + "\n");
        await repository.ActAsync("changed", new("push") { Name = "nowhere", Target = "refs/remotes/origin/side" });
    }

    [TestMethod]
    public async Task Branches_WithTheNameOfATag_AreTakenByTheirFullName()
    {
        using var repository = await Repository.CreateAsync();
        await repository.WithRemoteAsync();
        await repository.GitAsync("switch", "-q", "-c", "topic");
        await repository.CommitFileAsync("topic.txt", "1", "of the branch");
        await repository.GitAsync("push", "-q", "origin", "topic");
        await repository.GitAsync("tag", "topic", "main");
        await repository.GitAsync("tag", "origin/topic", "main");
        await repository.GitAsync("switch", "-q", "main");
        var commit = await repository.LineAsync("rev-parse", "refs/heads/topic");

        CollectionAssert.AreEqual(new[] { "of the branch", "start" }, (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "ref", "refs/heads/topic"))).Subjects);
        CollectionAssert.AreEqual(new[] { "start" }, (await repository.HistoryAsync(new(Epoch, repository.ProjectId, null, "ref", "refs/tags/topic"))).Subjects);
        await repository.ActAsync("ok", new("branchCreate") { Name = "copy", Target = "refs/remotes/origin/topic", SetUpstream = true });
        await repository.ActAsync("ok", new("branchCreate") { Name = "second", Target = "refs/heads/topic" });
        await repository.ActAsync("ok", new("branchUpstream") { Name = "second", Target = "refs/remotes/origin/topic" });
        foreach (var name in new[] { "copy", "second" })
        {
            var made = (await repository.OverviewAsync()).Branches.Single(branch => branch.Name == name);
            Assert.AreEqual((commit, "origin/topic"), (made.Commit, made.Upstream));
        }

        await repository.ActAsync("ok", new("merge") { Target = "refs/heads/topic", Mode = "noff" });
        Assert.AreEqual(commit, await repository.LineAsync("rev-parse", "HEAD^2"));
        // The message has the shortest name that is not that of the tag too, and the usual one where there is no such tag.
        foreach (var (target, message) in new[] { ("refs/heads/topic", "Merge branch 'heads/topic'"), ("refs/heads/second", "Merge branch 'second'"), ("refs/remotes/origin/topic", "Merge remote-tracking branch 'remotes/origin/topic'") })
        {
            await repository.GitAsync("reset", "-q", "--hard", "refs/tags/topic");
            await repository.ActAsync("ok", new("merge") { Target = target, Mode = "noff" });
            Assert.AreEqual(message, await repository.LineAsync("log", "-1", "--format=%s"));
        }
    }

    [TestMethod]
    public async Task Remotes_AreAddedChangedAndRemoved_AndTagsPushed()
    {
        using var repository = await Repository.CreateAsync();
        await repository.WithRemoteAsync();
        await repository.ActAsync("ok", new("remoteAdd") { Name = "fork", Url = "https://user:secret@example.invalid/a.git" });
        Assert.AreEqual("https://example.invalid/a.git", (await repository.OverviewAsync()).Remotes.Single(static remote => remote.Name == "fork").Url);
        await repository.ActAsync("ok", new("remoteUrl") { Name = "fork", Url = "/nowhere" });
        await repository.ActAsync("ok", new("remoteRemove") { Name = "fork" });
        await repository.ActAsync("ok", new("remotePrune") { Name = "origin" });

        await repository.ActAsync("ok", new("tagCreate") { Name = "light" });
        await repository.ActAsync("ok", new("tagCreate") { Name = "v1", Message = "-m first" });
        Assert.AreEqual("-m first", await repository.LineAsync("tag", "-l", "--format=%(contents:subject)", "v1"));
        await repository.ActAsync("exists", new("tagCreate") { Name = "v1" });
        await repository.ActAsync("ok", new("tagPush") { Name = "v1", Remote = "origin" });
        StringAssert.Contains(await repository.LineAsync("ls-remote", "--tags", "origin", "v1"), "refs/tags/v1");
        await repository.ActAsync("ok", new("remoteTagDelete") { Name = "v1", Remote = "origin" });
        await repository.ActAsync("ok", new("tagDelete") { Name = "v1" });
        CollectionAssert.AreEqual(new[] { "light" }, (await repository.OverviewAsync()).Tags.Select(static tag => tag.Name).ToArray());
    }

    [TestMethod]
    public async Task Stashes_AreNamedByTheirCommit()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("start.txt", "one");
        await repository.ActAsync("ok", new("stashPush") { Message = "one" });
        repository.Write("new.txt", "two");
        await repository.ActAsync("ok", new("stashPush") { Message = "two", Untracked = true });
        Assert.IsFalse(File.Exists(repository.At("new.txt")));
        var stashes = (await repository.OverviewAsync()).Stashes;
        CollectionAssert.AreEqual(new[] { "On main: two", "On main: one" }, stashes.Select(static stash => stash.Message).ToArray());

        await repository.ActAsync("ok", new("stashDrop") { Target = stashes[0].Commit });
        await repository.ActAsync("changed", new("stashDrop") { Target = stashes[0].Commit });
        await repository.ActAsync("ok", new("stashApply") { Target = stashes[1].Commit });
        Assert.AreEqual("one", File.ReadAllText(repository.At("start.txt")));
        await repository.GitAsync("checkout", "-q", "--", ".");
        await repository.ActAsync("ok", new("stashPop") { Target = stashes[1].Commit });
        Assert.IsEmpty((await repository.OverviewAsync()).Stashes);
        await repository.ActAsync("invalid", new("stashDrop") { Target = "stash@{0}" });
    }

    [TestMethod]
    public async Task Stash_ThatConflictsIsKept_AndItsMarksAreNotCommitted()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("start.txt", "stashed");
        await repository.ActAsync("ok", new("stashPush"));
        await repository.CommitFileAsync("start.txt", "committed", "other");
        var stash = (await repository.OverviewAsync()).Stashes.Single().Commit;
        await repository.ActAsync("conflicts", new("stashPop") { Target = stash });
        var stopped = await repository.OverviewAsync();
        Assert.AreEqual((null, 1, 1), (stopped.Operation, stopped.Conflicts.Length, stopped.Stashes.Length));
        await repository.CommitAsync("conflicts", "Marks", ["start.txt"]);

        await repository.ActAsync("markers", new("resolve") { Name = "start.txt" });
        await repository.ActAsync("ok", new("resolve") { Name = "start.txt", Mode = "theirs" });
        await repository.CommitAsync("ok", "Resolved", ["start.txt"]);
        Assert.AreEqual("stashed", await repository.LineAsync("show", "HEAD:start.txt"));
    }

    [TestMethod]
    public void ConflictMarks_AreFoundInAFileOfAnySizeAndEncoding()
    {
        var folder = Directory.CreateTempSubdirectory("CodeAlta-marks-").FullName;
        try
        {
            ConflictMarks Look(string text, System.Text.Encoding? encoding = null) { File.WriteAllText(Path.Combine(folder, "a.txt"), text, encoding ?? new System.Text.UTF8Encoding(false)); return ProjectGitChanges.FindConflictMarks(folder, "a.txt"); }
            const string both = "a\n<<<<<<< HEAD\nb\n=======\nc\n>>>>>>> topic\n";
            Assert.AreEqual(ConflictMarks.Found, Look(both));
            Assert.AreEqual(ConflictMarks.Found, Look(both.Replace("\n", "\r\n", StringComparison.Ordinal)));
            Assert.AreEqual(ConflictMarks.Found, Look(both[2..], new System.Text.UTF8Encoding(true)), "Right after the mark of the encoding.");
            Assert.AreEqual(ConflictMarks.Found, Look(both, System.Text.Encoding.Unicode));
            Assert.AreEqual(ConflictMarks.Found, Look(both, System.Text.Encoding.BigEndianUnicode));
            Assert.AreEqual(ConflictMarks.Found, Look("<<<<<<<<<\n=========\n>>>>>>>>>"), "Longer ones, without a name and without an end of line.");
            // Wherever a read of the file ends: in the mark, before it, after it.
            for (var length = 64 * 1024 - 20; length < 64 * 1024 + 4; length++) Assert.AreEqual(ConflictMarks.Found, Look(new string('x', length) + "\n" + both), $"{length}");
            foreach (var text in new[] { "", "a\n", "<<<<<<< HEAD\nb\n", "title\n=======\n", " <<<<<<< a\n >>>>>>> b\n", "<<<<<<<a\n>>>>>>>b\n", "x <<<<<<< a\nx >>>>>>> b\n", "<<<<<< a\n>>>>>> b\n", "><<<<<<< a\n<>>>>>>> b\n" })
                Assert.AreEqual(ConflictMarks.None, Look(text), text);
            Directory.CreateDirectory(Path.Combine(folder, "module"));
            Assert.AreEqual((ConflictMarks.None, ConflictMarks.None), (ProjectGitChanges.FindConflictMarks(folder, "gone.txt"), ProjectGitChanges.FindConflictMarks(folder, "module")));
            Look(both);
            using (Unreadable(Path.Combine(folder, "a.txt"))) Assert.AreEqual(ConflictMarks.Unknown, ProjectGitChanges.FindConflictMarks(folder, "a.txt"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public async Task Conflicts_ThatAreFarDownOrCannotBeRead_AreNotCommitted()
    {
        using var repository = await Repository.CreateAsync();
        // Larger than what the view shows of a file, with the conflict at its end.
        var lines = string.Concat(Enumerable.Range(0, 80_000).Select(static index => $"line {index} of a long file\n"));
        Assert.IsGreaterThan(ProjectGitService.MaximumFileBytes, lines.Length);
        await repository.CommitFileAsync("long.txt", lines + "end\n", "long");
        await repository.GitAsync("switch", "-q", "-c", "topic");
        await repository.CommitFileAsync("long.txt", lines + "topic\n", "topic");
        await repository.GitAsync("switch", "-q", "main");
        await repository.CommitFileAsync("long.txt", lines + "main\n", "main");
        await repository.ActAsync("conflicts", new("merge") { Target = "refs/heads/topic" });
        await repository.ActAsync("markers", new("resolve") { Name = "long.txt" });
        using (Unreadable(repository.At("long.txt"))) await repository.ActAsync("unchecked", new("resolve") { Name = "long.txt" });

        // A list of conflicts that git did not give is not a list without any.
        repository.Failing = static arguments => arguments.Contains("--unmerged");
        await repository.ActAsync("unchecked", new("resolve") { Name = "long.txt" });
        Assert.AreEqual("git_failed", (await repository.OverviewAsync()).Status);
        await repository.GitAsync("merge", "--abort");
        repository.Write("start.txt", "changed");
        await repository.CommitAsync("unchecked", "Not known", ["start.txt"]);
        Assert.AreEqual("main", await repository.LineAsync("log", "-1", "--format=%s"));
        repository.Failing = null;
        await repository.CommitAsync("ok", "Known", ["start.txt"]);
    }

    [TestMethod]
    public async Task Commit_TakesFilesThatWereStagedRemovedOrMovedWithGit()
    {
        using var repository = await Repository.CreateAsync();
        foreach (var name in new[] { "removed.txt", "moved.txt", "kept.txt", "partly.txt", "place" }) repository.Write(name, name + "\n1\n2\n3\n");
        await repository.GitAsync("add", "-A");
        await repository.GitAsync("commit", "-q", "-m", "files");
        async Task<string> Shown() => string.Join(' ', (await repository.GitAsync("show", "--name-status", "-M", "--format=", "HEAD")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static line => line.Replace('\t', ':')).Order(StringComparer.Ordinal));

        await repository.GitAsync("rm", "-q", "removed.txt", "kept.txt");
        await repository.GitAsync("mv", "moved.txt", "there.txt");
        await repository.CommitAsync("ok", "Removed and moved", ["removed.txt", "moved.txt", "there.txt"]);
        Assert.AreEqual("D:removed.txt R100:moved.txt:there.txt", await Shown());
        Assert.AreEqual("D  kept.txt", await repository.LineAsync("status", "--porcelain"), "What was not named stays staged.");
        await repository.CommitAsync("ok", "The other", ["kept.txt"]);

        // Staged once, changed again: the file is committed as it is now.
        repository.Write("partly.txt", "staged\n");
        await repository.GitAsync("add", "partly.txt");
        repository.Write("partly.txt", "staged\nand more\n");
        repository.Write("staged-new.txt", "1");
        await repository.GitAsync("add", "staged-new.txt");
        repository.Write("staged-new.txt", "2");
        await repository.CommitAsync("ok", "Partly", ["partly.txt", "staged-new.txt"]);
        Assert.AreEqual("staged\nand more\n2", await repository.GitAsync("show", "HEAD:partly.txt") + await repository.GitAsync("show", "HEAD:staged-new.txt"));

        // A file that made way for a folder, and the other way round.
        File.Delete(repository.At("place"));
        Directory.CreateDirectory(repository.At("place"));
        repository.Write("place/inside.txt", "1");
        await repository.CommitAsync("ok", "A folder", ["place", "place/inside.txt"]);
        Assert.AreEqual("A:place/inside.txt D:place", await Shown());
        Directory.Delete(repository.At("place"), recursive: true);
        repository.Write("place", "a file again");
        await repository.CommitAsync("ok", "A file", ["place", "place/inside.txt"]);
        Assert.AreEqual("A:place D:place/inside.txt", await Shown());
        Assert.AreEqual("", await repository.LineAsync("status", "--porcelain"));
        await repository.CommitAsync("changed", "Nowhere", ["never.txt"]);
    }

    [TestMethod]
    public async Task Commit_ThatAHookRefuses_LeavesWhatIsStagedAsItWas()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("old.txt", "old\nfile\n");
        await repository.GitAsync("add", "-A");
        await repository.GitAsync("commit", "-q", "-m", "files");
        repository.Write("start.txt", "staged");
        await repository.GitAsync("add", "start.txt");
        repository.Write("start.txt", "staged, then changed");
        await repository.GitAsync("mv", "old.txt", "new.txt");
        repository.Write("untracked.txt", "1");
        repository.Write("staged.txt", "1");
        await repository.GitAsync("add", "staged.txt");
        var before = (await repository.GitAsync("status", "--porcelain"), await repository.GitAsync("ls-files", "--stage"));
        var hook = repository.At(".git/hooks/pre-commit");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\necho the hook says no >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        string[] paths = ["start.txt", "old.txt", "new.txt", "untracked.txt", "staged.txt"];
        var refused = await repository.Service.CommitChangesAsync(new(Epoch, repository.ProjectId, null, "No", paths), default);
        Assert.AreEqual("failed", refused.Status);
        StringAssert.Contains(refused.Message, "the hook says no");
        Assert.AreEqual(before, (await repository.GitAsync("status", "--porcelain"), await repository.GitAsync("ls-files", "--stage")));

        File.Delete(hook);
        await repository.CommitAsync("ok", "Yes", paths);
        Assert.AreEqual("", await repository.LineAsync("status", "--porcelain"));
    }

    [TestMethod]
    public async Task Commit_TakesNamesWithSignsOfAPattern()
    {
        using var repository = await Repository.CreateAsync();
        // Windows has no file whose name holds a star.
        string[] names = OperatingSystem.IsWindows() ? ["[new] file.txt", "!a.txt"] : ["[new] file.txt", "!a.txt", "[new] *.txt", ":(top)b.txt"];
        foreach (var name in names) repository.Write(name, "1");
        repository.Write("n.txt", "a pattern would take it");
        await repository.CommitAsync("ok", "Names", names);
        CollectionAssert.AreEquivalent(names, (await repository.GitAsync("show", "-z", "--name-only", "--format=", "HEAD")).Split('\0', StringSplitOptions.RemoveEmptyEntries));
        Assert.AreEqual("?? n.txt", await repository.LineAsync("status", "--porcelain"));
    }

    [TestMethod]
    public async Task Commit_TakesTheNamedFilesOnly_AndCanReplaceTheLastOne()
    {
        using var repository = await Repository.CreateAsync();
        repository.Write("old.txt", "moved\nas\nit\nis\n");
        repository.Write("gone.txt", "1");
        await repository.GitAsync("add", "-A");
        await repository.GitAsync("commit", "-q", "-m", "files");
        repository.Write("start.txt", "changed");
        repository.Write("staged.txt", "stays staged");
        await repository.GitAsync("add", "staged.txt");
        repository.Write("[new] file.txt", "a name git could read as a pattern");
        repository.Write("other.txt", "not taken");
        File.Delete(repository.At("gone.txt"));
        File.Move(repository.At("old.txt"), repository.At("new.txt"));

        await repository.CommitAsync("ok", "  Take some  ", ["start.txt", "[new] file.txt", "gone.txt", "old.txt", "new.txt"]);
        Assert.AreEqual("Take some", await repository.LineAsync("log", "-1", "--format=%B"));
        CollectionAssert.AreEqual(new[] { "A\t[new] file.txt", "D\tgone.txt", "R100\told.txt\tnew.txt", "M\tstart.txt" }.Order(StringComparer.Ordinal).ToArray(),
            (await repository.GitAsync("-c", "core.quotePath=false", "show", "--name-status", "-M", "--format=", "HEAD")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToArray());
        Assert.AreEqual("A  staged.txt\n?? other.txt", (await repository.GitAsync("status", "--porcelain")).Trim());

        await repository.CommitAsync("ok", "Another message", [], amend: true);
        Assert.AreEqual("Another message", await repository.LineAsync("log", "-1", "--format=%s"));
        await repository.CommitAsync("ok", "With the other", ["other.txt"], amend: true);
        Assert.AreEqual("3", await repository.LineAsync("rev-list", "--count", "HEAD"));
        Assert.AreEqual("A  staged.txt", (await repository.GitAsync("status", "--porcelain")).Trim());

        await repository.CommitAsync("nothing", "Nothing", ["start.txt"]);
        await repository.CommitAsync("invalid", " ", ["start.txt"]);
        await repository.CommitAsync("invalid", "No file", []);
        await repository.CommitAsync("invalid", "Outside", ["../outside.txt"]);
    }

    [TestMethod]
    public async Task Merge_StopsOnAConflict_WhichIsResolvedAndContinuedOrAborted()
    {
        using var repository = await Repository.CreateAsync();
        await repository.ConflictAsync();
        await repository.ActAsync("conflicts", new("merge") { Target = "topic" });
        var stopped = await repository.OverviewAsync();
        Assert.AreEqual("merge", stopped.Operation?.Kind);
        CollectionAssert.AreEqual(new[] { new ProjectGitConflict("gone.txt", false, true), new ProjectGitConflict("start.txt", true, true) }, stopped.Conflicts);
        await repository.CommitAsync("operation", "Not now", ["start.txt"]);

        await repository.ActAsync("markers", new("resolve") { Name = "start.txt" });
        await repository.ActAsync("conflicts", new("continue"));
        await repository.ActAsync("ok", new("abort"));
        Assert.IsNull((await repository.OverviewAsync()).Operation);
        Assert.AreEqual("main", File.ReadAllText(repository.At("start.txt")));

        await repository.ActAsync("conflicts", new("merge") { Target = "topic" });
        await repository.ActAsync("ok", new("resolve") { Name = "start.txt", Mode = "theirs" });
        await repository.ActAsync("ok", new("resolve") { Name = "gone.txt", Mode = "ours" });
        await repository.ActAsync("changed", new("resolve") { Name = "start.txt" });
        await repository.ActAsync("ok", new("continue"));
        Assert.AreEqual(("topic", false), (File.ReadAllText(repository.At("start.txt")), File.Exists(repository.At("gone.txt"))));
        Assert.AreEqual("Merge branch 'topic'", await repository.LineAsync("log", "-1", "--format=%s"));
        await repository.ActAsync("no_operation", new("continue"));
    }

    [TestMethod]
    public async Task Merge_CanSetTheChangesAside()
    {
        using var repository = await Repository.CreateAsync();
        await repository.CommitFileAsync("lines.txt", "1\n2\n3\n4\n5\n", "lines");
        await repository.GitAsync("switch", "-q", "-c", "topic");
        await repository.CommitFileAsync("lines.txt", "one\n2\n3\n4\n5\n", "topic");
        await repository.GitAsync("switch", "-q", "main");
        repository.Write("lines.txt", "1\n2\n3\n4\nfive\n");
        await repository.ActAsync("dirty", new("merge") { Target = "topic" });
        await repository.ActAsync("ok", new("merge") { Target = "topic", Mode = "noff", Autostash = true });
        Assert.AreEqual("one\n2\n3\n4\nfive\n", File.ReadAllText(repository.At("lines.txt")));
        Assert.IsEmpty((await repository.OverviewAsync()).Stashes);

        // What was set aside and does not go back stays in the stashes.
        await repository.GitAsync("reset", "-q", "--hard", "HEAD^");
        repository.Write("lines.txt", "uno\n2\n3\n4\n5\n");
        await repository.ActAsync("autostash_conflicts", new("merge") { Target = "topic", Autostash = true });
        Assert.HasCount(1, (await repository.OverviewAsync()).Stashes);
    }

    [TestMethod]
    public async Task Rebase_ThatStopsSaysWhereItIs_AndIsSkippedOrContinued()
    {
        using var repository = await Repository.CreateAsync();
        await repository.ConflictAsync();
        await repository.GitAsync("switch", "-q", "topic");
        await repository.ActAsync("conflicts", new("rebase") { Target = "main" });
        var stopped = await repository.OverviewAsync();
        Assert.AreEqual(("rebase", 1, 1, "topic"), (stopped.Operation?.Kind, stopped.Operation?.Step, stopped.Operation?.Total, stopped.Operation?.Branch));
        Assert.IsTrue(stopped.Detached);
        await repository.ActAsync("ok", new("skip"));
        Assert.AreEqual(await repository.LineAsync("rev-parse", "main"), await repository.LineAsync("rev-parse", "topic"));
    }

    [TestMethod]
    public async Task CommitActions_PickRevertResetAndCheckOut()
    {
        using var repository = await Repository.CreateAsync();
        await repository.GitAsync("switch", "-q", "-c", "topic");
        await repository.CommitFileAsync("b.txt", "1", "add b");
        var picked = await repository.LineAsync("rev-parse", "HEAD");
        await repository.GitAsync("switch", "-q", "main");
        await repository.CommitFileAsync("c.txt", "1", "add c");
        await repository.ActAsync("ok", new("cherryPick") { Target = picked });
        Assert.IsTrue(File.Exists(repository.At("b.txt")));
        await repository.ActAsync("ok", new("revert") { Target = await repository.LineAsync("rev-parse", "HEAD") });
        Assert.IsFalse(File.Exists(repository.At("b.txt")));
        await repository.ActAsync("ok", new("reset") { Target = await repository.LineAsync("rev-parse", "HEAD~2"), Mode = "hard" });
        Assert.AreEqual("add c", await repository.LineAsync("log", "-1", "--format=%s"));
        await repository.ActAsync("ok", new("checkoutCommit") { Target = picked });
        Assert.IsTrue((await repository.OverviewAsync()).Detached);
    }

    [TestMethod]
    public async Task Actions_WaitForTheSessionsAtWork_AndForOneAnother()
    {
        using var repository = await Repository.CreateAsync();
        repository.Busy = [new("session", repository.Root, false)];
        Assert.IsTrue((await repository.OverviewAsync()).Busy);
        await repository.ActAsync("in_use", new("reset") { Target = await repository.LineAsync("rev-parse", "HEAD"), Mode = "hard" });
        await repository.CommitAsync("in_use", "Not mine", ["start.txt"]);
        await repository.ActAsync("ok", new("branchCreate") { Name = "beside" });
        repository.Busy = [];

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.Before = async () => { started.TrySetResult(); await release.Task; };
        var running = repository.ActAsync("ok", new("branchCreate") { Name = "first" });
        await started.Task.WithinAsync(TestTime.Limit(TimeSpan.FromSeconds(30)));
        await repository.ActAsync("action_running", new("branchCreate") { Name = "second" });
        release.SetResult();
        repository.Before = null;
        await running;
        await repository.ActAsync("ok", new("branchCreate") { Name = "second" });
        Assert.AreEqual("stale_epoch", (await repository.Service.ActAsync(new("another", repository.ProjectId, null, "fetch"), default)).Status);
    }

    [TestMethod]
    public async Task Actions_AndTheWorktreesService_ChangeARepositoryOneAtATime()
    {
        using var repository = await Repository.CreateAsync();
        var made = await repository.Trees.CreateAsync(new(Epoch, repository.ProjectId, "feature/tree"), default);
        Assert.AreEqual("ok", made.Status, made.Message);
        Hold Block() { var hold = new Hold(); repository.Before = hold.WaitAsync; return hold; }

        // The worktree waits for the commit; the session that started there meanwhile keeps it.
        repository.Write("start.txt", "2");
        var block = Block();
        var commit = repository.CommitAsync("ok", "Two steps", ["start.txt"]);
        await block.Started;
        var removal = repository.Trees.RemoveAsync(new(Epoch, repository.ProjectId, made.Folder, Force: true), default);
        var move = repository.Trees.SwitchAsync(new(Epoch, repository.ProjectId, made.Folder, "elsewhere", Create: true), default);
        await Task.Delay(TestTime.Milliseconds(200));
        Assert.IsFalse(removal.IsCompleted || move.IsCompleted, "Nothing else changes the repository before the commit is made.");
        repository.Busy = [new("session", made.Folder!, true)];
        repository.Before = null;
        block.Release();
        await commit;
        Assert.AreEqual(("in_use", "in_use"), ((await removal).Status, (await move).Status));
        Assert.IsTrue(Directory.Exists(made.Folder));
        repository.Busy = [];

        // While a worktree is removed nothing is committed, and a fetch goes on: it only talks to a remote.
        var held = new Hold();
        repository.BeforeTrees = arguments => arguments.Contains("remove") ? held.WaitAsync() : Task.CompletedTask;
        removal = repository.Trees.RemoveAsync(new(Epoch, repository.ProjectId, made.Folder, Force: true), default);
        await held.Started;
        repository.Write("start.txt", "3");
        await repository.CommitAsync("action_running", "Not now", ["start.txt"]);
        await repository.ActAsync("action_running", new("branchCreate") { Name = "beside" });
        await repository.ActAsync("ok", new("fetch"));
        held.Release();
        Assert.AreEqual("ok", (await removal).Status);
        await repository.CommitAsync("ok", "Now", ["start.txt"]);
    }

    [TestMethod]
    public async Task Actions_KnowARepositoryAndItsSessionsThroughALink()
    {
        TestLinks.RequireSymbolicLinks();
        using var repository = await Repository.CreateAsync();
        var link = repository.Root + "-link";
        Directory.CreateSymbolicLink(link, repository.Root);
        var linked = (await repository.Projects.UpsertFromPathAsync(link)).Id;
        Assert.AreNotEqual(repository.ProjectId, linked, "The two are projects of their own.");
        Task<ProjectGitActionResponse> Linked(string action, string? name = null, string? target = null) => repository.Service.ActAsync(new(Epoch, linked, null, action) { Name = name, Target = target, Mode = action == "reset" ? "hard" : null }, default);
        var head = await repository.LineAsync("rev-parse", "HEAD");

        // A session at work in the one keeps the other: the files are the same.
        repository.Busy = [new("session", link, false)];
        await repository.ActAsync("in_use", new("reset") { Target = head, Mode = "hard" });
        Assert.AreEqual("in_use", (await repository.Trees.SwitchAsync(new(Epoch, repository.ProjectId, repository.Root, "other", Create: true), default)).Status);
        repository.Busy = [new("session", repository.Root, false)];
        Assert.AreEqual("in_use", (await Linked("reset", target: head)).Status);
        Assert.AreEqual("in_use", (await repository.Trees.SwitchAsync(new(Epoch, linked, link, "other", Create: true), default)).Status);
        repository.Busy = [];

        var block = new Hold();
        repository.Before = block.WaitAsync;
        var running = repository.ActAsync("ok", new("branchCreate") { Name = "first" });
        await block.Started;
        Assert.AreEqual("action_running", (await Linked("branchCreate", "second")).Status);
        var move = repository.Trees.SwitchAsync(new(Epoch, linked, link, "moved", Create: true), default);
        await Task.Delay(TestTime.Milliseconds(200));
        Assert.IsFalse(move.IsCompleted);
        repository.Before = null;
        block.Release();
        await running;
        Assert.AreEqual("ok", (await move).Status);
        Assert.AreEqual("ok", (await Linked("branchCreate", "second")).Status);
    }

    [TestMethod]
    public async Task InteractiveRebase_ReordersMeltsRewordsAndDrops()
    {
        using var repository = await Repository.CreateAsync();
        foreach (var name in new[] { "a", "b", "c", "d", "e" }) await repository.CommitFileAsync(name + ".txt", name, "add " + name);
        var from = await repository.LineAsync("rev-parse", "HEAD~4");
        var plan = await repository.Service.RebaseCommitsAsync(new(Epoch, repository.ProjectId, null, from, null), default);
        Assert.AreEqual(("ok", 5, 0), (plan.Status, plan.Commits.Length, plan.Merges));
        Assert.IsFalse(plan.Commits[0].Published);
        string Commit(string name) => plan.Commits.Single(commit => commit.Message == "add " + name).Id;

        // d, then b with a (squashed) and c (its message left out) under a new message, and no e.
        repository.Write("start.txt", "not committed");
        await repository.RebaseAsync("ok", plan, [new(Commit("d"), "pick"), new(Commit("b"), "pick", "# b, \"quoted\"\n\n- $HOME `x`\n#c"), new(Commit("a"), "squash"), new(Commit("c"), "fixup"), new(Commit("e"), "drop")], autostash: true);
        Assert.AreEqual("# b, \"quoted\"\n\n- $HOME `x`\n#c", (await repository.GitAsync("log", "-1", "--format=%B")).Trim());
        Assert.AreEqual("add d", await repository.LineAsync("log", "-1", "--format=%s", "HEAD~1"));
        Assert.AreEqual("a.txt b.txt c.txt", string.Join(' ', (await repository.GitAsync("show", "--name-only", "--format=", "HEAD")).Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        Assert.IsFalse(File.Exists(repository.At("e.txt")));
        Assert.AreEqual("not committed", File.ReadAllText(repository.At("start.txt")));
        Assert.AreEqual("main", await repository.LineAsync("branch", "--show-current"));

        // The plan was made for a branch that is no longer there.
        await repository.RebaseAsync("changed", plan, [new(Commit("d"), "pick")]);
    }

    [TestMethod]
    public async Task InteractiveRebase_OfTheWholeHistoryPutsTheMessagesTogether()
    {
        using var repository = await Repository.CreateAsync();
        await repository.CommitFileAsync("a.txt", "a", "add a\n\nWhy a.");
        var from = await repository.LineAsync("rev-list", "--max-parents=0", "HEAD");
        var plan = await repository.Service.RebaseCommitsAsync(new(Epoch, repository.ProjectId, null, from, null), default);
        Assert.IsNull(plan.Onto);
        await repository.RebaseAsync("ok", plan, [new(plan.Commits[1].Id, "pick"), new(plan.Commits[0].Id, "squash")]);
        Assert.AreEqual("1", await repository.LineAsync("rev-list", "--count", "HEAD"));
        Assert.AreEqual("start\n\nadd a\n\nWhy a.", (await repository.GitAsync("log", "-1", "--format=%B")).Trim());
    }

    [TestMethod]
    public async Task InteractiveRebase_OntoABranchStopsOnAConflictAndCanBeContinued()
    {
        using var repository = await Repository.CreateAsync();
        await repository.WithRemoteAsync();
        await repository.ConflictAsync();
        await repository.GitAsync("switch", "-q", "topic");
        await repository.CommitFileAsync("late.txt", "1", "late");
        var plan = await repository.Service.RebaseCommitsAsync(new(Epoch, repository.ProjectId, null, null, "main"), default);
        Assert.AreEqual(2, plan.Commits.Length);
        await repository.RebaseAsync("conflicts", plan, [new(plan.Commits[1].Id, "pick", "topic, reworded"), new(plan.Commits[0].Id, "pick")]);
        await repository.RebaseAsync("operation", plan, [new(plan.Commits[1].Id, "pick"), new(plan.Commits[0].Id, "pick")]);
        await repository.ActAsync("ok", new("resolve") { Name = "start.txt", Mode = "theirs" });
        await repository.ActAsync("ok", new("resolve") { Name = "gone.txt", Mode = "theirs" });
        await repository.ActAsync("ok", new("continue"));
        CollectionAssert.AreEqual(new[] { "late", "topic, reworded", "main" }, (await repository.GitAsync("log", "-3", "--format=%s")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.AreEqual("topic", await repository.LineAsync("branch", "--show-current"));

        await repository.ActAsync("ok", new("push") { Name = "topic", Remote = "origin", SetUpstream = true });
        await repository.CommitFileAsync("later.txt", "1", "later");
        var published = await repository.Service.RebaseCommitsAsync(new(Epoch, repository.ProjectId, null, null, "main"), default);
        CollectionAssert.AreEqual(new[] { false, true, true }, published.Commits.Select(static commit => commit.Published).ToArray());
        Assert.AreEqual("not_ancestor", (await repository.Service.RebaseCommitsAsync(new(Epoch, repository.ProjectId, null, plan.Head, null), default)).Status);
    }

    // A branch whose first commit main has already, or that conflicts there, and two that follow it: on topic.
    private static async Task<ProjectGitRebaseCommitsResponse> StackAsync(Repository repository, bool conflicting)
    {
        await repository.GitAsync("switch", "-q", "-c", "topic");
        await repository.CommitFileAsync("start.txt", "topic", "first\n\nWhy first.");
        await repository.CommitFileAsync("b.txt", "b", "second");
        await repository.CommitFileAsync("c.txt", "c", "third");
        await repository.GitAsync("switch", "-q", "main");
        await repository.CommitFileAsync("other.txt", "1", "other");
        await repository.CommitFileAsync("start.txt", conflicting ? "main" : "topic", "last of main");
        await repository.GitAsync("switch", "-q", "topic");
        var plan = await repository.Service.RebaseCommitsAsync(new(Epoch, repository.ProjectId, null, null, "refs/heads/main"), default);
        Assert.AreEqual(3, plan.Commits.Length);
        return plan;
    }

    // The commits of topic that main does not have, the oldest first: each one its message and its files. Main is as it was.
    private static async Task<string> StackOfAsync(Repository repository)
    {
        Assert.AreEqual("topic", await repository.LineAsync("branch", "--show-current"));
        Assert.AreEqual("last of main", await repository.LineAsync("log", "-1", "--format=%B", "main"));
        Assert.AreEqual(await repository.LineAsync("rev-parse", "main"), await repository.LineAsync("merge-base", "main", "topic"), "The commits of main are not changed.");
        var commits = new List<string>();
        foreach (var id in (await repository.GitAsync("rev-list", "--reverse", "main..topic")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            commits.Add($"{(await repository.LineAsync("log", "-1", "--format=%B", id)).Replace("\n", "/", StringComparison.Ordinal)} [{string.Join(' ', (await repository.GitAsync("show", "--name-only", "--format=", id)).Split('\n', StringSplitOptions.RemoveEmptyEntries))}]");
        return string.Join(" + ", commits);
    }

    [TestMethod]
    [DataRow("pick pick pick", null, "second [b.txt] + third [c.txt]")]
    [DataRow("pick pick pick", "renamed", "renamed [] + second [b.txt] + third [c.txt]")]
    [DataRow("pick squash pick", null, "first//Why first.//second [b.txt] + third [c.txt]")]
    [DataRow("pick fixup pick", null, "first//Why first. [b.txt] + third [c.txt]")]
    [DataRow("pick pick fixup", null, "second [b.txt c.txt]")]
    public async Task InteractiveRebase_OfACommitTheOtherBranchHas_KeepsWhatIsMeltedIntoItApart(string actions, string? message, string expected)
    {
        using var repository = await Repository.CreateAsync();
        var plan = await StackAsync(repository, conflicting: false);
        await repository.RebaseAsync("ok", plan, [.. actions.Split(' ').Select((action, index) => new ProjectGitRebaseStep(plan.Commits[2 - index].Id, action, index == 0 ? message : null))]);
        Assert.AreEqual(expected, await StackOfAsync(repository));
    }

    [TestMethod]
    [DataRow("skip", "pick pick pick", "renamed", "second [b.txt] + third [c.txt]")]
    [DataRow("skip", "pick squash squash", null, "second//third [b.txt c.txt]")]
    [DataRow("skip", "pick squash pick", null, "second [b.txt] + third [c.txt]")]
    [DataRow("skip", "pick fixup fixup", null, "second [b.txt c.txt]")]
    [DataRow("skip", "pick fixup squash", "renamed", "second//third [b.txt c.txt]")]
    [DataRow("skip", "pick drop drop", "renamed", "")]
    [DataRow("continue", "pick pick pick", "renamed", "second [b.txt] + third [c.txt]")]
    [DataRow("continue", "pick squash fixup", null, "second [b.txt c.txt]")]
    public async Task InteractiveRebase_WithoutTheCommitItStoppedAt_KeepsWhatWasMeltedIntoItApart(string step, string actions, string? message, string expected)
    {
        using var repository = await Repository.CreateAsync("dépôt à moi 日本");
        var plan = await StackAsync(repository, conflicting: true);
        await repository.RebaseAsync("conflicts", plan, [.. actions.Split(' ').Select((action, index) => new ProjectGitRebaseStep(plan.Commits[2 - index].Id, action, index == 0 ? message : null))]);
        // Resolved as main has it, nothing is left of the commit.
        if (step == "continue") await repository.ActAsync("ok", new("resolve") { Name = "start.txt", Mode = "ours" });
        await repository.ActAsync("ok", new(step));
        Assert.AreEqual(expected, await StackOfAsync(repository));
        Assert.IsEmpty(Directory.GetFiles(repository.Temporary), "No instructions are left behind.");
    }

    [TestMethod]
    public async Task InteractiveRebase_SkipsOneThatWasMelted_AndLeavesItsGroupInPlace()
    {
        using var repository = await Repository.CreateAsync();
        await repository.CommitFileAsync("b.txt", "0", "b");
        await repository.GitAsync("switch", "-q", "-c", "topic");
        await repository.CommitFileAsync("a.txt", "a", "first");
        await repository.CommitFileAsync("b.txt", "topic", "second");
        await repository.CommitFileAsync("c.txt", "c", "third");
        await repository.GitAsync("switch", "-q", "main");
        await repository.CommitFileAsync("b.txt", "main", "last of main");
        await repository.GitAsync("switch", "-q", "topic");
        var plan = await repository.Service.RebaseCommitsAsync(new(Epoch, repository.ProjectId, null, null, "refs/heads/main"), default);
        await repository.RebaseAsync("conflicts", plan, [new(plan.Commits[2].Id, "pick"), new(plan.Commits[1].Id, "fixup"), new(plan.Commits[0].Id, "fixup")]);
        await repository.ActAsync("ok", new("skip"));
        Assert.AreEqual("first [a.txt c.txt]", await StackOfAsync(repository));
    }

    [TestMethod]
    public async Task InteractiveRebase_RefusesMessagesThatAreTooLongTogether()
    {
        using var repository = await Repository.CreateAsync();
        var half = new string('x', ProjectGitActions.MaximumMessageLength / 2);
        foreach (var name in new[] { "a", "b" }) await repository.CommitFileAsync(name, name, half);
        var plan = await repository.Service.RebaseCommitsAsync(new(Epoch, repository.ProjectId, null, await repository.LineAsync("rev-parse", "HEAD~1"), null), default);
        await repository.RebaseAsync("message_too_long", plan, [new(plan.Commits[1].Id, "pick"), new(plan.Commits[0].Id, "squash")]);
        Assert.AreEqual(plan.Head, await repository.LineAsync("rev-parse", "HEAD"));
        await repository.RebaseAsync("ok", plan, [new(plan.Commits[1].Id, "pick", "short"), new(plan.Commits[0].Id, "squash")]);
    }

    [TestMethod]
    public void RebaseInstructions_WithoutTheLastCommit_GiveItsPlaceToTheFirstOneMeltedIntoIt()
    {
        static (string? Instructions, string Combined) Left(string done, string todo) => ProjectGitRebase.WithoutLast(done, todo) is { } left ? (left.Instructions, string.Join(',', left.Combined)) : (null, "");
        Assert.AreEqual((null, ""), Left("pick a\n", "pick b\nfixup c\n"), "Nothing depends on it.");
        Assert.AreEqual((null, ""), Left("pick a\nfixup b\n", "fixup c\n"), "It is melted itself.");
        Assert.AreEqual((null, ""), Left("", "fixup c\n"));
        Assert.AreEqual(("pick c\n", ""), Left("pick a # one\n", "# a comment\nfixup -C b # message\n\npick c\n"));
        Assert.AreEqual(("noop\n", ""), Left("reword a\n", "fixup -C b # message\n"));
        Assert.AreEqual(("pick b\nfixup c # squash\nfixup d\npick e\n", "b,c"), Left("pick a\n", "fixup b # squash\nfixup c # squash\nfixup d\nfixup -C m # message\npick e\n"));
        // Instructions somebody wrote in a terminal.
        Assert.AreEqual(("pick b\ns c\nexec make\n", ""), Left("p a\n", "f -C b\ns c\nexec make\n"));
        Assert.AreEqual("pick b\nfixup c # squash\nfixup -C m # message\npick e\n", ProjectGitRebase.WithoutLast("pick a\n", "fixup b\nfixup c # squash\npick e\n")!.WithMessage("m"));
    }

    [TestMethod]
    public void Refs_BeyondTheLimit_AreLeftOutAndSaidSo()
    {
        static string Output(int count) => string.Concat(Enumerable.Range(0, count).Select(static index => $"refs/heads/b{index}\u001f{Id1}\u001fcommit\u001f\u001f\u001f\u001f1700000000\u001f\u001f\n"));
        var (full, cut) = (ProjectGitRefs.Parse(Output(ProjectGitRefs.MaximumRefs), null, null), ProjectGitRefs.Parse(Output(ProjectGitRefs.MaximumRefs + 1), null, null));
        Assert.AreEqual((ProjectGitRefs.MaximumRefs, false), (full.Branches.Length, full.Truncated));
        Assert.AreEqual((ProjectGitRefs.MaximumRefs, true), (cut.Branches.Length, cut.Truncated));
    }

    // Makes a file nobody can read, until it is disposed.
    private static IDisposable Unreadable(string path)
    {
        if (OperatingSystem.IsWindows()) return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        return new Undo(() => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, mode); });
    }

    private sealed class Undo(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    // Holds what awaits it until the test lets it go on.
    private sealed class Hold
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously), _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task.WithinAsync(TestTime.Limit(TimeSpan.FromSeconds(30)));

        public Task WaitAsync() { _started.TrySetResult(); return _release.Task; }

        public void Release() => _release.TrySetResult();
    }

    // What a test asks an action for: the request without the fields every one has.
    private sealed record Act(string Action)
    {
        public string? Name { get; init; }
        public string? NewName { get; init; }
        public string? Target { get; init; }
        public string? Expected { get; init; }
        public string? Remote { get; init; }
        public string? Url { get; init; }
        public string? Message { get; init; }
        public string? Mode { get; init; }
        public bool Force { get; init; }
        public bool Prune { get; init; }
        public bool SetUpstream { get; init; }
        public bool Checkout { get; init; }
        public bool Autostash { get; init; }
        public bool Untracked { get; init; }
    }

    private sealed record Page(ProjectGitHistoryCommit[] Commits, ProjectGitHistoryEvent End)
    {
        public string[] Subjects => [.. Commits.Select(static commit => commit.Subject)];
    }

    private sealed class Repository : IDisposable
    {
        private readonly string _home;
        private int _minutes;

        private Repository(string home, string root, CatalogOptions options, ProjectCatalog projects, string projectId)
        {
            _home = home;
            Root = root;
            ProjectId = projectId;
            Projects = projects;
            // With what a command line has to quote, and what is no ASCII.
            Temporary = Directory.CreateDirectory(Path.Combine(home, "temporary files é")).FullName;
            var config = new CodeAltaConfigStore(options);
            Trees = new WorktreesService(new GitWorktreeService(options, config, async (folder, arguments, timeout, token) =>
            {
                if (BeforeTrees is { } before) await before(arguments);
                return await GitWorktreeService.RunGitAsync(folder, arguments, timeout, new Dictionary<string, string> { ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = NoConfig }, token);
            }), projects, config, () => Busy, Epoch);
            Service = new ProjectGitService(projects, Epoch, (folder, arguments, maximum, token) => Failing?.Invoke(arguments) == true ? Task.FromResult<GitOutput?>(null) : ProjectGitService.RunGitAsync(folder, arguments, maximum, token), static () => DateTimeOffset.UtcNow, TestTime.Seconds(60))
            {
                BusySessions = () => Busy,
                TemporaryFolder = Temporary,
                RunAction = async (folder, arguments, timeout, environment, token) =>
                {
                    if (Before is { } before) await before();
                    return await GitWorktreeService.RunGitAsync(folder, arguments, timeout, new Dictionary<string, string>(environment) { ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = NoConfig }, token);
                },
            };
        }

        public static async Task<Repository> CreateAsync(string name = "repository", bool empty = false)
        {
            // The real path: git answers with it, and a temporary folder may be reached through a link.
            var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "CodeAlta-git-client-" + Guid.NewGuid().ToString("N"))).FullName;
            if (Directory.ResolveLinkTarget(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), returnFinalTarget: true) is { } target) home = Path.Combine(target.FullName, Path.GetFileName(home));
            var root = Directory.CreateDirectory(Path.Combine(home, name)).FullName;
            var options = new CatalogOptions { GlobalRoot = Directory.CreateDirectory(Path.Combine(home, "global")).FullName };
            var projects = new ProjectCatalog(options);
            var repository = new Repository(home, root, options, projects, (await projects.UpsertFromPathAsync(root)).Id);
            if ((await GitWorktreeService.RunGitAsync(root, ["--version"], GitWorktreeService.WriteTimeout, CancellationToken.None)).ExitCode == GitRun.NotStarted)
            {
                repository.Dispose();
                Assert.Inconclusive("git is not installed.");
            }

            await repository.GitAsync("init", "-q", "-b", "main");
            await repository.ConfigureAsync(root);
            if (!empty) await repository.CommitFileAsync("start.txt", "start", "start");
            return repository;
        }

        public string Root { get; }
        public string ProjectId { get; }
        public ProjectGitService Service { get; }
        public IReadOnlyList<SessionWorkFolder> Busy { get; set; } = [];

        /// <summary>The worktrees of the same repository, as the window changes them.</summary>
        public WorktreesService Trees { get; }

        public ProjectCatalog Projects { get; }

        /// <summary>Where the files git is given are written.</summary>
        public string Temporary { get; }

        /// <summary>Awaited before each git an action runs.</summary>
        public Func<Task>? Before { get; set; }

        /// <summary>Awaited before each git the worktrees service runs.</summary>
        public Func<IReadOnlyList<string>, Task>? BeforeTrees { get; set; }

        /// <summary>The reads that git does not answer.</summary>
        public Func<IReadOnlyList<string>, bool>? Failing { get; set; }

        private string NoConfig => Path.Combine(_home, "no-global-config");

        public string At(string relative) => Path.Combine(Root, relative);

        public void Write(string relative, string content) => File.WriteAllText(At(relative), content);

        public Task CommitFileAsync(string relative, string content, string message) => CommitFileInAsync(Root, relative, content, message);

        // Each commit is a minute after the one before, so that their order by date is the one they were made in.
        public async Task CommitFileInAsync(string folder, string relative, string content, string message)
        {
            var path = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content);
            await GitInAsync(folder, "add", "-A");
            var time = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero).AddMinutes(_minutes++).ToString("o");
            await RunAsync(folder, ["commit", "-q", "-m", message], new() { ["GIT_AUTHOR_DATE"] = time, ["GIT_COMMITTER_DATE"] = time });
        }

        /// <summary>Adds commits without a change, faster than one git for each.</summary>
        public async Task FillAsync(int count)
        {
            var input = new System.Text.StringBuilder();
            for (var index = 1; index <= count; index++)
                input.Append("commit refs/heads/main\ncommitter Test <test@example.invalid> ").Append(1_800_000_000 + index).Append(" +0000\ndata 6\nfilled\n").Append(index == 1 ? "from refs/heads/main^0\n" : "").Append('\n');
            await ImportAsync(input.ToString());
        }

        /// <summary>Gives git a stream of commits, whose dates and branches are what the test says.</summary>
        public async Task ImportAsync(string input)
        {
            var start = new ProcessStartInfo("git", ["fast-import", "--quiet"]) { WorkingDirectory = Root, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
            using var process = Process.Start(start)!;
            await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
            await process.WaitForExitAsync().WithinAsync(TestTime.Limit(TimeSpan.FromMinutes(1)));
            Assert.AreEqual(0, process.ExitCode);
        }

        /// <summary>Two branches that changed one file differently, and one of which deleted another; on main.</summary>
        public async Task ConflictAsync()
        {
            await CommitFileAsync("gone.txt", "1", "add gone");
            await GitAsync("switch", "-q", "-c", "topic");
            Write("gone.txt", "2");
            await CommitFileAsync("start.txt", "topic", "topic");
            await GitAsync("switch", "-q", "main");
            File.Delete(At("gone.txt"));
            await CommitFileAsync("start.txt", "main", "main");
        }

        /// <summary>Adds a remote with the main branch, and returns another clone of it.</summary>
        public async Task<string> WithRemoteAsync()
        {
            var (remote, other) = (Path.Combine(_home, "remote.git"), Path.Combine(_home, "other"));
            await GitAsync("init", "-q", "--bare", "-b", "main", remote);
            await GitAsync("remote", "add", "origin", remote);
            await GitAsync("push", "-q", "-u", "origin", "main");
            await GitAsync("clone", "-q", remote, other);
            await ConfigureAsync(other);
            return other;
        }

        public async Task<Page> HistoryAsync(ProjectGitHistoryRequest request)
        {
            var commits = new List<ProjectGitHistoryCommit>();
            ProjectGitHistoryEvent? end = null;
            await foreach (var item in Service.HistoryAsync(request, CancellationToken.None))
            {
                Assert.IsNull(end, "Nothing comes after the end.");
                if (item.Kind == "end") end = item; else commits.AddRange(item.Commits!);
            }

            Assert.IsNotNull(end);
            return new([.. commits], end);
        }

        public Task<ProjectGitOverviewResponse> OverviewAsync(string? known = null) => Service.OverviewAsync(new(Epoch, ProjectId, null, known), CancellationToken.None);

        public async Task ActAsync(string expected, Act act)
        {
            var answer = await Service.ActAsync(new(Epoch, ProjectId, null, act.Action)
            {
                Name = act.Name, NewName = act.NewName, Target = act.Target, Expected = act.Expected, Remote = act.Remote, Url = act.Url, Message = act.Message, Mode = act.Mode, Force = act.Force, Prune = act.Prune,
                SetUpstream = act.SetUpstream, Checkout = act.Checkout, Autostash = act.Autostash, Untracked = act.Untracked,
            }, CancellationToken.None);
            Assert.AreEqual(expected, answer.Status, $"{act}: {answer.Message}");
        }

        /// <summary>Pushes a branch to the one it follows, as the page asks for it from what it shows.</summary>
        public async Task PushAsync(string expected, string name, bool force = false)
        {
            var overview = await OverviewAsync();
            var upstream = overview.Branches.Single(branch => branch.Name == name).Upstream;
            await ActAsync(expected, new("push") { Name = name, Target = "refs/remotes/" + upstream, Force = force, Expected = force ? overview.RemoteBranches.Single(branch => branch.Name == upstream).Commit : null });
        }

        public async Task CommitAsync(string expected, string message, string[] paths, bool amend = false)
        {
            var answer = await Service.CommitChangesAsync(new(Epoch, ProjectId, null, message, paths, amend), CancellationToken.None);
            Assert.AreEqual(expected, answer.Status, answer.Message);
        }

        public async Task RebaseAsync(string expected, ProjectGitRebaseCommitsResponse plan, ProjectGitRebaseStep[] steps, bool autostash = false)
        {
            var answer = await Service.RebaseInteractiveAsync(new(Epoch, ProjectId, null, plan.Head, plan.Onto, steps, autostash), CancellationToken.None);
            Assert.AreEqual(expected, answer.Status, answer.Message);
        }

        public Task<string> GitAsync(params string[] arguments) => GitInAsync(Root, arguments);

        public async Task<string> LineAsync(params string[] arguments) => (await GitAsync(arguments)).Trim();

        public Task<string> GitInAsync(string folder, params string[] arguments) => RunAsync(folder, arguments, []);

        private async Task ConfigureAsync(string folder)
        {
            foreach (var (name, value) in new[] { ("user.name", "Test"), ("user.email", "test@example.invalid"), ("core.autocrlf", "false"), ("commit.gpgsign", "false") }) await GitInAsync(folder, "config", name, value);
        }

        private async Task<string> RunAsync(string folder, string[] arguments, Dictionary<string, string> environment)
        {
            environment["GIT_CONFIG_NOSYSTEM"] = "1";
            environment["GIT_CONFIG_GLOBAL"] = NoConfig;
            var run = await GitWorktreeService.RunGitAsync(folder, arguments, GitWorktreeService.WriteTimeout, environment, CancellationToken.None);
            Assert.AreEqual(0, run.ExitCode, $"git {string.Join(' ', arguments)}: {run.Error}");
            return run.Output;
        }

        public void Dispose()
        {
            try
            {
                // Git marks its objects read-only.
                foreach (var file in Directory.EnumerateFiles(_home, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(_home, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of a temporary directory.
            }
        }
    }
}
