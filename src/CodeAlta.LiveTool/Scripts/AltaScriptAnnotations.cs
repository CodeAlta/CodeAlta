using System.Collections.Frozen;

namespace CodeAlta.LiveTool.Scripts;

/// <summary>
/// The annotations of the <c>alta</c> commands a Code Mode script calls: what the command tree does not say about their
/// values, their stdin and the records they write.
/// </summary>
/// <remarks>
/// Required lists the options and the positional arguments the handler refuses to run without. A command that needs
/// one of two (<c>--message</c> or <c>--stdin</c>, <c>--project</c> or <c>--global</c>) lists neither: its description says it.
/// A <see cref="AltaValueKind.CommaList"/> or a <see cref="AltaValueKind.StringList"/> with <see cref="AltaValue.Values"/>
/// accepts those items only.
/// </remarks>
internal static class AltaScriptAnnotations
{
    private static readonly AltaValue ReasoningEffort = AltaValue.Enum("minimal", "low", "medium", "high", "xhigh", "max", "persistent", "none");

    // `--scope` of `session result` and `session report`; `turn` and `all` are accepted as aliases.
    private static readonly AltaValue ResultScope = AltaValue.Enum("last-turn", "session");

    private static readonly FrozenDictionary<string, AltaValue> SessionEventLists = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
    {
        ["include"] = new AltaValue(AltaValueKind.CommaList) { Values = ["user", "assistant", "reasoning", "tool", "host", "workflow", "event"] },
        ["kind"] = AltaValue.CommaList,
        ["fields"] = AltaValue.CommaList,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Gets the annotations by command path (<c>session create</c>).</summary>
    public static FrozenDictionary<string, AltaCommandAnnotation> Commands { get; } = new Dictionary<string, AltaCommandAnnotation>(StringComparer.Ordinal)
    {
        // Refused with usage.missingCurrentSession when the caller is no session.
        ["session current"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "SessionCurrent",
        },

        // Refused with both --project and --global, and without either when the caller is no session of a project (usage.missingScope).
        ["session create"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["tier"] = AltaValue.String,
                ["reasoning"] = ReasoningEffort,
                // One of the modes the provider offers (default, acceptEdits, bypassPermissions; Claude Code also plan,
                // auto, dontAsk): checked against the provider, so left a string.
                ["permission-mode"] = AltaValue.String,
                // A sandbox profile (workspace, strict, or one of the user's) or `off`.
                ["sandbox"] = AltaValue.String,
            },
            Required = [],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["prompt-id"] = "default",
                ["tier"] = "standard, when no model is named or inherited",
                ["base"] = "the commit the project folder is on",
            },
            Stdin = AltaStdinKind.None,
            Result = "SessionCreated",
        },

