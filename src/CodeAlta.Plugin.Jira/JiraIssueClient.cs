using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Jira;

/// <summary>What an operation on Jira gave: a value, or why there is none.</summary>
internal readonly record struct JiraResult<T>(T? Value, string? Problem, bool NeedsSignIn = false)
{
    public static implicit operator JiraResult<T>(T value) => new(value, null);

    public static JiraResult<T> Failed(string problem, bool needsSignIn = false) => new(default, problem, needsSignIn);
}

internal abstract partial class JiraIssueClient
{
    /// <summary>The fields a listing asks for. The CLI does not give the dates of the issues it searches.</summary>
    internal const string ListFields = "key,summary,status,issuetype,priority,assignee,reporter,labels";

    /// <summary>The fields the reading of one issue asks for.</summary>
    internal const string ViewFields = "summary,status,issuetype,priority,assignee,reporter,labels,created,updated,description,comment";

    /// <summary>Lists the issues a query finds, in the order of the query.</summary>
    public abstract Task<JiraResult<IReadOnlyList<TrackedItem>>> SearchAsync(JiraSettings settings, string jql, int limit, CancellationToken cancellationToken);

    /// <summary>Reads one issue with its description and its comments.</summary>
    public abstract Task<JiraResult<TrackedItemDetail>> ViewAsync(JiraSettings settings, string key, CancellationToken cancellationToken);

    /// <summary>Creates an issue and answers its key.</summary>
    public abstract Task<JiraResult<string>> CreateAsync(string project, string type, string summary, string? description, IReadOnlyList<string> labels, CancellationToken cancellationToken);

    /// <summary>Adds a comment to an issue.</summary>
    public abstract Task<string?> CommentAsync(string key, string body, CancellationToken cancellationToken);

    /// <summary>Moves an issue to a status of its workflow.</summary>
    public abstract Task<string?> TransitionAsync(string key, string status, CancellationToken cancellationToken);

    /// <summary>Assigns an issue: an email, an account id, or <c>@me</c>.</summary>
    public abstract Task<string?> AssignAsync(string key, string assignee, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the issues a query finds in several projects. Jira refuses a whole query for one project it does not
    /// show to the account: such a project is left out, and the others are asked again.
    /// </summary>
    /// <param name="settings">The site.</param>
    /// <param name="projects">The keys of the projects to look in.</param>
    /// <param name="jql">Writes the query for the projects that are left.</param>
    /// <param name="limit">The most issues to return.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>What was found, and the projects that were left out.</returns>
    public async Task<(JiraResult<IReadOnlyList<TrackedItem>> Found, IReadOnlyList<string> Hidden)> SearchAsync(JiraSettings settings, IReadOnlyList<string> projects,
        Func<IReadOnlyList<string>, string> jql, int limit, CancellationToken cancellationToken)
    {
        List<string>? hidden = null;
        while (true)
        {
            var found = await SearchAsync(settings, jql(projects), limit, cancellationToken).ConfigureAwait(false);
            if (found.Value is not null || projects.Count < 2 || found.Problem is not { } problem || HiddenProjectPattern().Match(problem) is not { Success: true } match
                || projects.FirstOrDefault(project => string.Equals(project, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) is not { } named) return (found, hidden ?? []);
            (hidden ??= []).Add(named);
            projects = [.. projects.Where(project => project != named)];
        }
    }

    /// <summary>Writes the part of a query that names the projects to look in.</summary>
    internal static string Projects(IReadOnlyList<string> projects)
        => projects.Count == 1 ? "project = " + Quote(projects[0]) : "project in (" + string.Join(", ", projects.Select(Quote)) + ")";

    protected static JiraResult<TrackedItemDetail> Detail(JsonElement issue, JiraSettings settings, bool wikiText = false)
    {
        if (Item(issue, settings) is not { } item) return JiraResult<TrackedItemDetail>.Failed("Jira gave an answer that could not be read.");
        var fields = issue.GetProperty("fields");
        var comments = new List<TrackedComment>();
        var total = 0;
        if (fields.TryGetProperty("comment", out var comment) && comment.ValueKind == JsonValueKind.Object)
        {
            total = comment.TryGetProperty("total", out var count) && count.TryGetInt32(out var number) ? number : 0;
            if (comment.TryGetProperty("comments", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                comments.AddRange(list.EnumerateArray().Select(entry => (Body: entry.TryGetProperty("body", out var body) ? JiraDocument.ToMarkdown(body, wikiText) : string.Empty, Entry: entry))
                    .Where(static entry => entry.Body.Length > 0)
                    .Select(static entry => new TrackedComment(Text(entry.Entry, "author", "displayName"), Date(Text(entry.Entry, "created")), entry.Body)));
            }
        }

        var description = fields.TryGetProperty("description", out var value) ? JiraDocument.ToMarkdown(value, wikiText) : string.Empty;
        return new TrackedItemDetail(item with { CommentCount = total }, description, comments) { MoreComments = total > comments.Count };
    }

    /// <summary>Writes a text between the quotes of a JQL query.</summary>
    internal static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>Gets whether a text is the key of an issue: <c>ALTA-12</c>.</summary>
    internal static bool IsKey(string? text) => text is { Length: > 2 and <= 64 } && KeyPattern().IsMatch(text);

    protected static TrackedItem? Item(JsonElement issue, JiraSettings settings)
    {
        if (Text(issue, "key") is not { } key || !issue.TryGetProperty("fields", out var fields) || Text(fields, "summary") is not { } summary) return null;
        var done = Text(fields, "status", "statusCategory", "key") == "done";
        return new(TrackedItemKind.Issue, key, summary, settings.BrowseUrl(key), done ? TrackedItemState.Closed : TrackedItemState.Open)
        {
            StateText = Text(fields, "status", "name"),
            Type = Text(fields, "issuetype", "name"),
            Priority = Text(fields, "priority", "name"),
            Author = Text(fields, "reporter", "displayName"),
            Assignees = Text(fields, "assignee", "displayName") is { } assignee ? [assignee] : [],
            Labels = fields.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                ? [.. labels.EnumerateArray().Select(static label => label.GetString()).OfType<string>().Select(static label => new TrackedLabel(label))]
                : [],
            CreatedAt = Date(Text(fields, "created")),
            UpdatedAt = Date(Text(fields, "updated")),
        };
    }

    protected static string? Text(JsonElement element, params ReadOnlySpan<string> path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element)) return null;
        }

        return element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } text ? text : null;
    }

    // Jira writes the offset of a date without its colon: 2026-10-07T23:17:18.501+0200.
    internal static DateTimeOffset? Date(string? text)
    {
        if (text is null) return null;
        if (text.Length > 5 && text[^5] is '+' or '-' && text[^3] != ':') text = text[..^2] + ":" + text[^2..];
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*-\d+$")]
    private static partial Regex KeyPattern();

    // What Jira answers for a project that does not exist, or that the account does not see.
    [GeneratedRegex(@"the value '([^']+)' does not exist for the field 'project'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HiddenProjectPattern();
}
