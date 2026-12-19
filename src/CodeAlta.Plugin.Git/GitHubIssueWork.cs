using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using CodeAlta.Agent;

namespace CodeAlta.Plugin.Git;

/// <summary>
/// The issues of a github.com repository as shared work, over the REST API, signed in with the account of a space. An
/// issue is claimed through the git ref <c>refs/alta/claims/issues/&lt;number&gt;</c>.
/// </summary>
/// <remarks>
/// GitHub creates a ref only where there is none, so of two attempts one is told it created it. Each attempt writes a
/// blob of its own first and points its ref at it: the SHA of the ref says whose claim it is. GitHub deletes a ref
/// without checking what it points at, so a claim is removed only by its owner right after it checked, and claims left
/// by a crash are removed by hand while no worker runs.
/// </remarks>
internal sealed class GitHubIssueWork : IssueWorkHttp, IIssueWork
{
    private const string ClaimPath = "alta/claims/issues/";

    /// <summary>Works on a repository with the GitHub account of the space the caller names.</summary>
    /// <param name="client">The client of the requests (<see cref="GitIssueLookup.CreateHttpClient()"/>); the caller owns it.</param>
    /// <param name="repository">A repository on github.com.</param>
    /// <param name="identity">The variables of the space: its <c>GH_TOKEN</c>, or the <c>gh</c> profile of its <c>GH_CONFIG_DIR</c>, signs the requests.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="repository"/> is not on github.com.</exception>
    internal GitHubIssueWork(HttpClient client, GitRepositoryReference repository, AgentProcessEnvironment identity)
        : this(client, repository, SignIn(repository, identity))
    {
    }

