using System.Buffers;
using System.Globalization;
using System.Text.Json;
using CodeAlta.Catalog;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.LiveTool;

// The `alta session archive-policy` commands: the archive policies of sessions (`[[sessions.archive_policies]]`) of the
// user's configuration file, or of the file of a project with `--project`. The file of a project is the project's. The
// policies of the user's file are a setting of the user: they change as `alta settings set` changes one, only where a
// window shows the change with a way to take it back, and only while the setting is one agents may change.
internal sealed partial class BuiltInAltaCommandContributor
{
    /// <summary>The id of the archive policies of the user's file in the catalog of the settings.</summary>
    internal const string ArchivePoliciesSettingId = "sessions.archive_policies";

    private static Command CreateSessionArchivePolicyCommand(AltaCommandContext context)
    {
        var group = Group("archive-policy", "List, add or remove the archive policies: which sessions CodeAlta archives by itself, by their labels or by the automation that started them.");
        group.Add(CreateArchivePolicyListCommand(context));
        group.Add(CreateArchivePolicyAddCommand(context));
        group.Add(CreateArchivePolicyRemoveCommand(context));
        AddHelpText(
            group,
            "A policy names sessions (those of some labels for sessions, the runs of some automations, or both) and when they are archived:",
            "once inactive for more than `--older-than-days`, beyond the `--keep-last` most recent ones of each project, or both at once.",
            "A session is archived, never deleted, with the sessions below it. A session open in a tab, bookmarked, at work or waiting is kept.",
            "Without `--project`, the policies are those of the user's configuration file, for the sessions of every project and the chats:",
            "change them only when the user asks for it; CodeAlta Desktop tells the user of the change, with a way to undo it.",
            "With `--project`, they are those of the `.alta/config.toml` of a project, for its own sessions, shared with its repository.",
            "A policy of a project archives nothing outside its project: it leaves alone a session with a session below it in another project.",
            "CodeAlta Desktop applies the policies when it starts, then every hour.",
            "Examples:",
            "  `alta session archive-policy list`",
            "  `alta session archive-policy add --label audit,pr-review --older-than-days 7`",
            "  `alta session archive-policy add --automation \"Nightly review\" --keep-last 10 --project <project>`",
            "  `alta session archive-policy remove 2`");
        return group;
    }

    private static Command CreateArchivePolicyListCommand(AltaCommandContext context)
    {
        string? project = null;
        var command = Leaf("list", "List the archive policies of the user's configuration file, or of the file of a project.");
        command.Add("project=", "The project whose file is read (id, slug, or path); the user's file when omitted.", value => project = value);
        command.Add(async (_, _) => await HandleArchivePolicyListAsync(context, project).ConfigureAwait(false));
        AddHelpText(command,
            "Each record has the `number` that `remove` takes. `applied: false` with a `problem` marks a policy the file writes that is not applied.",
            "Examples: `alta session archive-policy list`; `alta session archive-policy list --project <project>`.");
        return command;
    }

    private static Command CreateArchivePolicyAddCommand(AltaCommandContext context)
    {
        var labels = new List<string>();
        var automations = new List<string>();
        string? olderThanDays = null, keepLast = null, project = null;
        var command = Leaf("add", "Add an archive policy to the user's configuration file, or to the file of a project.");
        command.Add("label=", "A label for sessions whose sessions it archives: id, name or path; several separated by commas, or the option given again. A label under it counts too.",
            value => AddLabelReferences(labels, value));
        command.Add("automation=", "An automation whose runs it archives, by its name or its id; the option given again for several.",
            value => { if (NormalizeOptionalText(value) is { } name && !automations.Contains(name, StringComparer.OrdinalIgnoreCase)) automations.Add(name); });
        command.Add("older-than-days=", $"Archive a session inactive for more days than this (1 to {SessionArchivePolicy.MaximumDays}).", value => olderThanDays = value);
        command.Add("keep-last=", $"Keep this many of the most recent sessions of each project (1 to {SessionArchivePolicy.MaximumKeepLast}).", value => keepLast = value);
        command.Add("project=", "The project whose file gets the policy (id, slug, or path); the user's file when omitted.", value => project = value);
        command.Add(async (_, _) => await HandleArchivePolicyAddAsync(context, labels, automations, olderThanDays, keepLast, project).ConfigureAwait(false));
        AddHelpText(command,
            "Give `--label`, `--automation` or both, and `--older-than-days`, `--keep-last` or both: with both, a session is archived only when it is old enough and beyond the most recent ones.",
            "Without `--project`, only when the user asks for it. A policy the file already has is not added twice.",
            "`unknownLabels` and `unknownAutomations` name what matches no label for sessions and no automation now: the policy is written, and applies once they exist.",
            "Examples:",
            "  `alta session archive-policy add --label audit,pr-review --older-than-days 7`",
            "  `alta session archive-policy add --automation \"Nightly review\" --keep-last 10`",
            "  `alta session archive-policy add --label sre --older-than-days 3 --keep-last 5 --project <project>`");
        return command;
    }

