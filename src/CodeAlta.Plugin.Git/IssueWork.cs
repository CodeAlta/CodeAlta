using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Plugin.Git;

/// <summary>What a request of <see cref="IIssueWork"/> gave.</summary>
internal enum IssueWorkOutcome
{
    /// <summary>The provider answered and confirmed what was asked.</summary>
    Done,
    /// <summary>The claim of another attempt holds the issue.</summary>
    Taken,
    /// <summary>There is nothing: no claim of the issue, or no such issue.</summary>
    Gone,
    /// <summary>Nothing was written; the problem says why.</summary>
    Failed,
    /// <summary>The provider may have done it: read again before anything else, and never send it again blindly.</summary>
    Unclear,
}

/// <summary>The end of a request that gives nothing more than its outcome.</summary>
internal sealed record IssueWorkResult(IssueWorkOutcome Outcome, string? Problem = null)
{
    internal static readonly IssueWorkResult Done = new(IssueWorkOutcome.Done);
}

/// <summary>The end of a request that reads or makes a value, which is there when it is done.</summary>
internal sealed record IssueWorkResult<T>(IssueWorkOutcome Outcome, T? Value, string? Problem = null) where T : class;

/// <summary>
/// An issue as a worker sees it: its number is the one people write after <c>#</c> (the iid on GitLab, the id of the work
/// item on Azure DevOps). <paramref name="AuthorTrusted"/> says that its author is one of the people of the repository: on
/// GitHub the owner, a member or a collaborator, on GitLab a developer or more, on Azure DevOps anyone who could create
/// the work item, as the feeds of Azure DevOps take it.
/// </summary>
internal sealed record WorkIssue(int Number, string Title, string Url, string? Author, bool AuthorTrusted, DateTimeOffset CreatedAt, bool Open,
    IReadOnlyList<string> Labels, IReadOnlyList<string> Assignees);

/// <summary>
/// The claim of an issue by one attempt. <paramref name="Token"/> says which claim it is: on GitHub the SHA of the blob
/// that names the holder, the run and the issue; on GitLab the id of the project label that names them; on Azure DevOps
/// the tag of the work item that names them.
/// </summary>
internal sealed record IssueClaim(int Number, string Holder, string RunId, string Token);

/// <summary>
/// The issues of one repository that instances of CodeAlta share as work: list the ready ones, read one afresh, change
/// its labels, and claim it exclusively. Each provider claims in its own way (<see cref="GitHubIssueWork"/>,
/// <see cref="GitLabIssueWork"/>, <see cref="AzureDevOpsIssueWork"/>); a change is sent once: an answer that does not confirm it is
/// <see cref="IssueWorkOutcome.Unclear"/> or, when the provider refused it, <see cref="IssueWorkOutcome.Failed"/>.
/// </summary>
internal interface IIssueWork
{
    /// <summary>Lists the open issues with a label, oldest first, without pull or merge requests.</summary>
    ValueTask<IssueWorkResult<IReadOnlyList<WorkIssue>>> ListAsync(string label, int maximum, CancellationToken cancellationToken);

    /// <summary>
    /// Reads an issue as it is now; gone when the provider has no such issue, the number is not an issue, or the issue
    /// moved to another repository or number.
    /// </summary>
    ValueTask<IssueWorkResult<WorkIssue>> ReadAsync(int number, CancellationToken cancellationToken);

    /// <summary>Puts labels on an issue; the ones the repository lacks are made first. Done when the issue carries them all afterward.</summary>
    ValueTask<IssueWorkResult> AddLabelsAsync(int number, IReadOnlyList<string> labels, CancellationToken cancellationToken);

    /// <summary>Takes a label off an issue; done when the provider says the issue does not carry it.</summary>
    ValueTask<IssueWorkResult> RemoveLabelAsync(int number, string label, CancellationToken cancellationToken);

    /// <summary>
    /// Claims an issue for a run. Done only when the provider confirmed that this request made the claim. After an answer
    /// that may hide a conflict the claim is read: taken when another holds it; failed when the provider refused and no
    /// claim is there; unclear otherwise, also when the claim there names this run.
    /// </summary>
    ValueTask<IssueWorkResult<IssueClaim>> ClaimAsync(int number, string holder, string runId, CancellationToken cancellationToken);

