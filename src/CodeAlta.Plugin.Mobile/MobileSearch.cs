using System.Globalization;
using System.Text.Json.Nodes;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile;

/// <summary>
/// The search of the phone, on this computer: the sessions whose title, project or id holds every word, ranked as the search
/// of the desktop ranks them (the whole title, its start, the start of a word, anywhere; the latest active first among as good
/// matches), and the messages that the index of search finds with <c>alta search --kind message</c>, the index of the desktop's
/// search and of the agents. Only the sessions the phone sees are given, those of the spaces of the plugin, the archived ones
/// in a group of their own. Cached titles and index hits are candidates only; the session catalogue decides current access.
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

    // The full listing is for ranking only. Before a reply, just the candidates are read again by id.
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

        var assigned = sessions.Spaces.ToArray();
        var listing = ListAsync(assigned, cancellationToken);
        var finding = MobileAlta.RunAsync(alta, MessageSearch(projects, assigned), text, cancellationToken);
        var names = sessions.ProjectNamesAsync(cancellationToken);
        await Task.WhenAll(listing, finding, names).ConfigureAwait(false);
        var listed = await listing.ConfigureAwait(false);
        var found = await finding.ConfigureAwait(false);
        var projectNames = await names.ConfigureAwait(false);

        bool InProject(JsonObject item) => projects.Length == 0 || projects.Contains(MobileAlta.Text(item, "projectId") ?? "", StringComparer.Ordinal);
        var ranked = Rank(listed.Items.Where(item => InProject(item) && sessions.IsVisible(item)), words, projectNames);
        var candidates = ranked.Where(static item => !MobileSessions.IsArchived(item)).Take(MaximumSessions)
            .Concat(ranked.Where(MobileSessions.IsArchived).Take(MaximumArchived)).ToArray();
        var hits = found.OfType("alta.search.hit").ToArray();
        // A move, deletion or archive takes effect even while the title cache or the index is stale.
        // Include parents in the same check: a child may be visible without its parent's title being visible.
        var ids = candidates.Select(static item => MobileAlta.Text(item, "sessionId"))
            .Concat(candidates.Select(static item => MobileAlta.Text(item, "parentSessionId")))
            .Concat(hits.Select(static hit => MobileAlta.Text(hit, "sessionId")))
            .OfType<string>().Where(MobileApi.IsId).ToHashSet(StringComparer.Ordinal);
        // Use the assignments as they are at the access check, not as they were when the candidates were collected.
        var atCheck = sessions.Spaces.ToArray();
        var checkedSessions = ids.Count == 0 ? new MobileAltaResult(0, null, [])
            : await sessions.SearchListAsync(atCheck, ids.Count, MaximumListBytes, ids, cancellationToken).ConfigureAwait(false);
        if (!sessions.Spaces.SequenceEqual(atCheck, StringComparer.Ordinal))
            return Answer(text, [], [], [], false, "The spaces of the phone changed. Search again.");
        var visible = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in checkedSessions.OfType("alta.session.item"))
            if (MobileAlta.Text(item, "sessionId") is { } id && ids.Contains(id) && InProject(item) && sessions.IsVisible(item))
                visible.TryAdd(id, item);

        var titles = visible.ToDictionary(static entry => entry.Key, static entry => MobileAlta.Text(entry.Value, "title"), StringComparer.Ordinal);
        var current = Rank(candidates.Select(static item => MobileAlta.Text(item, "sessionId")).OfType<string>().Distinct(StringComparer.Ordinal)
            .Where(visible.ContainsKey).Select(id => visible[id]), words, projectNames);
        var open = await sessions.DescribeAsync(current.Where(static item => !MobileSessions.IsArchived(item)).Take(MaximumSessions), titles, cancellationToken).ConfigureAwait(false);
        var archived = await sessions.DescribeAsync(current.Where(MobileSessions.IsArchived).Take(MaximumArchived), titles, cancellationToken).ConfigureAwait(false);

        var messages = new List<JsonObject>();
        foreach (var hit in hits)
        {
            if (messages.Count == MaximumMessages) break;
            if (MobileAlta.Text(hit, "sessionId") is not { } id || !visible.TryGetValue(id, out var item) || MobileSessions.IsArchived(item)) continue;
            var projectId = MobileAlta.Text(item, "projectId");
            var role = MobileAlta.Text(hit, "role");
            messages.Add(new JsonObject
            {
                ["sessionId"] = id, ["contentId"] = ContentId(hit, id), ["title"] = MobileAlta.Text(item, "title"),
                ["project"] = projectId is not null && projectNames.TryGetValue(projectId, out var project) ? project : null,
                ["snippet"] = Preview(hit, role),
                ["at"] = MobileAlta.Text(hit, "at"), ["role"] = role,
            });
        }

        // Node serves the phone but has no search command in its registry. In that case the first command token is unknown.
        var off = found.ExitCode == Unavailable || (bool?)found.OfType("alta.search.summary").FirstOrDefault()?["enabled"] == false
            || (found.Error?.Contains("`search`", StringComparison.Ordinal) == true
                && found.Error.StartsWith("Unknown command or option", StringComparison.Ordinal));
        var error = listed.Error ?? checkedSessions.Error ?? (off ? null : found.Error);
        return Answer(text, open, archived, messages, off, error);
    }

    // The phone searches literal words from stdin, with the last one a prefix. A partial query needs neither an
    // embedding nor a scan of the vector index, and a meaning-only hit might have no words to find in the timeline.
    private static List<string> MessageSearch(IReadOnlyList<string> projects, IReadOnlyList<string> spaces)
    {
        List<string> args = ["search", "--stdin", "--kind", "message", "--prefix", "--mode", "keyword", "--limit", AskedMessages.ToString(CultureInfo.InvariantCulture)];
        foreach (var project in projects) args.AddRange(["--project", project]);
        // The journal index records pre-space sessions as Default. Include that bucket here and check its actual
        // project membership at the catalogue boundary below, just as a session opened by id does.
        foreach (var space in spaces) args.AddRange(["--space", space]);
        if (spaces.Count > 0 && !spaces.Contains("default", StringComparer.OrdinalIgnoreCase)) args.AddRange(["--space", "default"]);
        return args;
    }

    private static string? ContentId(JsonObject hit, string sessionId)
    {
        var prefix = $"msg:{sessionId}/";
        return MobileAlta.Text(hit, "ref") is { } reference && reference.Length > prefix.Length && reference.StartsWith(prefix, StringComparison.Ordinal)
            ? reference[prefix.Length..] : null;
    }

    private static string Preview(JsonObject hit, string? role)
    {
        // The phone marks the typed words itself. The index flattens prompt text and can cut off the label of a saved
        // attachment, so do not show previews with possible paths in that case. The timeline shows the actual attachment.
        var text = (MobileAlta.Text(hit, "snippet") ?? "").Replace("**", "", StringComparison.Ordinal);
        return role is "user" or "agent" && text.AsSpan().IndexOfAny('/', '\\') >= 0
            && (text.StartsWith('…') || text.EndsWith('…') || text.Contains("Local image", StringComparison.Ordinal)
                || text.Contains("Attached file (", StringComparison.Ordinal)) ? "" : text;
    }

    private async Task<Listed> ListAsync(string[] assigned, CancellationToken cancellationToken)
    {
        if (_listed is { } known && DateTimeOffset.UtcNow - known.ReadAt < ListLife && known.Spaces.SequenceEqual(assigned, StringComparer.Ordinal)) return known;
        var result = await sessions.SearchListAsync(assigned, ListedSessions, MaximumListBytes, null, cancellationToken).ConfigureAwait(false);
        var listed = new Listed(DateTimeOffset.UtcNow, assigned, [.. result.OfType("alta.session.item")], result.Error);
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

    private sealed record Listed(DateTimeOffset ReadAt, IReadOnlyList<string> Spaces, IReadOnlyList<JsonObject> Items, string? Error);
}