    private static Command CreateArchivePolicyRemoveCommand(AltaCommandContext context)
    {
        string? number = null, project = null;
        var command = Leaf("remove", "Remove an archive policy from the user's configuration file, or from the file of a project.");
        command.Add("<number>", "The number of the policy, as `alta session archive-policy list` prints it.", value => number = value);
        command.Add("project=", "The project whose file loses the policy (id, slug, or path); the user's file when omitted.", value => project = value);
        command.Add(async (_, _) => await HandleArchivePolicyRemoveAsync(context, number, project).ConfigureAwait(false));
        AddHelpText(command,
            "Without `--project`, only when the user asks for it. The sessions a policy archived stay archived.",
            "Examples: `alta session archive-policy remove 2`; `alta session archive-policy remove 1 --project <project>`.");
        return command;
    }

    private static async Task<int> HandleArchivePolicyListAsync(AltaCommandContext context, string? projectRef)
    {
        if (!TryGetArchivePolicyStore(context, out var store)) return AltaExitCodes.ServiceUnavailable;
        var (project, projectExit) = await ArchivePolicyProjectAsync(context, store, projectRef).ConfigureAwait(false);
        if (projectExit != AltaExitCodes.Success) return projectExit;
        IReadOnlyList<SessionArchivePolicyEntry> entries;
        try
        {
            entries = project is null ? store.LoadGlobalSessionArchivePolicyEntries() : store.LoadProjectSessionArchivePolicyEntries(project.ProjectPath);
        }
        catch (Exception exception) when (IsArchivePolicyFileFailure(exception))
        {
            return ArchivePolicyFileFailure(context, exception);
        }

        for (var index = 0; index < entries.Count; index++)
        {
            var record = ArchivePolicyRecord(context, "alta.session.archive_policy", entries[index].Document, index + 1, project);
            record["applied"] = entries[index].Policy is not null;
            record["problem"] = entries[index].Problem;
            WriteCanvasRecord(context, record);
        }

        WriteSummary(context, "alta.session.archive_policy.summary", entries.Count, truncated: false);
        return AltaExitCodes.Success;
    }

