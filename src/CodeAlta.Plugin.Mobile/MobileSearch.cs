using System.Globalization;
using System.Text.Json.Nodes;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile;

/// <summary>
/// The search of the phone, on this computer: the sessions whose title, project or id holds every word, ranked as the search
/// of the desktop ranks them (the whole title, its start, the start of a word, anywhere; the latest active first among as good
/// matches), and the messages that the index of search finds with <c>alta search --kind message</c>, the index of the desktop's
/// search and of the agents. Only the sessions the phone sees are given, those of the spaces of the plugin, the archived ones
/// in a group of their own: the index searches every space for a caller without a session, so its hits are kept to them too.
/// </summary>
internal sealed class MobileSearch(IPluginAltaService alta, MobileSessions sessions)
{
    /// <summary>The fewest characters a search looks for.</summary>
    internal const int MinimumQuery = 2;

    /// <summary>The most characters a search looks for.</summary>
    internal const int MaximumQuery = 200;

    /// <summary>The most sessions, archived sessions and messages found that the phone is given.</summary>
    internal const int MaximumSessions = 20, MaximumArchived = 10, MaximumMessages = 30;

    // Every session, the archived ones too: the list of a person who has more is cut at its least recent.
    private const int ListedSessions = 5000;
    private const int MaximumListBytes = 8 * 1024 * 1024;

    // The most hits alta gives: those of sessions the phone does not see are left out after.
    private const int AskedMessages = 50;

    // `AltaExitCodes.ServiceUnavailable`: the application has no index.
    private const int Unavailable = 5;

    // Each word typed searches again: the sessions are read once for a few seconds.
    private static readonly TimeSpan ListLife = TimeSpan.FromSeconds(10);

    private volatile Listed? _listed;

    /// <summary>Searches the sessions the phone sees, of the projects it keeps to (none: every project).</summary>
    /// <param name="query">What was typed.</param>
    /// <param name="projectIds">The projects the phone keeps to (the first <see cref="MobileSessions.MaximumProjects"/>), or null or none for every project.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The <c>sessions</c> found by their titles, the <c>archived</c> ones, the <c>messages</c> of the index, whether the
    /// index is off on this computer (<c>searchOff</c>), and the <c>error</c> of a part that could not be read.
    /// </returns>
    internal async Task<JsonObject> SearchAsync(string? query, IReadOnlyList<string>? projectIds, CancellationToken cancellationToken)
    {
        var text = (query ?? "").Trim();
        if (text.Length > MaximumQuery) text = text[..MaximumQuery];
        var words = Words(text);
        var projects = (projectIds ?? []).Where(MobileApi.IsId).Distinct(StringComparer.Ordinal).Take(MobileSessions.MaximumProjects).ToArray();
        if (text.Length < MinimumQuery || words.Length == 0) return Answer(text, [], [], [], false, null);

        var listing = ListAsync(cancellationToken);
        var finding = MobileAlta.RunAsync(alta, MessageSearch(text, projects), null, cancellationToken);
        var names = sessions.ProjectNamesAsync(cancellationToken);
        await Task.WhenAll(listing, finding, names).ConfigureAwait(false);
        var listed = await listing.ConfigureAwait(false);
        var found = await finding.ConfigureAwait(false);
        var projectNames = await names.ConfigureAwait(false);

        // The sessions the phone sees, of the projects it keeps to, by their ids.
        var visible = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in listed.Items)
        {
            if (MobileAlta.Text(item, "sessionId") is not { } id || !sessions.IsVisible(item)) continue;
            if (projects.Length > 0 && !projects.Contains(MobileAlta.Text(item, "projectId") ?? "", StringComparer.Ordinal)) continue;
            visible.TryAdd(id, item);
        }

        var ranked = Rank(visible.Values, words, projectNames);
        var titles = listed.Items.Where(static item => MobileAlta.Text(item, "sessionId") is not null)
            .DistinctBy(static item => MobileAlta.Text(item, "sessionId"), StringComparer.Ordinal)
            .ToDictionary(static item => MobileAlta.Text(item, "sessionId")!, static item => MobileAlta.Text(item, "title"), StringComparer.Ordinal);
        var open = await sessions.DescribeAsync(ranked.Where(static item => !MobileSessions.IsArchived(item)).Take(MaximumSessions), titles, cancellationToken).ConfigureAwait(false);
        var archived = await sessions.DescribeAsync(ranked.Where(MobileSessions.IsArchived).Take(MaximumArchived), titles, cancellationToken).ConfigureAwait(false);

        var hits = found.OfType("alta.search.hit").ToArray();
        var messages = new List<JsonObject>();
        foreach (var hit in hits)
        {
            if (messages.Count == MaximumMessages) break;
            if (MobileAlta.Text(hit, "sessionId") is not { } id || !visible.TryGetValue(id, out var item) || MobileSessions.IsArchived(item)) continue;
            var projectId = MobileAlta.Text(item, "projectId");
            messages.Add(new JsonObject
            {
                ["sessionId"] = id, ["title"] = MobileAlta.Text(item, "title") ?? MobileAlta.Text(hit, "title"),
                ["project"] = projectId is not null && projectNames.TryGetValue(projectId, out var project) ? project : null,
                // The words alta marks in bold, as the Markdown of the message may mark others: the phone marks the words typed itself.
                ["snippet"] = (MobileAlta.Text(hit, "snippet") ?? "").Replace("**", "", StringComparison.Ordinal),
                ["at"] = MobileAlta.Text(hit, "at"), ["role"] = MobileAlta.Text(hit, "role"),
            });
        }

