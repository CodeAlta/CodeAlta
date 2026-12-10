using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.CommandLine;

namespace CodeAlta.LiveTool;

// The `alta task` and `alta plan` commands: the follow-up tasks and the plans of a project, which are files
// under its `.alta/tasks/` and `.alta/plans/` folders.
internal sealed partial class BuiltInAltaCommandContributor
{
    /// <summary>The most characters of the Markdown one <c>show</c> returns.</summary>
    internal const int MaximumWorkItemMarkdown = 48 * 1024;

    private static readonly AltaCommandPolicy[] WorkItemPolicies =
    [
        Read("task list"),
        Read("task show"),
        Mutating("task create"),
        Mutating("task start"),
        Mutating("task complete"),
        Mutating("task later"),
        Mutating("task reopen"),
        Mutating("task dismiss"),
        Mutating("task remove"),
        Mutating("task give"),
        Mutating("task tag"),
        Read("tag list"),
        Mutating("tag matches"),
        Mutating("tag propose"),
        Read("plan list"),
        Read("plan show"),
        Mutating("plan status"),
        Mutating("plan remove"),
        Mutating("plan give"),
    ];

    private static Command CreateTaskCommand(AltaCommandContext context)
    {
        var group = Group("task", "Use the follow-up tasks of a project: pieces of work proposed to the user, kept as files under `.alta/tasks/`.");
        group.Add(CreateTaskListCommand(context));
        group.Add(CreateTaskShowCommand(context));
        group.Add(CreateTaskCreateCommand(context));
        group.Add(CreateTaskChangeCommand(context, "start", "Say that this session now does a task. It then shows as in progress, with this session."));
        group.Add(CreateTaskChangeCommand(context, "complete", "Mark a task as done, once the work is implemented and verified."));
        group.Add(CreateTaskChangeCommand(context, "later", "Set a task aside for later: it stays, out of the list of what waits for a decision."));
        group.Add(CreateTaskChangeCommand(context, "reopen", "Put a task back among the ones that wait for a decision."));
        group.Add(CreateTaskChangeCommand(context, "dismiss", "Dismiss a task that is not worth doing."));
        group.Add(CreateTaskChangeCommand(context, "remove", "Delete the file of a task."));
        group.Add(CreateWorkItemGiveCommand(context, WorkItemKinds.Task));
        group.Add(CreateTaskTagCommand(context));
        AddHelpText(
            group,
            "A task is one specific piece of work, separate from what the session was asked: a real gap, a problem or an improvement found on the way. The user sees a proposed task at once, as a card in the session that proposed it, and decides: start it in a new worktree, in this session or in a new session, keep it for later, or dismiss it.",
            "Propose a task only for something concrete that you verified and that is outside the current request. What belongs to the current request is done, not proposed. Look at `alta task list` first: do not propose what is already there. A session has at most a few open proposals.",
            "A task is not a plan: a plan (`alta plan`) describes how a larger piece of work will be done, for review before it starts.",
            "The commands use the project of the calling session; `--project` names another one. A completed or dismissed task is deleted, or kept, for good or for some days, when the user chose so in the settings.",
            "A task can have tags, which the user chose to organize the tasks of the project (`alta tag list`). Give a new task the tags whose description fits it, or whose name clearly does when the tag has none, with `--tag`; never invent one.",
            "A task has a short id: the four characters that end its id, such as `p53b` in `2026-11-08-fix-the-parser-p53b`. The commands take it as well as the id, and the user finds the task by it in the list of tasks and in the conversation. When you mention a task to the user, write its short id in code: `p53b`.",
            "Examples: `alta task list`; `alta task create --title \"Make the locator test pass on Windows\" --kind problem --summary \"...\" --stdin`; `alta task complete <task-id>`.");
        return group;
    }

    private static Command CreateTaskListCommand(AltaCommandContext context)
    {
        string? project = null;
        string? status = null;
        string? tag = null;
        var all = false;
        var command = Leaf("list", "List the tasks of a project: id, short id, title, kind, status, tags, and the session that does it.");
        command.Add("project=", "Project id, slug or path. Defaults to the project of the calling session, then to the cwd.", value => project = value);
        command.Add("all", "The tasks of every project.", value => all = value is not null);
        command.Add("status=", "`open` (default: pending, later and in progress), `pending`, `later`, `in-progress`, `done`, `dismissed` or `all`.", value => status = value);
        command.Add("tag=", "Only the tasks that have this tag.", value => tag = value);
        command.Add(async (_, _) => await HandleWorkItemListAsync(context, WorkItemKinds.Task, project, all, status, tag).ConfigureAwait(false));
        return command;
    }

