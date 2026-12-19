using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Scripts;
using XenoAtom.CommandLine;

namespace CodeAlta.LiveTool;

// The `alta automation` commands: the automations of a host that has some (the desktop app).
internal sealed partial class BuiltInAltaCommandContributor
{
    /// <summary>The most runs one call lists.</summary>
    internal const int MaximumAutomationRuns = 100;

    private static readonly AltaCommandPolicy[] AutomationPolicies =
    [
        Read("automation list"),
        Read("automation show"),
        Read("automation current"),
        Read("automation runs"),
        Mutating("automation run"),
        Mutating("automation create"),
        Mutating("automation enable"),
        Mutating("automation disable"),
        Disruptive("automation delete"),
        Mutating("automation work complete"),
        Mutating("automation work fail"),
    ];

    private static Command CreateAutomationCommand(AltaCommandContext context)
    {
        var group = Group("automation", "Use the automations of CodeAlta: prompts that start a session on a schedule, on an event of the repository, when a command succeeds, or by hand.");
        group.Add(CreateAutomationListCommand(context));
        group.Add(CreateAutomationShowCommand(context));
        group.Add(CreateAutomationCurrentCommand(context));
        group.Add(CreateAutomationRunsCommand(context));
        group.Add(CreateAutomationRunCommand(context));
        group.Add(CreateAutomationCreateCommand(context));
        group.Add(CreateAutomationEnableCommand(context, enable: true));
        group.Add(CreateAutomationEnableCommand(context, enable: false));
        group.Add(CreateAutomationDeleteCommand(context));
        group.Add(CreateAutomationTakeOverCommand(context));
        group.Add(CreateAutomationWaitingCommand(context));
        group.Add(CreateAutomationWorkCommand(context));
        AddHelpText(
            group,
            "An automation has a name, a prompt and triggers; each run starts a new session in its project, or a chat, and sends it the prompt. It is kept in the configuration of the user or of its project, so it outlives this session, unlike a reminder.",
            "A session started by an automation finds it with `alta automation current`. Such a session reads the automations; it does not run, create, enable, disable or delete one.",
            "What runs unattended is enabled by a person: an automation an agent creates is disabled, and an agent enables none (`automation.needsPerson`). The user enables it in the Automations tab. An agent still runs one by hand, disables or deletes one.",
            "With Sessions created by agents set to Same as the session that creates them, a session whose actions are reviewed cannot create, enable or run an automation (`automation.permissionDenied`): its future sessions do not retain the caller's permission mode. The user does this in the Automations tab.",
            "`allowed` is false for an automation that came with the repository of a project and that the user has not allowed yet in the Automations tab: its triggers start nothing until then. Only the user allows it.",
            "Triggers: `daily@09:00` (several times: `daily@09:00,17:30`), `hourly@15` (minute 15; every 2 hours: `hourly@15/2`), `weekly@mon,thu@08:30`, `cron@0 9 * * 1-5` (local time), `issue@opened`, `issue@labeled:<label>`, `pull_request@opened`, `pull_request@updated` (new commits), `pull_request@labeled:<label>`, `jira@created`, `jira@updated` (an issue of the Jira project of the project, when its configuration names one). No trigger: run it with `alta automation run`.",
            "`issue@ready` (or `issue@ready:<label>`) makes this computer a worker of a repository on github.com, gitlab.com, a self-managed GitLab or Azure DevOps Services (dev.azure.com), with the account of the space of its runs: each free place of the automation (`max_runs`) takes the oldest open issue labeled `ready-for-agent` that nobody is assigned, claims it, marks it `agent-working` and `alta-<instance id>`, and its run holds it past the end of its turn, until `alta automation work complete <run-id>` or `fail`. On GitHub the claim is the ref `refs/alta/claims/issues/<number>`; on GitLab it is the project label `alta-claim-issue-<iid>`, which no issue carries, so the account must be allowed to manage the labels of the project; on Azure DevOps it takes the open work items of the project of the repository with that tag, signs in only with the personal access token `AZURE_DEVOPS_EXT_PAT` of the space (never the Azure CLI), and the claim is the tag `alta-claim <instance id> <run id>` on the work item, whose state and assignee stay as they are. Without `+anyone` it takes only the issues of the people of the repository (on GitLab, developers or more; on Azure DevOps, anyone who can create work items in the project). It runs on this computer, never on machines with tags.",
            "A trigger of another tool (`jira_version`, `jira_query`, `slack`, `incident_io`, `webhook`) has settings of its own: write it as the inline table a configuration file holds, starting with `type = \"slack\"`, its credentials as `${secret:NAME}` references only (a token written in clear is refused). The user tests it, shows a sample event and tries it in the Automations tab; a hook of a server for `incident_io` and `webhook` is listed by `alta fleet hook list`.",
            "A command trigger, `command@<command line>`, keeps a command running that waits for something, such as `command@gh run watch 123 --exit-status`: each time the command ends with the exit code 0 the automation starts a session, with what the command printed after the prompt, and the command is started again; another exit code starts nothing. Everything after `command@` is the command, run in the shell of `shell_command`, in the folder of the project (the home folder for a chat). A host that has the user review the commands of its sessions refuses it (`automation.commandDenied`): the user then creates it in the Automations tab.",
            "An issue or pull request trigger watches the repository of the project on GitHub, GitLab or Azure DevOps, and runs for what the people of the repository open (its owner, the members of its organization, its collaborators). Add `+anyone`, as in `issue@opened+anyone`, only when the user asks to run for every author: what a stranger writes then reaches a session.",
            "Examples: `alta automation list`; `alta automation create --name \"Nightly review\" --trigger daily@23:00 --content \"Review what changed today.\"`; `alta automation run <id>`; `alta automation runs <id>`.");
        return group;
    }