    /// <summary>Checks that a claim still holds its issue: done when it does, taken when another does, gone when none does.</summary>
    ValueTask<IssueWorkResult> CheckOwnerAsync(IssueClaim claim, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a claim after checking that it still holds its issue, with one request. Done when the provider confirmed
    /// it; otherwise what the claim is now: gone, taken, failed while it is still the claim, unclear when it cannot be told.
    /// </summary>
    ValueTask<IssueWorkResult> ReleaseAsync(IssueClaim claim, CancellationToken cancellationToken);
}

/// <summary>
/// The hosts that asked to wait (429 with <c>Retry-After</c>), shared by the requests of all workers of an application:
/// a request to such a host waits until the time it named, and is not sent when that is further than <see cref="MaximumWait"/>.
/// </summary>
/// <param name="time">The clock.</param>
internal sealed class IssueWorkPacer(TimeProvider time)
{
    /// <summary>The longest a request waits for its host; longer, it is not sent.</summary>
    internal static readonly TimeSpan MaximumWait = TimeSpan.FromSeconds(60);

    // What a host that names no time is given.
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _until = new(StringComparer.OrdinalIgnoreCase);

    internal TimeProvider Time => time;

    /// <summary>The time until which a host asked to wait; null when it did not, or that time passed.</summary>
    internal DateTimeOffset? Until(string host) => _until.TryGetValue(host, out var until) && until > time.GetUtcNow() ? until : null;

    /// <summary>Keeps the requests to a host back as its answer asks.</summary>
    internal void Hold(string host, RetryConditionHeaderValue? retryAfter)
    {
        var now = time.GetUtcNow();
        var until = retryAfter?.Delta is { } delta ? now + delta : retryAfter?.Date ?? now + DefaultWait;
        _until.AddOrUpdate(host, until, (_, held) => held > until ? held : until);
    }
}

/// <summary>The requests of an <see cref="IIssueWork"/> over the REST API of a provider: shared by its runs, each request sent once.</summary>
internal abstract class IssueWorkHttp
{
    private readonly HttpClient _client;
    private readonly Func<CancellationToken, ValueTask<AuthenticationHeaderValue?>> _authorization;
    private readonly IssueWorkPacer? _pacer;
    private readonly SemaphoreSlim _signIn = new(1, 1);
    private Credentials? _credentials;

    // A generation, even for an anonymous request: a late 401 must not invalidate a newer sign-in.
    private sealed class Credentials(AuthenticationHeaderValue? header)
    {
        public AuthenticationHeaderValue? Header { get; } = header;
    }