    private static Command CreateTaskShowCommand(AltaCommandContext context)
    {
        string? id = null;
        string? project = null;
        var command = Leaf("show", "Show one task with its description.");
        command.Add("<task-id>", "Task id or short id from `alta task list`.", value => id = value);
        command.Add("project=", "Project id, slug or path. Defaults to the project of the calling session.", value => project = value);
        command.Add(async (_, _) => await HandleWorkItemShowAsync(context, WorkItemKinds.Task, project, id).ConfigureAwait(false));
        return command;
    }

    private static Command CreateTaskCreateCommand(AltaCommandContext context)
    {
        var options = new TaskCreateOptions();
        var command = Leaf("create", "Propose a follow-up task to the user. It is written under `.alta/tasks/` and shown at once in the session.");
        command.Add("title=", "What the task is, as an action in one line. Required.", value => options.Title = value);
        command.Add("kind=", "`gap` (something missing), `problem` (something wrong) or `improvement` (default).", value => options.Kind = value);
        command.Add("summary=", "One or two sentences for the card: what and why, without the details.", value => options.Summary = value);
        command.Add("content=", "The description. Prefer --stdin for several lines.", value => options.Content = value);
        command.Add("stdin", "Read the description from stdin.", value => options.UseStdin = value is not null);
        command.Add("tag=", "A tag of the project (`alta tag list`) whose description fits the task. Repeat it for several.", value => { if (value is not null) options.Tags.Add(value); });
        command.Add("project=", "The project the task belongs to, the one whose files it changes: id, slug or path. Defaults to the project of the calling session.", value => options.Project = value);
        command.Add(async (_, _) => await HandleTaskCreateAsync(context, options).ConfigureAwait(false));
        AddHelpText(
            command,
            "Write the description in Markdown for someone who was not there: `## Why` (what you saw, with the file and line or the command output that shows it), `## What to do` (the change, concretely) and `## Where` (the files or the area). Keep it short: a task is small enough to do in one sitting.",
            "A task for another project than the one of the calling session is created there with `--project`: the user sees it in the session that proposed it, and it is started in the project it belongs to.",
            "Example: `alta task create --title \"Report the provider error in the model list\" --kind gap --summary \"The model list shows nothing when a provider fails; it should say why.\" --stdin`.");
        return command;
    }

    private static Command CreateTaskChangeCommand(AltaCommandContext context, string name, string description)
    {
        string? id = null;
        string? project = null;
        var command = Leaf(name, description);
        command.Add("<task-id>", "Task id or short id from `alta task list`.", value => id = value);
        command.Add("project=", "Project id, slug or path. Defaults to the project of the calling session.", value => project = value);
        command.Add(async (_, _) => await HandleTaskChangeAsync(context, name, project, id).ConfigureAwait(false));
        return command;
    }

    private static Command CreateWorkItemGiveCommand(AltaCommandContext context, string kind)
    {
        string? id = null;
        string? project = null;
        string? session = null;
        var command = Leaf("give", $"Give a {kind} to another session of its project: the session is sent the {kind} as a prompt and shows as the one that carries it out.");
        command.Add($"<{kind}-id>", kind == WorkItemKinds.Task ? "Task id or short id from `alta task list`." : "Plan id from `alta plan list`.", value => id = value);
        command.Add("session=", $"The session that carries the {kind} out. Required.", value => session = value);
        command.Add("project=", "Project id, slug or path. Defaults to the project of the calling session.", value => project = value);
        command.Add(async (_, _) => await HandleWorkItemGiveAsync(context, kind, project, id, session).ConfigureAwait(false));
        AddHelpText(
            command,
            $"The prompt is the one a start from the Work items tab sends. A session that works takes it once it is idle, and a session nobody named takes the title of the {kind}.",
            $"The command returns once the prompt is handed over, not when the {kind} is done.",
            $"Example: `alta {kind} give <{kind}-id> --session <session-id>`.");
        return command;
    }

