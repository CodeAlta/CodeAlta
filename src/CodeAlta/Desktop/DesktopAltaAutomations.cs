using System.Globalization;
using CodeAlta.Automations;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;

namespace CodeAlta.Desktop;

/// <summary>
/// Gives the <c>alta automation</c> commands the automations of the application: the ones the window lists.
/// </summary>
/// <param name="automations">The automations of the application.</param>
/// <param name="projects">The host's project catalog, for the folder of the project a new automation runs in.</param>
/// <param name="acceptsCommands">
/// Whether a session may give an automation a command to run: not in a host that has the user review the commands
/// of its sessions.
/// </param>
/// <param name="placement">What places automations on machines, which takes their runs over through their servers; null without a fleet.</param>
/// <param name="serverWaiting">The runs of machines of servers that wait for this computer's person, from the messages of those servers; null without servers.</param>
internal sealed class DesktopAltaAutomations(AutomationService automations, ProjectCatalog projects, bool acceptsCommands = true, Fleet.DesktopAutomationPlacement? placement = null,
    Func<CancellationToken, Task<IReadOnlyList<AltaWaitingRun>>>? serverWaiting = null)
    : IAltaAutomations
{
    private const string CommandDenied = "This host has the user review the commands of its sessions: a session cannot create or enable an automation that runs a command. The user creates it in the Automations tab.";

    /// <inheritdoc />
    public bool CanSupplyScriptEventObject(string trigger)
        => AutomationTriggerText.TryParse(trigger, out var parsed, out _) && parsed is { IsEvent: true } or { IsSource: true };

    /// <inheritdoc />
    public IReadOnlyList<AltaAutomation> List() => [.. automations.Snapshot.Entries.Select(Automation)];

    /// <inheritdoc />
    public IReadOnlyList<AltaAutomationRun> ListRuns(string? id, int limit) => [.. automations.Runs(id, Math.Clamp(limit, 1, 1000)).Select(Run)];

    /// <inheritdoc />
    public async Task<AltaAutomationChange> TakeOverAsync(string runId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(runId) || runId.Length > 256 || runId.Any(char.IsControl)) return new("not_found");
        var (status, message, sessionId) = await AutomationTakeOvers.TakeOverAsync(automations, placement, null, runId.Trim(), cancellationToken).ConfigureAwait(false);
        return new(status, sessionId, message);
    }

    /// <inheritdoc />
    public async Task<AltaAutomationChange> TakeOverAsync(string runId, string machineId, string automationId, CancellationToken cancellationToken)
    {
        if (!IsName(runId) || !IsName(machineId) || !AutomationDefinition.IsId(automationId)) return new("not_found");
        if (placement is null) return new("refused", null, "Its machine is reached from no fleet here.");
        var (status, message, _) = (await placement.TakeOverAsync(automationId, machineId, runId.Trim(), cancellationToken).ConfigureAwait(false)).Status();
        return new(status, null, message);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AltaWaitingRun>> ListWaitingAsync(CancellationToken cancellationToken)
    {
        var waiting = new List<AltaWaitingRun>();
        foreach (var run in automations.Runs(null, 1000).Where(static run => run.Status == AutomationRun.Waiting))
            waiting.Add(new AltaWaitingRun(run.Id, run.AutomationId, run.Name, null, null, run.SessionId, run.StartedAt));
        if (placement is not null)
        {
            foreach (var entry in automations.Snapshot.Entries.Where(static entry => entry.Definition.IsPlaced))
            {
                foreach (var run in placement.Runs(entry.Id).Where(static run => run.Status == AutomationRun.Waiting))
                    waiting.Add(new AltaWaitingRun(run.Id, entry.Id, entry.Definition.Name, run.MachineId ?? entry.Definition.RunsOn, null, run.SessionId, run.StartedAt));
            }
        }

        // What the servers told the person waits, unless this computer already lists that run.
        if (serverWaiting is not null)
        {
            foreach (var run in await serverWaiting(cancellationToken).ConfigureAwait(false))
            {
                if (!waiting.Any(other => other.RunId == run.RunId)) waiting.Add(run);
            }
        }

        return [.. waiting.OrderByDescending(static run => run.Since)];
    }

    /// <inheritdoc />
    public async Task<AltaAutomationChange> FinishWorkAsync(string runId, bool succeeded, CancellationToken cancellationToken)
    {
        if (!IsName(runId)) return new("not_found");
        var (status, message) = await automations.FinishWorkAsync(runId.Trim(), succeeded).ConfigureAwait(false);
        return new(status, runId.Trim(), message);
    }

    private static bool IsName(string? text) => text is { Length: > 0 and <= 256 } && !text.Any(char.IsControl);

    /// <inheritdoc />
    public AltaAutomationRun? FindRunOfSession(string sessionId)
        => string.IsNullOrWhiteSpace(sessionId) ? null : automations.RunOfSession(sessionId.Trim()) is { } run ? Run(run) : null;

    /// <inheritdoc />
    public async Task<AltaAutomationRun?> RunAsync(string id, CancellationToken cancellationToken)
        => await automations.RunAsync(id, cancellationToken).ConfigureAwait(false) is { } run ? Run(run) : null;

    /// <inheritdoc />
    public async Task<AltaAutomationChange> CreateAsync(AltaAutomationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AutomationModelRef.TryParse(request.Model, out var model, out var problem)) return new("refused", null, problem);
        var tier = SessionStartTier.Parse(request.Tier);
        if (tier is null && !string.IsNullOrWhiteSpace(request.Tier)) return new("refused", null, AutomationConfig.TierProblem);
        var triggers = new List<AutomationTrigger>();
        foreach (var text in request.Triggers)
        {
            if (!AutomationTriggerText.TryParse(text, out var trigger, out problem)) return new("refused", null, problem);
            // The command of a trigger is one nobody reviewed.
            if (trigger!.IsCommand && !acceptsCommands) return new("denied", null, CommandDenied);
            triggers.Add(trigger);
        }

        string? folder = null;
        if (request.ProjectId is { } projectId)
        {
            var project = await projects.GetByIdAsync(projectId, cancellationToken).ConfigureAwait(false);
            if (project is null || project.Archived) return new("refused", null, "Its project is not one of the projects of CodeAlta.");
            folder = project.ProjectPath;
        }
        else if (request.StoreInProject)
        {
            return new("refused", null, "A chat is kept in the configuration of the user.");
        }

        var definition = new AutomationDefinition(AutomationDefinition.NewId(), request.Name ?? string.Empty)
        {
            Prompt = request.Script is null ? request.Prompt ?? string.Empty : string.Empty,
            Script = request.Script,
            ScriptArguments = request.Script is null ? null : request.ScriptArguments,
            ScriptMode = request.Script is null ? null : request.ScriptMode,
            ScriptAccess = request.Script is null ? null : request.ScriptAccess,
            Sandbox = string.IsNullOrWhiteSpace(request.Sandbox) ? null : request.Sandbox.Trim(),
            Enabled = request.Enabled,
            Space = request.Space,
            Project = request.StoreInProject ? null : folder,
            Model = model,
            Tier = tier,
            Agent = string.IsNullOrWhiteSpace(request.Agent) ? null : request.Agent.Trim(),
            CatchUp = request.CatchUp,
            Notify = request.Notify,
            Label = request.Label,
            Triggers = triggers,
        };
        return await automations.SaveAsync(definition, request.StoreInProject ? request.ProjectId : null, cancellationToken).ConfigureAwait(false) is { } refused
            ? new("refused", null, refused) : new("ok", definition.Id);
    }

    /// <inheritdoc />
    public async Task<AltaAutomationChange> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken)
    {
        if (automations.Snapshot.Find(id) is not { } entry) return new("not_found");
        // Enabling it starts its command; disabling it, or removing it, only ends one.
        if (enabled && !acceptsCommands && entry.Definition.Triggers.Any(static trigger => trigger.IsCommand)) return new("denied", id, CommandDenied);
        return await automations.SetEnabledAsync(id, enabled, cancellationToken).ConfigureAwait(false) is { } refused ? new("refused", id, refused) : new("ok", id);
    }

    /// <inheritdoc />
    public async Task<AltaAutomationChange> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        if (automations.Snapshot.Find(id) is null) return new("not_found");
        return await automations.DeleteAsync(id, cancellationToken).ConfigureAwait(false) is { } refused ? new("refused", id, refused) : new("ok", id);
    }

    private AltaAutomation Automation(AutomationEntry entry)
        => new(entry.Id, entry.Definition.Name, entry.Definition.Enabled, entry.Definition.Prompt, entry.ProjectId, entry.ProjectPath, entry.Source.FilePath,
            entry.Definition.Model.Format(), entry.Definition.Agent, [.. entry.Definition.Triggers.Select(AutomationTriggerText.Format)], entry.Problem,
            automations.NextDue(entry.Id), automations.IsRunning(entry.Id), automations.IsAllowed(entry))
            {
                Space = entry.Definition.Space,
                Tier = entry.Definition.Tier?.Name,
                Script = entry.Definition.Script,
                Autonomy = entry.Definition.Autonomy is { } autonomy
                    ? new(autonomy.AllowedTools, autonomy.MaxCallsPerHour, autonomy.ApprovalTimeout, autonomy.OnTimeout, autonomy.Approvers) : null,
            };

    private static AltaAutomationRun Run(AutomationRun run)
        => new(run.Id, run.AutomationId, run.Name, run.SessionId, run.ProjectId, run.StartedAt, run.EndedAt, run.Trigger, run.Detail, run.Status, run.Message);
}

