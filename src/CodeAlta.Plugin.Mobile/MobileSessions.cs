using System.Globalization;
using System.Text.Json.Nodes;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile;

/// <summary>
/// The sessions the phone sees: those of the spaces the plugin is assigned to (Settings &gt; Plugins), read with
/// <c>alta session list</c>, <c>alta session status</c> and <c>alta session events</c>. The archived ones are left out of the
/// list, and read when a search found them. A session of another space is not found, so the phone can neither read it nor
/// act on it.
/// </summary>
internal sealed class MobileSessions(IPluginAltaService alta, IPluginSpaceService spaces, MobileLive live, bool strictSpaces = false)
{
    /// <summary>The sessions of a page when the phone does not say.</summary>
    internal const int DefaultPageSize = 6;

    /// <summary>The most sessions of a page.</summary>
    internal const int MaximumPageSize = 50;

    private const int EventsPerRead = 400;
    private const int MaximumReads = 40;

    /// <summary>The prompts and answers a page of the latest events aims for: many events of a long turn fold into one line.</summary>
    internal const int MessagesPerPage = 20;

    /// <summary>The most reads of a page of the latest events, so that a turn with few messages stays a page.</summary>
    internal const int MaximumPageReads = 5;

    private const string IncludedEvents = "user,assistant,reasoning,tool,host,workflow";
    private const string EventFields = "sequenceNumber,timestamp,kind,content,metadata";
    private const int MaximumSummary = 300;
    private const int MaximumAncestors = 8;
    private static readonly TimeSpan NamesLife = TimeSpan.FromSeconds(30);

    private volatile MobileNames? _names;
    private MobileImages? _images;
    private MobileFiles? _files;

    /// <summary>The images of the timelines the phone sees.</summary>
    internal MobileImages Images => _images ??= new MobileImages(alta, this);

    /// <summary>The files that the answers of the timelines the phone sees link.</summary>
    internal MobileFiles Files => _files ??= new MobileFiles(alta, this);

    /// <summary>The ids of the spaces of the plugin; empty when it is in every space.</summary>
    internal IReadOnlyList<string> Spaces => spaces.GetAssignedSpaces();