    private static Command CreatePlanCommand(AltaCommandContext context)
    {
        var group = Group("plan", "Use the plans of a project: Markdown files under its plans folder (`.alta/plans/` by default) that say how a piece of work will be done.");
        string? project = null;
        string? status = null;
        var all = false;
        var list = Leaf("list", "List the plans of a project: id, title, status, and the session that carries it out.");
        list.Add("project=", "Project id, slug or path. Defaults to the project of the calling session, then to the cwd.", value => project = value);
        list.Add("all", "The plans of every project.", value => all = value is not null);
        list.Add("status=", "`open` (default: every plan that is not done), `draft`, `approved`, `in-progress`, `blocked`, `done` or `all`.", value => status = value);
        list.Add(async (_, _) => await HandleWorkItemListAsync(context, WorkItemKinds.Plan, project, all, status, tag: null).ConfigureAwait(false));
        group.Add(list);

        string? shownId = null;
        string? shownProject = null;
        var show = Leaf("show", "Show one plan with its text.");
        show.Add("<plan-id>", "Plan id from `alta plan list`: the name of its file without `.md`.", value => shownId = value);
        show.Add("project=", "Project id, slug or path. Defaults to the project of the calling session.", value => shownProject = value);
        show.Add(async (_, _) => await HandleWorkItemShowAsync(context, WorkItemKinds.Plan, shownProject, shownId).ConfigureAwait(false));
        group.Add(show);

        string? changedId = null;
        string? changedStatus = null;
        string? changedProject = null;
        var change = Leaf("status", "Set the status of a plan: `draft`, `approved`, `in-progress`, `done` or `blocked`.");
        change.Add("<plan-id>", "Plan id from `alta plan list`.", value => changedId = value);
        change.Add("<status>", "The new status.", value => changedStatus = value);
        change.Add("project=", "Project id, slug or path. Defaults to the project of the calling session.", value => changedProject = value);
        change.Add(async (_, _) => await HandlePlanStatusAsync(context, changedProject, changedId, changedStatus).ConfigureAwait(false));
        AddHelpText(
            change,
            "`approved` is set once the user approved the plan: the session then shows it as a card, and the user chooses where it is carried out (a new worktree, this session, a new session) or keeps it for later. Do not start the work yourself after setting it.",
            "`in-progress` says this session carries the plan out; `done` that everything in it is implemented and verified. A plan that is done is kept, or deleted when the user chose so in the settings: set `done` last, after the final update of the file.");
        group.Add(change);

        string? removedId = null;
        string? removedProject = null;
        var remove = Leaf("remove", "Delete the file of a plan.");
        remove.Add("<plan-id>", "Plan id from `alta plan list`.", value => removedId = value);
        remove.Add("project=", "Project id, slug or path. Defaults to the project of the calling session.", value => removedProject = value);
        remove.Add(async (_, _) => await HandlePlanRemoveAsync(context, removedProject, removedId).ConfigureAwait(false));
        AddHelpText(remove, "Remove only a plan the user asks you to remove.");
        group.Add(remove);
        group.Add(CreateWorkItemGiveCommand(context, WorkItemKinds.Plan));

        AddHelpText(
            group,
            "A plan is written as a file, `<plans_folder>/yyyy-mm-dd-<name>.md` (`.alta/plans/` by default, configurable via `[work_items] plans_folder`), with a front matter (`title`, `status`, `created`, `summary`). These commands list the plans, read one, and change its status without rewriting the file.",
            "The id of a plan is the name of its file without `.md`. A session that works in a git worktree which has the plan reads and updates that copy.",
            "Examples: `alta plan list`; `alta plan show 2026-10-07-task-cards`; `alta plan status 2026-10-07-task-cards approved`.");
        return group;
    }