/// <summary>
/// A trigger on one line, as the <c>alta automation</c> commands show and take it: <c>daily@09:00,17:30</c>,
/// <c>hourly@15</c>, <c>hourly@15/2</c>, <c>weekly@mon,thu@08:30</c>, <c>cron@0 9 * * 1-5</c>, <c>issue@opened</c>,
/// <c>issue@labeled:bug</c>, <c>issue@ready</c>, <c>pull_request@updated</c>, <c>pull_request@labeled:review</c>, the repository ones with
/// <c>+anyone</c> for items of any author, <c>jira@created</c>, <c>jira@updated</c>,
/// <c>command@gh run watch 123 --exit-status</c>. What follows <c>command@</c> is the command, whatever it holds;
/// the folder a command trigger names is not part of this form.
/// </summary>
internal static class AutomationTriggerText
{
    /// <summary>Writes a trigger.</summary>
    internal static string Format(AutomationTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return trigger.Kind switch
        {
            AutomationTriggerKind.Hourly => "hourly@" + trigger.Minute.ToString(CultureInfo.InvariantCulture) + (trigger.Every == 1 ? string.Empty : "/" + trigger.Every.ToString(CultureInfo.InvariantCulture)),
            AutomationTriggerKind.Daily => "daily@" + string.Join(',', trigger.At),
            AutomationTriggerKind.Weekly => "weekly@" + string.Join(',', trigger.Days.Select(static day => AutomationTrigger.DayNames[(int)day])) + "@" + string.Join(',', trigger.At),
            AutomationTriggerKind.Cron => "cron@" + trigger.Expression,
            AutomationTriggerKind.Command => "command@" + trigger.Command,
            // A trigger of a source without settings is its type and its events, as it is written.
            _ when trigger is { IsSource: true, Settings.Count: 0 } => trigger.Source + (trigger.On.Count > 0 ? "@" + string.Join(',', trigger.On) : string.Empty),
            // A trigger of another tool or of a source has settings of its own: the inline table of a configuration file.
            _ when trigger.IsIntegration || trigger.IsSource => AutomationConfig.Format(trigger),
            // A label ending in +anyone would collide with the author suffix: keep it lossless as a table.
            _ when trigger.Label is { } special && special.EndsWith("+anyone", StringComparison.OrdinalIgnoreCase) => AutomationConfig.Format(trigger),
            _ => trigger.KindName + "@" + trigger.Event + (trigger.Label is { } label ? ":" + label : string.Empty)
                + (trigger.Authors == AutomationAuthors.Anyone ? "+anyone" : string.Empty),
        };
    }