    internal GitHubIssueWork(HttpClient client, GitRepositoryReference repository, Func<CancellationToken, ValueTask<AuthenticationHeaderValue?>> authorization)
        : base(client, repository, authorization, null)
    {
        if (repository.Provider != GitRemoteProvider.GitHub || !string.Equals(repository.Host, GitRemoteUrl.GitHubHost, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"{repository.FullName} is not a repository of github.com.", nameof(repository));
    }

    private protected override string Accept => "application/vnd.github+json";

    private string Root => $"https://api.github.com/repos/{Uri.EscapeDataString(Repository.Owner)}/{Uri.EscapeDataString(Repository.Name)}";

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<IReadOnlyList<WorkIssue>>> ListAsync(string label, int maximum, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var answer = await SendAsync(HttpMethod.Get, FormattableString.Invariant(
            $"{Root}/issues?state=open&labels={Uri.EscapeDataString(label.Trim())}&sort=created&direction=asc&per_page={Math.Clamp(maximum, 1, 100)}"), null, cancellationToken).ConfigureAwait(false);
        return answer.Status == HttpStatusCode.OK && answer.Json is JsonArray items
            ? new(IssueWorkOutcome.Done, [.. items.Select(item => ParseIssue(item, null)).OfType<WorkIssue>()])
            : new(IssueWorkOutcome.Failed, null, answer.Problem ?? "GitHub answered no list.");
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<WorkIssue>> ReadAsync(int number, CancellationToken cancellationToken)
    {
        var answer = await SendAsync(HttpMethod.Get, FormattableString.Invariant($"{Root}/issues/{Positive(number)}"), null, cancellationToken).ConfigureAwait(false);
        if (answer.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            return new(IssueWorkOutcome.Gone, null, answer.Problem);
        if (answer.Status != HttpStatusCode.OK) return new(IssueWorkOutcome.Failed, null, answer.Problem);
        // A pull request shares the numbers of the issues, and is not work of an issue trigger. An issue that moved
        // is answered through a redirect, with the repository and number it has now.
        return ParseIssue(answer.Json, number) is { } issue ? new(IssueWorkOutcome.Done, issue) : new(IssueWorkOutcome.Gone, null, $"#{number} is not an issue of {Repository.FullName}.");
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> AddLabelsAsync(int number, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(labels);
        Positive(number);
        var names = labels.Select(LabelName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var name in names)
        {
            if (await EnsureLabelAsync(name, cancellationToken).ConfigureAwait(false) is { } failed) return failed;
        }

        return names.Length == 0 ? IssueWorkResult.Done : await WriteAsync(HttpMethod.Post, FormattableString.Invariant($"{Root}/issues/{number}/labels"),
            new JsonObject { ["labels"] = new JsonArray([.. names.Select(static name => JsonValue.Create(name))]) }, cancellationToken,
            answer => answer.Status == HttpStatusCode.OK && names.All(name => Names(answer.Json, "name").Contains(name, StringComparer.OrdinalIgnoreCase))).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<IssueWorkResult> RemoveLabelAsync(int number, string label, CancellationToken cancellationToken)
    {
        var name = LabelName(label);
        // Not found with this message: the issue does not carry the label. Any other not found is a problem.
        return new(WriteAsync(HttpMethod.Delete, FormattableString.Invariant($"{Root}/issues/{Positive(number)}/labels/") + Uri.EscapeDataString(name), null, cancellationToken,
            answer => answer.Status == HttpStatusCode.OK && answer.Json is JsonArray && !Names(answer.Json, "name").Contains(name, StringComparer.OrdinalIgnoreCase)
                || answer.Status == HttpStatusCode.NotFound && answer.Message == "Label does not exist"));
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<IssueClaim>> ClaimAsync(int number, string holder, string runId, CancellationToken cancellationToken)
    {
        Positive(number);
        ArgumentException.ThrowIfNullOrWhiteSpace(holder);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (holder.Any(char.IsControl) || runId.Any(char.IsControl)) throw new ArgumentException("The holder and the run are one line each.");
        // The blob of this attempt: no other attempt writes this content, so its SHA is this attempt's alone. One that
        // was not confirmed is not used: the ref would point at nothing.
        var content = FormattableString.Invariant($"codealta-claim\nholder: {holder}\nrun: {runId}\nissue: {number}\n");
        var blob = await SendAsync(HttpMethod.Post, $"{Root}/git/blobs", new JsonObject { ["content"] = content, ["encoding"] = "utf-8" }, cancellationToken).ConfigureAwait(false);
        if (blob.Status != HttpStatusCode.Created || Text(Get(blob.Json, "sha")) is not { } sha) return new(IssueWorkOutcome.Failed, null, blob.Problem ?? "GitHub answered a blob without its SHA.");

        var claim = new IssueClaim(number, holder, runId, sha);
        var created = await SendAsync(HttpMethod.Post, $"{Root}/git/refs", new JsonObject { ["ref"] = "refs/" + ClaimRef(number), ["sha"] = sha }, cancellationToken).ConfigureAwait(false);
        if (created.Status == HttpStatusCode.Created) return new(IssueWorkOutcome.Done, claim);
        // No answer: the ref may be there, and a reading would not tell whether it is still to come.
        if (created.Status == 0) return new(IssueWorkOutcome.Unclear, null, created.Problem);
        // Conflict or unprocessable can mean that the ref exists, or that the request was not valid; a server error may have created
        // it. Neither is a win nor a conflict before the ref is read.
        if (created.Status is not (HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity) && (int)created.Status < 500) return new(IssueWorkOutcome.Failed, null, created.Problem);
        // A ref of this blob is not a win: the same holder and run make the same blob, so an earlier attempt may have written it.
        var (now, problem) = await ReadClaimAsync(number, cancellationToken).ConfigureAwait(false);
        return now switch
        {
            null => new(IssueWorkOutcome.Unclear, null, problem),
            "" when created.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity => new(IssueWorkOutcome.Failed, null, created.Problem),
            "" => new(IssueWorkOutcome.Unclear, null, created.Problem),
            _ when now == sha => new(IssueWorkOutcome.Unclear, null, $"The claim of #{number} names this run, but GitHub did not confirm that this attempt made it."),
            _ => new(IssueWorkOutcome.Taken, null),
        };
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> CheckOwnerAsync(IssueClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var (now, problem) = await ReadClaimAsync(claim.Number, cancellationToken).ConfigureAwait(false);
        return now switch
        {
            null => new(IssueWorkOutcome.Failed, problem),
            "" => new(IssueWorkOutcome.Gone, $"The claim of #{claim.Number} is gone."),
            _ when now == claim.Token => IssueWorkResult.Done,
            _ => new(IssueWorkOutcome.Taken, $"Another claim holds #{claim.Number}."),
        };
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> ReleaseAsync(IssueClaim claim, CancellationToken cancellationToken)
    {
        var owner = await CheckOwnerAsync(claim, cancellationToken).ConfigureAwait(false);
        if (owner.Outcome != IssueWorkOutcome.Done) return owner;
        var deleted = await SendAsync(HttpMethod.Delete, $"{Root}/git/refs/{ClaimRef(claim.Number)}", null, cancellationToken).ConfigureAwait(false);
        if (deleted.Status == HttpStatusCode.NoContent) return IssueWorkResult.Done;
        if (deleted.Status == 0) return new(IssueWorkOutcome.Unclear, deleted.Problem);
        // Not confirmed: what the ref is now says what happened, and nothing is sent again.
        var after = await CheckOwnerAsync(claim, cancellationToken).ConfigureAwait(false);
        return after.Outcome switch
        {
            IssueWorkOutcome.Done => new(IssueWorkOutcome.Failed, deleted.Problem),
            IssueWorkOutcome.Failed => new(IssueWorkOutcome.Unclear, after.Problem),
            _ => after,
        };
    }

    private static Func<CancellationToken, ValueTask<AuthenticationHeaderValue?>> SignIn(GitRepositoryReference repository, AgentProcessEnvironment identity)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(identity);
        return async cancellationToken => (await GitIssueLookup.ResolveCredentialAsync(repository, identity, cancellationToken).ConfigureAwait(false))?.ToHeader();
    }

    // The claim ref of an issue without its refs/ start, as the ref endpoints name it.
    private static string ClaimRef(int number) => ClaimPath + number.ToString(CultureInfo.InvariantCulture);

    // The SHA the claim ref of an issue points at; empty when there is none; null, with why, when it cannot be read.
    private async Task<(string? Sha, string? Problem)> ReadClaimAsync(int number, CancellationToken cancellationToken)
    {
        // The singular ref endpoint matches the whole name only, never a longer ref that starts with it.
        var answer = await SendAsync(HttpMethod.Get, $"{Root}/git/ref/{ClaimRef(number)}", null, cancellationToken).ConfigureAwait(false);
        if (answer.Status == HttpStatusCode.NotFound) return (string.Empty, null);
        if (answer.Status != HttpStatusCode.OK) return (null, answer.Problem);
        return Text(Get(Get(answer.Json, "object"), "sha")) is { } sha ? (sha, null) : (null, "GitHub answered a ref without its target.");
    }

    // Null when the repository has the label now, else why not.
    private async Task<IssueWorkResult?> EnsureLabelAsync(string name, CancellationToken cancellationToken)
    {
        var url = $"{Root}/labels/{Uri.EscapeDataString(name)}";
        var found = await SendAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false);
        if (found.Status == HttpStatusCode.OK) return null;
        if (found.Status != HttpStatusCode.NotFound) return new(IssueWorkOutcome.Failed, found.Problem);
        var made = await WriteAsync(HttpMethod.Post, $"{Root}/labels", new JsonObject { ["name"] = name, ["color"] = "ededed" }, cancellationToken,
            static answer => answer.Status == HttpStatusCode.Created).ConfigureAwait(false);
        // Refused or not confirmed: another instance may have made it meanwhile, which a reading tells.
        return made.Outcome == IssueWorkOutcome.Done || (await SendAsync(HttpMethod.Get, url, null, cancellationToken).ConfigureAwait(false)).Status == HttpStatusCode.OK ? null : made;
    }

    private protected override bool IsLimited(HttpResponseMessage response)
        => response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.Forbidden
            && (response.Headers.RetryAfter is not null || response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0");

    // The issue of this repository; null for a pull request, an answer that is not one, or an issue of another
    // repository or number than asked (null for any number).
    private WorkIssue? ParseIssue(JsonNode? item, int? asked)
    {
        if (item is not JsonObject issue || issue.ContainsKey("pull_request") || issue["number"] is not JsonValue value || !value.TryGetValue<int>(out var number) || number <= 0
            || asked is not null && number != asked || Text(issue["title"]) is not { } title || Text(issue["html_url"]) is not { } page
            || !string.Equals(page, FormattableString.Invariant($"https://github.com/{Repository.Owner}/{Repository.Name}/issues/{number}"), StringComparison.OrdinalIgnoreCase)
            || !DateTimeOffset.TryParse(Text(issue["created_at"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var createdAt)) return null;
        return new WorkIssue(number, title, page, Text(Get(issue["user"], "login")), Text(issue["author_association"]) is "OWNER" or "MEMBER" or "COLLABORATOR",
            createdAt, Text(issue["state"]) == "open", Names(issue["labels"], "name"), Names(issue["assignees"], "login"));
    }

    // A label as GitHub names it in a path: "." and ".." would name the list of labels or the issue itself.
    private static string LabelName(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var name = label.Trim();
        return name is "." or ".." ? throw new ArgumentException($"'{name}' is not a label name.", nameof(label)) : name;
    }

}
