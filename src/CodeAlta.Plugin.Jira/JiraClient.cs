using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Jira;

/// <summary>The Jira account used by the CLI or identified by the server's personal access token.</summary>
/// <param name="SignedIn">Whether an account was found.</param>
/// <param name="Site">The site of that account.</param>
/// <param name="Email">The email of that account.</param>
/// <param name="Kind">How it signed in: OAuth, Cloud API token, or Server PAT.</param>
/// <param name="Username">The Server / Data Center username used for assignment.</param>
internal sealed record JiraAccount(bool SignedIn, string? Site = null, string? Email = null, string? Kind = null, string? Username = null);

/// <summary>
/// The Jira of one site, through the Atlassian CLI: who is signed in, the issues of a project, one issue with its
/// description and comments, and the changes an agent or the user asks for.
/// </summary>
internal sealed partial class JiraClient : JiraIssueClient
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);
    private readonly IJiraCli _cli;

    internal JiraClient(IJiraCli cli) => _cli = cli;

    /// <summary>The name of the logger of Jira, of the Issue trackers feature of the log.</summary>
    internal const string LoggerName = "CodeAlta.Issues.Jira";

    // Every run of the CLI is in the log, and what it said when it failed. Never its input: a token is given there.
    private async Task<JiraCliResult> RunAsync(IReadOnlyList<string> arguments, string? input, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await _cli.RunAsync(arguments, input, timeout, cancellationToken).ConfigureAwait(false);
        var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        // XenoAtom.Logging throws for a message with values before the log starts, as in a test.
        var log = LogManager.IsInitialized ? LogManager.GetLogger(LoggerName) : null;
        var command = Bound("acli " + string.Join(' ', arguments), 400);
        if (result.Succeeded) log?.Debug($"'{command}' ended in {elapsed} ms.");
        else log?.Info($"'{command}' exited with code {result.ExitCode} in {elapsed} ms: {Bound(result.Error.Length > 0 ? result.Error : result.Output, 600)}");
        return result;
    }

    private static string Bound(string text, int maximum)
    {
        var line = WhitespacePattern().Replace(text, " ").Trim();
        return line.Length <= maximum ? line : string.Concat(line.AsSpan(0, maximum), "…");
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    /// <summary>Says who the CLI is signed in as.</summary>
    public async Task<JiraAccount> GetAccountAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(["jira", "auth", "status"], null, Short, cancellationToken).ConfigureAwait(false);
        var text = result.Output + "\n" + result.Error;
        if (!result.Succeeded || Field(text, "Site") is not { } site) return new(false);
        return new(true, JiraSettings.NormalizeSite(site) ?? site, Field(text, "Email"), Field(text, "Authentication Type"));
    }

    /// <summary>Makes the account of a site the one the CLI uses, when it has one.</summary>
    public async Task<bool> SwitchAsync(string site, CancellationToken cancellationToken)
        => (await RunAsync(["jira", "auth", "switch", "--site", site], null, Short, cancellationToken).ConfigureAwait(false)).Succeeded;

    /// <summary>Signs in with an API token, which the CLI reads from its standard input.</summary>
    public async Task<string?> SignInWithTokenAsync(string site, string email, string token, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["jira", "auth", "login", "--site", site, "--email", email, "--token"], token + "\n", Long, cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? null : result.Message is { Length: > 0 } message ? message : "Jira refused the API token.";
    }

    /// <summary>Signs in through the browser: the CLI opens the page of Atlassian and waits for the user there.</summary>
    public async Task<string?> SignInWithBrowserAsync(TimeSpan patience, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["jira", "auth", "login", "--web"], null, patience, cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? null : result.ExitCode == -1 ? "The sign-in was not finished in the browser." : result.Message is { Length: > 0 } message ? message : "The sign-in did not complete.";
    }

    /// <summary>Lists the issues a query finds, in the order of the query.</summary>
    public override async Task<JiraResult<IReadOnlyList<TrackedItem>>> SearchAsync(JiraSettings settings, string jql, int limit, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["jira", "workitem", "search", "--jql", jql, "--fields", ListFields, "--limit", limit.ToString(CultureInfo.InvariantCulture), "--json"],
            null, Long, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) return Failure<IReadOnlyList<TrackedItem>>(result);
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Output) ? "[]" : result.Output);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return JiraResult<IReadOnlyList<TrackedItem>>.Failed("Jira gave an answer that could not be read.");
            return new([.. document.RootElement.EnumerateArray().Select(issue => Item(issue, settings)).OfType<TrackedItem>()], null);
        }
        catch (JsonException)
        {
            return JiraResult<IReadOnlyList<TrackedItem>>.Failed("Jira gave an answer that could not be read.");
        }
    }

    /// <summary>Reads one issue with its description and its comments.</summary>
    public override async Task<JiraResult<TrackedItemDetail>> ViewAsync(JiraSettings settings, string key, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["jira", "workitem", "view", key, "--fields", ViewFields, "--json"], null, Long, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) return Failure<TrackedItemDetail>(result);
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            return Detail(document.RootElement, settings);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return JiraResult<TrackedItemDetail>.Failed("Jira gave an answer that could not be read.");
        }
    }

    /// <summary>Creates an issue and answers its key.</summary>
    public override async Task<JiraResult<string>> CreateAsync(string project, string type, string summary, string? description, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var arguments = new List<string> { "jira", "workitem", "create", "--project", project, "--type", type, "--summary", summary, "--json" };
        if (!string.IsNullOrWhiteSpace(description)) arguments.AddRange(["--description", description]);
        if (labels.Count > 0) arguments.AddRange(["--label", string.Join(',', labels)]);
        var result = await RunAsync(arguments, null, Long, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) return Failure<string>(result);
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            return Text(document.RootElement, "key") is { } key ? key : JiraResult<string>.Failed("Jira created the issue but did not say its key.");
        }
        catch (JsonException)
        {
            return JiraResult<string>.Failed("Jira created the issue but did not say its key.");
        }
    }

    /// <summary>Adds a comment to an issue.</summary>
    public override async Task<string?> CommentAsync(string key, string body, CancellationToken cancellationToken)
        => Problem(await RunAsync(["jira", "workitem", "comment", "create", "--key", key, "--body", body], null, Long, cancellationToken).ConfigureAwait(false));

    /// <summary>Moves an issue to a status of its workflow.</summary>
    public override async Task<string?> TransitionAsync(string key, string status, CancellationToken cancellationToken)
        => Problem(await RunAsync(["jira", "workitem", "transition", "--key", key, "--status", status, "--yes"], null, Long, cancellationToken).ConfigureAwait(false));

    /// <summary>Assigns an issue: an email, an account id, or <c>@me</c>.</summary>
    public override async Task<string?> AssignAsync(string key, string assignee, CancellationToken cancellationToken)
        => Problem(await RunAsync(["jira", "workitem", "assign", "--key", key, "--assignee", assignee], null, Long, cancellationToken).ConfigureAwait(false));

    private static string? Problem(JiraCliResult result)
        => result.Succeeded ? null : result.Message is { Length: > 0 } message ? message : "Jira refused the change.";

    private static JiraResult<T> Failure<T>(JiraCliResult result)
    {
        var message = result.Message;
        var signIn = message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) || message.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
            || message.Contains("authenticate", StringComparison.OrdinalIgnoreCase) || message.Contains("401", StringComparison.Ordinal);
        return JiraResult<T>.Failed(result.ExitCode == 127 ? "The Atlassian CLI is not installed." : message.Length > 0 ? "Jira: " + message : "Jira did not answer.", signIn);
    }

    private static string? Field(string text, string name)
    {
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)) return trimmed[(name.Length + 1)..].Trim() is { Length: > 0 } value ? value : null;
        }

        return null;
    }
}