    private static async Task<int> HandleArchivePolicyAddAsync(AltaCommandContext context, IReadOnlyList<string> labelRefs, IReadOnlyList<string> automationRefs,
        string? olderThanDaysText, string? keepLastText, string? projectRef)
    {
        const string CommandPath = "alta session archive-policy add";
        if (labelRefs.Count == 0 && automationRefs.Count == 0)
            return UsageError(context, "usage.missingSessions", "Name the sessions the policy archives: --label, --automation, or both.", CommandPath);
        if (NormalizeOptionalText(olderThanDaysText) is null && NormalizeOptionalText(keepLastText) is null)
            return UsageError(context, "usage.missingWhen", "Say when a session is archived: --older-than-days, --keep-last, or both.", CommandPath);
        if (!TryReadArchivePolicyNumber(olderThanDaysText, out var olderThanDays))
            return UsageError(context, "usage.invalidNumber", $"--older-than-days is a number of days from 1 to {SessionArchivePolicy.MaximumDays}.", CommandPath);
        if (!TryReadArchivePolicyNumber(keepLastText, out var keepLast))
            return UsageError(context, "usage.invalidNumber", $"--keep-last is a number of sessions from 1 to {SessionArchivePolicy.MaximumKeepLast}.", CommandPath);
        if (!TryGetArchivePolicyStore(context, out var store)) return AltaExitCodes.ServiceUnavailable;
        var (project, projectExit) = await ArchivePolicyProjectAsync(context, store, projectRef).ConfigureAwait(false);
        if (projectExit != AltaExitCodes.Success) return projectExit;
        IAltaSettings? settings = null;
        if (project is null && !TryGetArchivePolicySettings(context, out settings, out var refused)) return refused;

        var (labels, unknownLabels, labelExit) = await ResolveArchivePolicyLabelsAsync(context, labelRefs, CommandPath).ConfigureAwait(false);
        if (labels is null) return labelExit;
        var known = context.Services.Get<IAltaAutomations>()?.List();
        var unknownAutomations = known is null ? [] : automationRefs.Where(reference => !known.Any(automation =>
            string.Equals(automation.Id, reference, StringComparison.OrdinalIgnoreCase) || string.Equals(automation.Name, reference, StringComparison.OrdinalIgnoreCase))).ToList();
        if (!SessionArchivePolicy.TryRead(new CodeAltaSessionArchivePolicyDocument { Labels = [.. labels], Automations = [.. automationRefs], OlderThanDays = olderThanDays, KeepLast = keepLast },
            out var policy, out var problem))
            return UsageError(context, "usage.invalidPolicy", problem!, CommandPath);

        SessionArchivePolicyEdit edit;
        try
        {
            // The window is told while the file is still locked: changes made at once are told in the order they were written.
            edit = project is null
                ? store.AddGlobalSessionArchivePolicy(policy!, saved => settings?.Announce(ArchivePoliciesSettingId, ArchivePoliciesJson(saved.After), ArchivePoliciesJson(saved.Before), OriginOf(context)))
                : store.AddProjectSessionArchivePolicy(project.ProjectPath, policy!);
        }
        catch (Exception exception) when (IsArchivePolicyFileFailure(exception))
        {
            return ArchivePolicyFileFailure(context, exception);
        }

        if (edit.Status == SessionArchivePolicyEdit.Full)
            return UsageError(context, "archivePolicy.full", $"The file holds {SessionArchivePolicy.MaximumPolicies} archive policies, the most that are read: remove one first.", CommandPath);
        var added = edit.Status == SessionArchivePolicyEdit.Ok;
        // The policy the file already had is the one answered, with its number.
        var place = added ? edit.After.Count - 1 : edit.Before.ToList().FindIndex(entry => entry.Policy?.IsSameAs(policy!) == true);
        var record = ArchivePolicyRecord(context, "alta.session.archive_policy.changed", edit.After[place].Document, place + 1, project);
        record["change"] = added ? "added" : "unchanged";
        record["unknownLabels"] = unknownLabels!.Count > 0 ? unknownLabels : null;
        record["unknownAutomations"] = unknownAutomations.Count > 0 ? unknownAutomations : null;
        record["undo"] = added ? $"alta session archive-policy remove {place + 1}{ArchivePolicyProjectOption(project)}" : null;
        WriteCanvasRecord(context, record);
        return AltaExitCodes.Success;
    }

    private static async Task<int> HandleArchivePolicyRemoveAsync(AltaCommandContext context, string? numberText, string? projectRef)
    {
        const string CommandPath = "alta session archive-policy remove";
        if (NormalizeOptionalText(numberText) is not { } text)
            return UsageError(context, "usage.missingNumber", "Give the number of the policy, as `alta session archive-policy list` prints it.", CommandPath);
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            return UsageError(context, "usage.invalidNumber", "The number of a policy is 1 or more, as `alta session archive-policy list` prints it.", CommandPath);
        if (!TryGetArchivePolicyStore(context, out var store)) return AltaExitCodes.ServiceUnavailable;
        var (project, projectExit) = await ArchivePolicyProjectAsync(context, store, projectRef).ConfigureAwait(false);
        if (projectExit != AltaExitCodes.Success) return projectExit;
        IAltaSettings? settings = null;
        if (project is null && !TryGetArchivePolicySettings(context, out settings, out var refused)) return refused;

        SessionArchivePolicyEdit edit;
        try
        {
            edit = project is null
                ? store.RemoveGlobalSessionArchivePolicy(number - 1, null, saved => settings?.Announce(ArchivePoliciesSettingId, ArchivePoliciesJson(saved.After), ArchivePoliciesJson(saved.Before), OriginOf(context)))
                : store.RemoveProjectSessionArchivePolicy(project.ProjectPath, number - 1);
        }
        catch (Exception exception) when (IsArchivePolicyFileFailure(exception))
        {
            return ArchivePolicyFileFailure(context, exception);
        }

        if (edit.Status != SessionArchivePolicyEdit.Ok)
            return NotFound(context, "archivePolicy.notFound", $"No archive policy has the number {number}: `alta session archive-policy list{ArchivePolicyProjectOption(project)}` numbers them.");
        var record = ArchivePolicyRecord(context, "alta.session.archive_policy.changed", edit.Changed!, number, project);
        record["change"] = "removed";
        // What was not applied cannot be added again as it was.
        record["undo"] = SessionArchivePolicy.TryRead(edit.Changed!, out _, out _) ? ArchivePolicyAddCommandLine(edit.Changed!, project) : null;
        WriteCanvasRecord(context, record);
        return AltaExitCodes.Success;
    }