    /// <summary>Reads a trigger.</summary>
    /// <returns>Whether the text is a trigger that can run; otherwise <paramref name="problem"/> says why not.</returns>
    internal static bool TryParse(string? text, out AutomationTrigger? trigger, out string? problem)
    {
        (trigger, problem) = (null, null);
        var value = text?.Trim() ?? string.Empty;
        if (value.StartsWith('{')) return TryParseTable(value, out trigger, out problem);
        var at = value.IndexOf('@');
        var name = (at < 0 ? value : value[..at]).Trim().ToLowerInvariant();
        var rest = at < 0 ? string.Empty : value[(at + 1)..].Trim();
        if (name == "pr") name = "pull_request";
        // The trigger of a source, of CodeAlta or of a plugin: its type and the events it starts on, project@added,archived.
        if (!AutomationTrigger.TryParseKind(name, out _) && AutomationSourceTypes.IsType(name))
        {
            trigger = new AutomationTrigger(AutomationTriggerKind.Source)
            {
                Source = name,
                On = [.. rest.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(static on => on.ToLowerInvariant()).Distinct(StringComparer.Ordinal)],
            };
            problem = AutomationConfig.Validate(new AutomationDefinition(AutomationDefinition.NewId(), "trigger") { Prompt = "trigger", Triggers = [trigger] });
            if (problem is null) return true;
            trigger = null;
            return false;
        }

        if (!AutomationTrigger.TryParseKind(name, out var kind))
        {
            problem = $"'{text}' is not a trigger. Write daily@09:00, hourly@15, weekly@mon,thu@08:30, cron@0 9 * * 1-5, issue@opened, pull_request@opened, jira@created, command@<command line>, project@added, automation@failed, <prefix>/<name>@<event> for a trigger of a plugin, or a trigger of another tool as a table, such as {{ type = \"slack\", channel = \"C0123ABCDEF\", app_token = \"${{secret:SLACK_APP}}\", bot_token = \"${{secret:SLACK_BOT}}\" }}.";
            return false;
        }

        if (new AutomationTrigger(kind).IsIntegration)
        {
            problem = $"A {AutomationIntegrationConfig.Name(kind)} trigger has settings of its own: write it as a table, such as {{ type = \"{name}\", ... }}, with its credentials as ${{secret:NAME}}.";
            return false;
        }

        switch (kind)
        {
            case AutomationTriggerKind.Hourly:
                var parts = rest.Split('/');
                if (parts.Length > 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var minute)
                    || !int.TryParse(parts.Length == 2 ? parts[1] : "1", NumberStyles.None, CultureInfo.InvariantCulture, out var every))
                {
                    problem = "An hourly trigger is written hourly@<minute>, or hourly@<minute>/<hours> for every few hours.";
                    return false;
                }

                trigger = new(kind) { Minute = minute, Every = every };
                break;
            case AutomationTriggerKind.Daily:
                if (!TryTimes(rest, out var daily, out problem)) return false;
                trigger = new(kind) { At = daily };
                break;
            case AutomationTriggerKind.Weekly:
                var split = rest.Split('@');
                var days = new List<DayOfWeek>();
                foreach (var day in split[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var index = Array.IndexOf(AutomationTrigger.DayNames, day.ToLowerInvariant());
                    if (index < 0)
                    {
                        problem = $"'{day}' is not a day of the week: sun, mon, tue, wed, thu, fri or sat.";
                        return false;
                    }

                    if (!days.Contains((DayOfWeek)index)) days.Add((DayOfWeek)index);
                }

                if (split.Length != 2 || !TryTimes(split[1], out var weekly, out problem))
                {
                    problem ??= "A weekly trigger is written weekly@<days>@<times>, such as weekly@mon,thu@08:30.";
                    return false;
                }

                days.Sort();
                trigger = new(kind) { Days = days, At = weekly };
                break;
            case AutomationTriggerKind.Cron:
                trigger = new(kind) { Expression = string.Join(' ', rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) };
                break;
            case AutomationTriggerKind.Command:
                // The command is taken as it is written, the marks it holds included.
                trigger = new(kind) { Command = rest };
                break;
            default:
                var anyone = rest.EndsWith("+anyone", StringComparison.OrdinalIgnoreCase);
                var raw = (anyone ? rest[..^"+anyone".Length] : rest).Trim();
                var colon = kind is AutomationTriggerKind.Issue or AutomationTriggerKind.PullRequest ? raw.IndexOf(':') : -1;
                var @event = (colon < 0 ? raw : raw[..colon]).Trim().ToLowerInvariant();
                var label = colon < 0 ? null : raw[(colon + 1)..].Trim() is { Length: > 0 } named ? named : null;
                if (kind == AutomationTriggerKind.Jira) @event = @event is "" or "opened" ? "created" : @event;
                trigger = new(kind)
                {
                    Event = @event.Length == 0 ? "opened" : @event,
                    Label = label,
                    Authors = anyone ? AutomationAuthors.Anyone : AutomationAuthors.Trusted,
                };
                break;
        }

        // What makes the trigger one that can run is said by the same check as for a configuration file.
        problem = AutomationConfig.Validate(new AutomationDefinition(AutomationDefinition.NewId(), "trigger") { Prompt = "trigger", Triggers = [trigger] });
        if (problem is null) return true;
        trigger = null;
        return false;
    }

