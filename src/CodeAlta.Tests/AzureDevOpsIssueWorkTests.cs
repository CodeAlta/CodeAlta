using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Plugin.Git;

namespace CodeAlta.Tests;

// Offline only: Azure DevOps is a fake handler, and the token is synthetic.
[TestClass]
public sealed class AzureDevOpsIssueWorkTests
{
    private const string Organization = "fabrikam";
    private const string Project = "Project One";
    private const string Api = "/fabrikam/Project%20One/_apis/wit/";
    private const string Ready = "ready-for-agent";

    private static readonly GitRepositoryReference Repository = GitRepositoryReference.AzureDevOps(Organization, Project, "app");

    [TestMethod]
    public async Task OfManyAttemptsAtOnce_OneWins_TheOthersGet412AndAreTaken_AndOnlyTheWinnerReleases()
    {
        var azure = new FakeAzure { HoldReads = 9 };
        azure.Add(7, Ready, "keep");
        var attempts = await Task.WhenAll(Enumerable.Range(0, 9).Select(index => Task.Run(async () =>
            await azure.Work().ClaimAsync(7, "w" + index, "run-" + index, CancellationToken.None))));
        var winner = attempts.Single(static result => result.Outcome == IssueWorkOutcome.Done).Value!;
        Assert.AreEqual(8, attempts.Count(static result => result.Outcome == IssueWorkOutcome.Taken && result.Value is null));
        Assert.AreEqual((9, 8), (azure.Count("PATCH"), azure.Statuses.Count(static status => status == HttpStatusCode.PreconditionFailed)), "each read revision 1; one PATCH won");
        Assert.AreEqual($"alta-claim {winner.Holder} {winner.RunId}", winner.Token);
        CollectionAssert.AreEquivalent(new[] { Ready, "keep", winner.Token }, azure.Items[7].Tags);
        foreach (var patch in azure.Patches)
        {
            Assert.AreEqual("application/json-patch+json", patch.ContentType);
            Assert.AreEqual(("test", "/rev", 1L), ((string)patch.Body[0]!["op"]!, (string)patch.Body[0]!["path"]!, (long)patch.Body[0]!["value"]!));
            Assert.AreEqual(("replace", "/fields/System.Tags"), ((string)patch.Body[1]!["op"]!, (string)patch.Body[1]!["path"]!), "tags that exist are replaced, never added");
        }

        var loser = new IssueClaim(7, "w9", "run-x", "alta-claim w9 run-x");
        Assert.AreEqual(IssueWorkOutcome.Taken, (await azure.Work().ReleaseAsync(loser, CancellationToken.None)).Outcome);
        Assert.AreEqual(9, azure.Count("PATCH"), "a claim that is not its own is never changed");
        Assert.AreEqual(IssueWorkOutcome.Done, (await azure.Work().ReleaseAsync(winner, CancellationToken.None)).Outcome);
        CollectionAssert.AreEqual(new[] { Ready, "keep" }, azure.Items[7].Tags);
        Assert.AreEqual(IssueWorkOutcome.Gone, (await azure.Work().CheckOwnerAsync(winner, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Done, (await azure.Work().ClaimAsync(7, "w9", "run-9", CancellationToken.None)).Outcome, "a released work item can be claimed again");
        Assert.IsFalse(azure.Patches.Any(static patch => patch.Body.ToJsonString().Contains("System.State", StringComparison.Ordinal) || patch.Body.ToJsonString().Contains("System.AssignedTo", StringComparison.Ordinal)),
            "neither the state nor the assignee is changed");
    }

    [TestMethod]
    public async Task AChangeOfAnotherBetweenReadAndPatch_Is412_WritesNothing_AndItsTagsStay()
    {
        var azure = new FakeAzure();
        azure.Add(3, Ready, "keep");
        var work = azure.Work();
        var claim = (await work.ClaimAsync(3, "w1", "run-1", CancellationToken.None)).Value!;

        azure.BeforePatch = static item => item.Tags.Add("person");
        var added = await work.AddLabelsAsync(3, ["agent-working", "alta-w1"], CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, added.Outcome);
        StringAssert.Contains(added.Problem, "nothing was written");
        CollectionAssert.AreEquivalent(new[] { Ready, "keep", claim.Token, "person" }, azure.Items[3].Tags);

        Assert.AreEqual(IssueWorkOutcome.Done, (await work.AddLabelsAsync(3, ["agent-working", "alta-w1", "AGENT-working"], CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.RemoveLabelAsync(3, Ready, CancellationToken.None)).Outcome);
        CollectionAssert.AreEquivalent(new[] { "keep", claim.Token, "person", "agent-working", "alta-w1" }, azure.Items[3].Tags);
        var patches = azure.Count("PATCH");
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.RemoveLabelAsync(3, "not-there", CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.AddLabelsAsync(3, ["Keep"], CancellationToken.None)).Outcome);
        Assert.AreEqual(patches, azure.Count("PATCH"), "nothing to change, nothing sent");

        // The claim under a change of another: 412, and no claim there, so nothing was written.
        azure.Add(4, Ready);
        azure.BeforePatch = static item => item.Tags.Add("person");
        var claimed = await work.ClaimAsync(4, "w1", "run-2", CancellationToken.None);
        Assert.AreEqual((IssueWorkOutcome.Failed, (IssueClaim?)null), (claimed.Outcome, claimed.Value));
        CollectionAssert.AreEquivalent(new[] { Ready, "person" }, azure.Items[4].Tags);

        // The tag that refuses a release: changed meanwhile, the claim stays this run's, and nothing is sent again.
        azure.BeforePatch = static item => item.Tags.Add("other");
        var released = await work.ReleaseAsync(claim, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, released.Outcome);
        Assert.IsTrue(azure.Items[3].Tags.Contains(claim.Token));
    }

    [TestMethod]
    public async Task AWorkItemWithoutTags_GetsThemAdded_AndAnAnswerThatDoesNotShowTheChangeIsUnclear()
    {
        var azure = new FakeAzure();
        azure.Add(5);
        var work = azure.Work();
        var claim = (await work.ClaimAsync(5, "w1", "run-1", CancellationToken.None)).Value!;
        Assert.AreEqual("add", (string)azure.Patches[^1].Body[1]!["op"]!, "a work item without tags has no field to replace");
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.AddLabelsAsync(5, ["agent-working"], CancellationToken.None)).Outcome);
        Assert.AreEqual("replace", (string)azure.Patches[^1].Body[1]!["op"]!);

        // 200 with the work item unchanged, as an add of tags that exist answered.
        azure.Patch = static () => (HttpStatusCode.OK, false);
        var patches = azure.Count("PATCH");
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await work.AddLabelsAsync(5, ["alta-w1"], CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await work.RemoveLabelAsync(5, "agent-working", CancellationToken.None)).Outcome);
        Assert.AreEqual(patches + 2, azure.Count("PATCH"), "each sent once");
        azure.Patch = null;