    private static Command CreateAutomationListCommand(AltaCommandContext context)
    {
        string? project = null;
        var chats = false;
        var command = Leaf("list", "List the automations: id, name, where each runs, its triggers, when it is next due and whether it runs now.");
        command.Add("project=", "Only the automations that run in this project: id, slug or path.", value => project = value);
        command.Add("chats", "Only the automations that run as a chat, in no project.", value => chats = value is not null);
        command.Add(async (_, _) => await HandleAutomationListAsync(context, project, chats).ConfigureAwait(false));
        return command;
    }

    private static Command CreateAutomationShowCommand(AltaCommandContext context)
    {
        string? id = null;
        var command = Leaf("show", "Show one automation with its prompt and its latest runs.");
        command.Add("<automation-id>", "Automation id from `alta automation list`.", value => id = value);
        command.Add((_, _) => ValueTask.FromResult(HandleAutomationShow(context, id)));
        return command;
    }

    private static Command CreateAutomationCurrentCommand(AltaCommandContext context)
    {
        string? session = null;
        var command = Leaf("current", "Show the automation that started a session, and the run that did.");
        command.Add("session=", "Session id. Defaults to the caller's current session.", value => session = value);
        command.Add((_, _) => ValueTask.FromResult(HandleAutomationCurrent(context, session)));
        AddHelpText(command, "The record `alta.automation.none` says the session was started by the user, or by another session. The `detail` of the run names the issue or the pull request that started it, or is the last line its command printed.");
        return command;
    }

    private static Command CreateAutomationRunsCommand(AltaCommandContext context)
    {
        string? id = null;
        string? limit = null;
        var command = Leaf("runs", "List the runs of an automation, newest first, each with the session it started.");
        command.Add("<automation-id>?", "Automation id. Without it, the runs of all the automations.", value => id = value);
        command.Add("limit=", $"The most runs to list, up to {MaximumAutomationRuns}. Defaults to 20.", value => limit = value);
        command.Add((_, _) => ValueTask.FromResult(HandleAutomationRuns(context, id, limit)));
        AddHelpText(command, "`status` is `running`, `completed`, `failed`, `cancelled`, `interrupted` (CodeAlta stopped during the run) or `skipped` (the previous run was still in progress). Read a session with `alta session show <session-id>`.");
        return command;
    }

    private static Command CreateAutomationRunCommand(AltaCommandContext context)
    {
        string? id = null;
        var command = AltaSubSessionsGate.Leaf(context, "run", "Run an automation now, whatever its triggers: it starts a new session and sends it the prompt.");
        command.Add("<automation-id>", "Automation id from `alta automation list`.", value => id = value);
        command.Add(async (_, _) => await HandleAutomationRunAsync(context, id).ConfigureAwait(false));
        AddHelpText(command, "The command returns once the session exists: it does not wait for its answer. Follow it with `alta automation runs <id>`.");
        return command;
    }

    private static Command CreateAutomationWaitingCommand(AltaCommandContext context)
    {
        var command = Leaf("waiting", "List the runs that wait for the user: on this computer, and on the machines of their servers.");
        command.Add(async (_, _) => await HandleAutomationWaitingAsync(context).ConfigureAwait(false));
        AddHelpText(command, "A run of a machine of a server is one the server told the user waits for their approval, such as a run of a team they are in. The user takes it over with `alta automation takeover <run-id> --machine <id> --automation <id>`.");
        return command;
    }

