using System.Globalization;
using System.Text;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace CodeAlta.Automations;

/// <summary>
/// The automations of one configuration file: each is a table <c>[automations.&lt;guid&gt;]</c>. Reading is on its
/// own, apart from the settings of the application, so that an automation written wrong is reported and nothing
/// else; writing replaces the text of one table and leaves every other character of the file as it is.
/// </summary>
internal static class AutomationConfig
{
    /// <summary>The name of the table that holds the automations.</summary>
    internal const string TableName = "automations";

    /// <summary>The largest configuration file read for its automations, in UTF-16 units.</summary>
    internal const int MaximumContentLength = 1024 * 1024;

    /// <summary>The most automations read from one file.</summary>
    internal const int MaximumAutomations = 64;

    /// <summary>Reads the automations of a configuration file.</summary>
    /// <param name="content">The text of the file.</param>
    /// <param name="source">The file, for what is reported.</param>
    /// <returns>The automations that can run, and what is wrong with the others.</returns>
    internal static (IReadOnlyList<AutomationDefinition> Definitions, IReadOnlyList<AutomationFault> Faults) Read(string content, AutomationSource source)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(source);
        if (content.Length > MaximumContentLength)
            return ([], [new(source, string.Empty, "The configuration file is too large to read its automations.")]);
        if (!content.Contains(TableName, StringComparison.Ordinal)) return ([], []);
        TomlTable root;
        try
        {
            root = TomlSerializer.Deserialize<TomlTable>(content) ?? [];
        }
        catch (TomlException exception)
        {
            return ([], [new(source, string.Empty, "The configuration file cannot be read: " + FirstLine(exception.Message))]);
        }

        if (!root.TryGetValue(TableName, out var value)) return ([], []);
        if (value is not TomlTable tables) return ([], [new(source, string.Empty, "automations is not a table of automations.")]);
        var definitions = new List<AutomationDefinition>();
        var faults = new List<AutomationFault>();
        foreach (var (key, entry) in tables)
        {
            if (definitions.Count + faults.Count == MaximumAutomations)
            {
                faults.Add(new(source, string.Empty, $"Only the first {MaximumAutomations} automations of a file are read."));
                break;
            }

            if (!Guid.TryParseExact(key, "D", out var id)) faults.Add(new(source, key, "The key of an automation is a GUID, such as " + AutomationDefinition.NewId() + "."));
            else if (entry is not TomlTable table) faults.Add(new(source, key, "An automation is a table."));
            else if (definitions.Any(definition => definition.Id == id.ToString("D"))) faults.Add(new(source, key, "Another automation of this file has the same identifier."));
            else if (TryRead(id.ToString("D"), table, source, out var definition, out var problem)) definitions.Add(definition!);
            else faults.Add(new(source, key, problem!));
        }