    // The labels a policy names, by their id: a label for sessions the caller sees by its id, its name or its path, else the
    // text itself when it can be the id of a label that does not exist yet (the label of an automation is made at its first run).
    private static async Task<(List<string>? Ids, List<string>? Unknown, int ExitCode)> ResolveArchivePolicyLabelsAsync(AltaCommandContext context,
        IReadOnlyList<string> references, string commandPath)
    {
        var ids = new List<string>(references.Count);
        var unknown = new List<string>();
        if (references.Count == 0) return (ids, unknown, AltaExitCodes.Success);
        IReadOnlyList<LabelDescriptor> all = [], visible = [];
        if (context.Services.Get<SpaceCatalog>() is { } spaces)
        {
            all = await spaces.Labels.LoadAsync(context.CancellationToken).ConfigureAwait(false);
            var own = await LabelCallerSpaceAsync(context, spaces).ConfigureAwait(false);
            visible = SessionLabelsIn(all, own is null ? null : [own.Id]);
        }

        foreach (var reference in references)
        {
            var text = reference.Trim();
            var matches = visible.Where(label => string.Equals(label.Id, text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
            {
                matches = [.. visible.Where(label => string.Equals(label.Name, text, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(NormalizeLabelPath(LabelCatalog.PathOf(label, all)), NormalizeLabelPath(text), StringComparison.OrdinalIgnoreCase))];
            }

            string id;
            if (matches.Count > 1)
            {
                return (null, null, UsageError(context, "label.ambiguous",
                    $"Several labels for sessions are named '{text}': give the id of one ({string.Join(", ", matches.Select(static label => label.Id))}).", commandPath));
            }
            else if (matches.Count == 1)
            {
                id = matches[0].Id;
            }
            else if (LabelDescriptor.IsValidId(text.ToLowerInvariant()))
            {
                id = text.ToLowerInvariant();
                unknown.Add(id);
            }
            else
            {
                return (null, null, UsageError(context, "label.invalid",
                    $"'{text}' names no label for sessions, and is not the id of one. List them with `alta label list --for sessions`.", commandPath));
            }

            if (!ids.Contains(id, StringComparer.Ordinal)) ids.Add(id);
        }

        return (ids, unknown, AltaExitCodes.Success);
    }

    // A policy as the records of the commands write it, which leave out what it does not have; `number` is its place in its file, from 1.
    private static Dictionary<string, object?> ArchivePolicyRecord(AltaCommandContext context, string type, CodeAltaSessionArchivePolicyDocument policy, int number,
        ProjectDescriptor? project)
        => new(StringComparer.Ordinal)
        {
            ["type"] = type,
            ["version"] = 1,
            ["correlationId"] = context.CorrelationId,
            ["number"] = number,
            ["scope"] = project is null ? "user" : "project",
            ["projectId"] = project?.Id,
            ["labels"] = policy.Labels ?? [],
            ["automations"] = policy.Automations ?? [],
            ["olderThanDays"] = policy.OlderThanDays,
            ["keepLast"] = policy.KeepLast,
        };

    // The policies of a file as the window reads them in the event of a change: what it shows, and what Undo starts from.
    internal static JsonElement ArchivePoliciesJson(IReadOnlyList<SessionArchivePolicyEntry> entries)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var entry in entries)
            {
                writer.WriteStartObject();
                writer.WriteStartArray("labels");
                foreach (var label in entry.Document.Labels ?? []) writer.WriteStringValue(label);
                writer.WriteEndArray();
                writer.WriteStartArray("automations");
                foreach (var automation in entry.Document.Automations ?? []) writer.WriteStringValue(automation);
                writer.WriteEndArray();
                if (entry.Document.OlderThanDays is { } days) writer.WriteNumber("olderThanDays", days);
                else writer.WriteNull("olderThanDays");
                if (entry.Document.KeepLast is { } keep) writer.WriteNumber("keepLast", keep);
                else writer.WriteNull("keepLast");
                writer.WriteBoolean("applied", entry.Policy is not null);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    // The command that adds a policy again, for the record of its removal.
    private static string ArchivePolicyAddCommandLine(CodeAltaSessionArchivePolicyDocument policy, ProjectDescriptor? project)
    {
        var line = new System.Text.StringBuilder("alta session archive-policy add");
        if (policy.Labels is { Count: > 0 } labels) line.Append(" --label ").Append(string.Join(',', labels));
        foreach (var automation in policy.Automations ?? []) line.Append(" --automation \"").Append(automation.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
        if (policy.OlderThanDays is { } days) line.Append(CultureInfo.InvariantCulture, $" --older-than-days {days}");
        if (policy.KeepLast is { } keep) line.Append(CultureInfo.InvariantCulture, $" --keep-last {keep}");
        return line.Append(ArchivePolicyProjectOption(project)).ToString();
    }

    private static string ArchivePolicyProjectOption(ProjectDescriptor? project) => project is null ? "" : $" --project {project.Id}";

    // The project whose file --project names, one of the space of the caller with a folder; null without --project, and
    // for a project whose file is the user's own (its folder holds the profile of CodeAlta, as the home folder does): what
    // is written there is a setting of the user, guarded and told as one.
    private static async Task<(ProjectDescriptor? Project, int ExitCode)> ArchivePolicyProjectAsync(AltaCommandContext context, CodeAltaConfigStore store, string? projectRef)
    {
        var (project, exitCode) = await ProjectOfCallerSpaceAsync(context, projectRef).ConfigureAwait(false);
        if (project is null) return (null, exitCode);
        if (string.IsNullOrWhiteSpace(project.ProjectPath)) return (null, NotFound(context, "project.noFolder", $"Project '{project.Id}' has no folder: it has no configuration file."));
        return (store.IsGlobalConfigOfProject(project.ProjectPath) ? null : project, AltaExitCodes.Success);
    }

    // A number an option gives: absent, or a whole number. Its bounds are those of the policy, checked with it.
    private static bool TryReadArchivePolicyNumber(string? text, out int? number)
    {
        number = null;
        if (NormalizeOptionalText(text) is not { } given) return true;
        if (!int.TryParse(given, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return false;
        number = value;
        return true;
    }

    private static bool TryGetArchivePolicyStore(AltaCommandContext context, out CodeAltaConfigStore store)
    {
        store = (context.Services.Get<CodeAltaConfigStore>() ?? (context.Services.Get<CatalogOptions>() is { } options ? new CodeAltaConfigStore(options) : null))!;
        if (store is not null) return true;
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "service.unavailable", AltaExitCodes.ServiceUnavailable,
            "Required in-process service 'CodeAltaConfigStore' is unavailable.");
        return false;
    }

    // The policies of the user's file change where `alta settings set` changes a setting: in a host whose window shows the
    // change with a way to take it back, and while the catalog lets agents change them.
    private static bool TryGetArchivePolicySettings(AltaCommandContext context, out IAltaSettings? settings, out int exitCode)
    {
        settings = context.Services.Get<IAltaSettings>();
        var setting = settings?.List().FirstOrDefault(static item => string.Equals(item.Id, ArchivePoliciesSettingId, StringComparison.Ordinal));
        if (settings is null || setting is null)
        {
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, "settings.unavailable", AltaExitCodes.ServiceUnavailable,
                "The archive policies of the user's file are changed in CodeAlta Desktop, which shows the change to the user. Here, change those of a project with --project.");
            exitCode = AltaExitCodes.ServiceUnavailable;
            return false;
        }

        if (setting.Agents != AltaSettingAccess.ReadWrite)
        {
            exitCode = SettingRefusal(context, setting, AltaSettingStatus.ReadOnly, null);
            return false;
        }

        exitCode = AltaExitCodes.Success;
        return true;
    }

    private static bool IsArchivePolicyFileFailure(Exception exception)
        => exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException;

    // The cause may quote the file: only what happened is said.
    private static int ArchivePolicyFileFailure(AltaCommandContext context, Exception exception)
    {
        var (code, message) = exception switch
        {
            InvalidDataException => ("config.invalid", "The configuration file cannot be parsed: fix it first."),
            InvalidOperationException => ("config.readOnly", "The configuration is read-only here."),
            _ => ("config.failed", "The configuration file could not be read or written."),
        };
        AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, AltaExitCodes.Failure, message);
        return AltaExitCodes.Failure;
    }
}