        // Refused without --message or --stdin (usage.missingMessage), and with both.
        ["session send"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["reasoning"] = ReasoningEffort,
                // One of `alta session choices`, or `provider`.
                ["permission-mode"] = AltaValue.String,
                // A profile of `alta session choices`, `off`, or `scope`.
                ["sandbox"] = AltaValue.String,
            },
            Required = ["session-id"],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["prompt-id"] = "the prompt the session runs",
            },
            Stdin = AltaStdinKind.Text,
            StdinDescription = "The prompt, in the place of `message`: for a prompt of several lines.",
            Result = "SessionSent",
        },

        ["session list"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["state"] = AltaValue.Enum("running", "idle", "inactive", "archived", "all"),
                // Refused when not positive (usage.invalidLimit).
                ["limit"] = AltaValue.Integer,
            },
            Required = [],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["limit"] = "50",
            },
            Stdin = AltaStdinKind.None,
            Result = "(SessionItem | SessionSummary)[]",
        },

        ["session status"] = new()
        {
            Required = ["session-id"],
            Stdin = AltaStdinKind.None,
            Result = "SessionStatus",
        },

        ["session result"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = ResultScope,
            },
            Required = ["session-id"],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["scope"] = "last-turn",
            },
            Stdin = AltaStdinKind.None,
            Result = "SessionResult",
        },

        // Refused without any session id, from the arguments or stdin (usage.missingSession).
        ["session report"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                // A repeated positional argument: one argument per id.
                ["session-id"] = AltaValue.StringList,
                ["scope"] = ResultScope,
                ["include"] = new AltaValue(AltaValueKind.CommaList) { Values = ["result", "metrics"] },
            },
            Required = [],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["scope"] = "last-turn",
                ["include"] = "result,metrics",
            },
            Stdin = AltaStdinKind.Text,
            StdinDescription = "More session ids, separated by spaces, commas or new lines.",
            Result = "(SessionReportItem | SessionReportNotFound | SessionReportSummary)[]",
        },

        ["session children"] = new()
        {
            Required = ["session-id"],
            Stdin = AltaStdinKind.None,
            Result = "(SessionItem | SessionChildrenSummary)[]",
        },

        // Refused without --command or --stdin (usage.missingCommand), and with both; without a session when no session
        // calls (usage.missingSession).
        ["job start"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                // Seconds (`1800`) or a time (`00:30:00`), at most 7 days: kept a string for the second form.
                ["timeout"] = AltaValue.String,
                ["notify"] = AltaValue.Enum("always", "success", "never"),
            },
            Required = [],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["notify"] = "always",
                ["cwd"] = "the folder the calling session works in",
                ["session"] = "the calling session",
            },
            Stdin = AltaStdinKind.Text,
            StdinDescription = "The command line, in the place of `command`: for a command of several lines, or with quotes.",
            Result = "JobStarted",
        },

        ["job status"] = new()
        {
            Required = ["job-id"],
            Stdin = AltaStdinKind.None,
            Result = "JobStatus",
        },

        ["job output"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                // From 1 (usage.invalidLines otherwise).
                ["lines"] = AltaValue.Integer,
            },
            Required = ["job-id"],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["lines"] = "as many as one call returns",
            },
            Stdin = AltaStdinKind.None,
            Result = "JobOutput",
        },

        ["project current"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "ProjectResolution",
        },

        // Without --detailed: one ProjectRefs record. With --detailed: one ProjectItem per project, then a ProjectSummary.
        ["project list"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "ProjectRefs | (ProjectItem | ProjectSummary)[]",
        },

        // The search form only: `show <ref>`, `load <ref>…`, `status` and `reindex` as the query are other forms with other
        // records (alta.search.item, alta.search.load, alta.search.status, alta.search.reindex).
        ["search"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                // `<query>*`: one string is the whole query; the other forms give their words apart (`["show", "<ref>"]`).
                ["query"] = AltaValue.StringList,
                ["kind"] = new AltaValue(AltaValueKind.CommaList)
                {
                    Values = ["message", "session", "note", "plan", "task", "skill", "tool", "mcp", "plugin", "command", "doc", "script", "setting"],
                },
                ["role"] = AltaValue.Enum("user", "assistant", "agent"),
                // `keyword` also accepts `keywords` and `words`; `meaning` also `semantic`.
                ["mode"] = AltaValue.Enum("auto", "keyword", "meaning"),
                // From 1 to 50.
                ["limit"] = AltaValue.Integer,
                // `30d`, `12h`, `2w`, `6m`, `1y`, or a date such as `2026-10-01`.
                ["since"] = AltaValue.String,
                ["until"] = AltaValue.String,
                // With `show` of a message only: from 0 to 10.
                ["context"] = AltaValue.Integer,
            },
            Required = ["query"],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = "every kind",
                ["project"] = "every project of the space",
                ["mode"] = "auto",
                ["limit"] = "10",
            },
            Stdin = AltaStdinKind.None,
            Result = "(SearchHit | SearchSummary)[] | AltaRecord",
        },

        ["task create"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["kind"] = AltaValue.Enum("gap", "problem", "improvement"),
                ["tag"] = AltaValue.StringList,
            },
        },
        ["task list"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["status"] = AltaValue.Enum("open", "pending", "later", "in-progress", "done", "dismissed", "all"),
            },
        },
        // Without --project, the policies of the user's file: changed only when the user asks, and only where a window shows the change.
        ["session archive-policy list"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "(ArchivePolicyItem | ArchivePolicySummary)[]",
        },
        // Refused without --label or --automation (usage.missingSessions) and without --older-than-days or --keep-last (usage.missingWhen).
        ["session archive-policy add"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["label"] = AltaValue.StringList,
                ["automation"] = AltaValue.StringList,
                ["older-than-days"] = AltaValue.Integer,
                ["keep-last"] = AltaValue.Integer,
            },
            Required = [],
            Stdin = AltaStdinKind.None,
            Result = "ArchivePolicyChanged",
        },
        ["session archive-policy remove"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal) { ["number"] = AltaValue.Integer },
            Required = ["number"],
            Stdin = AltaStdinKind.None,
            Result = "ArchivePolicyChanged",
        },

        ["prompt create"] = new() { Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal) { ["scope"] = AltaValue.Enum("global", "project") } },
        ["prompt show"] = new() { Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal) { ["scope"] = AltaValue.Enum("global", "project", "builtin", "all") } },
        ["prompt list"] = new() { Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal) { ["scope"] = AltaValue.Enum("global", "project", "builtin", "all") } },

        // The options that take several values in one, separated by commas: an array is joined, not repeated (the last
        // of a repeated option would be the only one kept).
        ["session tail"] = new() { Values = SessionEventLists },
        ["session events"] = new() { Values = SessionEventLists },
        ["fleet statistics"] = new() { Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal) { ["group-by"] = AltaValue.CommaList } },
        ["fleet audit list"] = new() { Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal) { ["action"] = AltaValue.CommaList } },

        ["issue list"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                // Also accepts issues, prs, pull_request, pull, mr, merge_request.
                ["kind"] = AltaValue.Enum("issue", "pr"),
                ["state"] = AltaValue.Enum("open", "closed", "merged", "all"),
                // github, gitlab, azure_devops, bitbucket, jira, or the service of another tracker plugin: left a string.
                ["tracker"] = AltaValue.String,
                // `<id>=<value>`, repeated: `sprint=@current`, `field:System.State=Ready`.
                ["filter"] = AltaValue.StringList,
                // Clamped to 1..100.
                ["limit"] = AltaValue.Integer,
            },
            Required = [],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["project"] = "the project of the calling session, then the cwd",
                ["tracker"] = "the first tracker that has the kind",
                ["kind"] = "issue",
                ["state"] = "open",
                ["limit"] = "30",
            },
            Stdin = AltaStdinKind.None,
            Result = "(Issue | IssueSummary)[]",
        },

        ["issue show"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["kind"] = AltaValue.Enum("issue", "pr"),
                ["tracker"] = AltaValue.String,
            },
            Required = ["id"],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["project"] = "the project of the calling session, then the cwd",
                ["kind"] = "issue",
            },
            Stdin = AltaStdinKind.None,
            Result = "Issue",
        },

        // Diagnostic records come first, then one record per tool, then the summary.
        ["mcp tool search"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "(McpToolDiagnostic | McpTool | McpToolSearch)[]",
        },

        // Diagnostic records (alta.mcp.tool.diagnostic) may come before the main record; exit code 1 without it.
        ["mcp tool describe"] = new()
        {
            Required = ["server", "tool"],
            Stdin = AltaStdinKind.None,
            Result = "McpToolDescribe",
        },

        // Diagnostic records may come before the main record. A tool that answers an error writes the record with
        // isError: true and exits with code 2; bad arguments write alta.mcp.error to stdout and exit with code 1.
        ["mcp tool call"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                // A JSON object; anything else is refused (invalid_arguments).
                ["arguments"] = AltaValue.Json,
            },
            Required = ["server", "tool"],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["arguments"] = "{}",
            },
            Stdin = AltaStdinKind.None,
            Result = "McpToolCall",
        },

        ["artifact types"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "(ArtifactTypeInfo | AltaRecord)[]",
        },

        ["artifact open"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactOpened",
        },

        ["artifact view list"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "(ArtifactViewItem | ArtifactViewSummary)[]",
        },

        ["artifact view show"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactViewState",
        },

        ["artifact view do"] = new()
        {
            Required = ["ref", "action"],
            Stdin = AltaStdinKind.Json,
            StdinDescription = "Optional JSON object payload for the view action (alternatively pass `input`).",
            Result = "ArtifactViewActionResult",
        },

        ["artifact view close"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactViewClosed",
        },

        ["artifact stores"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "AltaRecord[]",
        },

        ["artifact push"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "AltaRecord",
        },

        ["artifact pull"] = new()
        {
            Required = ["store-ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactDetail",
        },

        ["artifact font search"] = new()
        {
            Stdin = AltaStdinKind.None,
            Result = "AltaRecord[]",
        },

        ["artifact font list"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "AltaRecord[]",
        },

        ["artifact font install"] = new()
        {
            Required = ["ref", "font-id"],
            Stdin = AltaStdinKind.None,
            Result = "AltaRecord",
        },

        ["artifact list"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["origin"] = AltaValue.Enum("project", "outside"),
            },
            Stdin = AltaStdinKind.None,
            Result = "(ArtifactItem | ArtifactSummary)[]",
        },

        ["artifact show"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactDetail",
        },

        ["artifact create"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["label"] = AltaValue.StringList,
                ["use"] = AltaValue.StringList,
            },
            Required = ["name"],
            Stdin = AltaStdinKind.Json,
            StdinDescription = "Initial input for the artifact type as a JSON object or JSON string (`createInputSchema`).",
            Result = "ArtifactDetail",
        },

        ["artifact op"] = new()
        {
            Required = ["ref", "operation"],
            Stdin = AltaStdinKind.Json,
            StdinDescription = "Operation input as a JSON object or JSON string (`inputSchema` of the operation).",
            Result = "ArtifactOperation",
        },

        ["artifact update"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["label"] = AltaValue.StringList,
                ["library"] = AltaValue.StringList,
            },
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactDetail",
        },

        ["artifact banner"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["width"] = AltaValue.Number,
                ["height"] = AltaValue.Number,
            },
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactBanner",
        },

        ["artifact check"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactCheck",
        },

        ["artifact export"] = new()
        {
            Required = ["ref", "format", "out"],
            Stdin = AltaStdinKind.Json,
            StdinDescription = "Exporter options as a JSON object or JSON string (`optionsSchema` of the format).",
            Result = "ArtifactExported",
        },

        ["artifact remix"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactDetail",
        },

        ["artifact keep"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactDetail",
        },

        ["artifact pack"] = new()
        {
            Required = ["ref", "out"],
            Stdin = AltaStdinKind.None,
        },

        ["artifact unpack"] = new()
        {
            Required = ["zip"],
            Stdin = AltaStdinKind.None,
            Result = "ArtifactDetail",
        },

        ["artifact vendor"] = new() { Required = ["ref"], Stdin = AltaStdinKind.None },
        ["artifact upgrade"] = new() { Required = ["ref"], Stdin = AltaStdinKind.None, Result = "ArtifactDetail" },
        ["artifact delete"] = new() { Required = ["ref"], Stdin = AltaStdinKind.None },
        ["artifact link"] = new() { Required = ["ref"], Stdin = AltaStdinKind.None },
        ["artifact revisions"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["limit"] = AltaValue.Integer,
            },
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
        },
        ["artifact comment list"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["status"] = AltaValue.Enum("open", "addressed", "resolved"),
            },
            Required = ["ref"],
            Stdin = AltaStdinKind.None,
        },
        ["artifact comment add"] = new()
        {
            Required = ["ref"],
            Stdin = AltaStdinKind.Text,
            StdinDescription = "The text of the comment, in place of `body`.",
        },
        ["artifact comment reply"] = new()
        {
            Required = ["ref", "thread"],
            Stdin = AltaStdinKind.Text,
            StdinDescription = "The text of the reply, in place of `body`.",
        },
        ["artifact comment address"] = new() { Required = ["ref", "thread"], Stdin = AltaStdinKind.None },
        ["artifact inputs list"] = new() { Required = ["ref"], Stdin = AltaStdinKind.None },
        ["artifact inputs preview"] = new() { Required = ["ref", "slot"], Stdin = AltaStdinKind.None },
        ["artifact inputs bind"] = new() { Required = ["ref", "slot", "provider"], Stdin = AltaStdinKind.None },
        ["artifact inputs update"] = new() { Required = ["ref", "slot"], Stdin = AltaStdinKind.None },
        ["artifact inputs detach"] = new() { Required = ["ref", "slot"], Stdin = AltaStdinKind.None },

        ["memory list"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "user"),
                ["type"] = AltaValue.Enum("user", "feedback", "project", "reference"),
            },
            Stdin = AltaStdinKind.None,
            Result = "MemorySummary | (MemoryItem | MemorySummary)[]",
        },
        ["memory read"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "user"),
            },
            Required = ["id"],
            Stdin = AltaStdinKind.None,
            Result = "MemoryRecord",
        },
        ["memory search"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "user"),
                ["type"] = AltaValue.Enum("user", "feedback", "project", "reference"),
                ["limit"] = AltaValue.Integer,
            },
            Required = ["query"],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal) { ["limit"] = "10" },
            Stdin = AltaStdinKind.None,
            Result = "MemorySearchSummary | (MemorySearchHit | MemorySearchSummary)[]",
        },
        ["memory save"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "user"),
                ["type"] = AltaValue.Enum("user", "feedback", "project", "reference"),
            },
            Required = ["type", "name", "description"],
            Defaults = new Dictionary<string, string>(StringComparer.Ordinal) { ["scope"] = "project" },
            Stdin = AltaStdinKind.Text,
            StdinDescription = "Markdown body of the memory (in place of `body`).",
            Result = "MemorySaved",
        },
        ["memory delete"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "user"),
            },
            Required = ["id"],
            Stdin = AltaStdinKind.None,
            Result = "MemoryDeleted",
        },
        ["memory promote"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "user"),
                ["target"] = AltaValue.Enum("agents", "claude", "alta-rule", "claude-rule"),
            },
            Required = ["id", "target"],
            Stdin = AltaStdinKind.None,
            Result = "MemoryPromotionPreview | MemoryPromoted",
        },
        ["snippet list"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "global"),
            },
            Stdin = AltaStdinKind.None,
            Result = "Snippet | Snippet[] | undefined",
        },
        ["snippet show"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "global"),
            },
            Required = ["id"],
            Stdin = AltaStdinKind.None,
            Result = "Snippet",
        },
        ["snippet create"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "global"),
                ["shortcut"] = AltaValue.Enum("1", "2", "3", "4", "5", "6", "7", "8", "9"),
            },
            Required = ["title"],
            Stdin = AltaStdinKind.Text,
            StdinDescription = "Body text of the snippet (in place of `text`).",
            Result = "Snippet",
        },
        ["snippet update"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "global"),
                ["shortcut"] = AltaValue.Enum("1", "2", "3", "4", "5", "6", "7", "8", "9", "none"),
            },
            Required = ["id"],
            Stdin = AltaStdinKind.Text,
            StdinDescription = "Updated body text of the snippet (in place of `text`).",
            Result = "Snippet",
        },
        ["snippet move"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["to"] = AltaValue.Enum("project", "space", "global"),
                ["from"] = AltaValue.Enum("project", "space", "global"),
            },
            Required = ["id", "to"],
            Stdin = AltaStdinKind.None,
            Result = "SnippetMoved",
        },
        ["snippet delete"] = new()
        {
            Values = new Dictionary<string, AltaValue>(StringComparer.Ordinal)
            {
                ["scope"] = AltaValue.Enum("project", "space", "global"),
            },
            Required = ["id"],
            Stdin = AltaStdinKind.None,
            Result = "SnippetDeleted",
        },
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The TypeScript declarations of the records.</summary>
    public const string Types = """
        /** A record of a command: its type, and what its command writes. */
        interface AltaRecord { type: string; [property: string]: unknown; }

        type ReasoningEffort = "minimal" | "low" | "medium" | "high" | "xhigh" | "max" | "persistent" | "none";

        /** Who created a session or submitted a prompt. */
        interface ActorProvenance {
          kind: string;
          automationId?: string;
          sourceSessionId?: string;
          sourceProjectId?: string;
          sourceAgentId?: string;
          pluginRuntimeKey?: string;
          promptProvenance?: string;
          correlationId?: string;
          createdAt: string;
        }

        interface ModelSelection {
          providerKey: string;
          modelId?: string;
          reasoningEffort?: ReasoningEffort;
          modelRef: string;
          promptId: string;
          agentPromptId: string;
        }

        interface SessionSandbox {
          profile?: string;
          source: "session" | "model" | "provider" | "project" | "space" | "all_sessions" | "none";
          problem?: string;
        }

        /** The error that ended a failed or cancelled run. */
        interface FinalError {
          kind: "failed" | "cancelled";
          message: string;
          timestamp: string;
          runId?: string;
          exceptionType?: string;
          failureKind?: string;
          details?: Record<string, string>;
          causes?: string[];
        }

        interface UsageWindow {
          currentTokens?: number;
          tokenLimit?: number;
          messageCount?: number;
          label?: string;
          windowUsagePercentage?: number;
        }

        interface UsageOperation {
          model?: string;
          inputTokens?: number;
          outputTokens?: number;
          cachedInputTokens?: number;
          cacheReadTokens?: number;
          cacheWriteTokens?: number;
          reasoningTokens?: number;
          durationMs?: number;
          cost?: number;
          costUnit?: string;
          initiator?: string;
          parentToolCallId?: string;
          reasoningEffort?: string;
          label?: string;
        }

        interface Usage {
          window?: UsageWindow;
          lastOperation?: UsageOperation;
          scope: "Unknown" | "CurrentWindow" | "LastOperation" | "SessionTotal" | "Compaction" | "Truncation" | "RateLimitOnly";
          /** The name of the event that gave it, such as "CodexTokenCountEvent" or "ProviderUsage". */
          source: string;
          updatedAt: string;
        }

        interface UsageTotals {
          operationCount: number;
          inputTokens: number;
          outputTokens: number;
          cachedInputTokens: number;
          reasoningTokens: number;
          cacheWriteTokens: number;
          cost?: number;
          costUnit?: string;
        }

        interface AnswerSize { finalAnswerCharacters: number; finalAnswerWords: number; estimatedTokens: number; }

        type OutcomeStatus = "completed" | "failed" | "cancelled" | "running" | "unknown";

        interface CompactMetrics {
          scope: "last-turn" | "session";
          status: OutcomeStatus;
          eventCount: number;
          startedAt?: string;
          completedAt?: string;
          durationMs?: number;
          toolCallCount: number;
          finalAnswer: AnswerSize;
          usage?: Usage;
          providerOperations: UsageTotals;
          finalError?: FinalError;
        }

        interface DetailedMetrics {
          scope: "last-turn" | "session";
          status: OutcomeStatus;
          eventCount: number;
          runCount: number;
          startedAt?: string;
          completedAt?: string;
          durationMs?: number;
          finalAssistantAt?: string;
          userMessageCount: number;
          assistantMessageCount: number;
          toolCallCount: number;
          finalAnswer: AnswerSize;
          currentUsage?: Usage;
          providerOperations: UsageTotals;
          finalError?: FinalError;
          modelSelection: ModelSelection;
        }

        interface SessionCurrent extends AltaRecord {
          type: "alta.session.current";
          sessionId: string;
          sourceSessionId: string;
          sourceProjectId?: string;
          sourceAgentId?: string;
          callerKind: string;
          worktreeDirectory?: string;
        }

        /** What alta.session.item and alta.session.status say of a session. */
        interface SessionRecord extends AltaRecord {
          sessionId: string;
          kind: "global_session" | "project_session" | "internal_session";
          providerId: string;
          providerKey: string;
          projectId?: string;
          projectRef?: string;
          spaceId?: string;
          parentSessionId?: string;
          createdBy?: ActorProvenance;
          title: string;
          titleSource: "auto" | "user" | "unset";
          titleMode?: string;
          state: "running" | "idle" | "inactive" | "archived";
          status: "draft" | "active" | "waiting" | "blocked" | "background" | "completed" | "archived";
          archivedAt?: string;
          workingDirectory: string;
          worktreeDirectory?: string;
          latestSummary?: string;
          messageCount?: number;
          isRunning: boolean;
          queuedPromptCount: number;
          agentPromptId: string;
          promptId: string;
          modelSelection: ModelSelection;
          createdAt: string;
          updatedAt: string;
          lastActiveAt: string;
          startedAt?: string;
          sourcePath?: string;
          /** Written by session list and session status; never by session children. */
          sandbox?: SessionSandbox;
        }

        interface SessionItem extends SessionRecord {
          type: "alta.session.item";
          /** With session list --metrics only. */
          metrics?: CompactMetrics;
        }

        interface SessionStatus extends SessionRecord {
          type: "alta.session.status";
          childCount: number;
          childSessionIds: string[];
          /** Whether the session is being attached, replaced or detached: it cannot be deleted, archived or moved meanwhile. */
          transitionInProgress?: boolean;
          /** Whether a prompt of its queue is being sent, until the turn it starts ends. */
          queueDrainInProgress?: boolean;
          /** The other process that holds the session (altacli, another instance), when one does. */
          heldElsewhere?: { ownerKind?: string; processId?: number };
          /** What its model suggested as the next prompt once its last turn ended; absent once another turn started. */
          promptSuggestion?: string;
        }

        interface SessionSummary extends AltaRecord { type: "alta.session.summary"; count: number; truncated: boolean; }

        interface SessionChildrenSummary extends AltaRecord { type: "alta.session.children.summary"; count: number; truncated: boolean; }

        interface SessionCreated extends AltaRecord {
          type: "alta.session.created";
          sessionId: string;
          providerId: string;
          providerKey: string;
          projectId?: string;
          spaceId?: string;
          title: string;
          parentSessionId?: string;
          createdBy: ActorProvenance;
          workingDirectory: string;
          worktreeDirectory?: string;
          worktreeBranch?: string;
          worktreeWarning?: string;
          modelSelection: ModelSelection;
          tier?: string;
          permissionMode?: string;
          sandbox: SessionSandbox;
        }

        /** What an agent caller is told when the target is its child: its end comes as a notification. */
        interface PromptNotification {
          parentSessionId: string;
          automaticParentNotification: true;
          expected: true;
          shouldPoll: false;
          shouldYield: true;
          activeWaitAllowed: false;
          waitForCompletion: false;
          followUpMode: "notification";
          recommendedAction: "stop";
          forbiddenWaitActions: string[];
          nextStep: string;
          guidance: string;
        }

        /**
         * alta.session.submitted for a prompt sent, alta.session.steered when it went into the running turn of a peer,
         * alta.session.queued when --queue-if-busy queued it. The follow-up properties are written only when an agent sends
         * to its child (a session with a parent).
         */
        interface SessionSent extends AltaRecord {
          type: "alta.session.submitted" | "alta.session.steered" | "alta.session.queued";
          sessionId: string;
          runId?: string;
          queueItemId?: string;
          queued: boolean;
          /** True when the prompt was handed over before a run id was known. */
          detached: boolean;
          dispatchKind: "send";
          notificationExpected?: true;
          shouldPoll?: false;
          shouldYield?: true;
          activeWaitAllowed?: false;
          waitForCompletion?: false;
          followUpMode?: "notification";
          recommendedAction?: "stop";
          forbiddenWaitActions?: string[];
          nextStep?: string;
          notification?: PromptNotification;
          submittedBy: ActorProvenance;
          /** The first 160 characters of the prompt. */
          promptPreview: string;
        }

        interface FinalAnswer {
          text: string;
          characters: number;
          words: number;
          estimatedTokens: number;
          completedAt?: string;
        }

        interface SessionResultRecord extends AltaRecord {
          sessionId: string;
          providerId: string;
          providerKey: string;
          status: OutcomeStatus;
          scope: "last-turn" | "session";
          startedAt?: string;
          completedAt?: string;
          durationMs?: number;
          toolCallCount: number;
          modelSelection: ModelSelection;
          /** Absent when the scope has no answer, and in a report without `result`. */
          finalAnswer?: FinalAnswer;
          /** Absent unless the run failed or was cancelled, and in a report without `result`. */
          finalError?: FinalError;
        }

        interface SessionResult extends SessionResultRecord {
          type: "alta.session.result";
          metrics: DetailedMetrics;
        }

        interface SessionReportItem extends SessionResultRecord {
          type: "alta.session.report.item";
          /** Absent in a report without `metrics`. */
          metrics?: DetailedMetrics;
        }

        interface SessionReportNotFound extends AltaRecord {
          type: "alta.session.report.item";
          sessionId: string;
          status: "not_found";
          diagnostic: { code: string; exitCode: number; message: string; };
        }

        interface SessionReportSummary extends AltaRecord {
          type: "alta.session.report.summary";
          count: number;
          successCount: number;
          diagnosticCount: number;
          truncated: boolean;
        }

        type JobState = "running" | "succeeded" | "failed" | "timed_out" | "cancelled";

        interface JobRecord extends AltaRecord {
          id: string;
          state: JobState;
          /** Absent while it runs, and for a job cancelled or out of time. */
          exitCode?: number;
          title?: string;
          command: string;
          folder: string;
          sessionId: string;
          projectId?: string;
          notify: "always" | "success" | "never";
          timeoutSeconds?: number;
          processId?: number;
          startedAt: string;
          endedAt?: string;
          elapsedSeconds: number;
          outputCharacters: number;
          /** What became of the prompt that tells its end; absent while nothing was decided. */
          resultPrompt?: "none" | "steered" | "queued" | "failed";
        }

        interface JobStarted extends JobRecord { type: "alta.job.started"; nextStep: string; }

        interface JobStatus extends JobRecord {
          type: "alta.job.status";
          /** The last line it wrote, as shown last when rewritten in place; absent when it wrote nothing. */
          lastLine?: string;
        }

        interface JobOutput extends AltaRecord {
          type: "alta.job.output";
          id: string;
          state: JobState;
          exitCode?: number;
          title?: string;
          lineCount: number;
          truncated: boolean;
          text: string;
        }

        interface ProjectRecord extends AltaRecord {
          projectId: string;
          slug: string;
          name: string;
          displayName: string;
          projectPath: string;
          defaultBranch?: string;
          archived: boolean;
          sourcePath?: string;
          description?: string;
          tags: string[];
          /** The spaces of the project besides the default one, which holds every project. */
          spaces: string[];
          labels: string[];
          /** For a sub-project: the repository project whose map (`.alta/projects.toml`) declares it. */
          parentId?: string;
          /** For a sub-project: its folder in the repository, such as `services/billing`. */
          subPath?: string;
          /** For a sub-project: its key in the map. */
          key?: string;
          /** For a sub-project: the labels the map gives it. */
          declaredLabels?: string[];
          optional?: boolean;
          /** `folder` when its sessions write only its folder. */
          write?: "folder";
        }

        interface ProjectResolution extends ProjectRecord { type: "alta.project.resolution"; }

        interface ProjectItem extends ProjectRecord { type: "alta.project.item"; }

        interface ProjectSummary extends AltaRecord { type: "alta.project.summary"; count: number; truncated: boolean; spaceId: string; }

        /** Written without version and correlationId. */
        interface ProjectRefs {
          type: "alta.project.refs";
          spaceId: string;
          /** [slug, projectPath] of each project. */
          projects: [string, string][];
        }

        type SearchKind = "message" | "session" | "note" | "plan" | "task" | "skill" | "tool" | "mcp" | "plugin" | "command" | "doc" | "script";

        interface SearchHit extends AltaRecord {
          type: "alta.search.hit";
          rank: number;
          kind: SearchKind;
          ref: string;
          title: string;
          /** The matched words in **bold**. */
          snippet: string;
          at: string;
          match: "words" | "meaning" | "both";
          role?: "user" | "assistant" | "agent";
          sessionId?: string;
          runId?: string;
          projectId?: string;
          /** The next properties come from what the source of the hit recorded, when it did. */
          state?: string;
          server?: string;
          tool?: string;
          name?: string;
          page?: string;
          anchor?: string;
          path?: string;
          id?: string;
          shortcut?: string;
          /** The command that uses the hit. */
          next: string;
        }

        interface SearchSummary extends AltaRecord {
          type: "alta.search.summary";
          query: string;
          count: number;
          truncated: boolean;
          mode: "words+meaning" | "words";
          meaning: "ready" | "indexing" | "warming" | "failed" | "not_installed" | "off";
          /** While meaning is indexing only. */
          coverage?: number;
          kinds?: SearchKind[];
          projectId?: string;
          sessionId?: string;
          spaceId?: string;
          /** When nothing matched. */
          hint?: string;
        }

        interface Issue extends AltaRecord {
          type: "alta.issue";
          tracker: string;
          kind: "issue" | "pull_request";
          id: string;
          title: string;
          url: string;
          state: "open" | "draft" | "closed" | "merged";
          /** The state as the tracker names it, when it says more. */
          status?: string;
          issueType?: string;
          priority?: string;
          author?: string;
          assignees?: string[];
          labels?: string[];
          createdAt?: string;
          updatedAt?: string;
          commentCount?: number;
          sourceBranch?: string;
          targetBranch?: string;
          /** issue show only, from here on. */
          description?: string;
          descriptionTruncated?: true;
          comments?: { author?: string; createdAt?: string; body: string; }[];
          moreComments?: true;
          note?: string;
        }

        interface IssueSummary extends AltaRecord {
          type: "alta.issue.summary";
          count: number;
          more?: true;
          tracker: string;
          location: string;
          part?: string;
          kind: "issue" | "pull_request";
          /** Why the listing is empty or incomplete. */
          problem?: string;
          needsSignIn?: true;
          /** The filters applied, by id, with their values. */
          filters?: Record<string, string[]>;
        }

        interface McpToolDiagnostic extends AltaRecord {
          type: "alta.mcp.tool.diagnostic";
          code: string;
          message: string;
          server?: string;
          tool?: string;
          transport?: string;
        }

        interface McpToolRecord extends AltaRecord {
          server: string;
          tool: string;
          /** The name of the tool once loaded in a session (mcp__<server>__<tool>). */
          alias: string;
          title?: string;
          description?: string;
          enabled: boolean;
          disabledReason?: string;
          /** The JSON schema of the arguments. */
          inputSchema: { [key: string]: unknown };
          outputSchema?: { [key: string]: unknown };
        }

        interface McpTool extends McpToolRecord { type: "alta.mcp.tool"; }

        interface McpToolDescribe extends McpToolRecord { type: "alta.mcp.tool.describe"; }

        interface McpToolSearch extends AltaRecord {
          type: "alta.mcp.tool.search";
          server?: string;
          query?: string;
          matchingToolCount: number;
          diagnosticCount: number;
        }

        interface McpContentBlock {
          type: string;
          text?: string;
          mimeType?: string;
          /** What names an image or a resource, whose bytes are not written. */
          summary?: string;
        }

        interface McpToolCall extends AltaRecord {
          type: "alta.mcp.tool.call";
          server: string;
          tool: string;
          alias: string;
          isError: boolean;
          contentText?: string;
          content: McpContentBlock[];
          structuredContent?: unknown;
          truncated: boolean;
        }

        interface ArtifactProblem {
          code: string;
          message: string;
          severity?: "error" | "warning" | "info";
          path?: string;
          hint?: string;
        }

        interface ArtifactItem extends AltaRecord {
          type: "alta.artifact.item";
          id?: string;
          key?: string;
          title?: string;
          description?: string;
          typeId?: string;
          state: string;
          path: string;
          projectId?: string;
          repositoryId?: string;
          scope: string;
          icon?: string;
          color?: string;
          banner?: string;
          entry?: string;
          updatedAt?: string;
          labels?: string[];
        }

        interface ArtifactSummary extends AltaRecord {
          type: "alta.artifact.summary";
          count: number;
        }

        interface ArtifactDetail extends AltaRecord {
          type: "alta.artifact.detail" | "alta.artifact.created" | "alta.artifact.updated" | "alta.artifact.remixed" | "alta.artifact.kept" | "alta.artifact.unpacked" | "alta.artifact.upgrade";
          id?: string;
          key?: string;
          title?: string;
          description?: string;
          typeId?: string;
          state: string;
          path: string;
          revision?: string;
          scope: string;
          typeAvailable: boolean;
          skill?: string;
          operations?: string[];
          labels?: string[];
          problems?: ArtifactProblem[];
        }

        interface ArtifactOperation extends AltaRecord {
          type: "alta.artifact.operation";
          id?: string;
          operation: string;
          revision?: string;
          changed: string[];
          output?: unknown;
          errors?: ArtifactProblem[];
          warnings?: ArtifactProblem[];
          errorCount?: number;
          warningCount?: number;
        }

        interface ArtifactBanner extends AltaRecord {
          type: "alta.artifact.banner";
          id?: string;
          key?: string;
          title?: string;
          path: string;
          banner: string;
          target: string;
          width: number;
          height: number;
          bytes: number;
          revision?: string;
        }

        interface ArtifactCheck extends AltaRecord {
          type: "alta.artifact.check";
          id?: string;
          path: string;
          valid: boolean;
          errors: ArtifactProblem[];
          warnings: ArtifactProblem[];
          files: number;
          bytes: number;
        }

        interface ArtifactExported extends AltaRecord {
          type: "alta.artifact.exported";
          id?: string;
          path: string;
          format: string;
          out: string;
          bytes: number;
          includeReview: boolean;
          losses: ArtifactProblem[];
        }

        interface ArtifactViewActionInfo {
          name: string;
          description: string;
          readOnly: boolean;
          inputSchema?: unknown;
          outputSchema?: unknown;
        }

        interface ArtifactTypeInfo extends AltaRecord {
          type: "alta.artifact.type";
          id: string;
          name: string;
          description: string;
          command: string;
          skill?: string;
          agentPrompt?: string;
          typeVersion: number;
          minTypeVersion: number;
          pluginId: string;
          createInputSchema?: unknown;
          operations: unknown[];
          viewActions: ArtifactViewActionInfo[];
          exporters: unknown[];
        }

        interface ArtifactOpened extends AltaRecord {
          type: "alta.artifact.opened";
          id?: string;
          path?: string;
          document?: string;
          shownIn: "window" | "browser";
          url?: string;
          launched?: boolean;
          window?: string;
          active?: boolean;
          presenting?: boolean;
          state?: Record<string, unknown>;
          registeredActions?: string[];
        }

        interface ArtifactViewItem extends AltaRecord {
          type: "alta.artifact.view.item";
          id?: string;
          folder: string;
          title?: string;
          typeId?: string;
          window?: string;
          active: boolean;
          presenting: boolean;
          fromOutside: boolean;
        }

        interface ArtifactViewSummary extends AltaRecord {
          type: "alta.artifact.view.summary";
          count: number;
        }

        interface ArtifactViewState extends AltaRecord {
          type: "alta.artifact.view.state";
          id?: string;
          folder: string;
          typeId?: string;
          window?: string;
          active: boolean;
          presenting: boolean;
          fromOutside: boolean;
          state?: Record<string, unknown>;
          registeredActions: string[];
          actions: ArtifactViewActionInfo[];
        }

        interface ArtifactViewActionResult extends AltaRecord {
          type: "alta.artifact.view.action";
          id?: string;
          folder: string;
          action: string;
          status: string;
          output?: unknown;
          state?: Record<string, unknown>;
        }

        interface ArtifactViewClosed extends AltaRecord {
          type: "alta.artifact.view.closed";
          folder: string;
          closed: boolean;
        }

        /** An archive policy of a configuration file: the sessions it archives, and when. */
        interface ArchivePolicyRecord extends AltaRecord {
          /** Its place in its file, from 1: what `remove` takes. */
          number: number;
          scope: "user" | "project";
          projectId?: string;
          /** The ids of the labels for sessions whose sessions it archives. */
          labels: string[];
          /** The automations whose runs it archives, by their name or their id. */
          automations: string[];
          olderThanDays?: number;
          keepLast?: number;
        }

        interface ArchivePolicyItem extends ArchivePolicyRecord {
          type: "alta.session.archive_policy";
          /** False for a policy the file writes that is not applied; `problem` says why. */
          applied: boolean;
          problem?: string;
        }

        interface ArchivePolicySummary extends AltaRecord { type: "alta.session.archive_policy.summary"; count: number; truncated: boolean; }

        interface ArchivePolicyChanged extends ArchivePolicyRecord {
          type: "alta.session.archive_policy.changed";
          /** `unchanged` for a policy the file already had. */
          change: "added" | "removed" | "unchanged";
          /** Labels the policy names that are no label for sessions now. */
          unknownLabels?: string[];
          /** Automations the policy names that do not exist now. */
          unknownAutomations?: string[];
          /** The command that takes the change back. */
          undo?: string;
        }

        type MemoryScope = "project" | "space" | "user";
        type MemoryType = "user" | "feedback" | "project" | "reference";
        type MemoryOrigin = "user" | "agent" | "extracted" | "imported";

        interface MemoryItem extends AltaRecord {
          type: "alta.memory.item";
          id: string;
          scope: MemoryScope;
          scopeKey: string;
          memoryType: MemoryType;
          origin: MemoryOrigin;
          bucket: "active" | "pending";
          name: string;
          description: string;
          created: string;
          ref: string;
        }

        interface MemorySummary extends AltaRecord {
          type: "alta.memory.summary";
          count: number;
          bucket: "active" | "pending";
          mode: string;
          diagnosticCount: number;
        }

        interface MemoryRecord extends AltaRecord {
          type: "alta.memory.record";
          id: string;
          scope: MemoryScope;
          scopeKey: string;
          memoryType: MemoryType;
          origin: MemoryOrigin;
          name: string;
          description: string;
          created: string;
          body: string;
          sourceSessions?: string[];
          promotedTo?: string;
          ref: string;
        }

        interface MemorySearchHit extends AltaRecord {
          type: "alta.memory.search.hit";
          rank: number;
          id: string;
          scope: MemoryScope;
          scopeKey: string;
          memoryType: MemoryType;
          origin: MemoryOrigin;
          name: string;
          description: string;
          snippet: string;
          score: number;
          next: string;
        }

        interface MemorySearchSummary extends AltaRecord {
          type: "alta.memory.search.summary";
          query: string;
          count: number;
        }

        interface MemorySaved extends AltaRecord {
          type: "alta.memory.saved";
          id: string;
          scope: MemoryScope;
          scopeKey: string;
          memoryType: MemoryType;
          origin: MemoryOrigin;
          name: string;
          description: string;
          pending: boolean;
          ref: string;
          note: string;
        }

        interface MemoryDeleted extends AltaRecord {
          type: "alta.memory.deleted";
          id: string;
          scope?: MemoryScope;
          trashed: boolean;
        }

        interface MemoryPromotionPreview extends AltaRecord {
          type: "alta.memory.promotion_preview";
          id: string;
          applied: false;
          targetPath: string;
          baseHash?: string;
          diff?: string;
          note: string;
        }

        interface MemoryPromoted extends AltaRecord {
          type: "alta.memory.promoted";
          id: string;
          applied: true;
          targetPath: string;
          diff?: string;
        }

        type SnippetScope = "project" | "space" | "global";

        interface Snippet extends AltaRecord {
          type: "alta.snippet";
          id: string;
          scope: SnippetScope;
          spaceId?: string | null;
          title: string;
          shortcut?: number | null;
          effectiveShortcut?: number | null;
          overriddenBy?: SnippetScope | null;
          revision: string;
          file: string;
          updated: string;
          body?: string;
          displacedId?: string;
          displacedTitle?: string;
        }

        interface SnippetMoved extends AltaRecord {
          type: "alta.snippet.moved";
          id: string;
          fromScope: SnippetScope;
          toScope: SnippetScope;
          spaceId?: string | null;
          title: string;
          shortcut?: number | null;
          revision: string;
          file: string;
          displacedId?: string | null;
        }

        interface SnippetDeleted extends AltaRecord {
          type: "alta.snippet.deleted";
          id: string;
          scope: SnippetScope;
          spaceId?: string | null;
          title?: string;
        }
        """;
}