    /// <summary>A page of the sessions, the latest activity first.</summary>
    /// <param name="offset">The sessions to skip.</param>
    /// <param name="limit">The sessions of the page.</param>
    /// <param name="projectIds">The projects the phone keeps to, or null or none for every project.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="maximumPageSize">The bounded internal window for a merged machine list; public pages remain small.</param>
    internal async Task<JsonObject> ListAsync(int offset, int limit, IReadOnlyList<string>? projectIds, CancellationToken cancellationToken, int maximumPageSize = MaximumPageSize)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, maximumPageSize);
        var assigned = Spaces;
        var projects = (projectIds ?? []).Where(MobileApi.IsId).Distinct(StringComparer.Ordinal).ToArray();
        var sessions = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? error = null;
        // Each batch supplies enough sessions for the whole page before merging. Fit a dozen GUIDs in the
        // fleet's 512-character option. Keep the single-project command for older machines with small filters.
        var wanted = (offset + limit + 1).ToString(CultureInfo.InvariantCulture);
        var batchSize = strictSpaces && projects.Length <= 16 ? 1 : 12;
        foreach (var space in assigned.Count == 0 ? [null] : assigned.Cast<string?>())
        foreach (var batch in projects.Length == 0 ? [Array.Empty<string>()] : projects.Chunk(batchSize))
        {
            List<string> args = ["session", "list", "--limit", wanted];
            if (batch.Length == 1) args.AddRange(["--project", batch[0]]);
            else if (batch.Length > 1) args.AddRange(["--project-ids", string.Join(',', batch)]);
            if (space is not null) args.AddRange(["--space", space]);
            var result = await MobileAlta.RunLongAsync(alta, args, 3 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
            error ??= result.Error;
            foreach (var item in result.OfType("alta.session.item"))
                if (MobileAlta.Text(item, "sessionId") is { } id && !IsArchived(item) && VisibleSpace(item, assigned) && seen.Add(id)) sessions.Add(item);
        }

        var ordered = sessions.OrderByDescending(LastActivity).ThenBy(static item => MobileAlta.Text(item, "title"), StringComparer.OrdinalIgnoreCase).ToList();
        var names = await NamesAsync(cancellationToken).ConfigureAwait(false);
        var items = ordered.Skip(offset).Take(limit).ToArray();
        var (parents, titles) = await ParentsAsync(ordered, offset + items.Length, items, projects, cancellationToken).ConfigureAwait(false);
        var page = items.Select(item => (JsonNode)Describe(item, names, titles)).ToArray();
        return new JsonObject
        {
            ["sessions"] = new JsonArray(page), ["next"] = offset + page.Length, ["hasMore"] = ordered.Count > offset + page.Length,
            // The parents of its sub-agents that no page gave yet: the phone shows a sub-agent under its parent.
            ["parents"] = new JsonArray([.. parents.Select(item => (JsonNode)Describe(item, names, titles))]),
            ["projects"] = new JsonArray([.. projects.Select(static project => (JsonNode)project)]), ["machine"] = Environment.MachineName, ["error"] = error,
            // The spaces the phone sees; empty when it sees every space.
            ["spaces"] = new JsonArray([.. assigned.Select(space => (JsonNode)names.Space(space))]),
        };
    }

    /// <summary>
    /// The parents, grandparents and further ancestors of the sessions of a page that the pages up to this one do not hold: a
    /// parent is often less recently active than the sub-agents it started, so the phone would have it only pages later. Only
    /// those the phone sees (its spaces, not archived) and of the projects it keeps to are given; the title of every parent
    /// found is kept for the line of a sub-agent shown without it.
    /// </summary>
    private async Task<(List<JsonObject> Parents, Dictionary<string, string?> Titles)> ParentsAsync(List<JsonObject> ordered, int paged,
        IReadOnlyList<JsonObject> items, IReadOnlyList<string> projects, CancellationToken cancellationToken)
    {
        var read = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var item in ordered)
            if (MobileAlta.Text(item, "sessionId") is { } id) read.TryAdd(id, item);
        var held = new HashSet<string>(ordered.Take(paged).Select(static item => MobileAlta.Text(item, "sessionId")!), StringComparer.Ordinal);
        var parents = new List<JsonObject>();
        var titles = new Dictionary<string, string?>(StringComparer.Ordinal);
        IReadOnlyList<JsonObject> children = items;
        for (var depth = 0; depth < MaximumAncestors && children.Count > 0; depth++)
        {
            var wanted = children.Select(static child => MobileAlta.Text(child, "parentSessionId")).OfType<string>().Where(MobileApi.IsId)
                .Where(id => !titles.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
            var missing = wanted.Where(id => !read.ContainsKey(id)).ToArray();
            var found = await Task.WhenAll(missing.Select(id => FindAsync(id, cancellationToken))).ConfigureAwait(false);
            for (var index = 0; index < missing.Length; index++) read[missing[index]] = found[index];
            var next = new List<JsonObject>();
            foreach (var id in wanted)
            {
                if (read[id] is not { } parent) continue;
                titles[id] = MobileAlta.Text(parent, "title");
                if (IsArchived(parent) || held.Contains(id)) continue;
                if (projects.Count > 0 && !projects.Contains(MobileAlta.Text(parent, "projectId") ?? "", StringComparer.Ordinal)) continue;
                held.Add(id);
                parents.Add(parent);
                next.Add(parent);
            }

            children = next;
        }

        return (parents, titles);
    }

    /// <summary>A space as the phone shows it: its id, its name, its color and its icon.</summary>
    internal async Task<JsonObject> SpaceAsync(string spaceId, CancellationToken cancellationToken)
        => (await NamesAsync(cancellationToken).ConfigureAwait(false)).Space(spaceId);

    /// <summary>The names of the projects, by their ids.</summary>
    internal async Task<IReadOnlyDictionary<string, string>> ProjectNamesAsync(CancellationToken cancellationToken)
        => (await NamesAsync(cancellationToken).ConfigureAwait(false)).Projects;

    /// <summary>Sessions of <c>alta session list</c> as the list shows them; <paramref name="parentTitles"/> names the parents of sub-agents.</summary>
    internal async Task<JsonObject[]> DescribeAsync(IEnumerable<JsonObject> items, IReadOnlyDictionary<string, string?> parentTitles, CancellationToken cancellationToken)
    {
        var names = await NamesAsync(cancellationToken).ConfigureAwait(false);
        return [.. items.Select(item => Describe(item, names, parentTitles))];
    }

    /// <summary>The name of a provider, as the desktop shows it; its key when alta names it not.</summary>
    internal async Task<string> ProviderNameAsync(string providerKey, CancellationToken cancellationToken)
        => (await NamesAsync(cancellationToken).ConfigureAwait(false)).Providers.GetValueOrDefault(providerKey) ?? providerKey;

    /// <summary>One session as the list shows it, archived or not, or null when the phone does not see it.</summary>
    internal async Task<JsonObject?> GetAsync(string sessionId, CancellationToken cancellationToken)
    {
        var status = await FindAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return status is null ? null : Describe(status, await NamesAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The status of a session of the spaces of the plugin, archived or not; null for an id that is no session, or a session
    /// of another space.
    /// </summary>
    internal async Task<JsonObject?> FindAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (!MobileApi.IsId(sessionId)) return null;
        var result = await MobileAlta.RunAsync(alta, ["session", "status", sessionId], null, cancellationToken).ConfigureAwait(false);
        if (result.OfType("alta.session.status").FirstOrDefault() is not { } status) return null;
        var assigned = Spaces;
        // A session written before sessions had a space is in every space of its project.
        if (!VisibleSpace(status, assigned)) return null;
        if (assigned.Count > 0 && MobileAlta.Text(status, "spaceId") is null)
        {
            // The status has only the recorded space, not the membership of a legacy session. Ask the same question as the list.
            var listed = await SearchListAsync(assigned, 1, 64 * 1024, [sessionId], cancellationToken).ConfigureAwait(false);
            if (!listed.OfType("alta.session.item").Any(item => MobileAlta.Text(item, "sessionId") == sessionId)) return null;
        }
        // Only a status says what an idle session suggests (a list does not): each read of one gives it to the live state,
        // which pushes it to the phone as it does a suggestion it saw told. Opening a session reads its status.
        live.Adopt(sessionId, MobileAlta.Text(status, "projectId"), MobileAlta.Text(status, "promptSuggestion"));
        return status;
    }

    /// <summary>Whether a session is in the spaces of the phone, by the rule its own read follows.</summary>
    internal bool IsVisible(JsonObject item) => VisibleSpace(item, Spaces);

    private bool VisibleSpace(JsonObject item, IReadOnlyList<string> assigned)
        => assigned.Count == 0 || (MobileAlta.Text(item, "spaceId") is { } space
            ? assigned.Contains(space, StringComparer.OrdinalIgnoreCase) : !strictSpaces);

    /// <summary>Reads all states in the given spaces. An id selection is read from the current catalogue, not a cached listing.</summary>
    internal Task<MobileAltaResult> SearchListAsync(IReadOnlyList<string> assigned, int limit, int maximumBytes, IReadOnlyCollection<string>? ids,
        CancellationToken cancellationToken)
    {
        List<string> args = ["session", "list", "--state", "all"];
        foreach (var space in assigned) args.AddRange(["--space", space]);
        if (ids is not null)
            foreach (var id in ids) args.AddRange(["--id", id]);
        args.AddRange(["--limit", limit.ToString(CultureInfo.InvariantCulture)]);
        return MobileAlta.RunLongAsync(alta, args, maximumBytes, cancellationToken);
    }

    /// <summary>
    /// The timeline of a session after a sequence number, read with <c>alta session events</c> a page at a time, from the
    /// journal the desktop timeline is built from. The text of tool output is left out: the phone shows the calls, and the
    /// images an output gave the model; each event is projected by <see cref="MobileTimeline.Entry"/>.
    /// </summary>
    /// <returns>The events, or null when the phone does not see the session.</returns>
    internal async Task<JsonObject?> EventsAsync(string sessionId, long since, CancellationToken cancellationToken)
    {
        if (await FindAsync(sessionId, cancellationToken).ConfigureAwait(false) is null) return null;
        var events = new JsonArray();
        string? error = null;
        for (var read = 0; read < MaximumReads; read++)
        {
            var result = await MobileAlta.RunAsync(alta, ["session", "events", sessionId, "--since", since.ToString(CultureInfo.InvariantCulture),
                "--limit", EventsPerRead.ToString(CultureInfo.InvariantCulture), "--no-tool-output", "--tool-images", "--include", IncludedEvents,
                "--fields", EventFields], null, cancellationToken).ConfigureAwait(false);
            if (result.Error is not null)
            {
                error = result.Error;
                break;
            }

            var count = 0;
            foreach (var record in result.OfType("alta.session.event"))
            {
                count++;
                var sequence = SequenceOf(record);
                if (sequence > since) since = sequence;
                if (EntryOf(record) is { } entry) events.Add(entry);
            }

            // A read that filled its page, or whose output the host cut, says there may be more after the last one read.
            var more = result.Truncated || count >= EventsPerRead || result.OfType("alta.session.events.summary").Any(static summary => MobileAlta.Flag(summary, "truncated"));
            if (!more || count == 0) break;
        }

        return new JsonObject { ["since"] = since, ["events"] = events, ["error"] = error };
    }

    /// <summary>
    /// A page of the timeline of a session, from its end: the latest events, or those before a sequence number, as
    /// <see cref="EventsAsync"/> gives them. It holds about <see cref="MessagesPerPage"/> messages, and starts on a prompt
    /// when it holds one, so that no page cuts a turn in two unless the turn is longer than a page.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="before">The first sequence number the phone holds; null for the latest events.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The events; <c>since</c>, the last sequence number read; <c>before</c>, the first one of the page, which the next page
    /// asks for; and <c>hasMore</c>, whether events come before it. Null when the phone does not see the session.
    /// </returns>
    internal async Task<JsonObject?> LatestEventsAsync(string sessionId, long? before, CancellationToken cancellationToken)
    {
        if (await FindAsync(sessionId, cancellationToken).ConfigureAwait(false) is null) return null;
        var records = new List<JsonObject>();
        var messages = 0;
        var hasMore = false;
        string? error = null;
        for (var read = 0; read < MaximumPageReads && messages < MessagesPerPage; read++)
        {
            var result = await ReadTailAsync(sessionId, records.Count > 0 ? SequenceOf(records[0]) : before, cancellationToken).ConfigureAwait(false);
            if (result.Error is not null)
            {
                // What this read would have given is still to read: the phone asks again from the same place.
                error = result.Error;
                hasMore = before is not null || records.Count > 0;
                break;
            }

            var page = result.OfType("alta.session.event").ToArray();
            records.InsertRange(0, page);
            messages += page.Count(IsMessage);
            hasMore = page.Length > 0 && result.OfType("alta.session.tail.summary").Any(static summary => MobileAlta.Flag(summary, "truncated"));
            if (!hasMore) break;
        }

        // Back to the messages of a page, then on to the first prompt: what comes before it comes with the next page, whole.
        var since = records.Count > 0 ? SequenceOf(records[^1]) : 0;
        var start = 0;
        for (var (index, counted) = (records.Count - 1, 0); index >= 0; index--)
        {
            if (!IsMessage(records[index]) || ++counted < MessagesPerPage) continue;
            start = index;
            break;
        }

        var prompt = records.FindIndex(start, static record => MobileAlta.Text(record, "kind") == "user.message");
        if (prompt >= 0) start = prompt;
        if (start > 0)
        {
            records.RemoveRange(0, start);
            hasMore = true;
        }

        return new JsonObject
        {
            ["since"] = since, ["before"] = records.Count > 0 ? SequenceOf(records[0]) : before, ["hasMore"] = hasMore,
            ["events"] = new JsonArray([.. records.Select(EntryOf).OfType<JsonNode>()]), ["error"] = error,
        };
    }

    // One read back from a sequence number. The host cuts what is too long at its end, here the latest events of the read, so
    // a read it cut is made again with fewer events: nothing is missed between two pages.
    private async Task<MobileAltaResult> ReadTailAsync(string sessionId, long? before, CancellationToken cancellationToken)
    {
        for (var last = EventsPerRead; ; last /= 2)
        {
            List<string> args = ["session", "tail", sessionId, "--last", last.ToString(CultureInfo.InvariantCulture), "--no-tool-output", "--tool-images", "--include", IncludedEvents, "--fields", EventFields];
            if (before is { } edge) args.AddRange(["--before", edge.ToString(CultureInfo.InvariantCulture)]);
            var result = await MobileAlta.RunAsync(alta, args, null, cancellationToken).ConfigureAwait(false);
            if (!result.Truncated || result.Error is not null) return result;
            if (last == 1) return result with { Error = "An event of this session is too long to read." };
        }
    }

    private static bool IsMessage(JsonObject record) => MobileAlta.Text(record, "kind") is "user.message" or "assistant.message";

    private static long SequenceOf(JsonObject record) => record["sequenceNumber"] is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;

    // An event as the phone gets it; null for what only counts tokens.
    private static JsonObject? EntryOf(JsonObject record)
    {
        var kind = MobileAlta.Text(record, "kind") ?? "";
        return kind is "host.usageupdated" or "host.modelchanged" ? null : MobileTimeline.Entry(record, SequenceOf(record), kind);
    }

    /// <summary>
    /// The text of a user message without the lines that name its files with their paths on this computer
    /// (<c>Local image (title): path</c>, <c>Attached file (title): path</c>), and its files as the phone sees them: a title, a
    /// type and the id of the saved copy (its name, without a folder), which alta lists in the metadata of the message.
    /// </summary>
    internal static (string Text, JsonArray Attachments) WithoutPaths(string text, JsonArray listed)
    {
        var attachments = new JsonArray();
        var lines = new List<string>(text.Split('\n'));
        var removed = false;
        foreach (var item in listed.OfType<JsonObject>())
        {
            if (MobileAlta.Text(item, "title") is not { } title || MobileAlta.Text(item, "id") is not { } id || id.Contains('/') || id.Contains('\\')) continue;
            attachments.Add(new JsonObject { ["title"] = title, ["mediaType"] = MobileAlta.Text(item, "mediaType") ?? "application/octet-stream", ["id"] = id });
            // The last line that names it, as the host writes them.
            for (var index = lines.Count - 1; index >= 0; index--)
            {
                var line = lines[index].AsSpan().TrimEnd('\r');
                var named = line.StartsWith($"Local image ({title}): ", StringComparison.Ordinal) || line.StartsWith("Local image: ", StringComparison.Ordinal)
                    || line.StartsWith($"Attached file ({title}): ", StringComparison.Ordinal) || line.StartsWith($"Attached file ({id}): ", StringComparison.Ordinal);
                if (!named || !(line.EndsWith("/" + id, StringComparison.Ordinal) || line.EndsWith("\\" + id, StringComparison.Ordinal))) continue;
                lines.RemoveAt(index);
                removed = true;
                break;
            }
        }

        return (removed ? string.Join('\n', lines).TrimEnd('\r', '\n') : text, attachments);
    }

    // The names of the projects, the spaces, the models and the agent prompts, read at most every half minute: a page of the
    // list asks for them each time.
    private async Task<MobileNames> NamesAsync(CancellationToken cancellationToken)
    {
        if (_names is { } known && DateTimeOffset.UtcNow - known.ReadAt < NamesLife) return known;
        var projects = MobileAlta.RunAsync(alta, ["project", "list", "--detailed", "--all"], null, cancellationToken);
        var spaceList = MobileAlta.RunAsync(alta, ["space", "list"], null, cancellationToken);
        var models = MobileAlta.RunAsync(alta, ["model", "list", "--detailed"], null, cancellationToken);
        var prompts = MobileAlta.RunAsync(alta, ["prompt", "list"], null, cancellationToken);
        var providers = MobileAlta.RunAsync(alta, ["provider", "list", "--detailed"], null, cancellationToken);
        await Task.WhenAll(projects, spaceList, models, prompts, providers).ConfigureAwait(false);
        var names = new MobileNames(DateTimeOffset.UtcNow);
        foreach (var project in (await projects.ConfigureAwait(false)).OfType("alta.project.item"))
            if (MobileAlta.Text(project, "projectId") is { } id) names.Projects[id] = MobileAlta.Text(project, "displayName") ?? MobileAlta.Text(project, "name") ?? MobileAlta.Text(project, "slug") ?? id;
        foreach (var space in (await spaceList.ConfigureAwait(false)).OfType("alta.space.item"))
            if (MobileAlta.Text(space, "id") is { } id) names.Spaces[id] = space;
        foreach (var model in (await models.ConfigureAwait(false)).OfType("alta.model.item"))
        {
            if (MobileAlta.Text(model, "providerKey") is not { } provider) continue;
            if (MobileAlta.Text(model, "provider") is { } providerName) names.Providers[provider] = providerName;
            if (MobileAlta.Text(model, "modelId") is { } modelId) names.Models[(provider, modelId)] = MobileAlta.Text(model, "displayName") ?? modelId;
        }

        // A provider is named as the window names it; the provider of a model record is its configured name, or its key.
        foreach (var provider in (await providers.ConfigureAwait(false)).OfType("alta.provider.item"))
            if (MobileAlta.Text(provider, "providerKey") is { } key && MobileAlta.Text(provider, "displayName") is { } name) names.Providers[key] = name;

        foreach (var prompt in (await prompts.ConfigureAwait(false)).OfType("alta.prompt"))
            if (MobileAlta.Text(prompt, "promptId") is { } id) names.Prompts[id] = MobileAlta.Text(prompt, "name") ?? id;
        return _names = names;
    }

    private JsonObject Describe(JsonObject item, MobileNames names, IReadOnlyDictionary<string, string?>? parentTitles = null)
    {
        var parentId = MobileAlta.Text(item, "parentSessionId");
        var id = MobileAlta.Text(item, "sessionId")!;
        var projectId = MobileAlta.Text(item, "projectId");
        var at = LastActivity(item);
        var selection = item["modelSelection"] as JsonObject;
        var provider = MobileAlta.Text(selection, "providerKey") ?? MobileAlta.Text(item, "providerKey");
        var model = MobileAlta.Text(selection, "modelId");
        var agent = MobileAlta.Text(selection, "agentPromptId") ?? MobileAlta.Text(item, "agentPromptId");
        var session = new JsonObject
        {
            ["id"] = id,
            ["title"] = MobileAlta.Text(item, "title"),
            ["projectId"] = projectId,
            ["project"] = projectId is not null && names.Projects.TryGetValue(projectId, out var projectName) ? projectName : null,
            ["space"] = names.Space(MobileAlta.Text(item, "spaceId") ?? "default"),
            // What the session runs on, as the composer of the desktop says it.
            ["model"] = provider is null ? null : new JsonObject
            {
                ["provider"] = provider, ["providerName"] = names.Providers.GetValueOrDefault(provider) ?? provider,
                ["id"] = model, ["name"] = model is null ? null : names.Models.GetValueOrDefault((provider, model)) ?? model,
                ["reasoning"] = MobileAlta.Text(selection, "reasoningEffort"),
            },
            ["agent"] = agent is null ? null : new JsonObject { ["id"] = agent, ["name"] = names.Prompts.GetValueOrDefault(agent) ?? agent },
            // The last folder of the path, whatever the system that wrote it.
            ["worktree"] = MobileAlta.Text(item, "worktreeDirectory") is { } worktree ? worktree.TrimEnd('\\', '/').Split('\\', '/')[^1] : null,
            ["parentId"] = parentId,
            ["parentMachineId"] = MobileAlta.Text(item, "parentMachineId"),
            // The title of the parent, which a sub-agent shown without it names.
            ["parentTitle"] = parentId is not null && parentTitles?.GetValueOrDefault(parentId) is { } parentTitle ? parentTitle : null,
            ["summary"] = PlainSummary(MobileAlta.Text(item, "latestSummary")),
            ["lastActivity"] = at == DateTimeOffset.MinValue ? null : at.ToString("O", CultureInfo.InvariantCulture),
            // What the plugin saw of the session since it started; else what alta says of it now.
            ["live"] = live.Describe(id) ?? live.Quiet(id, projectId, MobileAlta.Flag(item, "isRunning")),
        };
        // Only an archived session says it: the phone reads it, and offers to restore it in place of the prompt.
        if (IsArchived(item)) session["archived"] = true;
        return session;
    }

    // The names the list shows, as alta gave them at one time.
    private sealed class MobileNames(DateTimeOffset readAt)
    {
        internal DateTimeOffset ReadAt { get; } = readAt;

        internal Dictionary<string, string> Projects { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal Dictionary<string, JsonObject> Spaces { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal Dictionary<string, string> Providers { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal Dictionary<(string Provider, string Model), string> Models { get; } = [];

        internal Dictionary<string, string> Prompts { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal JsonObject Space(string id)
        {
            Spaces.TryGetValue(id, out var space);
            return new JsonObject
            {
                ["id"] = id, ["name"] = MobileAlta.Text(space, "name") ?? id, ["color"] = MobileAlta.Text(space, "color"), ["icon"] = MobileAlta.Text(space, "icon"),
            };
        }
    }

    // The summary as one line of plain text: a row shows it in a line, without the marks of its Markdown.
    internal static string? PlainSummary(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        // The prose only: the lines of a code block are left out with its fences.
        var prose = new List<string>();
        var inCode = false;
        foreach (var line in markdown.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("```", StringComparison.Ordinal)) inCode = !inCode;
            else if (!inCode && MobileActivity.PlainLine(line) is { Length: > 0 } plain) prose.Add(plain);
        }

        var text = string.Join(' ', prose);
        if (text.Length == 0) return null;
        return text.Length <= MaximumSummary ? text : text[..(MaximumSummary - 1)] + "…";
    }

    /// <summary>Whether a session of <c>alta session list</c> or <c>alta session status</c> is archived.</summary>
    internal static bool IsArchived(JsonObject item)
        => string.Equals(MobileAlta.Text(item, "state"), "archived", StringComparison.OrdinalIgnoreCase)
           || string.Equals(MobileAlta.Text(item, "status"), "archived", StringComparison.OrdinalIgnoreCase);

    /// <summary>When a session was last active; <see cref="DateTimeOffset.MinValue"/> when it does not say.</summary>
    internal static DateTimeOffset LastActivity(JsonObject item)
    {
        foreach (var name in (string[])["lastActiveAt", "updatedAt", "createdAt"])
            if (MobileAlta.Text(item, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                return at;
        return DateTimeOffset.MinValue;
    }
}