        // Releasing the last tag clears the field: the next change adds it again.
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.RemoveLabelAsync(5, "agent-working", CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.ReleaseAsync(claim, CancellationToken.None)).Outcome);
        Assert.IsNull(azure.Items[5].Field);
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.ClaimAsync(5, "w1", "run-2", CancellationToken.None)).Outcome);
        Assert.AreEqual("add", (string)azure.Patches[^1].Body[1]!["op"]!);
    }

    [TestMethod]
    public async Task AnotherClaim_OrAnOldOne_ChangesNoTag()
    {
        var azure = new FakeAzure();
        azure.Add(6, Ready, "alta-claim w9 run-old");
        Assert.AreEqual(IssueWorkOutcome.Taken, (await azure.Work().ClaimAsync(6, "w1", "run-1", CancellationToken.None)).Outcome);
        var old = new IssueClaim(6, "w1", "run-0", "alta-claim w1 run-0");
        Assert.AreEqual(IssueWorkOutcome.Taken, (await azure.Work().CheckOwnerAsync(old, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Taken, (await azure.Work().ReleaseAsync(old, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Failed, (await azure.Work().AddLabelsAsync(6, ["agent-working"], CancellationToken.None)).Outcome, "a work object that holds no claim changes no claimed work item");
        Assert.AreEqual(0, azure.Count("PATCH"));

        // A person removed the claim of this run and another worker claimed the work item: its end changes nothing.
        azure.Add(8, Ready);
        var work = azure.Work();
        var mine = (await work.ClaimAsync(8, "w1", "run-1", CancellationToken.None)).Value!;
        var patches = azure.Count("PATCH");
        azure.Set(8, Ready, "alta-claim w2 run-2");
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.AddLabelsAsync(8, ["agent-done"], CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.RemoveLabelAsync(8, Ready, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Taken, (await work.CheckOwnerAsync(mine, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Taken, (await work.ReleaseAsync(mine, CancellationToken.None)).Outcome);
        Assert.AreEqual(patches, azure.Count("PATCH"));
        CollectionAssert.AreEqual(new[] { Ready, "alta-claim w2 run-2" }, azure.Items[8].Tags);

        // Gone, or beside another: nothing either.
        azure.Set(8, Ready);
        Assert.AreEqual(IssueWorkOutcome.Gone, (await work.CheckOwnerAsync(mine, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.AddLabelsAsync(8, ["agent-done"], CancellationToken.None)).Outcome);
        azure.Set(8, Ready, mine.Token, "alta-claim w2 run-2");
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.CheckOwnerAsync(mine, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.ReleaseAsync(mine, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.AddLabelsAsync(8, ["agent-done"], CancellationToken.None)).Outcome);
        Assert.AreEqual(patches, azure.Count("PATCH"));

        // A tag of a claim is never set or taken off as a label.
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await work.AddLabelsAsync(8, ["alta-claim w1 run-9"], CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await work.RemoveLabelAsync(8, "alta-claim w2 run-2", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await work.AddLabelsAsync(8, ["a;b"], CancellationToken.None));
    }

    [TestMethod]
    public async Task AClaimNotConfirmed_IsNeverAWin_AndIsNotSentAgain()
    {
        foreach (var (status, write, expected, reads) in new (HttpStatusCode?, bool, IssueWorkOutcome, int)[]
        {
            (HttpStatusCode.InternalServerError, false, IssueWorkOutcome.Unclear, 2),
            (HttpStatusCode.InternalServerError, true, IssueWorkOutcome.Unclear, 2),
            (HttpStatusCode.OK, false, IssueWorkOutcome.Unclear, 1),
            (null, false, IssueWorkOutcome.Unclear, 1),
            (HttpStatusCode.Forbidden, false, IssueWorkOutcome.Failed, 1),
            (HttpStatusCode.TooManyRequests, false, IssueWorkOutcome.Failed, 1),
            (HttpStatusCode.BadRequest, false, IssueWorkOutcome.Failed, 1),
            (HttpStatusCode.Found, false, IssueWorkOutcome.Failed, 1),
            (HttpStatusCode.NonAuthoritativeInformation, false, IssueWorkOutcome.Failed, 1),
        })
        {
            var azure = new FakeAzure { Patch = () => (status, write) };
            azure.Add(7, Ready);
            var claimed = await azure.Work().ClaimAsync(7, "w1", "run-1", CancellationToken.None);
            Assert.AreEqual((expected, (IssueClaim?)null), (claimed.Outcome, claimed.Value), $"{status} {write}");
            Assert.AreEqual((1, reads), (azure.Count("PATCH"), azure.Count("GET", "/workitems/7")), $"{status} {write}: sent once, read again only after 412 or a server error");
        }

        var page = new FakeAzure { Patch = static () => (HttpStatusCode.NonAuthoritativeInformation, false) };
        page.Add(7, Ready);
        StringAssert.Contains((await page.Work().ClaimAsync(7, "w1", "run-1", CancellationToken.None)).Problem, "sign-in page");
    }

    [TestMethod]
    public async Task AReleaseNotConfirmed_IsNotSentAgain_AndSaysWhatTheClaimIsNow()
    {
        foreach (var (status, write, expected) in new (HttpStatusCode?, bool, IssueWorkOutcome)[]
        {
            (HttpStatusCode.InternalServerError, true, IssueWorkOutcome.Gone),
            (HttpStatusCode.InternalServerError, false, IssueWorkOutcome.Failed),
            (HttpStatusCode.Forbidden, false, IssueWorkOutcome.Failed),
            (HttpStatusCode.NonAuthoritativeInformation, false, IssueWorkOutcome.Failed),
            (null, false, IssueWorkOutcome.Unclear),
        })
        {
            var azure = new FakeAzure();
            azure.Add(7, Ready);
            var claim = (await azure.Work().ClaimAsync(7, "w1", "run-1", CancellationToken.None)).Value!;
            azure.Patch = () => (status, write);
            Assert.AreEqual(expected, (await azure.Work().ReleaseAsync(claim, CancellationToken.None)).Outcome, $"{status} {write}");
            Assert.AreEqual(2, azure.Count("PATCH"), "the claim and one release");
        }
    }

    [TestMethod]
    public async Task TheReadyWorkItems_AreThoseOfTheProjectWithTheExactTag_OldestFirst_AndTwoRepositoriesShareThem()
    {
        var azure = new FakeAzure();
        azure.Add(1, Ready).Created = "2026-12-03T00:00:00Z";
        azure.Add(2, "Ready-For-Agent", "keep").Created = "2026-12-01T00:00:00Z";
        azure.Add(3, Ready + "-later").Created = "2026-12-02T00:00:00Z";
        azure.Add(4, Ready).Project = "Other";
        azure.Add(5, Ready).Organization = "contoso";
        azure.Add(6, Ready).State = "Closed";
        azure.Add(9, Ready).AssignedTo = "ana@example.com";

        var listed = await azure.Work().ListAsync($" {Ready} ", 500, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Done, listed.Outcome);
        var issues = listed.Value;
        Assert.IsNotNull(issues);
        CollectionAssert.AreEqual(new[] { 2, 1, 9 }, issues.Select(static issue => issue.Number).ToArray(), "another project, organization, state or tag is not listed");
        var (method, uri) = azure.Requests[0];
        Assert.AreEqual(("POST", Api + "wiql", "?$top=100&api-version=7.1"), (method, uri.AbsolutePath, uri.Query));
        foreach (var part in new[] { "[System.TeamProject] = @project", $"[System.Tags] CONTAINS '{Ready}'", "[System.AssignedTo] = ''", "NOT IN ('Closed', 'Done', 'Removed', 'Completed')", "ORDER BY [System.CreatedDate] ASC" })
            StringAssert.Contains(azure.Queries[0], part);
        Assert.AreEqual(Api + "workitems", azure.Requests[1].Uri.AbsolutePath);
        var first = issues[0];
        Assert.AreEqual(("https://dev.azure.com/fabrikam/Project%20One/_workitems/edit/2", "ana@example.com", true, true), (first.Url, first.Author, first.AuthorTrusted, first.Open));
        CollectionAssert.AreEqual(new[] { "ana@example.com" }, issues[2].Assignees.ToArray(), "listed, and not taken: it is assigned");

        Assert.AreEqual(IssueWorkOutcome.Done, (await azure.Work().ReadAsync(1, CancellationToken.None)).Outcome);
        foreach (var number in new[] { 4, 5, 99 })
            Assert.AreEqual(IssueWorkOutcome.Gone, (await azure.Work().ReadAsync(number, CancellationToken.None)).Outcome, $"#{number}");
        Assert.AreEqual(IssueWorkOutcome.Failed, (await azure.Work().ClaimAsync(4, "w1", "run-1", CancellationToken.None)).Outcome, "a work item of another project is not claimed");

        // A quote is doubled in the query, and a tag that cannot be one sends nothing.
        await azure.Work().ListAsync("it's", 30, CancellationToken.None);
        StringAssert.Contains(azure.Queries[^1], "CONTAINS 'it''s'");
        var sent = azure.Requests.Count;
        Assert.AreEqual(IssueWorkOutcome.Failed, (await azure.Work().ListAsync("a;b", 30, CancellationToken.None)).Outcome);
        Assert.AreEqual(sent, azure.Requests.Count);

        // Two repositories of one project list the same work items, and the first claim holds them for both.
        var api = azure.Work(GitRepositoryReference.AzureDevOps(Organization, Project, "api"));
        var shared = (await api.ListAsync(Ready, 30, CancellationToken.None)).Value;
        Assert.IsNotNull(shared);
        CollectionAssert.AreEqual(issues.Select(static issue => issue.Number).ToArray(), shared.Select(static issue => issue.Number).ToArray());
        Assert.AreEqual(IssueWorkOutcome.Done, (await azure.Work().ClaimAsync(2, "w1", "run-1", CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Taken, (await api.ClaimAsync(2, "w2", "run-2", CancellationToken.None)).Outcome);
        Assert.IsTrue(azure.Requests.All(static request => request.Uri.Host == "dev.azure.com" && request.Uri.Scheme == "https" && request.Uri.AbsolutePath.StartsWith(Api, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task OnlyTheTokenOfTheSpace_SignsTheRequests_AndWithoutItNothingIsSent()
    {
        const string token = "synthetic-pat";
        var azure = new FakeAzure();
        azure.Add(1, Ready);
        using var client = new HttpClient(azure, disposeHandler: false);
        var space = new AgentProcessEnvironment([new("AZURE_DEVOPS_EXT_PAT", token), new("GITHUB_TOKEN", "gh-dummy"), new("GITLAB_TOKEN", "gl-dummy")]);
        var work = new AzureDevOpsIssueWork(client, Repository, space, new IssueWorkPacer(TimeProvider.System));
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.ReadAsync(1, CancellationToken.None)).Outcome);
        CollectionAssert.AreEqual(new[] { "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token)) }, azure.Authorizations.Distinct().ToArray());

        // Refused: the problem never shows the token.
        azure.Refuse = HttpStatusCode.Unauthorized;
        var refused = await work.ReadAsync(1, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, refused.Outcome);
        StringAssert.Contains(refused.Problem, "asks to sign in");
        Assert.IsFalse(refused.Problem!.Contains(token, StringComparison.Ordinal) || refused.Problem.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token)), StringComparison.Ordinal));
        azure.Refuse = null;

        // No token of the space, whatever other tokens it has: every request fails before anything is sent.
        foreach (var identity in new[] { AgentProcessEnvironment.Empty, new AgentProcessEnvironment([new("AZURE_DEVOPS_EXT_PAT", " "), new("GITHUB_TOKEN", "gh-dummy"), new("SYSTEM_ACCESSTOKEN", "dummy")]) })
        {
            var sent = azure.Requests.Count;
            var unsigned = new AzureDevOpsIssueWork(client, Repository, identity, new IssueWorkPacer(TimeProvider.System));
            var claim = new IssueClaim(1, "w1", "run-1", "alta-claim w1 run-1");
            var outcomes = new[]
            {
                (await unsigned.ListAsync(Ready, 30, CancellationToken.None)).Problem,
                (await unsigned.ReadAsync(1, CancellationToken.None)).Problem,
                (await unsigned.ClaimAsync(1, "w1", "run-1", CancellationToken.None)).Problem,
                (await unsigned.AddLabelsAsync(1, ["agent-working"], CancellationToken.None)).Problem,
                (await unsigned.RemoveLabelAsync(1, Ready, CancellationToken.None)).Problem,
                (await unsigned.CheckOwnerAsync(claim, CancellationToken.None)).Problem,
                (await unsigned.ReleaseAsync(claim, CancellationToken.None)).Problem,
            };
            Assert.IsTrue(outcomes.All(static problem => problem?.Contains("AZURE_DEVOPS_EXT_PAT", StringComparison.Ordinal) == true));
            Assert.AreEqual(sent, azure.Requests.Count);
        }

        foreach (var other in new[] { GitRepositoryReference.GitHub("org", "repo"), GitRepositoryReference.GitLab("gitlab.com", "org", "repo") })
            Assert.ThrowsExactly<ArgumentException>(() => new AzureDevOpsIssueWork(client, other, space, new IssueWorkPacer(TimeProvider.System)));
    }

    [TestMethod]
    public async Task TheSignInPageAndTooManyRequests_AreRefusals()
    {
        var azure = new FakeAzure { SignInPage = true };
        azure.Add(1, Ready);
        var listed = await azure.Work().ListAsync(Ready, 30, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, listed.Outcome);
        StringAssert.Contains(listed.Problem, "sign-in page");
        Assert.AreEqual(IssueWorkOutcome.Failed, (await azure.Work().ClaimAsync(1, "w1", "run-1", CancellationToken.None)).Outcome);
        Assert.AreEqual(0, azure.Count("PATCH"));

        azure = new FakeAzure { Refuse = HttpStatusCode.TooManyRequests };
        azure.Add(1, Ready);
        var limited = await azure.Work(pacer: new IssueWorkPacer(TimeProvider.System)).ReadAsync(1, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, limited.Outcome);
        StringAssert.Contains(limited.Problem, "asked too often");
    }

    // Azure DevOps as far as the worker uses it: a query of the project, its work items, and changes of their tags in
    // a revision, as the REST API 7.1 of dev.azure.com answered them.
    private sealed class FakeAzure : HttpMessageHandler
    {
        private readonly TaskCompletionSource _allRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public Dictionary<int, Item> Items { get; } = [];
        public List<(string Method, Uri Uri)> Requests { get; } = [];
        public List<HttpStatusCode> Statuses { get; } = [];
        public List<string> Queries { get; } = [];
        public List<(string? ContentType, JsonArray Body)> Patches { get; } = [];
        public List<string> Authorizations { get; } = [];
        // The first so many reads of a work item wait for each other: attempts at once read the same revision.
        public int HoldReads { get; init; }
        public bool SignInPage { get; init; }
        public HttpStatusCode? Refuse { get; set; }
        // A change of another that comes between the read and the patch, once.
        public Action<Item>? BeforePatch { get; set; }
        // The answer of a patch, and whether it is written; a null status throws as a request that timed out.
        public Func<(HttpStatusCode? Status, bool Write)>? Patch { get; set; }

        public Item Add(int id, params string[] tags) => Items[id] = new Item(id) { Tags = [.. tags], Field = tags.Length > 0 ? true : null };

        public void Set(int id, params string[] tags)
        {
            lock (this)
            {
                var item = Items[id];
                item.Tags = [.. tags];
                item.Field = tags.Length > 0 ? true : null;
                item.Rev++;
            }
        }

        public IIssueWork Work(GitRepositoryReference? repository = null, IssueWorkPacer? pacer = null)
            => new AzureDevOpsIssueWork(new HttpClient(this, disposeHandler: false), repository ?? Repository, new AuthenticationHeaderValue("Basic", "c3ludGhldGlj"), pacer);

        public int Count(string method, string path = "")
        {
            lock (this) return Requests.Count(request => request.Method == method && request.Uri.AbsolutePath.EndsWith(path, StringComparison.Ordinal));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var uri = request.RequestUri!;
            var (method, path) = (request.Method.Method, uri.AbsolutePath);
            var single = path.StartsWith(Api + "workitems/", StringComparison.Ordinal) ? int.Parse(path[(Api.Length + 10)..], CultureInfo.InvariantCulture) : 0;
            (HttpStatusCode? Status, bool Write)? patch = null;
            lock (this)
            {
                Requests.Add((method, uri));
                if (request.Headers.Authorization is { } authorization) Authorizations.Add(authorization.ToString());
                if (method == "PATCH") patch = Patch?.Invoke();
            }

            if (patch is { Status: null }) throw new TaskCanceledException("timeout");
            HttpResponseMessage answer;
            var held = false;
            lock (this)
            {
                // The answer is made under the lock: what it shows is the work item as it is now.
                answer = Answer(method, path, uri, single, body, request.Content?.Headers.ContentType?.MediaType, patch);
                Statuses.Add(answer.StatusCode);
                if (HoldReads > 0 && method == "GET" && single > 0 && ++_reads <= HoldReads)
                {
                    held = true;
                    if (_reads == HoldReads) _allRead.TrySetResult();
                }
            }

            // Held reads are answered once all of them have their answer: none of their attempts patches before the last read.
            if (held) await _allRead.Task.WithinAsync(TestTime.Seconds(30), cancellationToken);
            return answer;
        }

        private HttpResponseMessage Answer(string method, string path, Uri uri, int single, string? body, string? contentType, (HttpStatusCode? Status, bool Write)? patch)
        {
            if (uri.Host != "dev.azure.com" || !path.StartsWith(Api, StringComparison.Ordinal)) return Json(HttpStatusCode.NotFound, "{\"message\":\"not found\"}");
            if (SignInPage) return new(HttpStatusCode.NonAuthoritativeInformation) { Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html") };
            if (Refuse is { } refused)
            {
                // Even a proxy that echoes the authorization header must not expose it in diagnostics.
                var refusal = Json(refused, new JsonObject { ["message"] = "refused " + Authorizations.LastOrDefault() }.ToJsonString());
                if (refused == HttpStatusCode.TooManyRequests) refusal.Headers.TryAddWithoutValidation("Retry-After", "1");
                return refusal;
            }

            switch (method)
            {
                case "POST" when path == Api + "wiql":
                    Queries.Add(JsonNode.Parse(body!)!["query"]!.GetValue<string>());
                    // What the service matched; the worker checks each work item all the same.
                    var ids = Items.Values.OrderBy(static item => item.Created, StringComparer.Ordinal).ThenBy(static item => item.Id).Select(static item => new JsonObject { ["id"] = item.Id, ["url"] = "x" });
                    return Json(HttpStatusCode.OK, new JsonObject { ["workItems"] = new JsonArray([.. ids]) }.ToJsonString());
                case "GET" when path == Api + "workitems":
                    var asked = System.Web.HttpUtility.ParseQueryString(uri.Query)["ids"]!.Split(',').Select(static id => int.Parse(id, CultureInfo.InvariantCulture));
                    return Json(HttpStatusCode.OK, new JsonObject { ["value"] = new JsonArray([.. asked.Where(Items.ContainsKey).Select(id => Items[id].Json())]) }.ToJsonString());
                case "GET" when single > 0:
                    return Items.TryGetValue(single, out var found) ? Json(HttpStatusCode.OK, found.Json().ToJsonString()) : Json(HttpStatusCode.NotFound, "{\"message\":\"TF401232: Work item does not exist.\"}");
                case "PATCH" when single > 0 && Items.TryGetValue(single, out var item):
                    if (contentType != "application/json-patch+json") return Json(HttpStatusCode.UnsupportedMediaType, "{\"message\":\"json-patch only\"}");
                    if (BeforePatch is { } before)
                    {
                        BeforePatch = null;
                        before(item);
                        item.Field = true;
                        item.Rev++;
                    }

                    var operations = JsonNode.Parse(body!)!.AsArray();
                    Patches.Add((contentType, operations));
                    if ((string)operations[0]!["op"]! != "test" || (long)operations[0]!["value"]! != item.Rev) return Json(HttpStatusCode.PreconditionFailed, "{\"message\":\"The rev does not match.\"}");
                    var status = patch?.Status ?? HttpStatusCode.OK;
                    var write = patch?.Write ?? true;
                    // An add of a field that exists answered 200 and changed nothing.
                    if (write && !((string)operations[1]!["op"]! == "add" && item.Field is not null))
                    {
                        var tags = ((string)operations[1]!["value"]!).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        item.Tags = [.. tags];
                        item.Field = tags.Length > 0 ? true : null;
                        item.Rev++;
                    }

                    if (status == HttpStatusCode.NonAuthoritativeInformation) return new(status) { Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html") };
                    return status == HttpStatusCode.OK ? Json(status, item.Json().ToJsonString()) : Json(status, "{\"message\":\"failed\"}");
                default:
                    return Json(HttpStatusCode.NotFound, "{\"message\":\"not found\"}");
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class Item(int id)
    {
        public int Id { get; } = id;
        public List<string> Tags { get; set; } = [];
        // Whether the work item has the field of the tags: Azure DevOps leaves it out when there are none.
        public bool? Field { get; set; }
        public long Rev { get; set; } = 1;
        public string Project { get; set; } = AzureDevOpsIssueWorkTests.Project;
        public string Organization { get; set; } = AzureDevOpsIssueWorkTests.Organization;
        public string State { get; set; } = "New";
        public string? AssignedTo { get; set; }
        public string Created { get; set; } = "2026-12-05T00:00:00Z";

        public JsonObject Json()
        {
            var fields = new JsonObject
            {
                ["System.Id"] = Id, ["System.TeamProject"] = Project, ["System.Title"] = "Work item " + Id, ["System.State"] = State, ["System.CreatedDate"] = Created,
                ["System.CreatedBy"] = new JsonObject { ["displayName"] = "Ana", ["uniqueName"] = "ana@example.com" },
            };
            if (Field is not null) fields["System.Tags"] = string.Join("; ", Tags);
            if (AssignedTo is not null) fields["System.AssignedTo"] = new JsonObject { ["displayName"] = "Ana", ["uniqueName"] = AssignedTo };
            return new JsonObject { ["id"] = Id, ["rev"] = Rev, ["fields"] = fields, ["url"] = $"https://dev.azure.com/{Organization}/0f6b6a3e-0000-4000-8000-000000000001/_apis/wit/workItems/{Id}" };
        }
    }
}
