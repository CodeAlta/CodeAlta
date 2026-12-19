using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using CodeAlta.Agent;

namespace CodeAlta.Plugin.Git;

/// <summary>
/// The issues of a project on gitlab.com or a self-managed GitLab as shared work, over the REST API v4 of its host,
/// signed in with the account of a space. An issue is claimed through the project label <c>alta-claim-issue-&lt;iid&gt;</c>,
/// which no issue ever carries.
/// </summary>
/// <remarks>
/// GitLab makes a project label only where its project has none of that name: of two attempts at once one is answered
/// 201, the others 400, 409 or 500. The description of the label names the holder, the run and the issue, and the
/// label of a claim is known by its id, so a claim is removed by its id only after its owner checked it, and a group
/// label of the same name, which the project inherits, is never touched. Claims left by a crash are removed by hand
/// while no worker runs. The project is read once by its path, and every other request names it by its id.
/// </remarks>
internal sealed class GitLabIssueWork : IssueWorkHttp, IIssueWork
{
    private const string ClaimPrefix = "alta-claim-issue-";
    private const int DeveloperAccess = 30;

    private readonly ConcurrentDictionary<long, bool> _trust = new();
    private long? _projectId;

    /// <summary>Works on a project with the GitLab account of the space the caller names.</summary>
    /// <param name="client">The client of the requests (<see cref="GitIssueLookup.CreateHttpClient()"/>); the caller owns it.</param>
    /// <param name="repository">A project on gitlab.com or a self-managed GitLab.</param>
    /// <param name="identity">
    /// The variables of the space: its <c>GITLAB_TOKEN</c> for the host of its own <c>GITLAB_HOST</c> (else gitlab.com), else
    /// the token of the application for the host the application names, else the <c>glab</c> profile of the host of the
    /// project, signs the requests; a token is never sent to another host.
    /// </param>
    /// <param name="pacer">Keeps the requests back while the host asked to wait.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="repository"/> is not on GitLab.</exception>
    internal GitLabIssueWork(HttpClient client, GitRepositoryReference repository, AgentProcessEnvironment identity, IssueWorkPacer pacer)
        : this(client, repository, SignIn(repository, identity), pacer)
    {
    }

    internal GitLabIssueWork(HttpClient client, GitRepositoryReference repository, Func<CancellationToken, ValueTask<AuthenticationHeaderValue?>> authorization, IssueWorkPacer? pacer)
        : base(client, repository, authorization, pacer)
    {
        if (repository.Provider != GitRemoteProvider.GitLab) throw new ArgumentException($"{repository.FullName} is not a project of GitLab.", nameof(repository));
    }

    private protected override string Accept => "application/json";