    private async ValueTask<Credentials> CredentialsAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _credentials) is { } known) return known;
        await _signIn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _credentials) is { } ready) return ready;
            var credentials = new Credentials(await _authorization(cancellationToken).ConfigureAwait(false));
            Volatile.Write(ref _credentials, credentials);
            return credentials;
        }
        finally
        {
            _signIn.Release();
        }
    }

    /// <param name="client">The client of the requests; the caller owns it.</param>
    /// <param name="repository">The repository.</param>
    /// <param name="authorization">Gives the header that signs the requests, read once before the first.</param>
    /// <param name="pacer">Keeps the requests back while their host asked to wait; null to send them as they come.</param>
    private protected IssueWorkHttp(HttpClient client, GitRepositoryReference repository, Func<CancellationToken, ValueTask<AuthenticationHeaderValue?>> authorization, IssueWorkPacer? pacer)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(authorization);
        (_client, Repository, _authorization, _pacer) = (client, repository, authorization, pacer);
    }

    private protected GitRepositoryReference Repository { get; }

    private protected string Provider => Repository.Provider.GetDisplayName();

    private protected abstract string Accept { get; }

    // The type of the body of a request.
    private protected virtual string ContentType(HttpMethod method) => "application/json";

    // Whether a success is an answer of the API, and not a page of the provider such as its sign-in page.
    private protected virtual bool IsAnswer(HttpResponseMessage response) => true;

    // Whether a refusal says that the account asked too often.
    private protected virtual bool IsLimited(HttpResponseMessage response) => response.StatusCode == HttpStatusCode.TooManyRequests;

    // Sends a change once. Confirmed: done. Refused with a redirect or client error, or not sent: failed. Otherwise unclear: a success
    // that does not show the change, a server error, or no answer.
    private protected async Task<IssueWorkResult> WriteAsync(HttpMethod method, string url, JsonNode? body, CancellationToken cancellationToken, Func<Answer, bool> confirms)
    {
        var answer = await SendAsync(method, url, body, cancellationToken).ConfigureAwait(false);
        if (answer.Status != 0 && confirms(answer)) return IssueWorkResult.Done;
        return new((int)answer.Status is >= 300 and < 500 ? IssueWorkOutcome.Failed : IssueWorkOutcome.Unclear,
            answer.Problem ?? string.Create(CultureInfo.InvariantCulture, $"{Provider} answered {(int)answer.Status} without what was asked."));
    }

    // Sends one request: the JSON of a success, the message of the provider and the problem of a refusal; status 0 when no
    // answer came. A request its host asked to hold back longer than the pacer waits is not sent (Sent is false, status 429).
    private protected async Task<Answer> SendAsync(HttpMethod method, string url, JsonNode? body, CancellationToken cancellationToken)
    {
        if (_pacer?.Until(Repository.Host) is { } until)
        {
            var wait = until - _pacer.Time.GetUtcNow();
            if (wait > IssueWorkPacer.MaximumWait)
            {
                return new(HttpStatusCode.TooManyRequests, null, null, string.Create(CultureInfo.InvariantCulture,
                    $"{Provider} asked to wait until {until.UtcDateTime:HH:mm:ss} UTC: nothing was sent."), Sent: false);
            }

            if (wait > TimeSpan.Zero) await Task.Delay(wait, _pacer.Time, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var credentials = await CredentialsAsync(cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(Accept));
            request.Headers.Authorization = credentials.Header;
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, ContentType(method));
            using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) _pacer?.Hold(Repository.Host, response.Headers.RetryAfter);
            // A page in place of an answer means that the request was not signed in: nothing was done.
            var signInPage = response.IsSuccessStatusCode && !IsAnswer(response);
            if (signInPage || response.StatusCode == HttpStatusCode.Unauthorized)
                Interlocked.CompareExchange(ref _credentials, null, credentials);
            if (signInPage)
            {
                return new(HttpStatusCode.Unauthorized, null, null, $"{Provider} answered its sign-in page: the account of the space has no valid token.");
            }
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return new(response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text, documentOptions: new() { AllowDuplicateProperties = false }), null, null);
            // A proxy can echo the authorization header. Never include a response body in diagnostics.
            var message = response.StatusCode == HttpStatusCode.NotFound ? TryMessage(text) : null;
            return new(response.StatusCode, null, message, Problem(response));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // A request that timed out is canceled by the client, not by the caller.
            return new(0, null, null, exception switch
            {
                JsonException => $"{Provider} answered what is not JSON.",
                OperationCanceledException => $"{Provider} did not answer in time.",
                _ => $"{Provider} could not be reached.",
            });
        }
    }

    private string Problem(HttpResponseMessage response)
    {
        var status = response.StatusCode;
        return IsLimited(response) ? $"{Provider} is asked too often. Try again later." : status switch
        {
            HttpStatusCode.Unauthorized => $"{Provider} asks to sign in: the account of the space has no valid token.",
            HttpStatusCode.Forbidden => $"{Provider} does not let the account of the space change {Repository.FullName}.",
            HttpStatusCode.NotFound => $"{Provider} does not show this in {Repository.FullName} to the account of the space.",
            _ => string.Create(CultureInfo.InvariantCulture, $"{Provider} answered {(int)status}."),
        };
    }

    // GitHub distinguishes a missing label from a missing issue by its message. Keep the status even for invalid JSON.
    private static string? TryMessage(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{')) return null;
        try { return Text(Get(JsonNode.Parse(trimmed, documentOptions: new() { AllowDuplicateProperties = false }), "message")); }
        catch (JsonException) { return null; }
    }

    private protected static string[] Names(JsonNode? array, string property)
        => array is JsonArray items ? [.. items.Select(item => Text(Get(item, property))).OfType<string>()] : [];

    private protected static JsonNode? Get(JsonNode? node, string property) => node is JsonObject item ? item[property] : null;

    private protected static string? Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private protected static int Positive(int number) => number > 0 ? number : throw new ArgumentOutOfRangeException(nameof(number), number, "An issue number is positive.");

    private protected readonly record struct Answer(HttpStatusCode Status, JsonNode? Json, string? Message, string? Problem, bool Sent = true);
}
