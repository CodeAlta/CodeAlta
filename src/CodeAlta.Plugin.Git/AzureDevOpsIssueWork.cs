using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using CodeAlta.Agent;

namespace CodeAlta.Plugin.Git;

/// <summary>
/// The work items of a project of Azure DevOps Services (dev.azure.com) as shared work, over its REST API, signed in with
/// the personal access token <c>AZURE_DEVOPS_EXT_PAT</c> of the space of an automation. A work item is claimed through
/// the tag <c>alta-claim &lt;holder&gt; &lt;run&gt;</c>.
/// </summary>
/// <remarks>
/// Each change of the tags is one JSON Patch that tests the revision the work item was read at and replaces its whole tag
/// list, or adds it when the work item has none: Azure DevOps answers 412 when another change came between, and may answer
/// 200 without a change to an <c>add</c> of tags that exist. Only an answer that shows the change confirms it. The tags are
/// changed only while the work item carries no claim, or the claim this object made alone; its state and assignee never
/// are. The work items are those of the project of the repository, so the repositories of one project share them.
/// </remarks>
internal sealed class AzureDevOpsIssueWork : IssueWorkHttp, IIssueWork
{
    /// <summary>The variable of the space whose personal access token signs the requests.</summary>
    internal const string TokenVariable = "AZURE_DEVOPS_EXT_PAT";

    private const string ClaimPrefix = "alta-claim ";
    private const string ApiVersion = "7.1";
    private const string Fields = "System.Id,System.Title,System.State,System.AssignedTo,System.CreatedBy,System.CreatedDate,System.Tags,System.TeamProject";

    private readonly bool _signed;
    // The claim this object made of each work item, until it released it.
    private readonly ConcurrentDictionary<int, string> _held = new();

    /// <summary>Works on the project of a repository with the personal access token of the space the caller names.</summary>
    /// <param name="client">The client of the requests (<see cref="GitIssueLookup.CreateHttpClient()"/>); the caller owns it.</param>
    /// <param name="repository">A repository of Azure DevOps Services.</param>
    /// <param name="identity">
    /// The variables of the space: only its <c>AZURE_DEVOPS_EXT_PAT</c> signs the requests, never a variable of the
    /// application or the Azure CLI. Without it nothing is sent.
    /// </param>
    /// <param name="pacer">Keeps the requests back while the host asked to wait.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="repository"/> is not on Azure DevOps Services.</exception>
    internal AzureDevOpsIssueWork(HttpClient client, GitRepositoryReference repository, AgentProcessEnvironment identity, IssueWorkPacer pacer)
        : this(client, repository, Header(identity), pacer)
    {
    }

