using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace CodeAlta.Plugin.Mobile;

// The work items of the phone: the tasks and the plans of the projects of the spaces of the plugin, on this computer, read
// and changed with `alta task` and `alta plan` as the agents of the desktop do. An item of a project the phone does not see
// is refused as unknown, in every method: the page never decides what the phone may reach.
internal sealed partial class MobileApi
{
    /// <summary>The most items one list holds.</summary>
    internal const int MaximumWorkItems = 500;

    private const int MaximumWorkItemBytes = 2 * 1024 * 1024;

    // The projects read at a time: each is two commands.
    private const int ProjectsAtATime = 4;

    /// <summary>
    /// The tasks and the plans that are not closed, of the projects the phone keeps to (none: every project it sees). Each says
    /// what tells it apart: its kind, its status, its project, its tags, and the session that carries it out.
    /// </summary>
    /// <param name="projectIds">The projects the phone keeps to (the first <see cref="MobileSessions.MaximumProjects"/>), or null or none for every project.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal Task<JsonObject> WorkItemsAsync(IReadOnlyList<string>? projectIds, CancellationToken cancellationToken)
        => WorkItemsAsync(projectIds, closed: false, cancellationToken);

    /// <summary>
    /// The open or closed tasks and plans of the projects the phone keeps to (none: every project it sees), with the count of
    /// every stage so the phone can switch between them without closed items crowding out the open list.
    /// </summary>
    /// <param name="projectIds">The projects the phone keeps to (the first <see cref="MobileSessions.MaximumProjects"/>), or null or none for every project.</param>
    /// <param name="closed">True to return the closed items (done plans, and kept done or dismissed tasks); false for the open ones.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal async Task<JsonObject> WorkItemsAsync(IReadOnlyList<string>? projectIds, bool closed, CancellationToken cancellationToken)
    {
        var (projects, error) = await ReadProjectsAsync(cancellationToken).ConfigureAwait(false);
        var kept = (projectIds ?? []).Where(IsId).Distinct(StringComparer.OrdinalIgnoreCase).Take(MobileSessions.MaximumProjects).ToArray();
        var listed = projects.Where(project => kept.Length == 0 || kept.Contains(project.Id, StringComparer.OrdinalIgnoreCase)).ToArray();
        var read = new List<(MobileProject Project, string Kind, JsonObject Record)>();
        var plansFolders = new JsonObject();
        foreach (var batch in listed.Chunk(ProjectsAtATime))
        {
            foreach (var (project, tasks, plans) in await Task.WhenAll(batch.Select(ReadAsync)).ConfigureAwait(false))
            {
                error ??= tasks.Error ?? plans.Error ?? (tasks.Truncated || plans.Truncated ? $"The work items of {project.Name} were not all read." : null);
                read.AddRange(tasks.OfType("alta.task").Select(record => (project, "task", record)));
                read.AddRange(plans.OfType("alta.plan").Select(record => (project, "plan", record)));
                if (MobileAlta.Text(plans.OfType("alta.plan.summary").FirstOrDefault(), "plansFolder") is { Length: > 0 } folder)
                {
                    plansFolders[project.Id] = folder;
                }
            }
        }

        // What a command answered for another project than the one asked is not the phone's.
        read.RemoveAll(static entry => !IsWorkItemId(MobileAlta.Text(entry.Record, "id"))
            || !string.Equals(MobileAlta.Text(entry.Record, "projectId"), entry.Project.Id, StringComparison.OrdinalIgnoreCase));

        // Open and closed items are capped separately so closed items never push open ones out of the list.
        var open = new List<(MobileProject Project, string Kind, JsonObject Record)>();
        var closedItems = new List<(MobileProject Project, string Kind, JsonObject Record)>();
        foreach (var entry in read)
        {
            if (IsClosedWorkItem(entry.Kind, entry.Record)) closedItems.Add(entry);
            else open.Add(entry);
        }

        var source = closed ? closedItems : open;
        var truncated = source.Count > MaximumWorkItems;
        var selected = truncated ? [.. source.Order(NewestFirstComparer).Take(MaximumWorkItems)] : source;

        // Check runners for every item returned and, when open items were not all selected, for open items whose stage depends on a runner.
        var runnerIds = selected.Select(static entry => MobileAlta.Text(entry.Record, "sessionId"));
        if (closed || truncated)
        {
            runnerIds = runnerIds.Concat(open.Where(static entry => NeedsRunnerForStage(entry.Kind, entry.Record))
                .Select(static entry => MobileAlta.Text(entry.Record, "sessionId")));
        }

        var runners = await RunnersAsync(runnerIds, cancellationToken).ConfigureAwait(false);
        int todo = 0, running = 0, later = 0;
        foreach (var entry in open)
        {
            switch (StageOf(entry.Kind, entry.Record, runners))
            {
                case "running": running++; break;
                case "later": later++; break;
                default: todo++; break;
            }
        }

        return new JsonObject
        {
            ["items"] = new JsonArray([.. selected.Select(entry => (JsonNode)DescribeWorkItem(entry.Project, entry.Kind, entry.Record, runners))]),
            ["counts"] = new JsonObject { ["todo"] = todo, ["running"] = running, ["later"] = later, ["closed"] = closedItems.Count },
            ["projects"] = new JsonArray([.. kept.Select(static project => (JsonNode)project)]), ["plansFolders"] = plansFolders, ["truncated"] = truncated, ["error"] = error,
        };

        async Task<(MobileProject Project, MobileAltaResult Tasks, MobileAltaResult Plans)> ReadAsync(MobileProject project)
        {
            var listedTasks = MobileAlta.RunLongAsync(alta, ["task", "list", "--project", project.Id, "--status", "all"], MaximumWorkItemBytes, cancellationToken);
            var listedPlans = MobileAlta.RunLongAsync(alta, ["plan", "list", "--project", project.Id, "--status", "all"], MaximumWorkItemBytes, cancellationToken);
            return (project, await listedTasks.ConfigureAwait(false), await listedPlans.ConfigureAwait(false));
        }
    }