/// <summary>The issues of the Jira projects of a CodeAlta project.</summary>
internal sealed class JiraTracker : IIssueTracker
{
    private static readonly TrackedItemKind[] Issues = [TrackedItemKind.Issue];
    private readonly JiraSettings _settings;
    private readonly Func<CancellationToken, ValueTask<JiraAccountUse>> _ready;

    /// <summary>Creates the tracker.</summary>
    /// <param name="settings">The site and its projects.</param>
    /// <param name="ready">Acquires the issue client for this site's account, or says why it is unavailable.</param>
    internal JiraTracker(JiraSettings settings, Func<CancellationToken, ValueTask<JiraAccountUse>> ready)
        => (_settings, _ready) = (settings, ready);

    /// <inheritdoc />
    public string Service => "jira";

    /// <inheritdoc />
    public string DisplayName => "Jira";

    /// <inheritdoc />
    public string Location => string.Join(", ", _settings.Projects);

    /// <inheritdoc />
    public string? WebUrl => _settings.IssuesUrl();

    /// <inheritdoc />
    public IReadOnlyList<string> Parts => _settings.HasSeveralProjects ? _settings.Projects : [];

    /// <inheritdoc />
    public IReadOnlyList<TrackedItemKind> Kinds => Issues;

    /// <summary>Writes the query of a listing of the issues of some projects.</summary>
    internal static string Query(IReadOnlyList<string> projects, TrackedItemFilter filter, string? text)
    {
        var jql = JiraClient.Projects(projects);
        jql += filter switch { TrackedItemFilter.Open => " AND statusCategory != Done", TrackedItemFilter.Closed => " AND statusCategory = Done", _ => string.Empty };
        var words = text?.Trim();
        if (!string.IsNullOrEmpty(words))
        {
            // A key, or the number of one, names an issue; anything else is looked for in the texts. A number is the
            // one of an issue of any of the projects: Jira answers those that exist.
            jql += JiraClient.IsKey(words) ? " AND key = " + JiraClient.Quote(words.ToUpperInvariant())
                : !words.All(char.IsAsciiDigit) ? " AND text ~ " + JiraClient.Quote(words)
                : projects.Count == 1 ? " AND key = " + JiraClient.Quote(projects[0] + "-" + words)
                : " AND key in (" + string.Join(", ", projects.Select(project => JiraClient.Quote(project + "-" + words))) + ")";
        }

        return jql + " ORDER BY updated DESC";
    }