    private string Api => $"https://{Repository.Host}/api/v4/projects/";

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<IReadOnlyList<WorkIssue>>> ListAsync(string label, int maximum, CancellationToken cancellationToken)
    {
        var name = LabelName(label);
        // GitLab reads labels=Any and labels=None, whatever their case, as any label and no label: never as the label of that name.
        if (name.Equals("Any", StringComparison.OrdinalIgnoreCase) || name.Equals("None", StringComparison.OrdinalIgnoreCase))
            return new(IssueWorkOutcome.Failed, null, $"GitLab reads the label '{name}' as {(name.Equals("Any", StringComparison.OrdinalIgnoreCase) ? "any label" : "no label")}: the ready label of a GitLab project has another name.");
        var (root, problem) = await ProjectAsync(cancellationToken).ConfigureAwait(false);
        if (root is null) return new(IssueWorkOutcome.Failed, null, problem);
        var answer = await SendAsync(HttpMethod.Get, FormattableString.Invariant(
            $"{root}/issues?state=opened&issue_type=issue&labels={Uri.EscapeDataString(name)}&order_by=created_at&sort=asc&per_page={Math.Clamp(maximum, 1, 100)}"), null, cancellationToken).ConfigureAwait(false);
        if (answer.Status != HttpStatusCode.OK || answer.Json is not JsonArray items) return new(IssueWorkOutcome.Failed, null, answer.Problem ?? "GitLab answered no list.");
        var issues = new List<WorkIssue>();
        foreach (var item in items)
        {
            if (await IssueAsync(item, null, cancellationToken).ConfigureAwait(false) is { } issue) issues.Add(issue);
        }

        return new(IssueWorkOutcome.Done, issues);
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<WorkIssue>> ReadAsync(int number, CancellationToken cancellationToken)
    {
        Positive(number);
        var (root, problem) = await ProjectAsync(cancellationToken).ConfigureAwait(false);
        if (root is null) return new(IssueWorkOutcome.Failed, null, problem);
        var answer = await SendAsync(HttpMethod.Get, FormattableString.Invariant($"{root}/issues/{number}"), null, cancellationToken).ConfigureAwait(false);
        if (answer.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone) return new(IssueWorkOutcome.Gone, null, answer.Problem);
        if (answer.Status != HttpStatusCode.OK) return new(IssueWorkOutcome.Failed, null, answer.Problem);
        return await IssueAsync(answer.Json, number, cancellationToken).ConfigureAwait(false) is { } issue
            ? new(IssueWorkOutcome.Done, issue)
            : new(IssueWorkOutcome.Gone, null, $"#{number} is not an issue of {Repository.FullName}.");
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> AddLabelsAsync(int number, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(labels);
        Positive(number);
        var names = labels.Select(LabelName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return IssueWorkResult.Done;
        // GitLab makes the project labels the project lacks, and keeps every other label of the issue.
        return await ChangeLabelsAsync(number, "add_labels", names, carried => names.All(name => carried.Contains(name, StringComparer.OrdinalIgnoreCase)), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> RemoveLabelAsync(int number, string label, CancellationToken cancellationToken)
    {
        var name = LabelName(label);
        Positive(number);
        return await ChangeLabelsAsync(number, "remove_labels", [name], carried => !carried.Contains(name, StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<IssueClaim>> ClaimAsync(int number, string holder, string runId, CancellationToken cancellationToken)
    {
        Positive(number);
        ArgumentException.ThrowIfNullOrWhiteSpace(holder);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (holder.Any(char.IsControl) || runId.Any(char.IsControl)) throw new ArgumentException("The holder and the run are one line each.");
        var holderLabel = "alta-" + holder;
        if (holderLabel.StartsWith(ClaimPrefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(holderLabel.AsSpan(ClaimPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return new(IssueWorkOutcome.Failed, null, "Choose another instance ID: its GitLab label is reserved for issue claims.");
        var (root, problem) = await ProjectAsync(cancellationToken).ConfigureAwait(false);
        if (root is null) return new(IssueWorkOutcome.Failed, null, problem);

        var description = Description(number, holder, runId);
        var created = await SendAsync(HttpMethod.Post, $"{root}/labels",
            new JsonObject { ["name"] = ClaimLabel(number), ["color"] = "#ededed", ["description"] = description }, cancellationToken).ConfigureAwait(false);
        if (created.Status == HttpStatusCode.Created)
        {
            // Only the label this request made wins: its name, its description and a project label with an id.
            return Claim(created.Json, number) is { } made && made.Description == description
                ? new(IssueWorkOutcome.Done, new IssueClaim(number, holder, runId, made.Id))
                : new(IssueWorkOutcome.Unclear, null, $"GitLab answered 201 for the claim of #{number} without the label of this run.");
        }

        // No answer: the label may be there, and a reading would not tell whether it is still to come.
        if (created.Status == 0) return new(IssueWorkOutcome.Unclear, null, created.Problem);
        // 400 and 409 say that the label exists, or that the request was not valid; a server error may have made it.
        // Neither is a win nor a conflict before the labels are read. Any other refusal, 429 included, or a request
        // held back, made nothing, and the pacer keeps the next request back as long as GitLab asked.
        var server = (int)created.Status >= 500;
        if (!server && created.Status is not (HttpStatusCode.BadRequest or HttpStatusCode.Conflict)) return new(IssueWorkOutcome.Failed, null, created.Problem);
        var (claims, unread) = await ReadClaimsAsync(root, number, cancellationToken).ConfigureAwait(false);
        return claims switch
        {
            null => new(IssueWorkOutcome.Unclear, null, unread),
            [] when !server => new(IssueWorkOutcome.Failed, null, created.Problem),
            [] => new(IssueWorkOutcome.Unclear, null, created.Problem),
            _ when claims.Any(claim => claim.Description == description)
                => new(IssueWorkOutcome.Unclear, null, $"The claim of #{number} names this run, but GitLab did not confirm that this attempt made it."),
            [_] => new(IssueWorkOutcome.Taken, null),
            _ => new(IssueWorkOutcome.Unclear, null, $"GitLab has several labels {ClaimLabel(number)}."),
        };
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> CheckOwnerAsync(IssueClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var (root, problem) = await ProjectAsync(cancellationToken).ConfigureAwait(false);
        if (root is null) return new(IssueWorkOutcome.Failed, problem);
        var (claims, unread) = await ReadClaimsAsync(root, claim.Number, cancellationToken).ConfigureAwait(false);
        var description = Description(claim.Number, claim.Holder, claim.RunId);
        return claims switch
        {
            null => new(IssueWorkOutcome.Failed, unread),
            [] => new(IssueWorkOutcome.Gone, $"The claim of #{claim.Number} is gone."),
            _ when claims.All(other => other.Id != claim.Token) => new(IssueWorkOutcome.Taken, $"Another claim holds #{claim.Number}."),
            [var only] when only.Description == description => IssueWorkResult.Done,
            [_] => new(IssueWorkOutcome.Failed, $"The label {ClaimLabel(claim.Number)} of this run was changed: it no longer names this run."),
            _ => new(IssueWorkOutcome.Failed, $"GitLab has several labels {ClaimLabel(claim.Number)}."),
        };
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> ReleaseAsync(IssueClaim claim, CancellationToken cancellationToken)
    {
        var owner = await CheckOwnerAsync(claim, cancellationToken).ConfigureAwait(false);
        if (owner.Outcome != IssueWorkOutcome.Done) return owner;
        var (root, _) = await ProjectAsync(cancellationToken).ConfigureAwait(false);
        // By its id: the label this run made, never one of the same name that another made since or a group gives.
        var deleted = await SendAsync(HttpMethod.Delete, $"{root}/labels/{Uri.EscapeDataString(claim.Token)}", null, cancellationToken).ConfigureAwait(false);
        if (deleted.Status is HttpStatusCode.NoContent or HttpStatusCode.OK) return IssueWorkResult.Done;
        if (deleted.Status == 0) return new(IssueWorkOutcome.Unclear, deleted.Problem);
        // Not confirmed: what the label is now says what happened, and nothing is sent again.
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

    private static string ClaimLabel(int number) => ClaimPrefix + number.ToString(CultureInfo.InvariantCulture);

    private static string Description(int number, string holder, string runId)
        => FormattableString.Invariant($"codealta-claim holder: {holder} run: {runId} issue: {number}");

    // The root of the project by its id, read once: the project its path names now, and only when GitLab answers that path
    // at the root of https://<host>/, where the token of the host goes and the pages of its issues are.
    private async Task<(string? Root, string? Problem)> ProjectAsync(CancellationToken cancellationToken)
    {
        if (_projectId is { } known) return (Api + known.ToString(CultureInfo.InvariantCulture), null);
        // The API is asked on https://<host>/ only, and a token is bound to the host, not to a port: a remote on another
        // port is not sent a token of port 443, nor port 443 a request meant for another port. Nothing is signed or sent.
        if (Repository.WebOrigin is { } origin)
            return (null, $"The remote of {Repository.FullName} is on {origin}: the GitLab worker works only with https://{Repository.Host}/ on the default port 443.");
        var answer = await SendAsync(HttpMethod.Get, Api + Uri.EscapeDataString(Repository.FullName), null, cancellationToken).ConfigureAwait(false);
        if (answer.Status != HttpStatusCode.OK) return (null, answer.Problem ?? "GitLab answered no project.");
        // A project that moved or was renamed is answered at its old path: it is not the one of the remote.
        if (Number(Get(answer.Json, "id")) is not { } id || id <= 0 || !string.Equals(Text(Get(answer.Json, "path_with_namespace")), Repository.FullName, StringComparison.OrdinalIgnoreCase))
            return (null, $"GitLab answers another project for {Repository.FullName}: it moved or was renamed.");
        // GitLab served over http, on another port or under a path names its pages elsewhere: none of its issues would be taken.
        var page = $"https://{Repository.Host}/{Repository.FullName}";
        if (!string.Equals(Text(Get(answer.Json, "web_url")), page, StringComparison.OrdinalIgnoreCase))
            return (null, $"GitLab did not confirm the project page {page}: the worker requires GitLab at the root of https://{Repository.Host}/.");
        _projectId = id;
        return (Api + id.ToString(CultureInfo.InvariantCulture), null);
    }

    // The project labels named as the claim of an issue, without the labels of its groups; null, with why, when they cannot be read.
    private async Task<(IReadOnlyList<ClaimLabelInfo>? Claims, string? Problem)> ReadClaimsAsync(string root, int number, CancellationToken cancellationToken)
    {
        var name = ClaimLabel(number);
        var answer = await SendAsync(HttpMethod.Get, $"{root}/labels?search={Uri.EscapeDataString(name)}&include_ancestor_groups=false&per_page=100", null, cancellationToken).ConfigureAwait(false);
        if (answer.Status != HttpStatusCode.OK || answer.Json is not JsonArray items) return (null, answer.Problem ?? "GitLab answered no labels.");
        // The search finds alta-claim-issue-10 for 1 too: only the whole name counts.
        return ([.. items.Select(item => Claim(item, number)).OfType<ClaimLabelInfo>()], null);
    }

    // A project label of the claim of an issue: its id and description; null for anything else.
    private static ClaimLabelInfo? Claim(JsonNode? label, int number)
    {
        if (Number(Get(label, "id")) is not { } id || id <= 0 || !string.Equals(Text(Get(label, "name")), ClaimLabel(number), StringComparison.OrdinalIgnoreCase)) return null;
        // Only a label GitLab names a project label is a claim: one of a group, or one that does not say, never is.
        if (Get(label, "is_project_label") is not JsonValue projectLabel || !projectLabel.TryGetValue<bool>(out var isProject) || !isProject) return null;
        return new(id.ToString(CultureInfo.InvariantCulture), Text(Get(label, "description")));
    }

    // Sends one change of the labels of an issue; done when the issue GitLab answers is the one asked and shows the change.
    private async Task<IssueWorkResult> ChangeLabelsAsync(int number, string change, string[] names, Func<string[], bool> shows, CancellationToken cancellationToken)
    {
        var (root, problem) = await ProjectAsync(cancellationToken).ConfigureAwait(false);
        if (root is null) return new(IssueWorkOutcome.Failed, problem);
        return await WriteAsync(HttpMethod.Put, FormattableString.Invariant($"{root}/issues/{number}"), new JsonObject { [change] = string.Join(',', names) }, cancellationToken,
            answer => answer.Status == HttpStatusCode.OK && Number(Get(answer.Json, "iid")) == number && Number(Get(answer.Json, "project_id")) == _projectId
                && Get(answer.Json, "labels") is JsonArray && shows(Labels(answer.Json))).ConfigureAwait(false);
    }

    // The issue of this project with this iid (any iid when null); null for another project, number or kind, or an
    // answer that is not one. GitLab names an issue at /-/issues/ or, as a work item, at /-/work_items/.
    private async Task<WorkIssue?> IssueAsync(JsonNode? item, int? asked, CancellationToken cancellationToken)
    {
        if (item is not JsonObject issue || Number(issue["iid"]) is not { } iid || iid is <= 0 or > int.MaxValue || asked is not null && iid != asked
            || Number(issue["project_id"]) != _projectId || Text(issue["issue_type"]) is { } type && type != "issue"
            || Text(issue["title"]) is not { } title || Text(issue["web_url"]) is not { } page
            || !DateTimeOffset.TryParse(Text(issue["created_at"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var createdAt))
            return null;
        var project = $"https://{Repository.Host}/{Repository.FullName}/-/";
        if (!string.Equals(page, FormattableString.Invariant($"{project}issues/{iid}"), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(page, FormattableString.Invariant($"{project}work_items/{iid}"), StringComparison.OrdinalIgnoreCase))
            return null;
        var author = issue["author"];
        var trusted = Number(Get(author, "id")) is { } authorId && await IsDeveloperAsync(authorId, asked is not null, cancellationToken).ConfigureAwait(false);
        return new WorkIssue((int)iid, title, page, Text(Get(author, "username")), trusted, createdAt, Text(issue["state"]) == "opened", Labels(issue), Names(issue["assignees"], "username"));
    }

    // Whether a person is a developer or more of the project, also through its groups; false when GitLab does not say so.
    private async Task<bool> IsDeveloperAsync(long user, bool refresh, CancellationToken cancellationToken)
    {
        // Deduplicate authors while listing, but recheck their access after the claim.
        if (!refresh && _trust.TryGetValue(user, out var known)) return known;
        var answer = await SendAsync(HttpMethod.Get, FormattableString.Invariant($"{Api}{_projectId}/members/all/{user}"), null, cancellationToken).ConfigureAwait(false);
        var trusted = answer.Status == HttpStatusCode.OK && Number(Get(answer.Json, "id")) == user && Number(Get(answer.Json, "access_level")) >= DeveloperAccess;
        // Only an answer about this person is kept: a refusal is asked again at the next reading.
        if (answer.Status is HttpStatusCode.OK or HttpStatusCode.NotFound) _trust[user] = trusted;
        return trusted;
    }

    // The labels of an issue: names, or objects with a name when GitLab gives their details.
    private static string[] Labels(JsonNode? issue)
        => Get(issue, "labels") is JsonArray items ? [.. items.Select(static item => Text(item) ?? Text(Get(item, "name"))).OfType<string>()] : [];

    private static long? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    // A label as GitLab takes it in a list: a comma would split it.
    private static string LabelName(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var name = label.Trim();
        return name.Contains(',') ? throw new ArgumentException($"'{name}' is not a label name.", nameof(label)) : name;
    }

    private sealed record ClaimLabelInfo(string Id, string? Description);
}