    internal AzureDevOpsIssueWork(HttpClient client, GitRepositoryReference repository, AuthenticationHeaderValue? authorization, IssueWorkPacer? pacer)
        : base(client, repository, _ => ValueTask.FromResult<AuthenticationHeaderValue?>(authorization), pacer)
    {
        if (repository.Provider != GitRemoteProvider.AzureDevOps || repository.Project is null || !string.Equals(repository.Host, GitRemoteUrl.AzureDevOpsHost, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"{repository.FullName} is not a repository of Azure DevOps Services.", nameof(repository));
        _signed = authorization is not null;
    }

    private protected override string Accept => "application/json";

    private string Root => $"https://{Repository.Host}/{Uri.EscapeDataString(Repository.Owner)}/{Uri.EscapeDataString(Repository.Project!)}";

    private string Api => Root + "/_apis/wit/";

    // Nothing is sent without the token of the space.
    private string? Unsigned => _signed ? null
        : $"The space of the automation sets no usable {TokenVariable}: the Azure DevOps worker signs in with the personal access token of that variable only, and sent nothing.";

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<IReadOnlyList<WorkIssue>>> ListAsync(string label, int maximum, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var name = label.Trim();
        if (TagProblem(name) is { } problem) return new(IssueWorkOutcome.Failed, null, problem);
        if (Unsigned is { } unsigned) return new(IssueWorkOutcome.Failed, null, unsigned);
        var top = Math.Clamp(maximum, 1, 100);
        // The open work items of the project of the repository that nobody is assigned, oldest first. CONTAINS matches
        // whole tags; the tag is checked again on each work item.
        var wiql = "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = @project AND [System.State] NOT IN (" + AzureDevOpsApi.Closed + ")"
            + " AND [System.AssignedTo] = '' AND [System.Tags] CONTAINS '" + name.Replace("'", "''", StringComparison.Ordinal) + "'"
            + " ORDER BY [System.CreatedDate] ASC, [System.Id] ASC";
        var found = await SendAsync(HttpMethod.Post, FormattableString.Invariant($"{Api}wiql?$top={top}&api-version={ApiVersion}"), new JsonObject { ["query"] = wiql }, cancellationToken).ConfigureAwait(false);
        if (found.Status != HttpStatusCode.OK || Get(found.Json, "workItems") is not JsonArray references) return new(IssueWorkOutcome.Failed, null, found.Problem ?? "Azure DevOps answered no list.");
        int[] ids = [.. references.Select(static item => Number(Get(item, "id"))).OfType<long>().Where(static id => id is > 0 and <= int.MaxValue).Select(static id => (int)id).Distinct().Take(top)];
        if (ids.Length == 0) return new(IssueWorkOutcome.Done, []);

        var read = await SendAsync(HttpMethod.Get, FormattableString.Invariant(
            $"{Api}workitems?ids={string.Join(',', ids)}&fields={Fields}&errorPolicy=omit&api-version={ApiVersion}"), null, cancellationToken).ConfigureAwait(false);
        if (read.Status != HttpStatusCode.OK || Get(read.Json, "value") is not JsonArray items) return new(IssueWorkOutcome.Failed, null, read.Problem ?? "Azure DevOps answered no work items.");
        var byId = new Dictionary<int, WorkIssue>();
        foreach (var item in items.Select(item => Parse(item, null)).OfType<WorkItem>())
        {
            if (item.Issue.Open && item.Issue.Labels.Contains(name, StringComparer.OrdinalIgnoreCase)) byId.TryAdd(item.Issue.Number, item.Issue);
        }

        // In the order of the query: the fields come in the order of the service.
        return new(IssueWorkOutcome.Done, [.. ids.Select(id => byId.GetValueOrDefault(id)).OfType<WorkIssue>()]);
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<WorkIssue>> ReadAsync(int number, CancellationToken cancellationToken)
    {
        Positive(number);
        if (Unsigned is { } unsigned) return new(IssueWorkOutcome.Failed, null, unsigned);
        var (item, answer) = await ReadItemAsync(number, cancellationToken).ConfigureAwait(false);
        if (item is not null) return new(IssueWorkOutcome.Done, item.Issue);
        return answer.Status is HttpStatusCode.OK or HttpStatusCode.NotFound or HttpStatusCode.Gone
            ? new(IssueWorkOutcome.Gone, null, answer.Problem ?? $"#{number} is not a work item of {Repository.FullName}.")
            : new(IssueWorkOutcome.Failed, null, answer.Problem);
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> AddLabelsAsync(int number, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(labels);
        Positive(number);
        var names = labels.Select(TagName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return IssueWorkResult.Done;
        return await ChangeTagsAsync(number, tags => [.. tags, .. names.Where(name => !tags.Contains(name, StringComparer.OrdinalIgnoreCase))],
            now => names.All(name => now.Issue.Labels.Contains(name, StringComparer.OrdinalIgnoreCase)), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> RemoveLabelAsync(int number, string label, CancellationToken cancellationToken)
    {
        var name = TagName(label);
        Positive(number);
        return await ChangeTagsAsync(number, tags => [.. tags.Where(tag => !tag.Equals(name, StringComparison.OrdinalIgnoreCase))],
            now => !now.Issue.Labels.Contains(name, StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult<IssueClaim>> ClaimAsync(int number, string holder, string runId, CancellationToken cancellationToken)
    {
        Positive(number);
        ArgumentException.ThrowIfNullOrWhiteSpace(holder);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (holder.Concat(runId).Any(static character => char.IsWhiteSpace(character) || char.IsControl(character) || character is ';' or ','))
            throw new ArgumentException("The holder and the run are one word each, without ; or ,.");
        if (Unsigned is { } unsigned) return new(IssueWorkOutcome.Failed, null, unsigned);
        var (item, answer) = await ReadItemAsync(number, cancellationToken).ConfigureAwait(false);
        if (item is null) return new(IssueWorkOutcome.Failed, null, answer.Problem ?? $"#{number} is not a work item of {Repository.FullName}.");
        var tag = ClaimTag(holder, runId);
        // Claimed already: nothing is written.
        if (Claims(item).Length > 0) return new(IssueWorkOutcome.Taken, null);

        var patched = await PatchAsync(item, [.. item.Issue.Labels, tag], cancellationToken).ConfigureAwait(false);
        if (Confirmed(patched, item, now => Claims(now) is [var only] && only.Equals(tag, StringComparison.OrdinalIgnoreCase)))
        {
            _held[number] = tag;
            return new(IssueWorkOutcome.Done, new IssueClaim(number, holder, runId, tag));
        }

        // No answer: the tag may be there, and a reading would not tell whether it is still to come.
        if (patched.Status == 0) return new(IssueWorkOutcome.Unclear, null, patched.Problem);
        // 412 says that the work item changed since it was read, and nothing was written; a server error may have written
        // it. Neither is a win nor a conflict before the work item is read again. Any other refusal, 429 and the sign-in
        // page included, or a request held back, wrote nothing.
        var server = (int)patched.Status >= 500;
        if (!server && patched.Status != HttpStatusCode.PreconditionFailed)
            return new((int)patched.Status is >= 400 and < 500 ? IssueWorkOutcome.Failed : IssueWorkOutcome.Unclear, null,
                patched.Problem ?? string.Create(CultureInfo.InvariantCulture, $"Azure DevOps answered {(int)patched.Status} for the claim of #{number} without the tag of this run."));
        var (now, unread) = await ReadItemAsync(number, cancellationToken).ConfigureAwait(false);
        return now is null ? new(IssueWorkOutcome.Unclear, null, unread.Problem ?? $"#{number} could not be read again.") : Claims(now) switch
        {
            [] when !server => new(IssueWorkOutcome.Failed, null, $"#{number} changed while it was claimed: nothing was written."),
            [] => new(IssueWorkOutcome.Unclear, null, patched.Problem),
            var claims when claims.Contains(tag, StringComparer.OrdinalIgnoreCase)
                => new(IssueWorkOutcome.Unclear, null, $"The claim of #{number} names this run, but Azure DevOps did not confirm that this attempt made it."),
            [_] => new(IssueWorkOutcome.Taken, null),
            _ => new(IssueWorkOutcome.Unclear, null, $"#{number} carries several claims."),
        };
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> CheckOwnerAsync(IssueClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (Unsigned is { } unsigned) return new(IssueWorkOutcome.Failed, unsigned);
        var (item, answer) = await ReadItemAsync(claim.Number, cancellationToken).ConfigureAwait(false);
        return Owner(item, answer, claim);
    }

    /// <inheritdoc />
    public async ValueTask<IssueWorkResult> ReleaseAsync(IssueClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (Unsigned is { } unsigned) return new(IssueWorkOutcome.Failed, unsigned);
        var (item, answer) = await ReadItemAsync(claim.Number, cancellationToken).ConfigureAwait(false);
        var owner = Owner(item, answer, claim);
        if (owner.Outcome != IssueWorkOutcome.Done || item is null) return owner;
        // In the revision that showed the claim of this run alone: a change since, of anyone, makes it 412.
        var patched = await PatchAsync(item, [.. item.Issue.Labels.Where(tag => !tag.Equals(claim.Token, StringComparison.OrdinalIgnoreCase))], cancellationToken).ConfigureAwait(false);
        if (Confirmed(patched, item, now => Claims(now).Length == 0))
        {
            _held.TryRemove(claim.Number, out _);
            return IssueWorkResult.Done;
        }

        if (patched.Status == 0) return new(IssueWorkOutcome.Unclear, patched.Problem);
        // Not confirmed: what the work item is now says what happened, and nothing is sent again.
        var after = await CheckOwnerAsync(claim, cancellationToken).ConfigureAwait(false);
        return after.Outcome switch
        {
            IssueWorkOutcome.Done => new(IssueWorkOutcome.Failed, patched.Problem ?? $"Azure DevOps did not remove the claim of #{claim.Number}."),
            IssueWorkOutcome.Failed => new(IssueWorkOutcome.Unclear, after.Problem),
            _ => after,
        };
    }

    private protected override string ContentType(HttpMethod method) => method == HttpMethod.Patch ? "application/json-patch+json" : "application/json";

    // Azure DevOps does not answer 401 to a request it wants signed in: it answers 203 with its sign-in page, or redirects
    // to that page. Only a JSON body is an answer of the API.
    private protected override bool IsAnswer(HttpResponseMessage response)
        => response.StatusCode != HttpStatusCode.NonAuthoritativeInformation
            && string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);

    private static AuthenticationHeaderValue? Header(AgentProcessEnvironment identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        // The variable of the space only: not the one of the application, and never the Azure CLI.
        return identity.Get(TokenVariable) is { } token && !string.IsNullOrWhiteSpace(token) ? GitRemoteCredential.Basic(string.Empty, token).ToHeader() : null;
    }

    private static string ClaimTag(string holder, string runId) => ClaimPrefix + holder + " " + runId;

    private static string[] Claims(WorkItem item) => [.. item.Issue.Labels.Where(static tag => tag.StartsWith(ClaimPrefix, StringComparison.OrdinalIgnoreCase))];

    // Why a name cannot be a tag the worker sets or looks for; null when it can.
    private static string? TagProblem(string name)
        => name.Contains(';') || name.Contains(',') ? $"'{name}' is not the name of one tag: Azure DevOps tags hold no ; or ,."
            : name.StartsWith(ClaimPrefix, StringComparison.OrdinalIgnoreCase) ? $"'{name}' is the tag of a claim." : null;

    private static string TagName(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var name = label.Trim();
        return TagProblem(name) is { } problem ? throw new ArgumentException(problem, nameof(label)) : name;
    }

    // What the claim of a run is in a work item as it was read.
    private IssueWorkResult Owner(WorkItem? item, Answer answer, IssueClaim claim)
    {
        if (item is null)
            return answer.Status is HttpStatusCode.OK or HttpStatusCode.NotFound or HttpStatusCode.Gone
                ? new(IssueWorkOutcome.Gone, $"#{claim.Number} is no longer a work item of {Repository.FullName}.")
                : new(IssueWorkOutcome.Failed, answer.Problem);
        return Claims(item) switch
        {
            [] => new(IssueWorkOutcome.Gone, $"The claim of #{claim.Number} is gone."),
            var claims when !claims.Contains(claim.Token, StringComparer.OrdinalIgnoreCase) => new(IssueWorkOutcome.Taken, $"Another claim holds #{claim.Number}."),
            [_] => IssueWorkResult.Done,
            _ => new(IssueWorkOutcome.Failed, $"#{claim.Number} carries several claims."),
        };
    }

    // Changes the tags of a work item as it is now, under the claim this object holds of it, or under none when it holds
    // none and the work item carries none.
    private async Task<IssueWorkResult> ChangeTagsAsync(int number, Func<string[], string[]> change, Func<WorkItem, bool> shows, CancellationToken cancellationToken)
    {
        if (Unsigned is { } unsigned) return new(IssueWorkOutcome.Failed, unsigned);
        var (item, answer) = await ReadItemAsync(number, cancellationToken).ConfigureAwait(false);
        if (item is null) return new(IssueWorkOutcome.Failed, answer.Problem ?? $"#{number} is not a work item of {Repository.FullName}.");
        var held = _held.GetValueOrDefault(number);
        var claims = Claims(item);
        if (claims.Length > 0 ? held is null || claims is not [var only] || !only.Equals(held, StringComparison.OrdinalIgnoreCase) : held is not null)
            return new(IssueWorkOutcome.Failed, $"The claim of #{number} is no longer the one of this run: its tags were left as they are.");
        var tags = change([.. item.Issue.Labels]);
        if (shows(item with { Issue = item.Issue with { Labels = tags } }) && tags.Length == item.Issue.Labels.Count) return IssueWorkResult.Done;
        // Sent once: refused, 412 included, nothing was written; otherwise what was written is not known.
        var patched = await PatchAsync(item, tags, cancellationToken).ConfigureAwait(false);
        if (Confirmed(patched, item, now => shows(now) && Claims(now).SequenceEqual(claims, StringComparer.OrdinalIgnoreCase))) return IssueWorkResult.Done;
        return new((int)patched.Status is >= 400 and < 500 ? IssueWorkOutcome.Failed : IssueWorkOutcome.Unclear, patched.Status == HttpStatusCode.PreconditionFailed
            ? $"#{number} changed while its tags were changed: nothing was written."
            : patched.Problem ?? string.Create(CultureInfo.InvariantCulture, $"Azure DevOps answered {(int)patched.Status} without the tags that were asked."));
    }

    // Sends the tags of a work item in the revision it was read at: replaced when it has tags, else added.
    private Task<Answer> PatchAsync(WorkItem item, IEnumerable<string> tags, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Patch, ItemUrl(item.Issue.Number), new JsonArray(
            new JsonObject { ["op"] = "test", ["path"] = "/rev", ["value"] = item.Revision },
            new JsonObject { ["op"] = item.HasTags ? "replace" : "add", ["path"] = "/fields/System.Tags", ["value"] = string.Join("; ", tags) }), cancellationToken);

    // Whether the answer to a patch is the work item in a later revision, as asked.
    private bool Confirmed(Answer answer, WorkItem before, Func<WorkItem, bool> shows)
        => answer.Status == HttpStatusCode.OK && Parse(answer.Json, before.Issue.Number) is { } now && now.Revision > before.Revision && shows(now);

    private string ItemUrl(int number) => FormattableString.Invariant($"{Api}workitems/{number}?api-version={ApiVersion}");

    private async Task<(WorkItem? Item, Answer Answer)> ReadItemAsync(int number, CancellationToken cancellationToken)
    {
        var answer = await SendAsync(HttpMethod.Get, FormattableString.Invariant($"{Api}workitems/{number}?fields={Fields}&api-version={ApiVersion}"), null, cancellationToken).ConfigureAwait(false);
        return (answer.Status == HttpStatusCode.OK ? Parse(answer.Json, number) : null, answer);
    }

    // A work item of the project of the repository in its organization, with this id (any id when null); null for another
    // project, organization or id, or an answer that is not one. Work item ids are unique in an organization: one read
    // through the project can belong to another.
    private WorkItem? Parse(JsonNode? node, int? asked)
    {
        if (node is not JsonObject item || Number(item["id"]) is not { } id || id is <= 0 or > int.MaxValue || asked is not null && id != asked
            || Number(item["rev"]) is not { } revision || item["fields"] is not JsonObject fields
            || !string.Equals(Text(fields["System.TeamProject"]), Repository.Project, StringComparison.OrdinalIgnoreCase)
            || Text(item["url"]) is not { } url || !url.StartsWith($"https://{Repository.Host}/{Repository.Owner}/", StringComparison.OrdinalIgnoreCase)
            || Text(fields["System.Title"]) is not { } title
            || !DateTimeOffset.TryParse(Text(fields["System.CreatedDate"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var createdAt))
            return null;
        var state = Text(fields["System.State"]);
        var open = state is not null && !AzureDevOpsApi.Closed.Contains("'" + state + "'", StringComparison.OrdinalIgnoreCase);
        // Someone is assigned when the field is there, even without a name the worker reads.
        var assignee = fields["System.AssignedTo"] is { } assigned ? Person(assigned) ?? "?" : null;
        string[] tags = [.. (Text(fields["System.Tags"]) ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
        // Anyone who could create a work item in the project is one of its people, as for the feeds of Azure DevOps.
        return new(new WorkIssue((int)id, title, FormattableString.Invariant($"{Root}/_workitems/edit/{id}"), Person(fields["System.CreatedBy"]), true, createdAt, open, tags,
            assignee is null ? Array.Empty<string>() : [assignee]), revision, fields["System.Tags"] is not null);
    }

    private static string? Person(JsonNode? identity) => Text(identity) ?? Text(Get(identity, "uniqueName")) ?? Text(Get(identity, "displayName"));

    private static long? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    // A work item as it was read: its revision, and whether it has the field of the tags.
    private sealed record WorkItem(WorkIssue Issue, long Revision, bool HasTags);
}