    private static async ValueTask<int> HandleAutomationWaitingAsync(AltaCommandContext context)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        foreach (var run in await automations.ListWaitingAsync(context.CancellationToken).ConfigureAwait(false))
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new
            {
                type = "alta.automation.waiting", version = 1, correlationId = context.CorrelationId, runId = run.RunId, automationId = run.AutomationId, name = run.Name,
                machineId = run.MachineId, machine = run.Machine, sessionId = run.SessionId, since = run.Since,
            });
        }

        return AltaExitCodes.Success;
    }

    private static Command CreateAutomationWorkCommand(AltaCommandContext context)
    {
        var group = Group("work", "End a run that holds an issue of an `issue@ready` trigger: its place stays taken until then.");
        foreach (var succeeded in new[] { true, false })
        {
            string? id = null;
            var command = Leaf(succeeded ? "complete" : "fail", succeeded
                ? "Say the work of a run is done: its issue gets `agent-done`, loses its claim, and the place of the run is free."
                : "Say the work of a run failed: its issue gets `agent-failed`, loses its claim, and the place of the run is free.");
            command.Add("<run-id>", "The run id its prompt names, or one from `alta automation runs`.", value => id = value);
            command.Add(async (_, _) => await HandleAutomationWorkAsync(context, id, succeeded).ConfigureAwait(false));
            group.Add(command);
        }

        AddHelpText(group, "A session ends the run that started it only; a person ends any run from a terminal. A run is ended once: a change GitHub, GitLab or Azure DevOps did not confirm is not sent again, and the issue then keeps its claim (the ref, the project label or the tag) for a person to remove while no worker runs. When the provider does not answer the first read of the claim, nothing is changed and the run goes on: run the same command again.");
        return group;
    }

    private static async ValueTask<int> HandleAutomationWorkAsync(AltaCommandContext context, string? id, bool succeeded)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(id) is not { } runId)
        {
            return UsageError(context, "usage.missingRun", "A run id is required.", "alta automation work " + (succeeded ? "complete" : "fail"));
        }

        // A session ends the work of its own run, never another's; outside a session, only the user (CLI, host, or on their behalf) ends any run.
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is { } session)
        {
            if (automations.FindRunOfSession(session)?.Id != runId)
            {
                return PermissionDenied(context, "automation.notOwnRun", "A session ends only the run that started it. Tell the user which run to end.");
            }
        }
        else if (!IsUserCaller(context) && !context.Caller.OnBehalfOfUser)
        {
            return PermissionDenied(context, "automation.notOwnRun", "Only the run's own session or the user can end a work run.");
        }

        var result = await automations.FinishWorkAsync(runId, succeeded, context.CancellationToken).ConfigureAwait(false);
        if (result.Status == "not_found")
        {
            return NotFound(context, "automation.runNotFound", $"Run '{runId}' was not found. List the runs with `alta automation runs`.");
        }

        if (result.Status != "ok")
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, result.Status == "refused" ? "automation.refused" : "automation.workLeft", AltaExitCodes.Failure,
                result.Message ?? "The run was not ended.");
            return AltaExitCodes.Failure;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new { type = "alta.automation.work.ended", version = 1, correlationId = context.CorrelationId, runId, status = succeeded ? "completed" : "failed" });
        return AltaExitCodes.Success;
    }

    private static Command CreateAutomationTakeOverCommand(AltaCommandContext context)
    {
        string? id = null;
        string? machine = null;
        string? automation = null;
        var command = Leaf("takeover", "Take a run that waits for a person over, for the user: what it asks then waits for them, and no timeout stops it.");
        command.Add("<run-id>", "Run id from `alta automation runs` or `alta automation waiting`.", value => id = value);
        command.Add("machine=", "The machine of a server that runs it, for a run of an automation not held here (`alta automation waiting`).", value => machine = value);
        command.Add("automation=", "Its automation, with --machine.", value => automation = value);
        command.Add(async (_, _) => await HandleAutomationTakeOverAsync(context, id, machine, automation).ConfigureAwait(false));
        AddHelpText(command, "Only the user takes a run over, from the Automations tab or the phone: an agent is refused (`automation.needsPerson`). What a run of autonomy asks is the user's to answer.");
        return command;
    }

    private static Command CreateAutomationCreateCommand(AltaCommandContext context)
    {
        var options = new AutomationCreateOptions();
        var command = AltaSubSessionsGate.Leaf(context, "create", "Create an automation: a prompt, or a script of the library, that starts a session by itself.");
        command.Add("name=", "Name of the automation, which also names the sessions it starts. Required.", value => options.Name = value);
        command.Add("content=", "The prompt sent at each run. Prefer --stdin for multi-line content.", value => options.Content = value);
        command.Add("stdin", "Read the prompt from stdin.", value => options.UseStdin = value is not null);
        command.Add("script=", "Run this script of the library (`alta script list`) in place of a prompt: its session runs it with `exec`.", value => options.Script = value);
        command.Add("script-args=", "The arguments of the script, a JSON object such as `{\"lenses\":[\"security\"]}`. A script that declares an `event` parameter gets what started the run (the issue, the pull request).", value => options.ScriptArguments = value);
        command.Add("script-mode=", "`direct` to run the script without a model, with no session: it calls the alta commands that change nothing, those of plugins, and the tools that read.", value => options.ScriptMode = value);
        command.Add("script-access=", "For a script without a model: `read` (default) or `write`, to let it edit files and run commands in its sandbox.", value => options.ScriptAccess = value);
        command.Add("sandbox=", "The sandbox it runs in: a profile, or `off`. Defaults to what the settings give.", value => options.Sandbox = value);
        command.Add("trigger=", "A trigger; repeat the option for several. Without one the automation is run by hand.", value => { if (value is not null) options.Triggers.Add(value); });
        command.Add("project=", "The project it runs in: id, slug or path. Defaults to the caller's project.", value => options.Project = value);
        command.Add("space=", "Run in this space id (user configuration only). Without it, use the project’s single space or the default.", value => options.Space = value);
        command.Add("chat", "Run as a chat, in no project.", value => options.Chat = value is not null);
        command.Add("store=", "Where it is written: `user` (default, the configuration of the user) or `project` (the .alta/config.toml of its project, shared with the repository).", value => options.Store = value);
        command.Add("model=", "Model ref `provider[:model][@effort]`. Defaults to the default provider and its first model.", value => options.Model = value);
        command.Add("tier=", "In place of `--model`, a built-in or custom tier of models, or `adaptive` or `adaptive:<level>` for Adaptive. Each run starts on the model the tier gives then.", value => options.Tier = value);
        command.Add("agent=", "Agent prompt id. Defaults to the default one.", value => options.Agent = value);
        command.Add("disabled", "Create it with its triggers disabled. An automation an agent creates is always disabled: a person enables it.", value => options.Disabled = value is not null);
        command.Add("catch-up", "Run what was missed while CodeAlta was closed: once for a schedule, and for each issue or pull request of a trigger.", value => options.CatchUp = value is not null);
        command.Add("notify=", "Tell the user with a notification of CodeAlta when a run ends: `always` for every run, `failures` for the runs that fail.", value => options.Notify = value);
        command.Add("label=", "The label for sessions the session of each run gets, by its id or its name; created at the first run when there is none. Without it, a label of the name of the automation.", value => options.Label = value);
        command.Add(async (_, _) => await HandleAutomationCreateAsync(context, options).ConfigureAwait(false));
        AddHelpText(
            command,
            "Write the prompt for a session that starts with nothing else: say what to look at and what to produce.",
            "Examples: `alta automation create --name \"Issue triage\" --trigger daily@09:00 --content \"Triage the issues opened since yesterday.\"`; `--trigger issue@opened` to run for every issue a maintainer opens; `--trigger \"command@gh run watch 123 --exit-status\"` to run each time that command succeeds; `--chat` for one that needs no project; `alta automation create --name \"PR review\" --trigger pull_request@opened --script review-pr` to run a script on each pull request.",
            "Triggers of CodeAlta and of plugins: `--trigger project@added,archived` when a project is added or archived, `--trigger automation@failed` when a run of another automation fails, `--trigger acme.deploys/deploy@succeeded` for a trigger of a plugin; with settings, write the table of the configuration file: `--trigger '{ type = \"project\", on = [\"added\"], space = \"work\" }'`.",
            "`--script <name> --script-mode direct` runs the script without a model, when the event only calls back into a plugin: `alta automation create --name \"Log deploys\" --chat --trigger acme.deploys/deploy@succeeded --script acme.deploys/log --script-mode direct`.");
        return command;
    }

    private static Command CreateAutomationEnableCommand(AltaCommandContext context, bool enable)
    {
        string? id = null;
        var command = enable
            ? Leaf("enable", "Enable the triggers of an automation. Refused to an agent (`automation.needsPerson`): a person enables it in the Automations tab.")
            : Leaf("disable", "Disable the triggers of an automation. It can still be run with `alta automation run`.");
        command.Add("<automation-id>", "Automation id from `alta automation list`.", value => id = value);
        command.Add(async (_, _) => await HandleAutomationChangeAsync(context, id, enable ? "enable" : "disable",
            (automations, automation) => automations.SetEnabledAsync(automation, enable, context.CancellationToken)).ConfigureAwait(false));
        return command;
    }

    private static Command CreateAutomationDeleteCommand(AltaCommandContext context)
    {
        string? id = null;
        var command = Leaf("delete", "Remove an automation from its configuration file. Its runs and their sessions stay.");
        command.Add("<automation-id>", "Automation id from `alta automation list`.", value => id = value);
        command.Add(async (_, _) => await HandleAutomationChangeAsync(context, id, "delete",
            (automations, automation) => automations.DeleteAsync(automation, context.CancellationToken)).ConfigureAwait(false));
        AddHelpText(command, "Delete only the automations you created, or the ones the user asks you to remove.");
        return command;
    }

    private static bool TryGetAutomations(AltaCommandContext context, out IAltaAutomations automations)
    {
        if (context.Services.Get<IAltaAutomations>() is { } found)
        {
            automations = found;
            return true;
        }

        automations = null!;
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable,
            "Required in-process service 'IAltaAutomations' is unavailable.");
        return false;
    }

    // A session that an automation started read what its trigger gave it, which may be a stranger's words: it neither
    // runs nor changes automations, so that nothing it was told can keep itself going.
    private static bool IsStartedByAutomation(AltaCommandContext context, IAltaAutomations automations)
        => NormalizeOptionalText(context.Caller.SourceSessionId) is { } session && automations.FindRunOfSession(session) is not null;

    private static int AutomationCommandDenied(AltaCommandContext context, string? message)
        => PermissionDenied(context, "automation.commandDenied",
            message ?? "The user reviews the commands of this session: it cannot create or enable an automation that runs a command. The user creates it in the Automations tab.");

    // A trigger that keeps a command running, `command@<command line>`: the name before the first `@`, as the host reads it.
    private static bool IsCommandTrigger(string trigger)
        => trigger.IndexOf('@') is >= 0 and var at && trigger.AsSpan(0, at).Trim().Equals("command", StringComparison.OrdinalIgnoreCase);

    private static int AutomationSessionDenied(AltaCommandContext context)
        => PermissionDenied(context, "automation.startedByAutomation",
            "A session started by an automation does not run or change automations. Say what you would do: the user decides.");

    private static bool AcceptsAutomationPrompt(AltaCommandContext context)
        => context.Services.Get<SessionRuntimeService>()?.AcceptsDeferredPromptFrom(NormalizeOptionalText(context.Caller.SourceSessionId)) != false;

    private static int AutomationPermissionDenied(AltaCommandContext context)
        => PermissionDenied(context, "automation.permissionDenied",
            "Sessions created by agents must keep their creator's permission policy, but an automation's future sessions do not retain it. Only a known session that bypasses permissions may create, enable or run one. The user creates, enables or runs it in the Automations tab.");

    private static async ValueTask<int> HandleAutomationListAsync(AltaCommandContext context, string? projectRef, bool chats)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        string? projectId = null;
        if (NormalizeOptionalText(projectRef) is { } reference)
        {
            if (chats)
            {
                return UsageError(context, "usage.scopeConflict", "Use either --project or --chats, not both.", "alta automation list");
            }

            if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
            {
                return AltaExitCodes.ServiceUnavailable;
            }

            if (await ResolveProjectAsync(catalog, reference, context, includeArchived: true).ConfigureAwait(false) is not { } project)
            {
                return NotFound(context, "project.notFound", $"Project '{reference}' was not found.");
            }

            projectId = project.Id;
        }

        var listed = automations.List()
            .Where(automation => chats ? automation.ProjectId is null : projectId is null || string.Equals(automation.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var automation in listed)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, AutomationRecord(context, "alta.automation", automation, prompt: false));
        }

        WriteSummary(context, "alta.automation.summary", listed.Length, truncated: false);
        return AltaExitCodes.Success;
    }

    private static int HandleAutomationShow(AltaCommandContext context, string? id)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(id) is not { } automationId)
        {
            return UsageError(context, "usage.missingAutomation", "An automation id is required.", "alta automation show");
        }

        if (FindAutomation(automations, automationId) is not { } automation)
        {
            return AutomationNotFound(context, automationId);
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, AutomationRecord(context, "alta.automation", automation, prompt: true));
        foreach (var run in automations.ListRuns(automation.Id, 5))
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, AutomationRunRecord(context, run));
        }

        return AltaExitCodes.Success;
    }

    private static int HandleAutomationCurrent(AltaCommandContext context, string? session)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (FirstNonEmpty(session, context.Caller.SourceSessionId) is not { } sessionId)
        {
            return UsageError(context, "usage.missingSession", "A session id is required outside a session caller. Use --session <session-id>.", "alta automation current");
        }

        if (automations.FindRunOfSession(sessionId) is not { } run)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, new { type = "alta.automation.none", version = 1, correlationId = context.CorrelationId, sessionId });
            return AltaExitCodes.Success;
        }

        // The automation may have been removed since: the run still says which one it was.
        if (FindAutomation(automations, run.AutomationId) is { } automation)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, AutomationRecord(context, "alta.automation", automation, prompt: true));
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, AutomationRunRecord(context, run));
        return AltaExitCodes.Success;
    }

    private static int HandleAutomationRuns(AltaCommandContext context, string? id, string? limitText)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        var limit = 20;
        if (NormalizeOptionalText(limitText) is { } text && (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > MaximumAutomationRuns))
        {
            return UsageError(context, "usage.invalidLimit", $"--limit is a number from 1 to {MaximumAutomationRuns}.", "alta automation runs");
        }

        string? automationId = null;
        if (NormalizeOptionalText(id) is { } reference)
        {
            // The runs of an automation that was removed can still be listed by its id.
            automationId = FindAutomation(automations, reference)?.Id ?? reference.ToLowerInvariant();
        }

        var runs = automations.ListRuns(automationId, limit);
        foreach (var run in runs)
        {
            AltaJsonlWriter.WriteRecord(context.Stdout, AutomationRunRecord(context, run));
        }

        WriteSummary(context, "alta.automation.run.summary", runs.Count, truncated: runs.Count == limit);
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleAutomationRunAsync(AltaCommandContext context, string? id)
    {
        if (await RefuseSettingsChangeAsync(context, "run an automation, whose session has the tools of its own space and agent prompt").ConfigureAwait(false) is { } settingsRefused)
        {
            return settingsRefused;
        }

        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (IsStartedByAutomation(context, automations))
        {
            return AutomationSessionDenied(context);
        }

        if (NormalizeOptionalText(id) is not { } reference)
        {
            return UsageError(context, "usage.missingAutomation", "An automation id is required.", "alta automation run");
        }

        if (!AcceptsAutomationPrompt(context)) return AutomationPermissionDenied(context);

        if (FindAutomation(automations, reference) is not { } automation || await automations.RunAsync(automation.Id, context.CancellationToken).ConfigureAwait(false) is not { } run)
        {
            return AutomationNotFound(context, reference);
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, AutomationRunRecord(context, run));
        if (run.Status != "failed")
        {
            return AltaExitCodes.Success;
        }

        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "automation.runFailed", AltaExitCodes.Failure, run.Message ?? "The automation did not start.");
        return AltaExitCodes.Failure;
    }

    private static async ValueTask<int> HandleAutomationTakeOverAsync(AltaCommandContext context, string? id, string? machine, string? automation)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (NormalizeOptionalText(id) is not { } runId)
        {
            return UsageError(context, "usage.missingRun", "A run id is required.", "alta automation takeover");
        }

        // A run that waits for a person is taken over by one: a command a plugin runs for the user (the phone), never an agent.
        if (!context.Caller.OnBehalfOfUser || IsSessionCaller(context))
        {
            return PermissionDenied(context, "automation.needsPerson",
                "A person takes a run over, in the Automations tab or on the phone: tell the user the run waits for them.");
        }

        var machineId = NormalizeOptionalText(machine);
        var automationId = NormalizeOptionalText(automation);
        if ((machineId is null) != (automationId is null))
        {
            return UsageError(context, "usage.missingAutomation", "--machine and --automation go together.", "alta automation takeover");
        }

        var result = machineId is not null && automationId is not null
            ? await automations.TakeOverAsync(runId, machineId, automationId, context.CancellationToken).ConfigureAwait(false)
            : await automations.TakeOverAsync(runId, context.CancellationToken).ConfigureAwait(false);
        if (result.Status == "not_found")
        {
            return NotFound(context, "automation.runNotFound", $"Run '{runId}' was not found. List the runs with `alta automation runs`.");
        }

        if (result.Status != "ok")
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "automation.refused", AltaExitCodes.Failure, result.Message ?? "The run was not taken over.");
            return AltaExitCodes.Failure;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new { type = "alta.automation.takenOver", version = 1, correlationId = context.CorrelationId, runId, sessionId = result.Id });
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleAutomationCreateAsync(AltaCommandContext context, AutomationCreateOptions options)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (IsStartedByAutomation(context, automations))
        {
            return AutomationSessionDenied(context);
        }

        if (NormalizeOptionalText(options.Name) is not { } name)
        {
            return UsageError(context, "usage.missingName", "A name is required. Use --name <text>.", "alta automation create");
        }

        if (!string.IsNullOrWhiteSpace(options.Content) && options.UseStdin)
        {
            return UsageError(context, "usage.contentConflict", "Use either --content or --stdin, not both.", "alta automation create");
        }

        var script = NormalizeOptionalText(options.Script);
        var scriptArguments = NormalizeOptionalText(options.ScriptArguments);
        if (script is not null && (!string.IsNullOrWhiteSpace(options.Content) || options.UseStdin))
        {
            return UsageError(context, "usage.contentConflict", "An automation runs a prompt or a script: use --content or --stdin, or --script, not both.", "alta automation create");
        }

        if (script is null && scriptArguments is not null)
        {
            return UsageError(context, "usage.scriptArgsWithoutScript", "--script-args are the arguments of --script: name the script.", "alta automation create");
        }

        if (script is not null && !CodeModeScriptLibrary.IsReference(script))
        {
            return UsageError(context, "usage.invalidScript", "--script is the name of a script of the library: lowercase letters, digits and hyphens (`alta script list`).", "alta automation create");
        }

        if (scriptArguments is not null && !IsJsonObject(scriptArguments))
        {
            return UsageError(context, "usage.invalidScriptArgs", "--script-args is a JSON object, such as {\"pr\": 42}.", "alta automation create");
        }

        var scriptMode = NormalizeOptionalText(options.ScriptMode)?.ToLowerInvariant();
        var scriptAccess = NormalizeOptionalText(options.ScriptAccess)?.ToLowerInvariant();
        if (scriptMode is not (null or "direct") || scriptAccess is not (null or "read" or "write"))
        {
            return UsageError(context, "usage.invalidScriptMode", "--script-mode is `direct`, and --script-access is `read` or `write`.", "alta automation create");
        }

        if ((scriptMode ?? scriptAccess) is not null && script is null || scriptAccess is not null && scriptMode is null)
        {
            return UsageError(context, "usage.scriptModeWithoutScript", "--script-mode is for --script, and --script-access for --script-mode direct.", "alta automation create");
        }

        var prompt = script is not null ? string.Empty
            : options.UseStdin ? await context.Stdin.ReadToEndAsync(context.CancellationToken).ConfigureAwait(false) : options.Content;
        if (script is null && string.IsNullOrWhiteSpace(prompt))
        {
            return UsageError(context, "usage.missingContent", "The prompt is required. Use --content <text> or --stdin, or --script <name>.", "alta automation create");
        }

        var store = NormalizeOptionalText(options.Store)?.ToLowerInvariant() ?? "user";
        if (store is not ("user" or "project"))
        {
            return UsageError(context, "usage.invalidStore", "--store is `user` or `project`.", "alta automation create");
        }

        string? projectId = null;
        string? projectPath = null;
        if (!options.Chat)
        {
            var reference = NormalizeOptionalText(options.Project) ?? NormalizeOptionalText(context.Caller.SourceProjectId);
            if (reference is not null)
            {
                if (!context.TryGetRequired<ProjectCatalog>(nameof(ProjectCatalog), out var catalog))
                {
                    return AltaExitCodes.ServiceUnavailable;
                }

                if (await ResolveProjectAsync(catalog, reference, context, includeArchived: false).ConfigureAwait(false) is not { } project)
                {
                    return NotFound(context, "project.notFound", $"Project '{reference}' was not found.");
                }

                projectId = project.Id;
                projectPath = project.ProjectPath;
            }
        }
        else if (NormalizeOptionalText(options.Project) is not null)
        {
            return UsageError(context, "usage.scopeConflict", "Use either --project or --chat, not both.", "alta automation create");
        }

        var tier = SessionStartTier.Parse(NormalizeOptionalText(options.Tier));
        if (tier is null && NormalizeOptionalText(options.Tier) is not null)
        {
            return UsageError(context, "usage.invalidTier", "`--tier` is complex, standard, quick or a tier of your own, or adaptive, or adaptive:<level> (low, medium, high, max).", "alta automation create");
        }

        if (tier is not null && NormalizeOptionalText(options.Model) is not null)
        {
            return UsageError(context, "usage.modelConflict", "Use either --model or --tier, not both.", "alta automation create");
        }

        if (store == "project" && projectId is null)
        {
            return UsageError(context, "usage.invalidStore", "`--store project` needs a project: a chat is kept in the configuration of the user.", "alta automation create");
        }

        string[] triggers = [.. options.Triggers.Select(static trigger => trigger.Trim()).Where(static trigger => trigger.Length > 0)];
        // The command of a trigger is one nobody reviews.
        if (triggers.Any(IsCommandTrigger) && ReviewsCommands(context))
        {
            return AutomationCommandDenied(context, null);
        }

        if (triggers.Any(IsCommandTrigger) && await ShellTurnedOffAsync(context, null).ConfigureAwait(false))
        {
            return PermissionDenied(context, "automation.shellDisabled", ShellTurnedOffMessage("create an automation that runs a command"));
        }

        if (await RefuseSettingsChangeAsync(context, "create an automation, whose sessions have the tools of their own space and agent prompt").ConfigureAwait(false) is { } settingsRefused)
        {
            return settingsRefused;
        }

        if (!AcceptsAutomationPrompt(context)) return AutomationPermissionDenied(context);

        // The script is checked as a run checks it: in the library of the project, and its arguments; an `event` it declares comes from the trigger.
        if (script is not null && context.Services.Get<CodeModeScriptLibrary>() is { } library
            && CodeModeScriptRunPrompt.Build(library, script, scriptArguments, "---\nevent",
                triggers.Length > 0 && triggers.All(automations.CanSupplyScriptEventObject) ? "{}" : null,
                projectPath, await CallerSpaceFilterAsync(context).ConfigureAwait(false), out var scriptProblem) is null)
        {
            return UsageError(context, "automation.scriptRefused", scriptProblem!, "alta automation create");
        }

        var change = await automations.CreateAsync(new AltaAutomationRequest(name, prompt!)
        {
            Script = script,
            ScriptArguments = scriptArguments,
            ScriptMode = scriptMode,
            ScriptAccess = scriptAccess == "read" ? null : scriptAccess,
            Sandbox = NormalizeOptionalText(options.Sandbox),
            ProjectId = projectId,
            Space = options.Space,
            StoreInProject = store == "project",
            Model = NormalizeOptionalText(options.Model),
            Tier = tier?.Name,
            Agent = NormalizeOptionalText(options.Agent),
            // What would run unattended stays disabled until a person enables it (doc/fleet/access-control.md).
            Enabled = !options.Disabled && !IsSessionCaller(context),
            CatchUp = options.CatchUp,
            Notify = NormalizeOptionalText(options.Notify)?.ToLowerInvariant(),
            Label = NormalizeOptionalText(options.Label),
            Triggers = triggers,
        }, context.CancellationToken).ConfigureAwait(false);
        if (change.Status == "denied")
        {
            return AutomationCommandDenied(context, change.Message);
        }

        if (change.Status != "ok" || change.Id is null || FindAutomation(automations, change.Id) is not { } created)
        {
            return UsageError(context, "automation.refused", change.Message ?? "The automation was not created.", "alta automation create");
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, AutomationRecord(context, "alta.automation.created", created, prompt: false,
            IsSessionCaller(context) ? "It is disabled: what runs unattended is enabled by a person. A person enables it in the Automations tab; `alta automation run <id>` runs it once meanwhile." : null));
        return AltaExitCodes.Success;
    }

    private static async ValueTask<int> HandleAutomationChangeAsync(AltaCommandContext context, string? id, string verb,
        Func<IAltaAutomations, string, Task<AltaAutomationChange>> change)
    {
        if (!TryGetAutomations(context, out var automations))
        {
            return AltaExitCodes.ServiceUnavailable;
        }

        if (IsStartedByAutomation(context, automations))
        {
            return AutomationSessionDenied(context);
        }

        if (NormalizeOptionalText(id) is not { } reference)
        {
            return UsageError(context, "usage.missingAutomation", "An automation id is required.", "alta automation " + verb);
        }

        if (FindAutomation(automations, reference) is not { } automation)
        {
            return AutomationNotFound(context, reference);
        }

        // Enabling it starts its command; disabling it, or removing it, only ends one.
        if (verb == "enable" && automation.Triggers.Any(IsCommandTrigger) && ReviewsCommands(context))
        {
            return AutomationCommandDenied(context, null);
        }

        if (verb == "enable" && automation.Triggers.Any(IsCommandTrigger) && await ShellTurnedOffAsync(context, null).ConfigureAwait(false))
        {
            return PermissionDenied(context, "automation.shellDisabled", ShellTurnedOffMessage("enable an automation that runs a command"));
        }

        if (verb == "enable" && await RefuseSettingsChangeAsync(context, "enable an automation, whose sessions have the tools of their own space and agent prompt").ConfigureAwait(false) is { } settingsRefused)
        {
            return settingsRefused;
        }

        if (verb == "enable" && !AcceptsAutomationPrompt(context)) return AutomationPermissionDenied(context);

        // What would run unattended is enabled by a person, never by an agent (doc/fleet/access-control.md).
        if (verb == "enable" && IsSessionCaller(context))
        {
            return PermissionDenied(context, "automation.needsPerson",
                $"Automation '{automation.Name}' runs by itself once enabled: a person enables it, in the Automations tab. Tell the user it waits for them; `alta automation run {automation.Id}` runs it once meanwhile.");
        }

        var result = await change(automations, automation.Id).ConfigureAwait(false);
        if (result.Status == "not_found")
        {
            return AutomationNotFound(context, reference);
        }

        if (result.Status == "denied")
        {
            return AutomationCommandDenied(context, result.Message);
        }

        if (result.Status != "ok")
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "automation.refused", AltaExitCodes.Failure, result.Message ?? "The automation was not changed.");
            return AltaExitCodes.Failure;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = verb == "delete" ? "alta.automation.deleted" : "alta.automation.changed",
            version = 1,
            correlationId = context.CorrelationId,
            id = automation.Id,
            name = automation.Name,
            enabled = verb == "delete" ? (bool?)null : verb == "enable",
        });
        return AltaExitCodes.Success;
    }

    // By its id, or by the start of it when that names one automation only.
    private static AltaAutomation? FindAutomation(IAltaAutomations automations, string reference)
    {
        var all = automations.List();
        if (all.FirstOrDefault(automation => string.Equals(automation.Id, reference, StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
        var matches = reference.Length < 4 ? [] : all.Where(automation => automation.Id.StartsWith(reference, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static int AutomationNotFound(AltaCommandContext context, string id)
        => NotFound(context, "automation.notFound", $"Automation '{id}' was not found. List the automations with `alta automation list`.");

    // A caller that is a session is an agent; a person calls from no session (the window, the command line).
    private static bool IsSessionCaller(AltaCommandContext context) => NormalizeOptionalText(context.Caller.SourceSessionId) is not null;

    private static object AutomationRecord(AltaCommandContext context, string type, AltaAutomation automation, bool prompt, string? note = null) => new
    {
        type,
        version = 1,
        correlationId = context.CorrelationId,
        id = automation.Id,
        name = automation.Name,
        enabled = automation.Enabled,
        runsIn = automation.ProjectId is null ? "chat" : "project",
        projectId = automation.ProjectId,
        projectPath = automation.ProjectPath,
        space = automation.Space,
        triggers = automation.Triggers,
        model = automation.Model,
        tier = automation.Tier,
        agent = automation.Agent,
        nextRunAt = automation.NextRunAt,
        running = automation.Running,
        allowed = automation.Allowed,
        problem = automation.Problem,
        file = automation.File,
        script = automation.Script,
        prompt = prompt && automation.Script is null ? automation.Prompt : null,
        autonomy = automation.Autonomy is { } autonomy ? new
        {
            allowedTools = autonomy.AllowedTools, maxCallsPerHour = autonomy.MaxCallsPerHour, approvalTimeout = autonomy.ApprovalTimeout,
            onTimeout = autonomy.OnTimeout, approvers = autonomy.Approvers,
        } : null,
        note,
    };

    private static object AutomationRunRecord(AltaCommandContext context, AltaAutomationRun run) => new
    {
        type = "alta.automation.run",
        version = 1,
        correlationId = context.CorrelationId,
        id = run.Id,
        automationId = run.AutomationId,
        name = run.Name,
        status = run.Status,
        trigger = run.Trigger,
        detail = run.Detail,
        sessionId = run.SessionId,
        projectId = run.ProjectId,
        startedAt = run.StartedAt,
        endedAt = run.EndedAt,
        message = run.Message,
        machineId = run.MachineId,
    };

    private sealed class AutomationCreateOptions
    {
        public string? Name { get; set; }

        public string? Content { get; set; }

        public bool UseStdin { get; set; }

        public List<string> Triggers { get; } = [];

        public string? Project { get; set; }

        public bool Chat { get; set; }

        public string? Store { get; set; }

        public string? Model { get; set; }

        public string? Space { get; set; }
        public string? Tier { get; set; }

        public string? Agent { get; set; }

        public bool Disabled { get; set; }

        public bool CatchUp { get; set; }

        public string? Notify { get; set; }

        public string? Label { get; set; }

        public string? Script { get; set; }

        public string? ScriptArguments { get; set; }

        public string? ScriptMode { get; set; }

        public string? ScriptAccess { get; set; }

        public string? Sandbox { get; set; }
    }

    private static bool IsJsonObject(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