        return (definitions, faults);
    }

    /// <summary>What is said of a <c>tier</c> that is none.</summary>
    internal const string TierProblem = "The tier of an automation is complex, standard, quick or a tier of your own, or adaptive, or adaptive:<level> (low, medium, high, max).";

    /// <summary>Checks a definition the way reading it back would, before it is written.</summary>
    /// <returns>What is wrong with it, or null.</returns>
    internal static string? Validate(AutomationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!AutomationDefinition.IsId(definition.Id)) return "The identifier of an automation is a GUID.";
        if (string.IsNullOrWhiteSpace(definition.Name)) return "An automation has a name.";
        if (definition.Name.Length > AutomationDefinition.MaximumNameLength || definition.Name.Any(char.IsControl)) return $"The name of an automation is one line of at most {AutomationDefinition.MaximumNameLength} characters.";
        if (definition.Script is { } script)
        {
            if (!CodeAlta.Orchestration.Runtime.Scripts.CodeModeScriptLibrary.IsReference(script))
                return "The script of an automation is the name of a script of the library: lowercase letters, digits and hyphens.";
            if (definition.Prompt.Length > 0) return "An automation runs a prompt or a script, not both.";
            if (definition.ScriptArguments is { } arguments && !IsObject(arguments)) return "The arguments of a script are a JSON object, such as { \"pr\": 42 }.";
            if (definition.ScriptMode is not (null or AutomationDefinition.DirectMode)) return "The mode of a script is direct, to run it without a model, or nothing.";
            if (definition.ScriptAccess is not (null or AutomationDefinition.ReadAccess or AutomationDefinition.WriteAccess)) return "The access of a script is read or write.";
            if (definition.ScriptAccess is not null && definition.ScriptMode is null) return "The access of a script is for a script that runs without a model (script_mode = \"direct\").";
        }
        else if (definition.ScriptArguments is not null || definition.ScriptMode is not null || definition.ScriptAccess is not null)
        {
            return "Arguments, a mode and an access are for an automation that runs a script.";
        }
        else if (string.IsNullOrWhiteSpace(definition.Prompt))
        {
            return "An automation has a prompt.";
        }

        if (definition.Prompt.Length > AutomationDefinition.MaximumPromptLength) return $"The prompt of an automation has at most {AutomationDefinition.MaximumPromptLength} characters.";
        if (definition.Prompt.Any(static character => char.IsControl(character) && character is not ('\n' or '\t')) || !IsWellFormed(definition.Prompt))
            return "The prompt of an automation is plain text.";
        if (definition.Space is { } space && !SpaceDescriptor.IsValidId(space)) return $"'{space}' is not the identifier of a space.";
        if (definition.Project is { } project && (project.Length is 0 or > 4096 || project.Any(char.IsControl))) return "The project of an automation is the path of its folder.";
        if (definition.RunsOn is { } machine && (machine.Length is 0 or > AutomationDefinition.MaximumMachineLength || machine.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character))))
            return "The machine an automation runs on is the id of a paired machine.";
        if (definition.RunsOnTags is { } tags)
        {
            if (definition.RunsOn is not null) return "An automation runs on one machine or on the machines with some tags, not both.";
            if (tags.Count is 0 or > AutomationDefinition.MaximumTags || !tags.All(AutomationDefinition.IsTag)
                || tags.Distinct(StringComparer.OrdinalIgnoreCase).Count() != tags.Count)
                return $"The tags an automation runs on are 1 to {AutomationDefinition.MaximumTags} tags of machines, each letters, digits, -, _, . and :, such as runs_on = {{ tags = [\"gpu\", \"linux\"] }}.";
            if (definition.Triggers.FirstOrDefault(static trigger => !AutomationPools.Takes(trigger)) is { } kept)
                return $"The machines with some tags take schedules, cron, issues, pull requests and Jira, not a {kept.KindName} trigger: {AutomationPools.Why(kept)}";
        }

        if (definition.TimeZone is { } zone && (zone.Length is 0 or > 64 || zone.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character))
                || definition.FindTimeZone() is null))
            return "The time zone of an automation is the id of a time zone this machine knows, such as Europe/Paris.";
        if (definition.MaxRuns is { } maxRuns && maxRuns is < 1 or > AutomationDefinition.MaximumRuns)
            return $"max_runs is how many runs of the automation work at once on a machine: 1 to {AutomationDefinition.MaximumRuns}.";
        if (definition.Notify is not (null or AutomationDefinition.NotifyAlways or AutomationDefinition.NotifyFailures))
            return "notify is always (every run that ends tells you) or failures (a run that fails does).";
        if (definition.Label is { } label && (!SpaceDescriptor.IsValidName(label) || label.Length > LabelDescriptor.MaximumNameLength))
            return $"The label of the runs of an automation is the id or the name of a label for sessions: 1 to {LabelDescriptor.MaximumNameLength} characters on one line.";
        if (definition.PublishTo is { } scope && (scope != "organization" && !(scope.StartsWith("team:", StringComparison.Ordinal) && scope.Length is > 5 and <= 133
                && !scope.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character))) || !definition.IsPlaced))
            return "An automation is published to a team (team:<id>) or to the organization of the machine it runs on.";
        if (definition.Tier is not null)
        {
            if (!definition.Model.IsEmpty) return "An automation runs on a tier or on a model, not both.";
            if (definition.IsPlaced) return "A tier is one of the machine that runs the automation: an automation that runs on another machine names its model.";
        }

        if (definition.Agent is { } agent && (agent.Length is 0 or > 256 || agent.Any(char.IsControl))) return "The agent prompt of an automation is a name.";
        if (definition.PermissionMode is { } mode && (mode.Length is 0 or > 64 || mode.Any(char.IsControl) || mode.Trim() != mode))
            return "The permission mode of an automation is a name.";
        if (definition.Sandbox is { } sandbox && (sandbox.Length is 0 or > 256 || sandbox.Any(char.IsControl) || sandbox.Trim() != sandbox))
            return "The sandbox of an automation is the name of a profile, or off.";
        if (definition.Environment is { } environment
            && (environment.Length is 0 or > 64 || !environment.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')))
            return "The environment of an automation is the name of an environment of the fleet: letters, digits, - and _, at most 64.";
        if (definition.Autonomy?.Validate() is { } autonomy) return autonomy;
        if (definition.Triggers.Count > AutomationDefinition.MaximumTriggers) return $"An automation has at most {AutomationDefinition.MaximumTriggers} triggers.";
        foreach (var trigger in definition.Triggers)
        {
            if (trigger.IsCommand)
            {
                if (string.IsNullOrWhiteSpace(trigger.Command)) return "A command trigger has a command.";
                if (trigger.Command.Length > AutomationTrigger.MaximumCommandLength || trigger.Command.Any(char.IsControl) || !IsWellFormed(trigger.Command))
                    return $"The command of a trigger is one line of at most {AutomationTrigger.MaximumCommandLength} characters.";
                if (trigger.Folder is { } folder && (string.IsNullOrWhiteSpace(folder) || folder.Length > AutomationTrigger.MaximumFolderLength || folder.Any(char.IsControl) || !IsWellFormed(folder)))
                    return "The folder of a command trigger is a path.";
            }
            else if (trigger.IsIntegration)
            {
                if (AutomationIntegrationConfig.Validate(trigger) is { } integration) return integration;
            }
            else if (trigger.IsSource)
            {
                if (AutomationSourceConfig.Validate(trigger) is { } source) return source;
            }
            else if (trigger.IsSchedule)
            {
                if (!AutomationSchedule.TryCreate(trigger, out _, out var error)) return error;
                if (trigger.Expression is { Length: > AutomationTrigger.MaximumExpressionLength }) return "The cron expression is too long.";
            }
            else if (trigger.IsTracker)
            {
                if (trigger.Event is not ("created" or "updated")) return "A Jira trigger starts when an issue is created or updated.";
            }
            else if (trigger.Kind == AutomationTriggerKind.Issue ? trigger.Event is not ("opened" or "labeled" or "ready") : trigger.Event is not ("opened" or "updated" or "labeled"))
            {
                return trigger.Kind == AutomationTriggerKind.Issue ? "An issue trigger starts when an issue is opened, labeled or ready." : "A pull request trigger starts when one is opened, updated or labeled.";
            }
            else if (trigger.IsReady && definition.IsDirect)
            {
                return "A ready trigger needs a session to finish its work, not a script without a model.";
            }
            else if (trigger.Event == "labeled" || trigger.IsReady && trigger.Label is not null)
            {
                if (string.IsNullOrWhiteSpace(trigger.Label)) return "A labeled trigger names the label to watch.";
                if (trigger.Label.Length > AutomationTrigger.MaximumLabelLength || trigger.Label.Any(char.IsControl) || !IsWellFormed(trigger.Label) || trigger.Label.Trim() != trigger.Label)
                    return $"The label of a trigger is one line of at most {AutomationTrigger.MaximumLabelLength} characters.";
                if (trigger.IsReady && AutomationService.ReadyLabelProblem(trigger.Label) is { } ready) return ready;
            }
            else if (trigger.Label is not null)
            {
                return "label is for a labeled trigger.";
            }
        }

        return definition.Triggers.Select(static trigger => trigger.Key).Distinct(StringComparer.Ordinal).Count() == definition.Triggers.Count
            ? null : "Two triggers of the automation are the same.";
    }

    /// <summary>Writes an automation in the text of a configuration file: over its table when it has one, at the end otherwise.</summary>
    /// <param name="content">The text of the file; empty for a file that does not exist yet.</param>
    /// <param name="definition">The automation, already valid.</param>
    /// <returns>The new text of the file.</returns>
    /// <exception cref="InvalidDataException">The file cannot be parsed, or the automation is not written as a table of its own.</exception>
    internal static string Write(string content, AutomationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(definition);
        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var text = Format(definition, newline);
        var ranges = Locate(content, definition.Id);
        if (ranges.Count == 0)
        {
            var separator = content.Length == 0 ? string.Empty : content.EndsWith('\n') ? newline : newline + newline;
            return content + separator + text;
        }

        // The table takes the place of the first of its parts; a trigger written as a table of its own goes with it.
        var builder = new StringBuilder(content);
        for (var index = ranges.Count - 1; index > 0; index--) RemoveWithBlankLine(builder, ranges[index]);
        builder.Remove(ranges[0].Start, ranges[0].Length).Insert(ranges[0].Start, text);
        return builder.ToString();
    }

    /// <summary>Removes an automation from the text of a configuration file.</summary>
    /// <returns>The new text, or the same text when the file has no such automation.</returns>
    /// <exception cref="InvalidDataException">The file cannot be parsed, or the automation is not written as a table of its own.</exception>
    internal static string Remove(string content, string id)
    {
        ArgumentNullException.ThrowIfNull(content);
        var ranges = Locate(content, id);
        if (ranges.Count == 0) return content;
        var builder = new StringBuilder(content);
        for (var index = ranges.Count - 1; index >= 0; index--) RemoveWithBlankLine(builder, ranges[index]);
        return builder.ToString();
    }

    // The blank line that set a table apart goes with it.
    private static void RemoveWithBlankLine(StringBuilder builder, (int Start, int Length) range)
    {
        var (start, length) = range;
        if (start >= 2 && builder[start - 1] == '\n' && (builder[start - 2] == '\n' || start >= 3 && builder[start - 2] == '\r' && builder[start - 3] == '\n'))
        {
            var blank = builder[start - 2] == '\r' ? 2 : 1;
            (start, length) = (start - blank, length + blank);
        }

        builder.Remove(start, length);
    }

    // The text of each table of the automation, in the order of the file: from the start of the line of its header
    // to the end of the line of its last value.
    private static List<(int Start, int Length)> Locate(string content, string id)
    {
        if (content.Length == 0) return [];
        DocumentSyntax document;
        try
        {
            document = SyntaxParser.ParseStrict(content);
        }
        catch (TomlException exception)
        {
            throw new InvalidDataException("The configuration file cannot be read: " + FirstLine(exception.Message), exception);
        }

        var ranges = new List<(int Start, int Length)>();
        foreach (var table in document.Tables)
        {
            var name = Parts(table.Name);
            if (name.Count < 2 || name[0] != TableName || !string.Equals(name[1], id, StringComparison.OrdinalIgnoreCase)) continue;
            var start = table.Span.Start.Offset;
            while (start > 0 && content[start - 1] is ' ' or '\t') start--;
            var end = table.Span.End.Offset + 1;
            while (end < content.Length && content[end - 1] != '\n') end++;
            ranges.Add((start, Math.Min(end, content.Length) - start));
        }

        if (ranges.Count > 0) return ranges;
        // Written another way (a dotted key, an inline table): replacing text would not replace it.
        var (definitions, faults) = Read(content, new AutomationSource(string.Empty, null, null));
        return definitions.Any(definition => definition.Id == id) || faults.Any(fault => string.Equals(fault.Key, id, StringComparison.OrdinalIgnoreCase))
            ? throw new InvalidDataException("This automation is not written as a table of its own. Edit it in the configuration file.")
            : ranges;
    }

    private static List<string> Parts(KeySyntax? key)
    {
        var parts = new List<string>();
        if (key?.Key is null) return parts;
        parts.Add(Part(key.Key));
        foreach (var dotted in key.DotKeys) parts.Add(Part(dotted.Key));
        return parts;

        static string Part(BareKeyOrStringValueSyntax? part) => part switch
        {
            BareKeySyntax bare => bare.Key?.Text ?? string.Empty,
            StringValueSyntax text => text.Value ?? string.Empty,
            _ => string.Empty,
        };
    }

    private static bool TryRead(string id, TomlTable table, AutomationSource source, out AutomationDefinition? definition, out string? problem)
    {
        definition = null;
        if (!TryText(table, "name", out var name, out problem) || !TryText(table, "prompt", out var prompt, out problem)
            || !TryText(table, "project", out var project, out problem) || !TryText(table, "model", out var model, out problem)
            || !TryText(table, "agent", out var agent, out problem) || !TryFlag(table, "enabled", true, out var enabled, out problem)
            || !TryFlag(table, "catch_up", false, out var catchUp, out problem) || !TryText(table, "permission_mode", out var permissionMode, out problem)
            || !TryText(table, "sandbox", out var sandbox, out problem) || !TryText(table, "script", out var script, out problem)
            || !TryText(table, "script_args", out var scriptArguments, out problem) || !TryFlag(table, "sub_sessions", true, out var subSessions, out problem)
            || !TryRunsOn(table, out var runsOn, out var runsOnTags, out problem) || !TryText(table, "environment", out var environment, out problem)
            || !TryText(table, "publish_to", out var publishTo, out problem) || !TryText(table, "script_mode", out var scriptMode, out problem)
            || !TryText(table, "script_access", out var scriptAccess, out problem) || !TryText(table, "time_zone", out var timeZone, out problem)
            || !TryText(table, "tier", out var tierName, out problem) || !TryText(table, "notify", out var notify, out problem)
            || !TryText(table, "label", out var label, out problem) || !TryText(table, "space", out var space, out problem)) return false;
        int? maxRuns = null;
        if (table.TryGetValue("max_runs", out var maxRunsValue))
        {
            if (maxRunsValue is not long read || read is < 1 or > AutomationDefinition.MaximumRuns)
            {
                problem = $"max_runs is how many runs of the automation work at once on a machine: 1 to {AutomationDefinition.MaximumRuns}.";
                return false;
            }

            maxRuns = (int)read;
        }
        bool? review = null;
        if (table.ContainsKey("review_before_commit"))
        {
            if (!TryFlag(table, "review_before_commit", false, out var flag, out problem)) return false;
            review = flag;
        }

        if (!AutomationModelRef.TryParse(model, out var reference, out problem)) return false;
        var tier = SessionStartTier.Parse(Blank(tierName));
        if (tier is null && Blank(tierName) is not null)
        {
            problem = TierProblem;
            return false;
        }

        AutomationAutonomy? autonomy = null;
        if (table.TryGetValue("autonomy", out var autonomyValue))
        {
            if (autonomyValue is not TomlTable autonomyTable || !TryReadAutonomy(autonomyTable, out autonomy, out problem))
            {
                problem ??= "autonomy is a table, such as { allowed_tools = [\"restart_pod\"], approval_timeout = 30 }.";
                return false;
            }
        }

        var triggers = new List<AutomationTrigger>();
        if (table.TryGetValue("triggers", out var value))
        {
            var items = value switch
            {
                TomlTableArray array => array.Cast<object>(),
                TomlArray array => array.Cast<object>(),
                TomlTable single => [single],
                _ => null,
            };
            if (items is null)
            {
                problem = "triggers is a list of tables.";
                return false;
            }

            foreach (var item in items)
            {
                if (item is not TomlTable trigger || !TryReadTrigger(trigger, out var read, out problem))
                {
                    problem ??= "A trigger is a table with a type.";
                    return false;
                }

                triggers.Add(read!);
            }
        }

        definition = new AutomationDefinition(id, (name ?? string.Empty).Trim())
        {
            Enabled = enabled,
            Prompt = (prompt ?? string.Empty).ReplaceLineEndings("\n").Trim(),
            Script = Blank(script),
            ScriptArguments = Blank(scriptArguments),
            ScriptMode = Blank(scriptMode)?.ToLowerInvariant(),
            ScriptAccess = Blank(scriptAccess)?.ToLowerInvariant(),
            Space = space,
            // The folder a project automation runs in is the one of its file.
            Project = source.IsGlobal ? Blank(project) : null,
            // Only an automation of the user is placed on another machine; one a device assigned here runs here.
            RunsOn = source.IsGlobal && !source.IsAssigned ? Blank(runsOn) : null,
            RunsOnTags = source.IsGlobal && !source.IsAssigned ? runsOnTags : null,
            PublishTo = source.IsGlobal && !source.IsAssigned ? Blank(publishTo) : null,
            MaxRuns = maxRuns,
            TimeZone = Blank(timeZone),
            Model = reference,
            Tier = tier,
            Agent = Blank(agent),
            PermissionMode = Blank(permissionMode),
            ReviewBeforeCommit = review,
            Sandbox = Blank(sandbox),
            Environment = Blank(environment),
            SessionOptions = AgentSessionOptions.Stored(new AgentSessionOptions { SubSessions = subSessions }),
            Autonomy = autonomy,
            CatchUp = catchUp,
            Triggers = triggers,
            Notify = Blank(notify)?.ToLowerInvariant(),
            Label = Blank(label),
        };
        problem = Validate(definition) ?? SourceProblem(definition, source);
        return problem is null;
    }

    /// <summary>What an automation may not do in the file it is in, or null.</summary>
    internal static string? SourceProblem(AutomationDefinition definition, AutomationSource source)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsGlobal && definition.Space is not null) return "Only an automation in your own configuration can choose its space.";
        // Edits and commands without a sandbox, with nobody to approve them, are what the user says in their own file only.
        if (!source.IsGlobal && definition is { IsDirect: true, ScriptAccess: AutomationDefinition.WriteAccess }
            && (definition.Sandbox is null || string.Equals(definition.Sandbox, "off", StringComparison.OrdinalIgnoreCase)))
            return "An automation of a project that writes without a model names its sandbox profile: only your own configuration runs one without a sandbox.";
        return null;
    }

    // autonomy = { allowed_tools = [...], max_calls_per_hour = N, approval_timeout = minutes, on_timeout = "stop", approvers = "owner" }
    private static bool TryReadAutonomy(TomlTable table, out AutomationAutonomy? autonomy, out string? problem)
    {
        autonomy = null;
        foreach (var key in table.Keys)
        {
            if (key is not ("allowed_tools" or "max_calls_per_hour" or "approval_timeout" or "on_timeout" or "approvers" or "oncall"))
            {
                problem = $"autonomy has no {key}: allowed_tools, max_calls_per_hour, approval_timeout, on_timeout, approvers or oncall.";
                return false;
            }
        }

        if (!AutomationToolConfig.TryRead(table, out var tools, out var described, out problem) || !TryText(table, "on_timeout", out var onTimeout, out problem)
            || !TryText(table, "approvers", out var approvers, out problem)) return false;
        AutomationOnCall? onCall = null;
        if (table.TryGetValue("oncall", out var onCallValue))
        {
            if (onCallValue is not TomlTable onCallTable || onCallTable.Keys.Any(static key => key is not ("source" or "schedule" or "token" or "region"))
                || !TryText(onCallTable, "source", out var source, out problem) || !TryText(onCallTable, "schedule", out var schedule, out problem)
                || !TryText(onCallTable, "token", out var token, out problem) || !TryText(onCallTable, "region", out var region, out problem))
            {
                problem ??= "oncall is a table: { source = \"pagerduty\", schedule = \"…\", token = \"${secret:NAME}\" }, with region = \"eu\" for Opsgenie in Europe.";
                return false;
            }

            onCall = new AutomationOnCall((source ?? string.Empty).Trim().ToLowerInvariant(), (schedule ?? string.Empty).Trim(), (token ?? string.Empty).Trim())
            {
                Region = Blank(region)?.ToLowerInvariant(),
            };
        }

        int? calls = null, timeout = null;
        foreach (var (key, assign) in new (string, Action<int>)[] { ("max_calls_per_hour", value => calls = value), ("approval_timeout", value => timeout = value) })
        {
            if (!table.TryGetValue(key, out var value)) continue;
            if (value is not long number || number < 0 || number > int.MaxValue)
            {
                problem = key + " is a whole number.";
                return false;
            }

            assign((int)number);
        }

        autonomy = new AutomationAutonomy
        {
            AllowedTools = [.. tools.Select(static tool => tool.Trim())],
            MaxCallsPerHour = calls,
            ApprovalTimeout = timeout,
            OnTimeout = Blank(onTimeout)?.ToLowerInvariant() ?? AutomationAutonomy.StopOnTimeout,
            Approvers = Blank(approvers)?.ToLowerInvariant() ?? AutomationAutonomy.OwnerApprovers,
            Tools = described,
            OnCall = onCall,
        };
        return true;
    }

    private static string Format(AutomationAutonomy autonomy)
    {
        var builder = new StringBuilder("{ allowed_tools = ").Append(AutomationToolConfig.Format(autonomy));
        if (autonomy.MaxCallsPerHour is { } calls) builder.Append(", max_calls_per_hour = ").Append(calls.ToString(CultureInfo.InvariantCulture));
        if (autonomy.ApprovalTimeout is { } timeout) builder.Append(", approval_timeout = ").Append(timeout.ToString(CultureInfo.InvariantCulture));
        if (autonomy.OnTimeout != AutomationAutonomy.StopOnTimeout) builder.Append(", on_timeout = ").Append(Quote(autonomy.OnTimeout));
        if (autonomy.Approvers != AutomationAutonomy.OwnerApprovers) builder.Append(", approvers = ").Append(Quote(autonomy.Approvers));
        if (autonomy.OnCall is { } onCall)
        {
            builder.Append(", oncall = { source = ").Append(Quote(onCall.Source)).Append(", schedule = ").Append(Quote(onCall.Schedule)).Append(", token = ").Append(Quote(onCall.Token));
            if (onCall.Region is { } region) builder.Append(", region = ").Append(Quote(region));
            builder.Append(" }");
        }
        return builder.Append(" }").ToString();
    }

    internal static bool TryReadTrigger(TomlTable table, out AutomationTrigger? trigger, out string? problem)
    {
        trigger = null;
        if (!TryText(table, "type", out var type, out problem)) return false;
        if (!AutomationTrigger.TryParseKind(type, out var kind))
        {
            // The trigger of a source is read whatever its source says: a plugin that is not active keeps its triggers.
            if (AutomationSourceTypes.IsType(type?.Trim())) return AutomationSourceConfig.TryRead(type!.Trim(), table, out trigger, out problem);
            problem = $"'{type}' is not a trigger: hourly, daily, weekly, cron, issue, pull_request, jira, command, jira_version, jira_query, slack, incident_io, webhook, "
                + $"{string.Join(", ", AutomationSourceTypes.BuiltIn)}, or <prefix>/<name> for a trigger of a plugin.";
            return false;
        }

        if (new AutomationTrigger(kind).IsIntegration) return AutomationIntegrationConfig.TryRead(kind, table, out trigger, out problem);

        if (!TryNumber(table, "minute", 0, out var minute, out problem) || !TryNumber(table, "every", 1, out var every, out problem)
            || !TryTexts(table, "at", out var at, out problem) || !TryTexts(table, "days", out var days, out problem)
            || !TryText(table, "expression", out var expression, out problem) || !TryText(table, "event", out var @event, out problem)
            || !TryText(table, "label", out var label, out problem) || !TryText(table, "authors", out var authors, out problem)
            || !TryText(table, "command", out var command, out problem) || !TryText(table, "cwd", out var folder, out problem)) return false;
        var times = new List<AutomationTime>();
        foreach (var text in at)
        {
            if (!AutomationTime.TryParse(text, out var time))
            {
                problem = $"'{text}' is not a time of day, such as 09:00.";
                return false;
            }

            if (!times.Contains(time)) times.Add(time);
        }

        var weekDays = new List<DayOfWeek>();
        foreach (var text in days)
        {
            var name = text.Trim().ToLowerInvariant();
            var day = Array.FindIndex(AutomationTrigger.DayNames, candidate => name == candidate || name.Length > 3 && ((DayOfWeek)Array.IndexOf(AutomationTrigger.DayNames, candidate)).ToString().Equals(name, StringComparison.OrdinalIgnoreCase));
            if (day < 0)
            {
                problem = $"'{text}' is not a day of the week, such as mon.";
                return false;
            }

            if (!weekDays.Contains((DayOfWeek)day)) weekDays.Add((DayOfWeek)day);
        }

        if (authors is not null && authors.Trim().ToLowerInvariant() is not ("trusted" or "anyone"))
        {
            problem = "authors is trusted or anyone.";
            return false;
        }

        times.Sort();
        weekDays.Sort();
        trigger = new AutomationTrigger(kind)
        {
            Minute = minute,
            Every = every,
            At = times,
            Days = weekDays,
            Expression = kind == AutomationTriggerKind.Cron ? string.Join(' ', (expression ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : null,
            // An issue of Jira is created where one of a repository is opened: both words are read for it.
            Event = (@event ?? (kind == AutomationTriggerKind.Jira ? "created" : "opened")).Trim().ToLowerInvariant() is var read && kind == AutomationTriggerKind.Jira && read == "opened" ? "created" : read,
            Label = kind is AutomationTriggerKind.Issue or AutomationTriggerKind.PullRequest ? Blank(label) : null,
            Authors = authors?.Trim().ToLowerInvariant() == "anyone" ? AutomationAuthors.Anyone : AutomationAuthors.Trusted,
            Command = kind == AutomationTriggerKind.Command ? (command ?? string.Empty).Trim() : null,
            Folder = kind == AutomationTriggerKind.Command ? Blank(folder) : null,
        };
        return true;
    }

    internal static bool TryText(TomlTable table, string key, out string? text, out string? problem)
    {
        (text, problem) = (null, null);
        if (!table.TryGetValue(key, out var value)) return true;
        if (value is not string read)
        {
            problem = key + " is a text.";
            return false;
        }

        text = read;
        return true;
    }

    // runs_on is the id of one machine, or { tags = [...] } for the machines that have all of these tags.
    private static bool TryRunsOn(TomlTable table, out string? machine, out IReadOnlyList<string>? tags, out string? problem)
    {
        (machine, tags, problem) = (null, null, null);
        if (!table.TryGetValue("runs_on", out var value)) return true;
        if (value is string text)
        {
            machine = text;
            return true;
        }

        if (value is TomlTable target && target.Count == 1 && target.TryGetValue("tags", out var listed) && listed is TomlArray array && array.All(static item => item is string))
        {
            tags = [.. array.Cast<string>().Select(static tag => tag.Trim())];
            return true;
        }

        problem = "runs_on is the id of a machine, or the tags of machines, such as runs_on = { tags = [\"gpu\", \"linux\"] }.";
        return false;
    }

    internal static bool TryTexts(TomlTable table, string key, out IReadOnlyList<string> texts, out string? problem)
    {
        (texts, problem) = ([], null);
        if (!table.TryGetValue(key, out var value)) return true;
        if (value is string single) texts = [single];
        else if (value is TomlArray array && array.All(static item => item is string)) texts = [.. array.Cast<string>()];
        else problem = key + " is a text or a list of texts.";
        return problem is null;
    }

    internal static bool TryFlag(TomlTable table, string key, bool fallback, out bool flag, out string? problem)
    {
        (flag, problem) = (fallback, null);
        if (!table.TryGetValue(key, out var value)) return true;
        if (value is not bool read)
        {
            problem = key + " is true or false.";
            return false;
        }

        flag = read;
        return true;
    }

    private static bool TryNumber(TomlTable table, string key, int fallback, out int number, out string? problem)
    {
        (number, problem) = (fallback, null);
        if (!table.TryGetValue(key, out var value)) return true;
        if (value is not long read || read is < 0 or > 1440)
        {
            problem = key + " is a whole number.";
            return false;
        }

        number = (int)read;
        return true;
    }

    private static string Format(AutomationDefinition definition, string newline)
    {
        var builder = new StringBuilder();
        builder.Append('[').Append(TableName).Append('.').Append(definition.Id).Append(']').Append(newline);
        builder.Append("name = ").Append(Quote(definition.Name)).Append(newline);
        builder.Append("enabled = ").Append(definition.Enabled ? "true" : "false").Append(newline);
        // A folder of Windows is written with the slashes every system reads, which need no escape.
        if (definition.Project is { } project) builder.Append("project = ").Append(Quote(OperatingSystem.IsWindows() ? project.Replace('\\', '/') : project)).Append(newline);
        if (definition.Space is { } space) builder.Append("space = ").Append(Quote(space)).Append(newline);
        if (definition.RunsOn is { } machine) builder.Append("runs_on = ").Append(Quote(machine)).Append(newline);
        if (definition.RunsOnTags is { } tags) builder.Append("runs_on = { tags = [").Append(string.Join(", ", tags.Select(Quote))).Append("] }").Append(newline);
        if (definition.MaxRuns is { } maxRuns) builder.Append("max_runs = ").Append(maxRuns.ToString(CultureInfo.InvariantCulture)).Append(newline);
        if (definition.TimeZone is { } zone) builder.Append("time_zone = ").Append(Quote(zone)).Append(newline);
        if (definition.PublishTo is { } scope) builder.Append("publish_to = ").Append(Quote(scope)).Append(newline);
        if (definition.Model.Format() is { } model) builder.Append("model = ").Append(Quote(model)).Append(newline);
        if (definition.Tier is { } tier) builder.Append("tier = ").Append(Quote(tier.Name)).Append(newline);
        if (definition.Agent is { } agent) builder.Append("agent = ").Append(Quote(agent)).Append(newline);
        if (definition.PermissionMode is { } mode) builder.Append("permission_mode = ").Append(Quote(mode)).Append(newline);
        if (definition.ReviewBeforeCommit is { } review) builder.Append("review_before_commit = ").Append(review ? "true" : "false").Append(newline);
        if (definition.Sandbox is { } sandbox) builder.Append("sandbox = ").Append(Quote(sandbox)).Append(newline);
        if (definition.Environment is { } environment) builder.Append("environment = ").Append(Quote(environment)).Append(newline);
        if (definition.Autonomy is { } autonomy) builder.Append("autonomy = ").Append(Format(autonomy)).Append(newline);
        // An option is written only when it is not its default.
        if (AgentSessionOptions.Stored(definition.SessionOptions) is { SubSessions: false }) builder.Append("sub_sessions = false").Append(newline);
        if (definition.CatchUp) builder.Append("catch_up = true").Append(newline);
        if (definition.Notify is { } notify) builder.Append("notify = ").Append(Quote(notify)).Append(newline);
        if (definition.Label is { } label) builder.Append("label = ").Append(Quote(label)).Append(newline);
        if (definition.Triggers.Count > 0)
        {
            builder.Append("triggers = [").Append(newline);
            foreach (var trigger in definition.Triggers) builder.Append("  ").Append(Format(trigger)).Append(',').Append(newline);
            builder.Append(']').Append(newline);
        }

        if (definition.Script is { } script)
        {
            builder.Append("script = ").Append(Quote(script)).Append(newline);
            if (definition.ScriptArguments is { } arguments) builder.Append("script_args = ").Append(Quote(arguments.ReplaceLineEndings(" "))).Append(newline);
            if (definition.ScriptMode is { } scriptMode) builder.Append("script_mode = ").Append(Quote(scriptMode)).Append(newline);
            if (definition.ScriptAccess is { } access) builder.Append("script_access = ").Append(Quote(access)).Append(newline);
            return builder.ToString();
        }

        // Without quotes of its own, a prompt is written as it is typed: no character of it needs an escape.
        var prompt = definition.Prompt.ReplaceLineEndings("\n").Trim();
        var literal = !prompt.Contains("'''", StringComparison.Ordinal) && !prompt.Any(static character => char.IsControl(character) && character is not ('\n' or '\t'));
        builder.Append("prompt = ").Append(literal ? "'''" : "\"\"\"").Append(newline);
        builder.Append((literal ? prompt : Escape(prompt, multiline: true)).Replace("\n", newline, StringComparison.Ordinal)).Append(newline);
        builder.Append(literal ? "'''" : "\"\"\"").Append(newline);
        return builder.ToString();
    }

    /// <summary>Writes a trigger as the inline table a configuration file holds, such as <c>{ type = "daily", at = ["09:00"] }</c>.</summary>
    internal static string Format(AutomationTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        if (trigger.IsIntegration) return AutomationIntegrationConfig.Format(trigger);
        if (trigger.IsSource) return AutomationSourceConfig.Format(trigger);
        var builder = new StringBuilder("{ type = ").Append(Quote(trigger.KindName));
        switch (trigger.Kind)
        {
            case AutomationTriggerKind.Hourly:
                builder.Append(", minute = ").Append(trigger.Minute.ToString(CultureInfo.InvariantCulture));
                if (trigger.Every != 1) builder.Append(", every = ").Append(trigger.Every.ToString(CultureInfo.InvariantCulture));
                break;
            case AutomationTriggerKind.Daily:
                builder.Append(", at = ").Append(List(trigger.At.Select(static time => time.ToString())));
                break;
            case AutomationTriggerKind.Weekly:
                builder.Append(", days = ").Append(List(trigger.Days.Select(static day => AutomationTrigger.DayNames[(int)day])));
                builder.Append(", at = ").Append(List(trigger.At.Select(static time => time.ToString())));
                break;
            case AutomationTriggerKind.Cron:
                builder.Append(", expression = ").Append(Quote(trigger.Expression ?? string.Empty));
                break;
            case AutomationTriggerKind.Command:
                builder.Append(", command = ").Append(Quote(trigger.Command ?? string.Empty));
                if (trigger.Folder is { } folder) builder.Append(", cwd = ").Append(Quote(folder));
                break;
            default:
                builder.Append(", event = ").Append(Quote(trigger.Event));
                if (trigger.Label is { } label) builder.Append(", label = ").Append(Quote(label));
                if (trigger.Authors == AutomationAuthors.Anyone) builder.Append(", authors = \"anyone\"");
                break;
        }

        return builder.Append(" }").ToString();

        static string List(IEnumerable<string> values) => "[" + string.Join(", ", values.Select(Quote)) + "]";
    }

    internal static string Quote(string text) => "\"" + Escape(text, multiline: false) + "\"";

    private static string Escape(string text, bool multiline)
    {
        var builder = new StringBuilder(text.Length + 8);
        foreach (var character in text)
        {
            switch (character)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\n' when multiline: builder.Append('\n'); break;
                case '\t' when multiline: builder.Append('\t'); break;
                case '\n': builder.Append("\\n"); break;
                case '\t': builder.Append("\\t"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (char.IsControl(character)) builder.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                    else builder.Append(character);
                    break;
            }
        }

        return builder.ToString();
    }

    internal static bool IsWellFormed(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (!char.IsSurrogate(text[index])) continue;
            if (!char.IsHighSurrogate(text[index]) || ++index == text.Length || !char.IsLowSurrogate(text[index])) return false;
        }

        return true;
    }

    internal static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static bool IsObject(string json)
    {
        if (json.Length > AutomationDefinition.MaximumScriptArgumentsLength) return false;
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

    private static string FirstLine(string message)
    {
        var line = message.ReplaceLineEndings("\n").Split('\n')[0].Trim();
        return line.Length <= 300 ? line : line[..300];
    }
}