    private static bool TryGetWorkItems(AltaCommandContext context, out WorkItemService items)
    {
        if (context.Services.Get<WorkItemService>() is { } found)
        {
            items = found;
            return true;
        }

        items = null!;
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable,
            "Required in-process service 'WorkItemService' is unavailable.");
        return false;
    }

    // The project a command works on: the one it names, else the one of the calling session, else the one of the cwd.
    private static async Task<(ProjectDescriptor? Project, int ExitCode)> ResolveWorkItemProjectAsync(AltaCommandContext context, string? projectRef)
    {
        if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
        {
            return (null, AltaExitCodes.ServiceUnavailable);
        }

        var reference = NormalizeOptionalText(projectRef) ?? NormalizeOptionalText(context.Caller.SourceProjectId);
        var project = reference is not null
            ? await ResolveProjectAsync(catalog, reference, context, includeArchived: false).ConfigureAwait(false)
            : await catalog.GetByPathAsync(ResolvePath(context, context.Cwd ?? Environment.CurrentDirectory), context.CancellationToken).ConfigureAwait(false);
        if (project is null || project.Archived)
        {
            return (null, NotFound(context, "project.notFound", reference is null ? "No catalog project matches the current directory. Use --project." : $"Project '{reference}' was not found."));
        }

        if (IsMobileCaller(context) && !MobileReachesProject(context, project))
        {
            return (null, MobileProjectRefused(context));
        }

        // The files of the items are read and written by CodeAlta, outside the sandbox: a sandboxed session reaches
        // those of its own project alone.
        if (await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is { } sandbox
            && !string.Equals(project.Id, NormalizeOptionalText(context.Caller.SourceProjectId), StringComparison.OrdinalIgnoreCase))
        {
            return (null, PermissionDenied(context, "sandbox.projectDenied", AltaSandboxGate.Refusal(sandbox, "reach the tasks and plans of another project")));
        }

        return (project, AltaExitCodes.Success);
    }

    private static async ValueTask<int> HandleWorkItemListAsync(AltaCommandContext context, string kind, string? projectRef, bool all, string? status, string? tag)
    {
        var command = $"alta {kind} list";
        if (!TryGetWorkItems(context, out var items))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var filter = NormalizeOptionalText(status)?.ToLowerInvariant() ?? "open";
        var known = kind == WorkItemKinds.Task
            ? new[] { "open", "all", "pending", "later", "in-progress", "done", "dismissed" }
            : ["open", "all", "draft", "approved", "in-progress", "blocked", "done"];
        if (!known.Contains(filter))
        {
            return UsageError(context, "usage.invalidStatus", $"--status is one of: {string.Join(", ", known)}.", command);
        }

        var tagFilter = WorkItemFiles.TagNameOf(tag);
        if (NormalizeOptionalText(tag) is not null && tagFilter is null)
        {
            return UsageError(context, "usage.invalidTag", $"'{tag}' is not a tag name. List the tags with `alta tag list`.", command);
        }

        IReadOnlyList<ProjectDescriptor> projects;
        if (all)
        {
            if (NormalizeOptionalText(projectRef) is not null)
            {
                return UsageError(context, "usage.scopeConflict", "Use either --project or --all, not both.", command);
            }

            if (await AltaSandboxGate.OfCallerAsync(context).ConfigureAwait(false) is { } sandbox)
            {
                return PermissionDenied(context, "sandbox.projectDenied", AltaSandboxGate.Refusal(sandbox, "reach the tasks and plans of every project"));
            }

            if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
            {
                return AltaExitCodes.ServiceUnavailable;
            }

            // The phone lists the projects of the spaces of its plugin alone.
            var mobile = IsMobileCaller(context);
            projects = [.. (await catalog.LoadAsync(context.CancellationToken).ConfigureAwait(false))
                .Where(project => !project.Archived && (!mobile || MobileReachesProject(context, project)))];
        }
        else
        {
            var (project, exitCode) = await ResolveWorkItemProjectAsync(context, projectRef).ConfigureAwait(false);
            if (project is null)
            {
                return exitCode;
            }

            projects = [project];
        }

        var count = 0;
        foreach (var project in projects)
        {
            if (kind == WorkItemKinds.Task)
            {
                foreach (var task in items.ListTasks(project))
                {
                    var link = items.GetLink(project.Id, kind, task.Id);
                    var shown = TaskStatusName(task, link);
                    if ((filter == "all" || filter == shown || filter == "open" && shown is "pending" or "later" or "in-progress")
                        && (tagFilter is null || task.Tags.Contains(tagFilter)))
                    {
                        AltaJsonlWriter.WriteRecord(context.Stdout, TaskRecord(context, project, task, link, markdown: null));
                        count++;
                    }
                }
            }
            else
            {
                var worktree = all ? null : CallerWorktree(context, project);
                var plansFolder = items.GetPlansFolder(project);
                foreach (var plan in items.ListPlans(project, worktree))
                {
                    var name = WorkItemFiles.NameOf(plan.Status);
                    if (filter == "all" || filter == name || filter == "open" && plan.Status != WorkPlanStatus.Done)
                    {
                        AltaJsonlWriter.WriteRecord(context.Stdout, PlanRecord(context, project, plan, plansFolder, items.GetLink(project.Id, kind, plan.Id), markdown: null, truncated: false));
                        count++;
                    }
                }
            }
        }

        if (kind == WorkItemKinds.Plan && projects.Count == 1)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.plan.summary",
                version = 1,
                correlationId = context.CorrelationId,
                count,
                truncated = false,
                plansFolder = items.GetPlansFolder(projects[0]),
            });
        }
        else
        {
            WriteSummary(context, $"alta.{kind}.summary", count, truncated: false);
        }

        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleWorkItemShowAsync(AltaCommandContext context, string kind, string? projectRef, string? id)
    {
        var command = $"alta {kind} show";
        if (!TryGetWorkItems(context, out var items))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(id) is not { } itemId)
        {
            return UsageError(context, "usage.missingId", $"A {kind} id is required.", command);
        }

        var (project, exitCode) = await ResolveWorkItemProjectAsync(context, projectRef).ConfigureAwait(false);
        if (project is null)
        {
            return exitCode;
        }

        if (kind == WorkItemKinds.Task)
        {
            if (FindTask(context, items, project, itemId, command, out var notFound) is not { } task)
            {
                return notFound;
            }

            AltaJsonlWriter.WriteRecord(context.Stdout, TaskRecord(context, project, task, items.GetLink(project.Id, kind, task.Id), task.Body));
            return AltaExitCodes.Success;
        }

        var worktree = CallerWorktree(context, project);
        if (FindPlan(context, items, project, itemId, worktree) is not { } plan || items.ReadMarkdown(project, kind, plan.Id, MaximumWorkItemMarkdown, worktree) is not { } text)
        {
            return WorkItemNotFound(context, kind, itemId);
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, PlanRecord(context, project, plan, items.GetPlansFolder(project), items.GetLink(project.Id, kind, plan.Id), text.Markdown, text.Truncated));
        return AltaExitCodes.Success;
    }

    // What the session that proposes an item runs with: a session started for the item takes the same.
    private static async Task<WorkItemSelection?> CallerSelectionAsync(AltaCommandContext context, string? sessionId)
    {
        if (sessionId is null)
        {
            return null;
        }

        var resolved = await ResolveSessionModelSelectionAsync(context, sessionId).ConfigureAwait(false);
        return resolved.Selection is { ProviderKey: { Length: > 0 } provider } selection
            ? new(provider, selection.ModelId, selection.ReasoningEffort?.ToString().ToLowerInvariant())
            : null;
    }

    private static async ValueTask<int> HandleTaskCreateAsync(AltaCommandContext context, TaskCreateOptions options)
    {
        const string Command = "alta task create";
        if (!TryGetWorkItems(context, out var items))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(options.Title) is not { } title)
        {
            return UsageError(context, "usage.missingTitle", "--title is required: what the task is, as an action in one line.", Command);
        }

        if (options.UseStdin == (options.Content is not null))
        {
            return UsageError(context, "usage.missingContent", "Give the description of the task with --stdin or with --content, not both.", Command);
        }

        var body = options.UseStdin ? await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false) : options.Content!;
        if (string.IsNullOrWhiteSpace(body))
        {
            return UsageError(context, "usage.missingContent", "The description of the task is empty: say why, what to do and where.", Command);
        }

        var (project, exitCode) = await ResolveWorkItemProjectAsync(context, options.Project).ConfigureAwait(false);
        if (project is null)
        {
            return exitCode;
        }

        if (UnknownTags(items, project, options.Tags) is { } unknown)
        {
            return UsageError(context, "usage.unknownTag", unknown, Command);
        }

        // A project of the catalog whose folder was moved or deleted: writing the task would make the folder again.
        if (!Directory.Exists(project.ProjectPath))
        {
            return NotFound(context, "project.folderMissing", $"The folder of the project '{project.DisplayName}' is missing: {project.ProjectPath}");
        }

        WorkTaskCreation creation;
        try
        {
            var proposer = NormalizeOptionalText(context.Caller.SourceSessionId);
            creation = items.CreateTask(project, new WorkTaskDraft(title, options.Kind, options.Summary, body) { Tags = options.Tags }, proposer,
                await CallerSelectionAsync(context, proposer).ConfigureAwait(false));
        }
        catch (ArgumentException exception)
        {
            return UsageError(context, "usage.invalidTask", exception.Message.Split(" (Parameter", 2)[0], Command);
        }
        catch (IOException exception)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "task.writeFailed", AltaExitCodes.Failure, $"The task could not be written: {exception.Message}");
            return AltaExitCodes.Failure;
        }

        if (creation.Task is not { } task)
        {
            return creation.Refusal switch
            {
                WorkTaskRefusal.Disabled => PermissionDenied(context, "task.proposalsDisabled",
                    "The user turned task proposals off in the settings. Do not create the task: mention the finding in your answer instead."),
                WorkTaskRefusal.TooManyProposals => PermissionDenied(context, "task.tooManyProposals",
                    $"This session already has {WorkItemService.MaximumProposals} proposed tasks waiting for a decision of the user. Keep the most useful ones: mention the rest in your answer instead."),
                _ => PermissionDenied(context, "task.tooManyTasks", $"The project already has {WorkItemService.MaximumItems} tasks."),
            };
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, TaskRecord(context, project, task, items.GetLink(project.Id, WorkItemKinds.Task, task.Id), markdown: null) with
        {
            type = "alta.task.created",
            nextStep = task.ShortId is { } shortId
                ? $"The user now sees this task and decides what to do with it. Do not start it yourself; finish your current work and mention the task in one line of your answer, by its short id in code (`{shortId}`) and its title."
                : "The user now sees this task and decides what to do with it. Do not start it yourself; finish your current work and mention the task in one line of your answer.",
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleTaskChangeAsync(AltaCommandContext context, string action, string? projectRef, string? id)
    {
        var command = $"alta task {action}";
        if (!TryGetWorkItems(context, out var items))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(id) is not { } taskId)
        {
            return UsageError(context, "usage.missingId", "A task id is required.", command);
        }

        var session = NormalizeOptionalText(context.Caller.SourceSessionId);
        if (action == "start" && session is null)
        {
            return UsageError(context, "usage.missingSession", "Only a session starts a task this way.", command);
        }

        var (project, exitCode) = await ResolveWorkItemProjectAsync(context, projectRef).ConfigureAwait(false);
        if (project is null)
        {
            return exitCode;
        }

        if (FindTask(context, items, project, taskId, command, out var notFound) is not { } task)
        {
            return notFound;
        }

        taskId = task.Id;

        var done = action switch
        {
            "start" => Start(),
            "complete" => items.CompleteTask(project, taskId),
            "later" => items.SetTaskStatus(project, taskId, WorkTaskStatus.Later),
            "reopen" => items.SetTaskStatus(project, taskId, WorkTaskStatus.Pending),
            "dismiss" => items.DismissTask(project, taskId),
            _ => items.RemoveTask(project, taskId),
        };
        if (!done)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "task.writeFailed", AltaExitCodes.Failure, $"The file of the task '{taskId}' could not be changed.");
            return AltaExitCodes.Failure;
        }

        var after = items.GetTask(project, taskId);
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.task.changed",
            version = 1,
            correlationId = context.CorrelationId,
            id = taskId,
            projectId = project.Id,
            project = project.Slug,
            action,
            task.Title,
            status = after is null ? (action == "complete" ? "done" : "removed") : TaskStatusName(after, items.GetLink(project.Id, WorkItemKinds.Task, taskId)),
            kept = after is not null,
        });
        return AltaExitCodes.Success;

        bool Start()
        {
            // A task the session proposed itself keeps its card, which now says that the session works on it: the
            // user did not start it, and sees that it started.
            var proposed = string.Equals(items.GetLink(project.Id, WorkItemKinds.Task, taskId)?.ProposedBy, session, StringComparison.Ordinal);
            return items.StartWork(project, WorkItemKinds.Task, taskId, session!, acknowledge: !proposed);
        }
    }

    private static async ValueTask<int> HandlePlanStatusAsync(AltaCommandContext context, string? projectRef, string? id, string? status)
    {
        const string Command = "alta plan status";
        if (!TryGetWorkItems(context, out var items))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(id) is not { } planId)
        {
            return UsageError(context, "usage.missingId", "A plan id is required.", Command);
        }

        if (WorkItemFiles.PlanStatusOf(status) is not { } next)
        {
            return UsageError(context, "usage.invalidStatus", "The status is one of: draft, approved, in-progress, done, blocked.", Command);
        }

        var (project, exitCode) = await ResolveWorkItemProjectAsync(context, projectRef).ConfigureAwait(false);
        if (project is null)
        {
            return exitCode;
        }

        var worktree = CallerWorktree(context, project);
        if (FindPlan(context, items, project, planId, worktree) is not { } named)
        {
            return WorkItemNotFound(context, WorkItemKinds.Plan, planId);
        }

        planId = named.Id;

        if (!items.SetPlanStatus(project, planId, next, worktree))
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "plan.writeFailed", AltaExitCodes.Failure, $"The file of the plan '{planId}' could not be changed.");
            return AltaExitCodes.Failure;
        }

        // The session that had its plan approved shows it; the one that says it carries it out runs it.
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is { } session)
        {
            if (next == WorkPlanStatus.Approved)
            {
                items.Propose(project.Id, WorkItemKinds.Plan, planId, session, await CallerSelectionAsync(context, session).ConfigureAwait(false));
            }
            else if (next == WorkPlanStatus.InProgress)
            {
                items.SetRunner(project.Id, WorkItemKinds.Plan, planId, session);
            }
        }

        if (items.GetPlan(project, planId, worktree) is not { } plan || next == WorkPlanStatus.Done && items.Settings.CompletedPlans == WorkItemClosing.Delete)
        {
            // The user does not keep completed plans: the file is gone with the work it described.
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.plan.removed",
                version = 1,
                correlationId = context.CorrelationId,
                id = planId,
                projectId = project.Id,
                project = project.Slug,
                status = WorkItemFiles.NameOf(next),
                message = "The plan is done. Its file was deleted: the settings do not keep completed plans.",
            });
            return AltaExitCodes.Success;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, PlanRecord(context, project, plan, items.GetPlansFolder(project), items.GetLink(project.Id, WorkItemKinds.Plan, planId), markdown: null, truncated: false) with
        {
            type = "alta.plan.changed",
            nextStep = next == WorkPlanStatus.Approved
                ? "The user now sees the approved plan in this session and chooses where it is carried out. Do not start the work and do not hand off: say in one line that the plan is ready, and stop."
                : null,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandlePlanRemoveAsync(AltaCommandContext context, string? projectRef, string? id)
    {
        const string Command = "alta plan remove";
        if (!TryGetWorkItems(context, out var items))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(id) is not { } planId)
        {
            return UsageError(context, "usage.missingId", "A plan id is required.", Command);
        }

        var (project, exitCode) = await ResolveWorkItemProjectAsync(context, projectRef).ConfigureAwait(false);
        if (project is null)
        {
            return exitCode;
        }

        if (FindPlan(context, items, project, planId) is not { } plan)
        {
            return WorkItemNotFound(context, WorkItemKinds.Plan, planId);
        }

        planId = plan.Id;

        if (!items.RemovePlan(project, planId))
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "plan.writeFailed", AltaExitCodes.Failure, $"The file of the plan '{planId}' could not be deleted.");
            return AltaExitCodes.Failure;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.plan.removed",
            version = 1,
            correlationId = context.CorrelationId,
            id = planId,
            projectId = project.Id,
            project = project.Slug,
            plan.Title,
        });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleWorkItemGiveAsync(AltaCommandContext context, string kind, string? projectRef, string? id, string? sessionRef)
    {
        var command = $"alta {kind} give";
        if (!TryGetWorkItems(context, out var items))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(id) is not { } itemId)
        {
            return UsageError(context, "usage.missingId", $"A {kind} id is required.", command);
        }

        if (NormalizeOptionalText(sessionRef) is not { } sessionId)
        {
            return UsageError(context, "usage.missingSession", $"--session is required: the session that carries the {kind} out.", command);
        }

        var (project, exitCode) = await ResolveWorkItemProjectAsync(context, projectRef).ConfigureAwait(false);
        if (project is null)
        {
            return exitCode;
        }

        if (kind == WorkItemKinds.Task)
        {
            if (FindTask(context, items, project, itemId, command, out var notFound) is not { } task)
            {
                return notFound;
            }

            itemId = task.Id;
        }

        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var infoResult = await ResolveSessionInfoAsync(context, sessionId).ConfigureAwait(false);
        if (infoResult.ExitCode != AltaExitCodes.Success)
        {
            return infoResult.ExitCode;
        }

        // The item is carried out where its files are: by a session of its project, in the folder of the project or in a worktree of it.
        var session = infoResult.Info!.Session;
        if (!string.Equals(session.ProjectRef, project.Id, StringComparison.OrdinalIgnoreCase))
        {
            return UsageError(context, "usage.otherProject", $"Session '{session.SessionId}' is not a session of the project '{project.Slug}': a {kind} is carried out by a session of its project.", command);
        }

        // A plan is the one of the checkout the session works in when that checkout has it, as `alta plan show` reads it there.
        if (kind == WorkItemKinds.Plan && FindPlan(context, items, project, itemId, session.WorktreeDirectory) is { } plan)
        {
            itemId = plan.Id;
        }

        if (items.GetHandover(project, kind, itemId, session.WorktreeDirectory) is not { } handover)
        {
            return WorkItemNotFound(context, kind, itemId);
        }

        // The prompt goes as a send does, under the same rules; a session that works takes it after its turn.
        var sent = await HandleSessionSendAsync(context, session.SessionId,
            new PromptOptions { Message = handover.Prompt(session.WorktreeDirectory ?? project.ProjectPath), QueueIfBusy = true, NoWait = true }, PromptDispatchKind.Send).ConfigureAwait(false);
        if (sent != AltaExitCodes.Success)
        {
            return sent;
        }

        // The prompt is with the session, which is recorded whatever happens next. A task that was set aside and whose file
        // cannot be written still says so: the answer tells, since it is then still offered to start.
        var started = items.StartWork(project, kind, itemId, session.SessionId);

        // A session nobody named is named for what it does, as the one the Work items tab creates: once it took the item, never
        // when the send was refused. The item is given whether or not the provider of the session lets it be named now.
        try
        {
            if ((await runtime.GetSessionTitleAsync(session.SessionId, context.CancellationToken).ConfigureAwait(false))?.Source == AgentSessionTitleSource.Auto
                && SessionRuntimeService.SessionTitleError(handover.SessionTitle) is null)
            {
                await runtime.SetSessionTitleAsync(session.SessionId, handover.SessionTitle, changeMode: false, mode: null, context.CancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = $"alta.{kind}.given",
            version = 1,
            correlationId = context.CorrelationId,
            id = itemId,
            projectId = project.Id,
            project = project.Slug,
            sessionId = session.SessionId,
            warning = started ? null : $"The session has the {kind}, but the file of the {kind} could not be written: it still says where it was before, and can be started again by mistake.",
        });
        return AltaExitCodes.Success;
    }

    private static int MobileProjectRefused(AltaCommandContext context)
        => Unsupported(context, "space.notAssignedToMobile", "The Mobile plugin reaches the tasks and the plans of the projects of its assigned spaces alone. Nothing was changed.");

    // What a command is given for an item is its id, the name of its file or the path of that file (`.alta/tasks/<id>.md`): the
    // last part is what the work items know it by, and they say which item it names.
    private static string ItemName(string reference) => Path.GetFileName(reference);

    // The phone names an item by the id its list gave, at any time after: it is that item or none, never what the id would name
    // as a reference once its file is gone (another item, by the name of its file or by its short id).
    private static WorkPlan? FindPlan(AltaCommandContext context, WorkItemService items, ProjectDescriptor project, string reference, string? workingDirectory = null)
        => IsMobileCaller(context) ? items.GetPlan(project, reference, workingDirectory) is { } plan && string.Equals(plan.Id, reference, StringComparison.Ordinal) ? plan : null
            : items.FindPlan(project, ItemName(reference), workingDirectory);

    // The task a reference names: by its id, or by its short id when one task has it.
    private static WorkTask? FindTask(AltaCommandContext context, WorkItemService items, ProjectDescriptor project, string reference, string command, out int exitCode)
    {
        var found = IsMobileCaller(context)
            ? items.GetTask(project, reference) is { } named && string.Equals(named.Id, reference, StringComparison.Ordinal) ? [named] : []
            : items.FindTasks(project, ItemName(reference));
        if (found.Count == 1)
        {
            exitCode = AltaExitCodes.Success;
            return found[0];
        }

        exitCode = found.Count == 0
            ? WorkItemNotFound(context, WorkItemKinds.Task, reference)
            : UsageError(context, "usage.ambiguousTask", $"The short id '{reference}' names several tasks: {string.Join(", ", found.Select(static task => task.Id))}. Use the full id.", command);
        return null;
    }

    private static int WorkItemNotFound(AltaCommandContext context, string kind, string id)
        => NotFound(context, $"{kind}.notFound", $"The project has no {kind} '{id}'. List them with `alta {kind} list`.");

    // What a task is for the user: the session that does it makes a pending task one in progress.
    private static string TaskStatusName(WorkTask task, WorkItemLink? link)
        => task.Status == WorkTaskStatus.Pending && link?.Runner is not null ? "in-progress" : WorkItemFiles.NameOf(task.Status);

    private static WorkItemRecord TaskRecord(AltaCommandContext context, ProjectDescriptor project, WorkTask task, WorkItemLink? link, string? markdown)
        => new("alta.task", 1, context.CorrelationId, task.Id, task.ShortId, project.Id, project.Slug, task.Title, task.Kind, TaskStatusName(task, link), null, task.Tags.Count > 0 ? [.. task.Tags] : null, task.Summary, task.Created,
            WorkItemFiles.TasksFolder + "/" + task.Id + ".md", link?.ProposedBy, link?.Runner, markdown, null, null);

    private static WorkItemRecord PlanRecord(AltaCommandContext context, ProjectDescriptor project, WorkPlan plan, string plansFolder, WorkItemLink? link, string? markdown, bool truncated)
        => new("alta.plan", 1, context.CorrelationId, plan.Id, null, project.Id, project.Slug, plan.Title, null, WorkItemFiles.NameOf(plan.Status), plan.StatusText, null, plan.Summary, plan.Created,
            plansFolder + "/" + plan.Id + ".md", link?.ProposedBy, link?.Runner, markdown, truncated ? true : null, null);

#pragma warning disable IDE1006, SA1300 // The names are those of the JSONL record.
    private sealed record WorkItemRecord(string type, int version, string correlationId, string id, string? shortId, string projectId, string project, string title, string? kind,
        string status, string? statusText, string[]? tags, string? summary, string? created, string file, string? proposedBy, string? sessionId, string? markdown, bool? truncated, string? nextStep);
#pragma warning restore IDE1006, SA1300

    private sealed class TaskCreateOptions
    {
        public string? Title { get; set; }

        public string? Kind { get; set; }

        public string? Summary { get; set; }

        public string? Content { get; set; }

        public bool UseStdin { get; set; }

        public string? Project { get; set; }

        public List<string> Tags { get; } = [];
    }
}