    /// <summary>Says which projects a listing could not read, in words for the user.</summary>
    internal static string? Hidden(IReadOnlyList<string> projects)
        => projects.Count == 0 ? null
            : $"Jira does not show the project{(projects.Count == 1 ? string.Empty : "s")} {string.Join(", ", projects)} to this account: {(projects.Count == 1 ? "its" : "their")} issues are not listed. Check `projects` in [jira] of .alta/issues.toml.";

    /// <inheritdoc />
    public async ValueTask<TrackedItemPage> ListAsync(TrackedItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Kind != TrackedItemKind.Issue || query.Filter == TrackedItemFilter.Merged) return new([]);
        using var use = await _ready(cancellationToken).ConfigureAwait(false);
        if (use.Problem is { } problem) return new([]) { Problem = problem, NeedsSignIn = use.NeedsSignIn };
        var limit = Math.Clamp(query.Limit, 1, 100);
        // One project of several is asked alone; a key the settings do not name is not asked at all.
        IReadOnlyList<string> asked = _settings.Projects;
        if (query.Part is { } part)
        {
            if (JiraSettings.NormalizeProject(part) is not { } project || !_settings.Has(project)) return new([]) { Problem = $"Jira: this project names no Jira project {part.Trim()}." };
            asked = [project];
        }

        var (found, hidden) = await use.Client.SearchAsync(_settings, asked, projects => Query(projects, query.Filter, query.Text), limit + 1, cancellationToken).ConfigureAwait(false);
        if (found.Value is not { } items) return new([]) { Problem = found.Problem, NeedsSignIn = found.NeedsSignIn };
        return new(items.Count > limit ? [.. items.Take(limit)] : items) { More = items.Count > limit, Problem = Hidden(hidden) };
    }

    /// <inheritdoc />
    public async ValueTask<TrackedItemDetail?> ReadAsync(TrackedItemKind kind, string id, CancellationToken cancellationToken)
    {
        if (kind != TrackedItemKind.Issue || !JiraClient.IsKey(id)) return null;
        using var use = await _ready(cancellationToken).ConfigureAwait(false);
        if (use.Problem is not null) return null;
        return (await use.Client.ViewAsync(_settings, id.ToUpperInvariant(), cancellationToken).ConfigureAwait(false)).Value;
    }
}

/// <summary>
/// The Jira of a project whose files of the issues cannot be used: it lists nothing and says why, so that the Issues tab
/// shows what to fix instead of losing Jira without a word.
/// </summary>
internal sealed class JiraProblemTracker : IIssueTracker
{
    private static readonly ImmutableArray<TrackedItemKind> Issues = [TrackedItemKind.Issue];

    /// <summary>Creates the tracker.</summary>
    /// <param name="problem">Why Jira is off (<see cref="JiraSettings.Problem(string?)"/>).</param>
    internal JiraProblemTracker(string problem) => Problem = problem;

    /// <summary>Gets why Jira is off.</summary>
    internal string Problem { get; }

    /// <inheritdoc />
    public string Service => "jira";

    /// <inheritdoc />
    public string DisplayName => "Jira";

    /// <inheritdoc />
    public string Location => string.Empty;

    /// <inheritdoc />
    public string? WebUrl => null;

    /// <inheritdoc />
    public IReadOnlyList<TrackedItemKind> Kinds => Issues;

    /// <inheritdoc />
    public ValueTask<TrackedItemPage> ListAsync(TrackedItemQuery query, CancellationToken cancellationToken)
        => ValueTask.FromResult(new TrackedItemPage([]) { Problem = Problem });

    /// <inheritdoc />
    public ValueTask<TrackedItemDetail?> ReadAsync(TrackedItemKind kind, string id, CancellationToken cancellationToken)
        => ValueTask.FromResult<TrackedItemDetail?>(null);
}