        // The index of a computer where search is off finds nothing, and says so only in its status.
        var off = found.ExitCode == Unavailable || (hits.Length == 0 && found.Error is null && await IsOffAsync(cancellationToken).ConfigureAwait(false));
        var error = listed.Error ?? (off ? null : found.Error);
        return Answer(text, open, archived, messages, off, error);
    }

    // The arguments of the search of messages. Its words are one argument, so that a word is never read as a form of the
    // command (`show <ref>`, `load <ref>`) nor as an option; `status` and `reindex` alone are those forms, quoted they are words.
    // The phone searches as its words are typed: the last one also matches the start of a word.
    private static List<string> MessageSearch(string text, IReadOnlyList<string> projects)
    {
        var query = text is "status" or "reindex" || text.StartsWith('-') ? $"\"{text.Replace("\"", "", StringComparison.Ordinal)}\"" : text;
        List<string> args = ["search", query, "--kind", "message", "--prefix", "--limit", AskedMessages.ToString(CultureInfo.InvariantCulture)];
        // Several projects are one search of every project, whose hits are kept to them.
        if (projects.Count == 1) args.AddRange(["--project", projects[0]]);
        return args;
    }

    private async Task<bool> IsOffAsync(CancellationToken cancellationToken)
    {
        var status = await MobileAlta.RunAsync(alta, ["search", "status"], null, cancellationToken).ConfigureAwait(false);
        return status.OfType("alta.search.status").FirstOrDefault() is { } record && record["enabled"] is JsonValue value && value.TryGetValue<bool>(out var enabled) && !enabled;
    }

    private async Task<Listed> ListAsync(CancellationToken cancellationToken)
    {
        if (_listed is { } known && DateTimeOffset.UtcNow - known.ReadAt < ListLife) return known;
        var result = await MobileAlta.RunLongAsync(alta, ["session", "list", "--state", "all", "--limit", ListedSessions.ToString(CultureInfo.InvariantCulture)],
            MaximumListBytes, cancellationToken).ConfigureAwait(false);
        var listed = new Listed(DateTimeOffset.UtcNow, [.. result.OfType("alta.session.item")], result.Error);
        // A list that failed is read again at the next search.
        if (result.Error is null) _listed = listed;
        return listed;
    }

    /// <summary>The sessions that hold every word, the best first: a step of the ranking outweighs the time, the time decides inside a step.</summary>
    internal static List<JsonObject> Rank(IEnumerable<JsonObject> items, IReadOnlyList<string> words, IReadOnlyDictionary<string, string> projectNames)
    {
        var found = new List<(JsonObject Item, int Score, DateTimeOffset At, string Id)>();
        foreach (var item in items)
        {
            var id = MobileAlta.Text(item, "sessionId") ?? "";
            var project = MobileAlta.Text(item, "projectId") is { } projectId && projectNames.TryGetValue(projectId, out var name) ? name : "";
            if (FieldsScore(words, [(MobileAlta.Text(item, "title") ?? "", 0), (project, 60), (id, 90)]) is { } score)
                found.Add((item, score, MobileSessions.LastActivity(item), id));
        }

        return [.. found.OrderBy(static match => match.Score / 1000).ThenByDescending(static match => match.At).ThenBy(static match => match.Score)
            .ThenBy(static match => match.Id, StringComparer.Ordinal).Select(static match => match.Item)];
    }

    /// <summary>The words of a query, without their case.</summary>
    internal static string[] Words(string text) => text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// How well a word is found in a text, as the search of the desktop ranks it: the whole text, then its start, then the start
    /// of one of its words, then anywhere in it. Lower is better; null when the word is not in the text.
    /// </summary>
    internal static int? WordScore(string text, string word)
    {
        var value = text.ToLowerInvariant();
        if (value == word) return 0;
        if (value.StartsWith(word, StringComparison.Ordinal)) return 1000;
        var index = value.IndexOf(word, StringComparison.Ordinal);
        if (index < 0) return null;
        return char.IsWhiteSpace(value[index - 1]) || value[index - 1] is '_' or '/' or '\\' or '.' or ':' or '-' ? 2000 + index : 3000 + index;
    }

    /// <summary>The score of something several texts describe, each with a bias: every word is in one of them, at its best place.</summary>
    internal static int? FieldsScore(IReadOnlyList<string> words, IReadOnlyList<(string Text, int Bias)> fields)
    {
        var total = 0;
        foreach (var word in words)
        {
            int? best = null;
            foreach (var (text, bias) in fields)
                if (WordScore(text, word) is { } score && (best is null || score + bias < best)) best = score + bias;
            if (best is null) return null;
            total += best.Value;
        }

        return total;
    }

    private static JsonObject Answer(string query, IReadOnlyList<JsonObject> open, IReadOnlyList<JsonObject> archived, IReadOnlyList<JsonObject> messages, bool off, string? error)
        => new()
        {
            ["query"] = query, ["sessions"] = new JsonArray([.. open]), ["archived"] = new JsonArray([.. archived]), ["messages"] = new JsonArray([.. messages]),
            ["searchOff"] = off, ["machine"] = Environment.MachineName, ["error"] = error,
        };

    private sealed record Listed(DateTimeOffset ReadAt, IReadOnlyList<JsonObject> Items, string? Error);
}