    // A trigger written as the inline table of a configuration file: { type = "jira_query", jql = "...", ... }.
    private static bool TryParseTable(string text, out AutomationTrigger? trigger, out string? problem)
    {
        (trigger, problem) = (null, null);
        Tomlyn.Model.TomlTable? table;
        try
        {
            table = Tomlyn.TomlSerializer.Deserialize<Tomlyn.Model.TomlTable>("trigger = " + text.ReplaceLineEndings(" "))?["trigger"] as Tomlyn.Model.TomlTable;
        }
        catch (Tomlyn.TomlException exception)
        {
            problem = "The trigger is not a table: " + exception.Message.ReplaceLineEndings(" ");
            return false;
        }

        if (table is null || !AutomationConfig.TryReadTrigger(table, out trigger, out problem))
        {
            problem ??= "A trigger is a table with a type.";
            trigger = null;
            return false;
        }

        problem = AutomationConfig.Validate(new AutomationDefinition(AutomationDefinition.NewId(), "trigger") { Prompt = "trigger", Triggers = [trigger!] });
        if (problem is null) return true;
        trigger = null;
        return false;
    }

    private static bool TryTimes(string text, out List<AutomationTime> times, out string? problem)
    {
        (times, problem) = ([], null);
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!AutomationTime.TryParse(part, out var time))
            {
                problem = $"'{part}' is not a time of day, such as 09:00.";
                return false;
            }

            if (!times.Contains(time)) times.Add(time);
        }

        times.Sort();
        if (times.Count > 0) return true;
        problem = "A time of day is missing, such as 09:00.";
        return false;
    }
}