    /// <summary>One task or plan, with its Markdown.</summary>
    /// <returns>The item, or null when the phone does not see its project or the project has no such item.</returns>
    internal async Task<JsonObject?> WorkItemAsync(string projectId, string kind, string id, CancellationToken cancellationToken)
    {
        if (await ReadWorkItemAsync(projectId, kind, id, cancellationToken).ConfigureAwait(false) is not { } shown) return null;
        return new JsonObject
        {
            ["item"] = await DescribeWorkItemAsync(shown.Project, kind, shown.Record, cancellationToken).ConfigureAwait(false),
            ["markdown"] = MobileAlta.Text(shown.Record, "markdown") ?? "", ["truncated"] = MobileAlta.Flag(shown.Record, "truncated"), ["error"] = null,
        };
    }

    /// <summary>
    /// Does what the Work items tab of the desktop does to an item: <c>{ action }</c>, for a task <c>later</c>, <c>reopen</c>,
    /// <c>complete</c> or <c>dismiss</c>, for a plan <c>ready</c>, <c>complete</c> or <c>reopen</c>.
    /// </summary>
    /// <returns>Whether it was done, and the item as it is now (none when its file is gone); null when the phone does not see the item.</returns>
    internal async Task<JsonObject?> ActOnWorkItemAsync(string projectId, string kind, string id, JsonObject body, CancellationToken cancellationToken)
    {
        var action = MobileAlta.Text(body, "action");
        var known = kind == "task" ? action is "later" or "reopen" or "complete" or "dismiss" : action is "ready" or "complete" or "reopen";
        if (await ReadWorkItemAsync(projectId, kind, id, cancellationToken).ConfigureAwait(false) is not { } shown) return null;
        if (!known) return new JsonObject { ["ok"] = false, ["error"] = "Unknown action." };
        var itemId = MobileAlta.Text(shown.Record, "id")!;
        string[] command = kind == "task" ? ["task", action!, itemId, "--project", shown.Project.Id]
            : ["plan", "status", itemId, action == "complete" ? "done" : "approved", "--project", shown.Project.Id];
        // Not tied to the request: a phone that gives up must not leave the change half way.
        var result = await MobileAlta.RunAsync(alta, command, null, CancellationToken.None).ConfigureAwait(false);
        if (result.Error is not null) return new JsonObject { ["ok"] = false, ["error"] = result.Error };
        // A task that is done or dismissed, and a plan that is done, are deleted unless the settings keep them.
        var after = await ReadWorkItemAsync(shown.Project.Id, kind, itemId, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true, ["error"] = null,
            ["item"] = after is null ? null : await DescribeWorkItemAsync(after.Value.Project, kind, after.Value.Record, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// Starts an item in a new session of its project, with the model, the effort, the agent prompt, the permission mode and
    /// the worktree chosen on the phone (as <see cref="CreateAsync(MobilePromptBody, CancellationToken)"/> takes them), then gives
    /// it the item with <c>alta task give</c> or <c>alta plan give</c>: the prompt of a start from the desktop.
    /// </summary>
    /// <returns>The session, with what kept the item from being given to it; null when the phone does not see the item.</returns>
    internal async Task<JsonObject?> StartWorkItemAsync(string projectId, string kind, string id, JsonObject body, CancellationToken cancellationToken)
    {
        if (InvalidTierOption(body)) return Error("Invalid tier name.");
        // The item, in its project as the phone sees it: what one start of it is told apart by.
        if (await ReadWorkItemAsync(projectId, kind, id, cancellationToken).ConfigureAwait(false) is not { } named) return null;
        var itemId = MobileAlta.Text(named.Record, "id")!;
        var start = $"{named.Project.Id}\n{kind}\n{itemId}";
        // One start of an item at a time, from here until it succeeded or failed: another one meanwhile starts nothing.
        if (!_workStarts.TryAdd(start, 0)) return Error("It is being started.");
        var giving = false;
        try
        {
            // Read again, now that no other start runs: one that just ended gave the item to its session. Everything is checked
            // before the session is created, so that a refusal leaves no empty session behind.
            if (await ReadWorkItemAsync(named.Project.Id, kind, itemId, cancellationToken).ConfigureAwait(false) is not { } shown) return null;
            var item = await DescribeWorkItemAsync(shown.Project, kind, shown.Record, cancellationToken).ConfigureAwait(false);
            if ((string?)item["stage"] is "running") return Error("A session already carries it out.");
            if ((string?)item["stage"] is "closed") return Error("It is closed: reopen it first.");

            var (sessionId, createError) = await CreateSessionAsync(shown.Project, body).ConfigureAwait(false);
            if (sessionId is null) return Error(createError!);
            // Not tied to the request, as a prompt: the phone stops waiting for a command that takes long, and the start goes on.
            // Its end, whatever it is, is what lets the item be started again: by then alta recorded the session, or gave nothing.
            var give = MobileAlta.RunAsync(alta, [kind, "give", itemId, "--project", shown.Project.Id, "--session", sessionId], null, CancellationToken.None);
            giving = true;
            _ = give.ContinueWith(static (ended, state) =>
            {
                var (starts, started) = ((ConcurrentDictionary<string, byte>, string))state!;
                starts.TryRemove(started, out byte _);
                // What it failed with was told to the phone that waited, or to nobody.
                _ = ended.Exception;
            }, (_workStarts, start), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var given = await WithinPatienceAsync(give).ConfigureAwait(false);
            if (given is null) return new JsonObject { ["id"] = sessionId, ["pending"] = true, ["error"] = null };
            // The session has the item, and alta may say that the file of the item could not be written.
            var warning = MobileAlta.Text(given.OfType($"alta.{kind}.given").FirstOrDefault(), "warning");
            return new JsonObject { ["id"] = sessionId, ["sendError"] = given.Error, ["warning"] = warning, ["error"] = null };
        }
        finally
        {
            // A start that ended before anything was given: refused, or its session not created.
            if (!giving) _workStarts.TryRemove(start, out _);
        }
    }

    // An item of a project the phone sees, as `show` gives it; null for a project of another space, or one that has no such item.
    // The phone names an item by the id its list gave: alta answers it with that item or with none (it resolves no reference
    // for the phone), and an answer for another id is not the item.
    private async Task<(MobileProject Project, JsonObject Record)?> ReadWorkItemAsync(string projectId, string kind, string id, CancellationToken cancellationToken)
    {
        if (kind is not ("task" or "plan") || !IsWorkItemId(id) || !IsId(projectId)) return null;
        var (projects, _) = await ReadProjectsAsync(cancellationToken).ConfigureAwait(false);
        if (projects.FirstOrDefault(known => string.Equals(known.Id, projectId, StringComparison.OrdinalIgnoreCase)) is not { } project) return null;
        var result = await MobileAlta.RunLongAsync(alta, [kind, "show", id, "--project", project.Id], MaximumWorkItemBytes, cancellationToken).ConfigureAwait(false);
        var record = result.OfType("alta." + kind).FirstOrDefault();
        return record is not null && string.Equals(MobileAlta.Text(record, "id"), id, StringComparison.Ordinal)
            && string.Equals(MobileAlta.Text(record, "projectId"), project.Id, StringComparison.OrdinalIgnoreCase) ? (project, record) : null;
    }

    /// <summary>Whether a text is the id of a task or a plan: the name of a file, never a path.</summary>
    internal static bool IsWorkItemId(string? value) => IsId(value) && value!.AsSpan().IndexOfAny('/', '\\') < 0 && value is not ("." or "..");

    private async Task<JsonObject> DescribeWorkItemAsync(MobileProject project, string kind, JsonObject record, CancellationToken cancellationToken)
        => DescribeWorkItem(project, kind, record, await RunnersAsync([MobileAlta.Text(record, "sessionId")], cancellationToken).ConfigureAwait(false));

    // The sessions that carry items out: whether each is still there (the link to a session that was deleted says nothing),
    // and its title when the phone sees it. Every one is asked about, so that an item is in the list where it is when opened.
    private async Task<Dictionary<string, (bool Exists, string? Title, bool Visible)>> RunnersAsync(IEnumerable<string?> ids, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, (bool Exists, string? Title, bool Visible)>(StringComparer.Ordinal);
        foreach (var batch in ids.OfType<string>().Where(IsId).Distinct(StringComparer.Ordinal).Chunk(ProjectsAtATime))
        {
            foreach (var (id, runner) in await Task.WhenAll(batch.Select(ReadAsync)).ConfigureAwait(false)) found[id] = runner;
        }

        return found;

        async Task<(string Id, (bool Exists, string? Title, bool Visible) Runner)> ReadAsync(string id)
        {
            if (await sessions.FindAsync(id, cancellationToken).ConfigureAwait(false) is { } visible) return (id, (true, MobileAlta.Text(visible, "title"), true));
            // A session of another space carries the item out all the same: the phone says so, and does not link it.
            var status = await MobileAlta.RunAsync(alta, ["session", "status", id], null, cancellationToken).ConfigureAwait(false);
            return (id, (status.OfType("alta.session.status").Any(), null, false));
        }
    }

    private static readonly Comparer<(MobileProject Project, string Kind, JsonObject Record)> NewestFirstComparer = Comparer<(MobileProject Project, string Kind, JsonObject Record)>.Create(static (left, right) =>
    {
        var leftCreated = MobileAlta.Text(left.Record, "created");
        var rightCreated = MobileAlta.Text(right.Record, "created");
        var byDate = leftCreated is not null && rightCreated is not null
            ? string.CompareOrdinal(rightCreated, leftCreated)
            : leftCreated is not null ? -1 : rightCreated is not null ? 1 : 0;
        if (byDate != 0) return byDate;
        var leftTitle = MobileAlta.Text(left.Record, "title") ?? MobileAlta.Text(left.Record, "id") ?? "";
        var rightTitle = MobileAlta.Text(right.Record, "title") ?? MobileAlta.Text(right.Record, "id") ?? "";
        return string.Compare(leftTitle, rightTitle, StringComparison.OrdinalIgnoreCase);
    });

    private static bool IsClosedWorkItem(string kind, JsonObject record)
    {
        var status = MobileAlta.Text(record, "status");
        return kind == "task" ? status is "done" or "dismissed" : status == "done";
    }

    private static bool NeedsRunnerForStage(string kind, JsonObject record)
    {
        var status = MobileAlta.Text(record, "status");
        return kind == "task"
            ? status is not ("done" or "dismissed" or "later")
            : status is not ("done" or "in-progress");
    }

    private static string StageOf(string kind, JsonObject record, IReadOnlyDictionary<string, (bool Exists, string? Title, bool Visible)> runners)
    {
        var runner = MobileAlta.Text(record, "sessionId");
        var known = runner is not null && runners.TryGetValue(runner, out var asked) ? asked : default;
        var listed = MobileAlta.Text(record, "status") ?? (kind == "task" ? "pending" : "draft");
        var status = kind == "task" && listed == "in-progress" ? "pending" : listed;
        return StageOf(kind, status, known.Exists);
    }

    private static string StageOf(string kind, string status, bool runnerExists)
        => kind == "task"
            ? status switch { "done" or "dismissed" => "closed", "later" => "later", _ => runnerExists ? "running" : "todo" }
            : status == "done" ? "closed" : runnerExists || status == "in-progress" ? "running" : "todo";

    // An item as the phone shows it. Its stage is the one of the desktop: a task waits (todo), is carried out by a session that
    // is still there (running), is set aside (later) or closed; a plan whose file says it is in progress is, whoever carries it out.
    private static JsonObject DescribeWorkItem(MobileProject project, string kind, JsonObject record, IReadOnlyDictionary<string, (bool Exists, string? Title, bool Visible)> runners)
    {
        var runner = MobileAlta.Text(record, "sessionId");
        // A runner that is no session id was not asked about: it carries nothing out.
        var known = runner is not null && runners.TryGetValue(runner, out var asked) ? asked : default;
        var listed = MobileAlta.Text(record, "status") ?? (kind == "task" ? "pending" : "draft");
        // alta says of a task that a session does that it is in progress: its file says pending.
        var status = kind == "task" && listed == "in-progress" ? "pending" : listed;
        var stage = StageOf(kind, status, known.Exists);
        var id = MobileAlta.Text(record, "id")!;
        return new JsonObject
        {
            ["projectId"] = project.Id, ["project"] = project.Name, ["kind"] = kind, ["id"] = id, ["shortId"] = MobileAlta.Text(record, "shortId"),
            ["title"] = MobileAlta.Text(record, "title") ?? id, ["summary"] = MobileAlta.Text(record, "summary"),
            // Why a task exists: gap, problem or improvement.
            ["category"] = kind == "task" ? MobileAlta.Text(record, "kind") : null,
            ["status"] = status, ["statusText"] = MobileAlta.Text(record, "statusText"), ["stage"] = stage, ["tags"] = Strings(record["tags"]),
            ["created"] = MobileAlta.Text(record, "created"), ["file"] = MobileAlta.Text(record, "file"),
            ["session"] = known.Exists && known.Visible ? new JsonObject { ["id"] = runner, ["title"] = known.Title } : null,
        };
    }
}
