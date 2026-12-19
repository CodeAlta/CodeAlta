using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Plugin.Git;

namespace CodeAlta.Tests;

[TestClass]
public sealed class GitLabIssueWorkTests
{
    private const string Host = "code.example.com";
    private const string Labels = "/api/v4/projects/42/labels";

    [TestMethod]
    public async Task OfManyAttemptsAtOnce_OneWins_TheOthersAreTaken_AndOnlyTheWinnerReleasesItsLabelById()
    {
        var gitlab = new FakeGitLab();
        gitlab.Add(7);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 9).Select(index => Task.Run(async () =>
            await gitlab.Work().ClaimAsync(7, "lab-" + index, "run-" + index, CancellationToken.None))));
        var winner = attempts.Single(result => result.Outcome == IssueWorkOutcome.Done).Value!;
        Assert.AreEqual(8, attempts.Count(result => result.Outcome == IssueWorkOutcome.Taken && result.Value is null), "400, 409 and 500 are read: another holds it.");
        var label = gitlab.ProjectLabels.Single();
        Assert.AreEqual((label.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), "alta-claim-issue-7"), (winner.Token, label.Value.Name));
        Assert.AreEqual($"codealta-claim holder: {winner.Holder} run: {winner.RunId} issue: 7", label.Value.Description);
        Assert.IsTrue(gitlab.Issues[7].Labels.All(static name => !name.StartsWith("alta-claim", StringComparison.Ordinal)), "No issue carries a claim.");

        var loser = winner with { RunId = "run-x", Token = "1" };
        Assert.AreEqual(IssueWorkOutcome.Taken, (await gitlab.Work().ReleaseAsync(loser, CancellationToken.None)).Outcome);
        Assert.AreEqual(0, gitlab.Count("DELETE"), "A claim that is not its own is never deleted.");
        Assert.AreEqual(IssueWorkOutcome.Done, (await gitlab.Work().ReleaseAsync(winner, CancellationToken.None)).Outcome);
        Assert.AreEqual($"{Labels}/{winner.Token}", gitlab.Requests.Single(request => request.Method == "DELETE").Uri.AbsolutePath, "By its numeric id.");
        Assert.AreEqual(IssueWorkOutcome.Gone, (await gitlab.Work().CheckOwnerAsync(winner, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Done, (await gitlab.Work().ClaimAsync(7, "lab-9", "run-9", CancellationToken.None)).Outcome, "A released issue can be claimed again.");
    }

    [TestMethod]
    public async Task OnlyA201WithTheLabelOfThisRunWins_AndAnUnknownResultIsNeverAWin()
    {
        // 201 for a label that does not name this run, or that is not a project label: made, but not confirmed as this run's.
        var gitlab = new FakeGitLab { CreateLabel = (_, _) => (HttpStatusCode.Created, true, "codealta-claim holder: other run: run-0 issue: 7", true) };
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);
        gitlab = new FakeGitLab { CreateLabel = (_, description) => (HttpStatusCode.Created, true, description, false) };
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);

        // A server error is unclear when no label is there, or the label of this run; exactly one label of another is taken (above).
        // 400 or 409 with no label there is a refusal.
        foreach (var (status, write, expected) in new (HttpStatusCode, bool, IssueWorkOutcome)[]
        {
            (HttpStatusCode.InternalServerError, false, IssueWorkOutcome.Unclear),
            (HttpStatusCode.InternalServerError, true, IssueWorkOutcome.Unclear),
            (HttpStatusCode.BadRequest, false, IssueWorkOutcome.Failed),
            (HttpStatusCode.Conflict, true, IssueWorkOutcome.Unclear),
        })
        {
            gitlab = new FakeGitLab { CreateLabel = (_, description) => (status, write, description, true) };
            var claimed = await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None);
            Assert.AreEqual((expected, null), (claimed.Outcome, claimed.Value), $"{status} {write}");
            Assert.AreEqual(1, gitlab.Count("GET", Labels), "the labels are read once");
            Assert.AreEqual(1, gitlab.Count("POST", Labels), "never sent again");
        }

        // No answer, a refusal or too many requests: nothing is read, nothing sent again.
        foreach (var (create, expected) in new (Func<string, string, (HttpStatusCode, bool, string, bool)>, IssueWorkOutcome)[]
        {
            ((_, _) => throw new HttpRequestException("reset"), IssueWorkOutcome.Unclear),
            ((_, description) => (HttpStatusCode.Forbidden, false, description, true), IssueWorkOutcome.Failed),
            ((_, description) => (HttpStatusCode.TooManyRequests, false, description, true), IssueWorkOutcome.Failed),
        })
        {
            gitlab = new FakeGitLab { CreateLabel = create };
            Assert.AreEqual(expected, (await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);
            Assert.AreEqual(0, gitlab.Count("GET", Labels));
        }

        // A holder label must never double as the claim label of another issue.
        gitlab = new FakeGitLab();
        Assert.AreEqual(IssueWorkOutcome.Failed, (await gitlab.Work().ClaimAsync(8, "claim-issue-7", "run-1", default)).Outcome);
        Assert.AreEqual(0, gitlab.Requests.Count);

        // A group label of the name blocks the claim: it is neither read as a claim nor a win.
        gitlab = new FakeGitLab();
        gitlab.GroupLabels.Add("alta-claim-issue-7");
        var blocked = await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, blocked.Outcome);
        StringAssert.Contains(gitlab.Requests.Last().Uri.Query, "include_ancestor_groups=false");
    }

    [TestMethod]
    public async Task AClaimThatWasLost_IsNeverReleased_AndAReleaseNotConfirmedIsNotSentAgain()
    {
        var gitlab = new FakeGitLab();
        var claim = (await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Value!;

        // More than a page of substring matches: GitLab returns exact matches first.
        for (var index = 0; index < 100; index++)
            gitlab.ProjectLabels[1000 + index] = new("alta-claim-issue-7" + index, "other");
        Assert.AreEqual(IssueWorkOutcome.Done, (await gitlab.Work().CheckOwnerAsync(claim, default)).Outcome);

        // A person removed the label and another worker claimed the issue: a label of the same name, with another id.
        gitlab.ProjectLabels.Clear();
        Assert.AreEqual(IssueWorkOutcome.Gone, (await gitlab.Work().CheckOwnerAsync(claim, CancellationToken.None)).Outcome);
        var other = (await gitlab.Work().ClaimAsync(7, "lab-2", "run-2", CancellationToken.None)).Value!;
        Assert.AreEqual(IssueWorkOutcome.Taken, (await gitlab.Work().CheckOwnerAsync(claim, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Taken, (await gitlab.Work().ReleaseAsync(claim, CancellationToken.None)).Outcome);
        Assert.AreEqual(0, gitlab.Count("DELETE"));

        // Its own label, changed by a person: not released.
        var id = long.Parse(other.Token, System.Globalization.CultureInfo.InvariantCulture);
        gitlab.ProjectLabels[id] = gitlab.ProjectLabels[id] with { Description = "edited" };
        Assert.AreEqual(IssueWorkOutcome.Failed, (await gitlab.Work().ReleaseAsync(other, CancellationToken.None)).Outcome);
        Assert.AreEqual(0, gitlab.Count("DELETE"));

        foreach (var (answer, removes, expected) in new (HttpStatusCode?, bool, IssueWorkOutcome)[]
        {
            (HttpStatusCode.InternalServerError, true, IssueWorkOutcome.Gone),
            (HttpStatusCode.InternalServerError, false, IssueWorkOutcome.Failed),
            (HttpStatusCode.Forbidden, false, IssueWorkOutcome.Failed),
            (null, false, IssueWorkOutcome.Unclear),
        })
        {
            gitlab = new FakeGitLab();
            claim = (await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Value!;
            gitlab.DeleteLabel = () => answer is { } status ? (status, removes) : throw new TaskCanceledException("timeout");
            Assert.AreEqual(expected, (await gitlab.Work().ReleaseAsync(claim, CancellationToken.None)).Outcome, $"{answer} {removes}");
            Assert.AreEqual(1, gitlab.Count("DELETE"));
        }
    }

    [TestMethod]
    public async Task ARetryAfter_IsWaitedForBeforeTheNextRequest_AndOneTooLongSendsNothing()
    {
        var pacer = new IssueWorkPacer(TimeProvider.System);
        var gitlab = new FakeGitLab { TooMany = ("/api/v4/projects/42/issues/3", "1") };
        gitlab.Add(3);
        var work = gitlab.Work(pacer);
        var read = await work.ReadAsync(3, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, read.Outcome);
        StringAssert.Contains(read.Problem, "GitLab is asked too often");

        var clock = Stopwatch.StartNew();
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.ReadAsync(3, CancellationToken.None)).Outcome, "the issue is read again only by a new request");
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900), clock.Elapsed, "after the time GitLab named");

        // A wait longer than a request may take: nothing is sent to that host, also by the next worker.
        gitlab.TooMany = ("/api/v4/projects/42/issues/3", "3600");
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.ReadAsync(3, CancellationToken.None)).Outcome);
        var sent = gitlab.Requests.Count;
        var held = await gitlab.Work(pacer).AddLabelsAsync(3, ["agent-working"], CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, held.Outcome);
        StringAssert.Contains(held.Problem, "nothing was sent");
        Assert.AreEqual(sent, gitlab.Requests.Count);
        Assert.AreEqual(IssueWorkOutcome.Failed, (await gitlab.Work(pacer).ClaimAsync(3, "lab", "run-1", CancellationToken.None)).Outcome);
        Assert.AreEqual(sent, gitlab.Requests.Count);
    }

    [TestMethod]
    public async Task TheReadyIssues_AreListedOldestFirst_FromThisProjectOnly_AndAnIssueIsReadAfresh()
    {
        var gitlab = new FakeGitLab();
        gitlab.Add(1, author: 5);
        gitlab.Add(2, author: 6, page: "work_items");
        gitlab.Add(3, author: 5);
        gitlab.Extra.Add(Issue(4, project: 7));
        gitlab.Extra.Add(Issue(5).Replace("team/sub/app", "team/other", StringComparison.Ordinal));
        gitlab.Extra.Add(Issue(6).Replace("\"issue_type\":\"issue\"", "\"issue_type\":\"task\"", StringComparison.Ordinal));
        var work = gitlab.Work();

        var list = await work.ListAsync(" ready for agent ", 500, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Done, list.Outcome);
        Assert.AreEqual("/api/v4/projects/team%2Fsub%2Fapp", gitlab.Requests[0].Uri.AbsolutePath, "the project by its path, once");
        Assert.AreEqual("/api/v4/projects/42/issues?state=opened&issue_type=issue&labels=ready%20for%20agent&order_by=created_at&sort=asc&per_page=100", gitlab.Requests[1].Uri.PathAndQuery);
        Assert.AreEqual($"https://{Host}", gitlab.Requests[1].Uri.GetLeftPart(UriPartial.Authority));
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, list.Value!.Select(static issue => issue.Number).ToArray(), "another project, another page or another kind is not listed");
        Assert.AreEqual((true, false, true), (list.Value![0].AuthorTrusted, list.Value[1].AuthorTrusted, list.Value[2].AuthorTrusted), "a developer, a reporter");
        Assert.AreEqual(2, gitlab.Count("GET", "/members/all/5") + gitlab.Count("GET", "/members/all/6"), "each author is asked once");
        Assert.AreEqual(("ana", true), (list.Value[0].Author, list.Value[0].Open));
        CollectionAssert.AreEqual(new[] { "ready for agent", "keep" }, list.Value[0].Labels.ToArray());

        gitlab.Access[5] = 20;
        Assert.IsFalse((await work.ReadAsync(1, default)).Value!.AuthorTrusted, "Access can change between listing and claiming.");
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.ReadAsync(2, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Gone, (await work.ReadAsync(9, CancellationToken.None)).Outcome);
        gitlab.Answer = (8, Issue(1));
        Assert.AreEqual(IssueWorkOutcome.Gone, (await work.ReadAsync(8, CancellationToken.None)).Outcome, "answered with another iid");
        Assert.AreEqual(1, gitlab.Count("GET", "/api/v4/projects/team%2Fsub%2Fapp"));

        // The path names another project now: it moved or was renamed, and nothing of it is taken.
        gitlab.PathWithNamespace = "team/elsewhere";
        var moved = await gitlab.Work().ListAsync("ready for agent", 30, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, moved.Outcome);
        StringAssert.Contains(moved.Problem, "moved or was renamed");
    }

    [TestMethod]
    public async Task Labels_AreAddedAndRemovedByName_AndTheOthersOfTheIssueStay()
    {
        var gitlab = new FakeGitLab();
        gitlab.Add(3);
        var work = gitlab.Work();
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.AddLabelsAsync(3, ["agent-working", "alta-lab", "AGENT-working"], CancellationToken.None)).Outcome);
        Assert.AreEqual("{\"add_labels\":\"agent-working,alta-lab\"}", gitlab.Bodies.Last());
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.RemoveLabelAsync(3, "ready for agent", CancellationToken.None)).Outcome);
        Assert.AreEqual("{\"remove_labels\":\"ready for agent\"}", gitlab.Bodies.Last());
        CollectionAssert.AreEqual(new[] { "keep", "agent-working", "alta-lab" }, gitlab.Issues[3].Labels.ToArray());
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.RemoveLabelAsync(3, "not-there", CancellationToken.None)).Outcome);

        // An answer that does not show the change is not confirmed; a refusal changed nothing.
        gitlab.KeepLabels = false;
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await work.AddLabelsAsync(3, ["agent-done"], CancellationToken.None)).Outcome);
        gitlab.ChangeStatus = HttpStatusCode.Forbidden;
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.RemoveLabelAsync(3, "keep", CancellationToken.None)).Outcome);

        gitlab.ChangeStatus = HttpStatusCode.OK;
        gitlab.Answer = (3, "{\"iid\":3,\"project_id\":42}");
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await work.RemoveLabelAsync(3, "keep", default)).Outcome);
        gitlab.Answer = (3, Issue(3, project: 43, labels: []));
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await work.RemoveLabelAsync(3, "keep", default)).Outcome);

        // A comma would split the name: refused before anything is sent.
        var sent = gitlab.Requests.Count;
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await work.RemoveLabelAsync(3, "a,b", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await work.AddLabelsAsync(3, ["ok", "a,b"], CancellationToken.None));
        Assert.AreEqual(sent, gitlab.Requests.Count);
    }

    [TestMethod]
    public async Task ASelfManagedHostTheSpaceNames_IsKnownAsGitLab_AndGetsTheTokenOfTheSpace()
    {
        var space = new AgentProcessEnvironment([new("GITLAB_HOST", $"https://{Host}/"), new("GITLAB_TOKEN", "space-token")]);
        // The token the space gives its host, chosen without the process environment or glab; the requests carry it through the fake header.
        var token = GitIssueLookup.SelectGitLabToken(Host, space.Get, static _ => null);
        Assert.IsTrue(token == "space-token", "the token of the space goes to the host it names");
        var gitlab = new FakeGitLab();
        gitlab.Add(3);
        using var client = new HttpClient(gitlab);
        Func<CancellationToken, ValueTask<System.Net.Http.Headers.AuthenticationHeaderValue?>> header
            = _ => ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(GitRemoteCredential.TryBearer(token)?.ToHeader());
        var work = new GitLabIssueWork(client, GitRepositoryReference.GitLab(Host, "team/sub", "app"), header, new IssueWorkPacer(TimeProvider.System));
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.ReadAsync(3, CancellationToken.None)).Outcome);
        CollectionAssert.AreEqual(new[] { "Bearer space-token" }, gitlab.Authorizations.Distinct().ToArray());
        Assert.ThrowsExactly<ArgumentException>(() => new GitLabIssueWork(client, GitRepositoryReference.GitHub("team", "app"), header, new IssueWorkPacer(TimeProvider.System)));

        var directory = Directory.CreateTempSubdirectory("CodeAlta.GitLabIssueWorkTests.");
        try
        {
            if (!Git(directory.FullName, "init", "-q") || !Git(directory.FullName, "remote", "add", "origin", $"git@{Host}:team/sub/app.git")) Assert.Inconclusive("git is not available.");
            var repository = await GitIssueLookup.DetectRepositoryAsync(directory.FullName, space, CancellationToken.None);
            Assert.AreEqual((GitRemoteProvider.GitLab, Host, "team/sub/app"), (repository?.Provider, repository?.Host, repository?.FullName));
            if (!GitRemoteUrl.ReadGitLabHostsFromEnvironment().Contains(Host))
                Assert.IsNull(await GitIssueLookup.DetectRepositoryAsync(directory.FullName, AgentProcessEnvironment.Empty, CancellationToken.None), "a host nobody names is not GitLab");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void AToken_GoesOnlyToTheDefaultHostOfItsOwnVariables()
    {
        // Synthetic variables only: neither the process environment nor glab is read.
        static Func<string, string?> Variables(params (string Name, string Value)[] variables)
            => name => variables.FirstOrDefault(variable => variable.Name == name).Value;
        var process = Variables(("GITLAB_TOKEN", "process-dummy"));
        void Expect(string? expected, string host, Func<string, string?> processVariables, params (string Name, string Value)[] space)
            => Assert.IsTrue(GitIssueLookup.SelectGitLabToken(host, Variables(space), processVariables) == expected,
                $"{host} with {string.Join(' ', space.Select(static variable => variable.Name))}: expected {expected ?? "no token"}.");

        // No session variables: the token of the process, for gitlab.com.
        Assert.IsTrue(GitIssueLookup.SelectGitLabToken("gitlab.com", null, process) == "process-dummy");

        // The space names its host and no token: the token of the process, for gitlab.com, never goes there.
        Expect(null, Host, process, ("GITLAB_HOST", Host));
        Expect("process-dummy", "gitlab.com", process, ("GITLAB_HOST", Host));

        // A token of the space, also as GITLAB_ACCESS_TOKEN, comes before the GITLAB_TOKEN of the process, for the host of the space only.
        Expect("space-dummy", "gitlab.com", process, ("GITLAB_ACCESS_TOKEN", "space-dummy"));
        Expect("space-dummy", Host, process, ("GITLAB_HOST", $"https://{Host}/"), ("GITLAB_ACCESS_TOKEN", "space-dummy"));
        Expect("process-dummy", "gitlab.com", process, ("GITLAB_HOST", Host), ("GITLAB_ACCESS_TOKEN", "space-dummy"));
        Expect(null, "other.example.com", process, ("GITLAB_HOST", Host), ("GITLAB_ACCESS_TOKEN", "space-dummy"));

        // An invalid host is not gitlab.com. A different port or base path is not the HTTPS root.
        Expect(null, "gitlab.com", Variables(), ("GITLAB_HOST", "bad host"), ("GITLAB_TOKEN", "private"));
        Expect(null, Host, Variables(), ("GITLAB_HOST", Host + ":8443"), ("GITLAB_TOKEN", "private"));
        Expect(null, Host, Variables(), ("GITLAB_HOST", $"https://{Host}/gitlab"), ("GITLAB_TOKEN", "private"));

        // The process names another host: its token goes there only.
        var internalProcess = Variables(("GITLAB_TOKEN", "process-dummy"), ("GITLAB_HOST", "gitlab.internal.example"));
        Expect(null, "other.example.com", internalProcess);
        Expect("process-dummy", "gitlab.internal.example", internalProcess);
    }

    [TestMethod]
    public async Task AnyAndNone_AreRefusedAsReadyLabels_BeforeAnythingIsSent()
    {
        foreach (var label in new[] { "Any", "none", " NONE ", "aNy" })
        {
            var gitlab = new FakeGitLab();
            gitlab.Add(1);
            var listed = await gitlab.Work().ListAsync(label, 30, CancellationToken.None);
            Assert.AreEqual((IssueWorkOutcome.Failed, 0, 0), (listed.Outcome, gitlab.Requests.Count, gitlab.SignIns), label);
            StringAssert.Contains(listed.Problem, "ready label of a GitLab project");
        }

        // Only those two names: a label that starts like them is listed.
        var other = new FakeGitLab();
        Assert.AreEqual(IssueWorkOutcome.Done, (await other.Work().ListAsync("Anything", 30, CancellationToken.None)).Outcome);
    }

    [TestMethod]
    public async Task ARemoteOnAnotherWebPort_IsRefusedBeforeSigningIn_AndHttpOrSshRemotesKeepTheirHost()
    {
        string[] hosts = [Host];
        GitRepositoryReference Parse(string remote)
            => GitRemoteUrl.TryParse(remote, hosts, out var repository) ? repository : throw new AssertFailedException("not parsed: " + remote);

        // An https or http remote on a port that is not the default of its scheme: nothing is signed or sent.
        foreach (var (remote, origin) in new[] { ($"https://{Host}:8443/team/sub/app.git", $"https://{Host}:8443"), ($"http://{Host}:8080/team/sub/app.git", $"http://{Host}:8080"),
            ($"https://user:dummy-secret@{Host}:8443/team/sub/app.git", $"https://{Host}:8443") })
        {
            var repository = Parse(remote);
            Assert.AreEqual((Host, "team/sub/app", origin), (repository.Host, repository.FullName, repository.WebOrigin), remote);
            var gitlab = new FakeGitLab();
            gitlab.Add(3);
            var work = gitlab.Work(repository: repository);
            var listed = await work.ListAsync("ready for agent", 30, CancellationToken.None);
            Assert.AreEqual(IssueWorkOutcome.Failed, listed.Outcome);
            StringAssert.Contains(listed.Problem, origin);
            Assert.IsFalse(listed.Problem!.Contains("dummy-secret", StringComparison.Ordinal), "the user info of a remote is never shown");
            Assert.AreEqual(IssueWorkOutcome.Failed, (await work.ReadAsync(3, CancellationToken.None)).Outcome);
            Assert.AreEqual(IssueWorkOutcome.Failed, (await work.ClaimAsync(3, "lab", "run-1", CancellationToken.None)).Outcome);
            Assert.AreEqual(IssueWorkOutcome.Failed, (await work.AddLabelsAsync(3, ["agent-working"], CancellationToken.None)).Outcome);
            Assert.AreEqual((0, 0), (gitlab.Requests.Count, gitlab.SignIns), remote);
        }

        // The default port, written or not, http on 80 and SSH on any port: the host as before, and the API on https only.
        foreach (var remote in new[] { $"https://{Host}:443/team/sub/app.git", $"http://{Host}/team/sub/app.git", $"http://{Host}:80/team/sub/app.git",
            $"ssh://git@{Host}:2222/team/sub/app.git", $"git@{Host}:team/sub/app.git" })
        {
            var repository = Parse(remote);
            Assert.AreEqual((Host, "team/sub/app", (string?)null), (repository.Host, repository.FullName, repository.WebOrigin), remote);
            var gitlab = new FakeGitLab();
            gitlab.Add(3);
            Assert.AreEqual(IssueWorkOutcome.Done, (await gitlab.Work(repository: repository).ReadAsync(3, CancellationToken.None)).Outcome, remote);
            Assert.IsTrue(gitlab.Requests.All(static request => request.Uri.Scheme == "https" && request.Uri.IsDefaultPort), remote);
        }

        // The hosts of github.com and gitlab.com, and other providers, are as before.
        var github = Parse("https://github.com:8443/owner/repo.git");
        Assert.AreEqual((GitRemoteProvider.GitHub, "github.com", (string?)null), (github.Provider, github.Host, github.WebOrigin));
        var hosted = Parse("git@gitlab.com:group/sub/project.git");
        Assert.AreEqual((GitRemoteProvider.GitLab, "gitlab.com", "group/sub", "project", (string?)null), (hosted.Provider, hosted.Host, hosted.Owner, hosted.Name, hosted.WebOrigin));
    }

    [TestMethod]
    public async Task AProjectWhosePageIsNotAtTheRootOfHttpsOnItsHost_IsAProblem_NotAnEmptyList()
    {
        foreach (var page in new[] { $"http://{Host}/team/sub/app", $"https://{Host}:8443/team/sub/app", $"https://{Host}/gitlab/team/sub/app", $"https://other.example.com/team/sub/app", $"https://user:dummy-secret@{Host}/team/sub/app" })
        {
            var gitlab = new FakeGitLab { WebUrl = page };
            gitlab.Add(1);
            var listed = await gitlab.Work().ListAsync("ready for agent", 30, CancellationToken.None);
            Assert.AreEqual((IssueWorkOutcome.Failed, (IReadOnlyList<WorkIssue>?)null), (listed.Outcome, listed.Value), page);
            StringAssert.Contains(listed.Problem, $"https://{Host}/team/sub/app");
            Assert.IsFalse(listed.Problem!.Contains("dummy-secret", StringComparison.Ordinal));
            Assert.AreEqual(0, gitlab.Count("GET", "/issues"), "the issues are not listed");
        }
    }

    [TestMethod]
    public async Task ALabelThatDoesNotSayItIsAProjectLabel_IsNeverAClaim()
    {
        // GitLab answers the label of this run without is_project_label: made, but not confirmed as a project label.
        var gitlab = new FakeGitLab { ProjectFlag = false };
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);

        // A label of the name that does not say what it is: neither a claim of another nor this run's.
        gitlab = new FakeGitLab();
        var claim = (await gitlab.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Value!;
        gitlab.ProjectFlag = false;
        Assert.AreEqual(IssueWorkOutcome.Gone, (await gitlab.Work().CheckOwnerAsync(claim, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Gone, (await gitlab.Work().ReleaseAsync(claim, CancellationToken.None)).Outcome);
        Assert.AreEqual(0, gitlab.Count("DELETE"));
        Assert.AreEqual(IssueWorkOutcome.Failed, (await gitlab.Work().ClaimAsync(7, "lab-2", "run-2", CancellationToken.None)).Outcome, "409, and no label that is a claim");
    }

    private static bool Git(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            return process.WaitForExit(TestTime.Seconds(10)) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string Issue(int iid, int project = 42, int author = 5, string page = "issues", IEnumerable<string>? labels = null)
        => new JsonObject
        {
            ["iid"] = iid, ["project_id"] = project, ["title"] = "Issue " + iid, ["web_url"] = $"https://{Host}/team/sub/app/-/{page}/{iid}", ["state"] = "opened",
            ["created_at"] = $"2026-12-0{Math.Min(iid, 9)}T00:00:00Z", ["author"] = new JsonObject { ["id"] = author, ["username"] = "ana" }, ["issue_type"] = "issue",
            ["labels"] = new JsonArray([.. (labels ?? ["ready for agent", "keep"]).Select(static label => JsonValue.Create(label))]), ["assignees"] = new JsonArray(),
        }.ToJsonString();

    // GitLab as far as the worker uses it: a project read by its path, its issues, and its labels, of which a project has
    // one of a name only; group labels the project inherits.
    private sealed class FakeGitLab : HttpMessageHandler
    {
        private int _conflicts;
        private long _nextId = 100;

        public SortedDictionary<int, (List<string> Labels, int Author, string Page)> Issues { get; } = [];
        public List<string> Extra { get; } = [];
        public Dictionary<long, ProjectLabel> ProjectLabels { get; } = [];
        public HashSet<string> GroupLabels { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, int> Access { get; } = new() { [5] = 30, [6] = 20 };
        public List<(string Method, Uri Uri)> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public List<string> Authorizations { get; } = [];
        public string PathWithNamespace { get; set; } = "team/sub/app";
        public string WebUrl { get; set; } = $"https://{Host}/team/sub/app";
        // How often a worker asked for the header that signs its requests.
        public int SignIns { get; private set; }
        public bool KeepLabels { get; set; } = true;
        // False: the labels GitLab answers do not say whether they are project labels.
        public bool ProjectFlag { get; set; } = true;
        public HttpStatusCode ChangeStatus { get; set; } = HttpStatusCode.OK;
        public (int Iid, string Json)? Answer { get; set; }
        public (string Path, string RetryAfter)? TooMany { get; set; }

        /// <summary>Answers the creation of a label (name, description): its status, whether it is written, the description and whether it is a project label.</summary>
        public Func<string, string, (HttpStatusCode Status, bool Write, string Description, bool Project)>? CreateLabel { get; set; }

        /// <summary>Answers the deletion of a label, and whether it is removed; null to remove it.</summary>
        public Func<(HttpStatusCode Status, bool Remove)>? DeleteLabel { get; set; }

        public void Add(int iid, int author = 5, string page = "issues") => Issues[iid] = (["ready for agent", "keep"], author, page);

        public IIssueWork Work(IssueWorkPacer? pacer = null, GitRepositoryReference? repository = null)
            => new GitLabIssueWork(new HttpClient(this, disposeHandler: false), repository ?? GitRepositoryReference.GitLab(Host, "team/sub", "app"),
                _ =>
                {
                    lock (this) SignIns++;
                    return ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(null);
                }, pacer);

        public int Count(string method, string path = "")
        {
            lock (this) return Requests.Count(request => request.Method == method && request.Uri.AbsolutePath.EndsWith(path, StringComparison.Ordinal));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var json = body is null ? null : JsonNode.Parse(body);
            var uri = request.RequestUri!;
            var (method, path) = (request.Method.Method, uri.AbsolutePath);
            lock (this)
            {
                Requests.Add((method, uri));
                if (body is not null) Bodies.Add(body);
                if (request.Headers.Authorization is { } authorization) Authorizations.Add(authorization.ToString());
                if (uri.Host != Host) return Json(HttpStatusCode.NotFound, "{}");
                if (TooMany is { } limit && path == limit.Path)
                {
                    TooMany = null;
                    var limited = Json(HttpStatusCode.TooManyRequests, "{\"message\":\"Retry later\"}");
                    limited.Headers.TryAddWithoutValidation("Retry-After", limit.RetryAfter);
                    return limited;
                }

                if (method == "GET" && path == "/api/v4/projects/team%2Fsub%2Fapp") return Json(HttpStatusCode.OK, new JsonObject { ["id"] = 42, ["path_with_namespace"] = PathWithNamespace, ["web_url"] = WebUrl }.ToJsonString());
                if (!path.StartsWith("/api/v4/projects/42/", StringComparison.Ordinal)) return Json(HttpStatusCode.NotFound, "{\"message\":\"404 Not Found\"}");
                var rest = path["/api/v4/projects/42/".Length..];
                switch (method)
                {
                    case "GET" when rest == "issues":
                        return Json(HttpStatusCode.OK, "[" + string.Join(',', Issues.Keys.Select(IssueJson).Concat(Extra)) + "]");
                    case "GET" when rest.StartsWith("issues/", StringComparison.Ordinal):
                        var iid = int.Parse(rest[7..], System.Globalization.CultureInfo.InvariantCulture);
                        if (Answer is { } answer && answer.Iid == iid) return Json(HttpStatusCode.OK, answer.Json);
                        return Issues.ContainsKey(iid) ? Json(HttpStatusCode.OK, IssueJson(iid)) : Json(HttpStatusCode.NotFound, "{\"message\":\"404 Issue Not Found\"}");
                    case "PUT" when rest.StartsWith("issues/", StringComparison.Ordinal):
                        var number = int.Parse(rest[7..], System.Globalization.CultureInfo.InvariantCulture);
                        if (ChangeStatus != HttpStatusCode.OK) return Json(ChangeStatus, "{\"message\":\"403 Forbidden\"}");
                        if (Answer is { } changed && changed.Iid == number) return Json(HttpStatusCode.OK, changed.Json);
                        // KeepLabels false: GitLab answers success, and the issue shows no change.
                        if (!KeepLabels) return Json(HttpStatusCode.OK, IssueJson(number));
                        foreach (var name in json!["add_labels"]?.GetValue<string>().Split(',') ?? []) if (!Issues[number].Labels.Contains(name)) Issues[number].Labels.Add(name);
                        foreach (var name in json["remove_labels"]?.GetValue<string>().Split(',') ?? []) Issues[number].Labels.Remove(name);
                        return Json(HttpStatusCode.OK, IssueJson(number));
                    case "GET" when rest.StartsWith("members/all/", StringComparison.Ordinal):
                        var user = int.Parse(rest[12..], System.Globalization.CultureInfo.InvariantCulture);
                        return Access.TryGetValue(user, out var level) ? Json(HttpStatusCode.OK, $"{{\"id\":{user},\"access_level\":{level}}}") : Json(HttpStatusCode.NotFound, "{}");
                    case "POST" when rest == "labels":
                        return Create(json!["name"]!.GetValue<string>(), json["description"]!.GetValue<string>());
                    case "GET" when rest == "labels":
                        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                        var search = query["search"] ?? string.Empty;
                        var found = ProjectLabels.Where(label => label.Value.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(label => label.Value.Name.Equals(search, StringComparison.OrdinalIgnoreCase)).Take(100)
                            .Select(label => Label(label.Key, label.Value.Name, label.Value.Description, true)).ToList();
                        if (query["include_ancestor_groups"] != "false") found.AddRange(GroupLabels.Where(name => name.Contains(search, StringComparison.OrdinalIgnoreCase)).Select(name => Label(1, name, null, false)));
                        // What the search also finds: a longer name.
                        found.Add(Label(2, search + "0", "codealta-claim of another issue", true));
                        return Json(HttpStatusCode.OK, "[" + string.Join(',', found) + "]");
                    case "DELETE" when rest.StartsWith("labels/", StringComparison.Ordinal):
                        var id = long.Parse(rest[7..], System.Globalization.CultureInfo.InvariantCulture);
                        var (status, remove) = DeleteLabel?.Invoke() ?? (HttpStatusCode.NoContent, true);
                        if (remove) ProjectLabels.Remove(id);
                        return new HttpResponseMessage(status);
                    default:
                        return Json(HttpStatusCode.NotFound, "{\"message\":\"404 Not Found\"}");
                }
            }
        }

        // Of attempts at once, GitLab answered one 201 and the others 400, 409 or 500, as on gitlab.com.
        private HttpResponseMessage Create(string name, string description)
        {
            var exists = ProjectLabels.Values.Any(label => label.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) || GroupLabels.Contains(name);
            var (status, write, written, project) = CreateLabel?.Invoke(name, description)
                ?? (exists ? (++_conflicts % 3) switch { 0 => HttpStatusCode.BadRequest, 1 => HttpStatusCode.Conflict, _ => HttpStatusCode.InternalServerError } : HttpStatusCode.Created,
                    !exists, description, true);
            if (!write) return Json(status, "{\"message\":{\"title\":[\"has already been taken\"]}}");
            var id = ++_nextId;
            ProjectLabels[id] = new(name, written);
            return Json(status, status == HttpStatusCode.Created ? Label(id, name, written, project) : "{\"message\":\"500 Internal Server Error\"}");
        }

        private string IssueJson(int iid) => Issue(iid, author: Issues[iid].Author, page: Issues[iid].Page, labels: Issues[iid].Labels);

        private string Label(long id, string name, string? description, bool project)
        {
            var label = new JsonObject { ["id"] = id, ["name"] = name, ["description"] = description, ["color"] = "#ededed" };
            if (ProjectFlag) label["is_project_label"] = project;
            return label.ToJsonString();
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed record ProjectLabel(string Name, string? Description);
}
