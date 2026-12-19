using System.Net;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Plugin.Git;

namespace CodeAlta.Tests;

[TestClass]
public sealed class GitHubIssueWorkTests
{
    private const string Ref = "/repos/team/app/git/ref/alta/claims/issues/7";

    [TestMethod]
    public async Task OfManyAttemptsAtOnce_OneWins_TheOthersAreTaken_AndOnlyTheWinnerReleases()
    {
        var github = new FakeGitHub();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
            await github.Work().ClaimAsync(7, "lab-" + index, "run-" + index, CancellationToken.None))));
        var winner = attempts.Single(result => result.Outcome == IssueWorkOutcome.Done).Value!;
        Assert.AreEqual(7, attempts.Count(result => result.Outcome == IssueWorkOutcome.Taken && result.Value is null));
        Assert.AreEqual(github.Refs["refs/alta/claims/issues/7"], winner.Token);
        StringAssert.Contains(github.Blobs[winner.Token], $"holder: {winner.Holder}\nrun: {winner.RunId}\nissue: 7\n");

        var loser = winner with { RunId = "run-x", Token = "other" };
        Assert.AreEqual(IssueWorkOutcome.Taken, (await github.Work().ReleaseAsync(loser, CancellationToken.None)).Outcome);
        Assert.AreEqual(0, github.Count("DELETE"), "A claim that is not its own is never deleted.");
        Assert.AreEqual(IssueWorkOutcome.Done, (await github.Work().CheckOwnerAsync(winner, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Done, (await github.Work().ReleaseAsync(winner, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Gone, (await github.Work().CheckOwnerAsync(winner, CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Done, (await github.Work().ClaimAsync(7, "lab-9", "run-9", CancellationToken.None)).Outcome, "A released issue can be claimed again.");
    }

    [TestMethod]
    public async Task OnlyAConfirmedCreationWins_AndAnUnprocessableClaimIsTakenOnlyWhenAnotherRefIsThere()
    {
        // 422 with no ref: the request was refused for another reason, neither a win nor a conflict.
        var github = new FakeGitHub { CreateRef = (_, _) => (HttpStatusCode.UnprocessableEntity, false) };
        var refused = await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Failed, refused.Outcome);
        StringAssert.Contains(refused.Problem, "422");

        github.CreateRef = (_, _) => (HttpStatusCode.Conflict, false);
        github.Refs["refs/alta/claims/issues/7"] = "other";
        Assert.AreEqual(IssueWorkOutcome.Taken, (await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);

        // A server error: a ref of its own blob read afterward is no win, as none is a free issue.
        github = new FakeGitHub { CreateRef = (_, _) => (HttpStatusCode.BadGateway, true) };
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);
        github = new FakeGitHub { CreateRef = (_, _) => (HttpStatusCode.BadGateway, false) };
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);

        // The same holder and run twice: the second attempt finds the blob of the first and does not win again.
        github = new FakeGitHub();
        Assert.AreEqual(IssueWorkOutcome.Done, (await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);
        var again = await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None);
        Assert.AreEqual((IssueWorkOutcome.Unclear, null), (again.Outcome, again.Value));

        // No answer at all: unclear, and nothing more is sent.
        github = new FakeGitHub { CreateRef = (_, _) => throw new HttpRequestException("reset") };
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);
        Assert.AreEqual(0, github.Count("GET"));

        // A blob that was not confirmed is never pointed at.
        github = new FakeGitHub { BlobStatus = HttpStatusCode.InternalServerError };
        Assert.AreEqual(IssueWorkOutcome.Failed, (await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Outcome);
        Assert.AreEqual(0, github.Count("POST", "/git/refs"));
    }

    [TestMethod]
    public async Task AReleaseGitHubDoesNotConfirm_IsNeverSentAgain_AndSaysWhatTheRefIsNow()
    {
        foreach (var (answer, removes, expected) in new (HttpStatusCode?, bool, IssueWorkOutcome)[]
        {
            (HttpStatusCode.InternalServerError, true, IssueWorkOutcome.Gone),
            (HttpStatusCode.Forbidden, false, IssueWorkOutcome.Failed),
            (null, false, IssueWorkOutcome.Unclear),
        })
        {
            var github = new FakeGitHub();
            var claim = (await github.Work().ClaimAsync(7, "lab", "run-1", CancellationToken.None)).Value!;
            github.DeleteRef = () => answer is { } status ? (status, removes) : throw new TaskCanceledException("timeout");
            Assert.AreEqual(expected, (await github.Work().ReleaseAsync(claim, CancellationToken.None)).Outcome, $"{answer}");
            Assert.AreEqual(1, github.Count("DELETE"));
        }
    }

    [TestMethod]
    public async Task TheReadyIssues_AreListedOldestFirst_WithoutPullRequests_AndAnIssueIsReadAfresh()
    {
        var github = new FakeGitHub();
        var list = await github.Work().ListAsync(" ready for agent ", 500, CancellationToken.None);
        Assert.AreEqual(IssueWorkOutcome.Done, list.Outcome);
        Assert.AreEqual("/repos/team/app/issues?state=open&labels=ready%20for%20agent&sort=created&direction=asc&per_page=100", github.Requests[0].Uri.PathAndQuery);
        var issue = list.Value!.Single();
        Assert.AreEqual((3, "Old", "ana", true, true), (issue.Number, issue.Title, issue.Author, issue.AuthorTrusted, issue.Open));
        CollectionAssert.AreEqual(new[] { "ready-for-agent" }, issue.Labels.ToArray());
        CollectionAssert.AreEqual(new[] { "bo" }, issue.Assignees.ToArray());

        var fresh = await github.Work().ReadAsync(3, CancellationToken.None);
        Assert.AreEqual((IssueWorkOutcome.Done, false), (fresh.Outcome, fresh.Value!.AuthorTrusted));
        Assert.AreEqual(IssueWorkOutcome.Gone, (await github.Work().ReadAsync(4, CancellationToken.None)).Outcome, "A pull request is not an issue.");
        Assert.AreEqual(IssueWorkOutcome.Gone, (await github.Work().ReadAsync(5, CancellationToken.None)).Outcome);

        // An issue that moved is answered with a redirect (or, when followed, with its new repository or number): not the issue asked for.
        Assert.AreEqual(IssueWorkOutcome.Gone, (await github.Work().ReadAsync(6, CancellationToken.None)).Outcome, "Moved to another repository.");
        Assert.AreEqual(IssueWorkOutcome.Gone, (await github.Work().ReadAsync(8, CancellationToken.None)).Outcome, "Answered with another number.");
        github.ReadStatus = HttpStatusCode.MovedPermanently;
        Assert.AreEqual(IssueWorkOutcome.Gone, (await github.Work().ReadAsync(3, CancellationToken.None)).Outcome, "Unfollowed 301 redirect.");
        github.ReadStatus = null;
    }

    [TestMethod]
    public async Task Labels_AreMadeWhenMissing_AndARemovalIsDoneOnlyWhenGitHubSaysTheIssueLacksIt()
    {
        var github = new FakeGitHub();
        Assert.AreEqual(IssueWorkOutcome.Done, (await github.Work().AddLabelsAsync(3, ["agent-working", "alta-lab", "AGENT-working"], CancellationToken.None)).Outcome);
        Assert.AreEqual(1, github.Count("POST", "/app/labels"), "Only the label the repository lacks is made.");
        StringAssert.Contains(github.Bodies.Last(), "{\"labels\":[\"agent-working\",\"alta-lab\"]}");

        // Another instance made it meanwhile: 422, then the label is there.
        github.MakeLabel = HttpStatusCode.UnprocessableEntity;
        Assert.AreEqual(IssueWorkOutcome.Done, (await github.Work().AddLabelsAsync(3, ["agent-done"], CancellationToken.None)).Outcome);
        github.MakeLabel = HttpStatusCode.Forbidden;
        Assert.AreEqual(IssueWorkOutcome.Failed, (await github.Work().AddLabelsAsync(3, ["agent-failed"], CancellationToken.None)).Outcome);

        // A success that does not show every label asked for is not confirmed.
        github.KeepLabels = 1;
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await github.Work().AddLabelsAsync(3, ["agent-working", "alta-lab"], CancellationToken.None)).Outcome);

        Assert.AreEqual(IssueWorkOutcome.Done, (await github.Work().RemoveLabelAsync(3, "not-there", CancellationToken.None)).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Failed, (await github.Work().RemoveLabelAsync(99, "ready", CancellationToken.None)).Outcome);

        // 200 OK on label removal confirms the label is absent from the returned array.
        github.DeleteLabelResponse = (HttpStatusCode.OK, "[{\"name\":\"other\"}]");
        Assert.AreEqual(IssueWorkOutcome.Done, (await github.Work().RemoveLabelAsync(3, "agent-working", CancellationToken.None)).Outcome);
        github.DeleteLabelResponse = (HttpStatusCode.OK, "[{\"name\":\"agent-working\"}]");
        Assert.AreEqual(IssueWorkOutcome.Unclear, (await github.Work().RemoveLabelAsync(3, "agent-working", CancellationToken.None)).Outcome);
        // A 4xx refusal with malformed JSON starting with '{', or an unfollowed 3xx redirect, stays Failed, never Unclear.
        github.DeleteLabelResponse = (HttpStatusCode.Forbidden, "{broken json");
        Assert.AreEqual(IssueWorkOutcome.Failed, (await github.Work().RemoveLabelAsync(3, "agent-working", CancellationToken.None)).Outcome);
        github.DeleteLabelResponse = (HttpStatusCode.TemporaryRedirect, "");
        Assert.AreEqual(IssueWorkOutcome.Failed, (await github.Work().RemoveLabelAsync(3, "agent-working", CancellationToken.None)).Outcome);
        github.DeleteLabelResponse = null;

        // "." and ".." would name the list of labels or the issue in the path: refused before anything is sent.
        var sent = github.Requests.Count;
        foreach (var name in new[] { ".", " .. " })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await github.Work().RemoveLabelAsync(3, name, CancellationToken.None));
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await github.Work().AddLabelsAsync(3, ["ok", name], CancellationToken.None));
        }

        Assert.AreEqual(sent, github.Requests.Count);
    }

    [TestMethod]
    public async Task TheAccountOfTheNamedSpace_SignsTheRequests()
    {
        var github = new FakeGitHub();
        using var client = new HttpClient(github);
        var space = new AgentProcessEnvironment([new("GH_TOKEN", "space-token")]);
        Assert.AreEqual("space-token", GitIssueLookup.SelectGitHubToken(space, name => name == "GITHUB_TOKEN" ? "application-token" : null));
        var work = new GitHubIssueWork(client, GitRepositoryReference.GitHub("team", "app"), space);
        await work.ReadAsync(3, CancellationToken.None);
        Assert.AreEqual("Bearer space-token", github.Authorizations.Single());
        Assert.ThrowsExactly<ArgumentException>(() => new GitHubIssueWork(client, GitRepositoryReference.GitLab("gitlab.com", "team", "app"), AgentProcessEnvironment.Empty));

        // After 401 Unauthorized, the next call re-reads credentials so a refreshed token recovers a long-lived work handle.
        var signIns = 0;
        var refreshing = new GitHubIssueWork(client, GitRepositoryReference.GitHub("team", "app"), _ => ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token-" + ++signIns)));
        github.ReadStatus = HttpStatusCode.Unauthorized;
        Assert.AreEqual(IssueWorkOutcome.Failed, (await refreshing.ReadAsync(3, CancellationToken.None)).Outcome);
        github.ReadStatus = null;
        Assert.AreEqual(IssueWorkOutcome.Done, (await refreshing.ReadAsync(3, CancellationToken.None)).Outcome);
        Assert.AreEqual(2, signIns);
        Assert.AreEqual("Bearer token-2", github.Authorizations[^1]);
    }

    [TestMethod]
    public async Task ALateUnauthorizedResponse_DoesNotInvalidateTheNextSignIn()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var github = new FakeGitHub { HoldFirst = release.Task };
        using var client = new HttpClient(github);
        var signIns = 0;
        var work = new GitHubIssueWork(client, GitRepositoryReference.GitHub("team", "app"), _ =>
            ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(new("Bearer", "token-" + ++signIns)));

        var late = work.ReadAsync(3, default);
        github.ReadStatus = HttpStatusCode.Unauthorized;
        Assert.AreEqual(IssueWorkOutcome.Failed, (await work.ReadAsync(3, default)).Outcome);
        github.ReadStatus = null;
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.ReadAsync(3, default)).Outcome);
        release.SetResult();
        Assert.AreEqual(IssueWorkOutcome.Failed, (await late).Outcome);
        Assert.AreEqual(IssueWorkOutcome.Done, (await work.ReadAsync(3, default)).Outcome);
        Assert.AreEqual(2, signIns);
    }

    // GitHub as far as the worker uses it: refs that are created only where there is none, blobs, labels and issues.
    private sealed class FakeGitHub : HttpMessageHandler
    {
        private readonly HashSet<string> _labels = new(StringComparer.OrdinalIgnoreCase) { "agent-working" };

        public Dictionary<string, string> Refs { get; } = [];
        public Dictionary<string, string> Blobs { get; } = [];
        public List<(string Method, Uri Uri)> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public List<string> Authorizations { get; } = [];
        public HttpStatusCode BlobStatus { get; set; } = HttpStatusCode.Created;
        public HttpStatusCode MakeLabel { get; set; } = HttpStatusCode.Created;
        public Task? HoldFirst { get; set; }
        public HttpStatusCode? ReadStatus { get; set; }
        public (HttpStatusCode Status, string Body)? DeleteLabelResponse { get; set; }
        public int KeepLabels { get; set; } = int.MaxValue;

        /// <summary>Answers the creation of a ref, and whether it is written; null to create it only where there is none.</summary>
        public Func<string, string, (HttpStatusCode Status, bool Write)>? CreateRef { get; set; }

        /// <summary>Answers the deletion of a ref, and whether it is removed; null to remove it.</summary>
        public Func<(HttpStatusCode Status, bool Remove)>? DeleteRef { get; set; }

        public IIssueWork Work()
            => new GitHubIssueWork(new HttpClient(this, disposeHandler: false), GitRepositoryReference.GitHub("team", "app"), _ => ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(null));

        public int Count(string method, string? path = null)
        {
            lock (this) return Requests.Count(request => request.Method == method && (path is null || request.Uri.AbsolutePath.EndsWith(path, StringComparison.Ordinal)));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (HoldFirst is { } held)
            {
                HoldFirst = null;
                await held.WithinAsync(TestTime.Seconds(10), cancellationToken);
                return Answer(HttpStatusCode.Unauthorized, "{}");
            }

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            using var json = body is null ? null : JsonDocument.Parse(body);
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method.Method;
            lock (this)
            {
                Requests.Add((method, request.RequestUri));
                if (body is not null) Bodies.Add(body);
                if (request.Headers.Authorization is { } authorization) Authorizations.Add(authorization.ToString());
                switch (method, path)
                {
                    case ("POST", "/repos/team/app/git/blobs"):
                        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(body!)));
                        Blobs[sha] = json!.RootElement.GetProperty("content").GetString()!;
                        return Answer(BlobStatus, $"{{\"sha\":\"{sha}\"}}");
                    case ("POST", "/repos/team/app/git/refs"):
                        var name = json!.RootElement.GetProperty("ref").GetString()!;
                        var target = json.RootElement.GetProperty("sha").GetString()!;
                        var (status, write) = CreateRef?.Invoke(name, target) ?? (Refs.ContainsKey(name) ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.Created, true);
                        if (write) Refs.TryAdd(name, target);
                        return Answer(status, status == HttpStatusCode.Created ? "{}" : "{\"message\":\"Reference already exists\"}");
                    case ("GET", Ref):
                        return Refs.TryGetValue("refs/alta/claims/issues/7", out var at) ? Answer(HttpStatusCode.OK, $"{{\"object\":{{\"sha\":\"{at}\"}}}}") : Answer(HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
                    case ("DELETE", "/repos/team/app/git/refs/alta/claims/issues/7"):
                        var (deleted, remove) = DeleteRef?.Invoke() ?? (HttpStatusCode.NoContent, true);
                        if (remove) Refs.Remove("refs/alta/claims/issues/7");
                        return new HttpResponseMessage(deleted);
                    case ("GET", "/repos/team/app/issues"):
                        return Answer(HttpStatusCode.OK, $"[{Issue(3, "OWNER")},{{\"number\":4,\"pull_request\":{{}}}}]");
                    case ("GET", "/repos/team/app/issues/3"):
                        return ReadStatus is { } readStatus ? Answer(readStatus, "{\"message\":\"Bad credentials\"}") : Answer(HttpStatusCode.OK, Issue(3, "NONE"));
                    case ("GET", "/repos/team/app/issues/6"):
                        return Answer(HttpStatusCode.OK, Issue(6, "OWNER").Replace("team/app/issues/6", "team/other/issues/6", StringComparison.Ordinal));
                    case ("GET", "/repos/team/app/issues/8"):
                        return Answer(HttpStatusCode.OK, Issue(9, "OWNER"));
                    case ("GET", "/repos/team/app/issues/4"):
                        return Answer(HttpStatusCode.OK, "{\"number\":4,\"title\":\"PR\",\"pull_request\":{}}");
                    case ("GET", _) when path.StartsWith("/repos/team/app/labels/", StringComparison.Ordinal):
                        return _labels.Contains(Uri.UnescapeDataString(path[23..])) ? Answer(HttpStatusCode.OK, "{}") : Answer(HttpStatusCode.NotFound, "{}");
                    case ("POST", "/repos/team/app/labels"):
                        if (MakeLabel is HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity) _labels.Add(json!.RootElement.GetProperty("name").GetString()!);
                        return Answer(MakeLabel, "{}");
                    case ("POST", "/repos/team/app/issues/3/labels"):
                        // GitHub answers the labels the issue carries now; KeepLabels leaves some out.
                        var carried = json!.RootElement.GetProperty("labels").EnumerateArray().Take(KeepLabels).Select(label => $"{{\"name\":\"{label.GetString()}\"}}");
                        return Answer(HttpStatusCode.OK, $"[{string.Join(',', carried)}]");
                    case ("DELETE", _) when path.StartsWith("/repos/team/app/issues/3/labels/", StringComparison.Ordinal):
                        return DeleteLabelResponse is { } deleteReply ? Answer(deleteReply.Status, deleteReply.Body) : Answer(HttpStatusCode.NotFound, "{\"message\":\"Label does not exist\"}");
                    default:
                        return Answer(HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
                }
            }
        }

        private static string Issue(int number, string association)
            => $"{{\"number\":{number},\"title\":\"Old\",\"html_url\":\"https://github.com/team/app/issues/{number}\",\"state\":\"open\",\"created_at\":\"2026-12-01T00:00:00Z\","
                + $"\"user\":{{\"login\":\"ana\"}},\"author_association\":\"{association}\",\"labels\":[{{\"name\":\"ready-for-agent\"}}],\"assignees\":[{{\"login\":\"bo\"}}]}}";

        private static HttpResponseMessage Answer(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
