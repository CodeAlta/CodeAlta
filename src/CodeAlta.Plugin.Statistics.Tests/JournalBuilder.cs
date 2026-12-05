using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;

namespace CodeAlta.Plugin.Statistics.Tests;

/// <summary>
/// Writes synthetic session journals in the shape the application writes them: the discriminators first, the payload,
/// then the envelope (<c>backendId</c>, <c>sessionId</c>, <c>timestamp</c>, <c>runId</c>). Every text is a placeholder.
/// </summary>
internal sealed class JournalBuilder
{
    private readonly List<string> _lines = [];

    public JournalBuilder(string sessionId = "11111111-1111-1111-1111-111111111111", string provider = "codex")
    {
        SessionId = sessionId;
        Provider = provider;
    }

    public string SessionId { get; }

    /// <summary>The session the forks of the tests name as their source.</summary>
    public const string ForkSourceId = "99999999-9999-9999-9999-999999999999";

    public string Provider { get; set; }

    public IReadOnlyList<string> Lines => _lines;

    public static DateTimeOffset Time(int minute, double seconds = 0)
        => new DateTimeOffset(2026, 10, 9, 10, 0, 0, TimeSpan.Zero).AddMinutes(minute).AddSeconds(seconds);

    public static string Text(string value) => JsonSerializer.Serialize(value);

    /// <summary>The <c>SKILL.md</c> of a skill of the user who runs the tests, which the facts name <c>user/&lt;name&gt;</c>.</summary>
    public static string UserSkillPath(string skill)
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".alta", "skills", skill, "SKILL.md");

    /// <summary>The text of the result of an <c>alta skill activate</c>: a record whose payload says where the skill comes from.</summary>
    public static string ActivationResult(string skill, string sourceKind)
        => JsonSerializer.Serialize(new { type = "alta.skill.activated", skillName = skill, payload = $"<skill_content name=\"{skill}\" source=\"x\" source_kind=\"{sourceKind}\" path=\"p\">\n# Skill: {skill}\n</skill_content>" });

    public static string Json(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    public string Envelope(DateTimeOffset time, string? run, string? provider = null)
        => $"\"backendId\":\"{provider ?? Provider}\",\"sessionId\":\"{SessionId}\",\"timestamp\":\"{Json(time)}\""
           + (run is null ? string.Empty : $",\"runId\":\"{run}\"") + "}";

    public JournalBuilder Add(string line)
    {
        _lines.Add(line);
        return this;
    }

    public JournalBuilder AddRaw(string eventType, string rawJson, DateTimeOffset time, string? run = null)
        => Add($"{{\"$type\":\"raw\",\"backendEventType\":\"{eventType}\",\"raw\":{rawJson},{Envelope(time, run)}");

    public JournalBuilder Header(
        DateTimeOffset time,
        string kind = "ProjectSession",
        string? projectRef = "22222222-2222-2222-2222-222222222222",
        string? parent = null,
        string? createdByKind = null,
        string? createdBySession = null,
        string? automation = null,
        string title = "A title",
        bool legacy = false,
        DateTimeOffset? countedFrom = null,
        string forkKind = "Fork",
        int rewindCount = 0,
        string? spaceId = null,
        string correlation = "c")
    {
        var raw = new StringBuilder("{\"schema_version\":1,");
        raw.Append(legacy ? $"\"thread_id\":\"{SessionId}\"," : $"\"session_id\":\"{SessionId}\",");
        raw.Append($"\"kind\":\"{kind}\",\"backend_id\":\"{Provider}\",\"provider_key\":\"{Provider}\"");
        if (projectRef is not null)
        {
            raw.Append($",\"project_ref\":\"{projectRef}\"");
        }

        if (spaceId is not null)
        {
            raw.Append($",\"space_id\":\"{spaceId}\"");
        }

        if (parent is not null)
        {
            raw.Append($",\"parent_session_id\":\"{parent}\"");
        }

        if (createdByKind is not null)
        {
            raw.Append($",\"created_by\":{{\"Kind\":\"{createdByKind}\"");
            if (createdBySession is not null)
            {
                raw.Append($",\"SourceSessionId\":\"{createdBySession}\"");
            }

            if (automation is not null)
            {
                raw.Append($",\"AutomationId\":\"{automation}\"");
            }

            raw.Append($",\"CorrelationId\":{Text(correlation)},\"CreatedAt\":\"{Json(time)}\"}}");
        }

        if (countedFrom is { } from)
        {
            // The lineage of a session that starts with the turns of another one; its kind is not the kind of the session.
            raw.Append($",\"forked_from\":{{\"session_id\":\"{ForkSourceId}\",\"root_session_id\":\"{ForkSourceId}\",\"title\":\"A source\",\"kind\":\"{forkKind}\",\"turn_count\":1,\"before_run_id\":\"r\",\"forked_at\":\"{Json(time)}\",\"counted_from\":\"{Json(from)}\"}}");
        }

        if (rewindCount > 0)
        {
            raw.Append($",\"rewind_count\":{rewindCount}");
        }

        raw.Append($",\"working_directory\":\"C:\\\\placeholder\",\"title\":{Text(title)},\"created_at\":\"{Json(time)}\"}}");
        return AddRaw(legacy ? "codealta.threadHeader" : "codealta.sessionHeader", raw.ToString(), time);
    }

    public JournalBuilder State(
        DateTimeOffset time,
        string? model = "gpt-6.1-sol",
        string? effort = "Low",
        string? permission = null,
        string? parent = null,
        string? createdByKind = null,
        string[]? provenance = null,
        int queued = 0,
        bool legacy = false)
    {
        var raw = new StringBuilder($"{{\"provider_key\":\"{Provider}\"");
        if (model is not null)
        {
            raw.Append($",\"model_id\":\"{model}\"");
        }

        if (effort is not null)
        {
            raw.Append($",\"reasoning_effort\":\"{effort}\"");
        }

        if (permission is not null)
        {
            raw.Append($",\"permission_mode\":\"{permission}\"");
        }

        raw.Append(",\"agent_prompt_id\":\"default\",\"archived\":false");
        if (parent is not null)
        {
            raw.Append($",\"parent_session_id\":\"{parent}\"");
        }

        if (createdByKind is not null)
        {
            raw.Append($",\"created_by\":{{\"Kind\":\"{createdByKind}\",\"CreatedAt\":\"{Json(time)}\"}}");
        }

        raw.Append(",\"prompt_provenance\":[").Append(string.Join(',', provenance ?? [])).Append("],\"queued_prompts\":[");
        for (var index = 0; index < queued; index++)
        {
            raw.Append(index > 0 ? "," : string.Empty).Append($"{{\"queue_item_id\":\"q{index}\",\"kind\":\"send\",\"prompt\":\"…\",\"state\":\"queued\",\"created_at\":\"{Json(time)}\"}}");
        }

        raw.Append("]}");
        return AddRaw(legacy ? "codealta.threadState" : "codealta.sessionState", raw.ToString(), time);
    }

    public static string Provenance(
        string promptId,
        string dispatchKind,
        DateTimeOffset createdAt,
        string? runId = null,
        bool queued = false,
        string? submittedByKind = null,
        string? sourceSession = null)
    {
        var builder = new StringBuilder($"{{\"prompt_id\":\"{promptId}\",\"kind\":\"{dispatchKind}\"");
        if (runId is not null)
        {
            builder.Append($",\"run_id\":\"{runId}\"");
        }

        builder.Append($",\"queued\":{(queued ? "true" : "false")},\"prompt_preview\":\"…\"");
        if (submittedByKind is not null)
        {
            builder.Append($",\"submitted_by\":{{\"Kind\":\"{submittedByKind}\"");
            if (sourceSession is not null)
            {
                builder.Append($",\"SourceSessionId\":\"{sourceSession}\"");
            }

            builder.Append($",\"CreatedAt\":\"{Json(createdAt)}\"}}");
        }

        return builder.Append($",\"created_at\":\"{Json(createdAt)}\"}}").ToString();
    }

    public JournalBuilder LocalSnapshot(DateTimeOffset time, int padding = 0)
        => AddRaw("local.sessionState", $"{{\"sessionId\":\"{SessionId}\",\"protocolFamily\":\"codex\",\"providerKey\":\"{Provider}\",\"updatedAt\":\"{Json(time)}\",\"loadedSkills\":[],\"padding\":\"{new string('x', padding)}\"}}", time);

    public JournalBuilder ModelChanged(DateTimeOffset time, string run, string provider, string model, string effort = "High", string agentPrompt = "default")
    {
        Provider = provider;
        return Add($"{{\"$type\":\"sessionUpdate\",\"kind\":\"ModelChanged\",\"details\":{{\"providerKey\":\"{provider}\",\"agentPromptId\":\"{agentPrompt}\",\"promptId\":\"{agentPrompt}\",\"modelId\":\"{model}\",\"reasoningEffort\":\"{effort}\"}},{Envelope(time, run)}");
    }

    public JournalBuilder User(
        DateTimeOffset time,
        string run,
        string text = "hello world",
        string[]? itemTypes = null,
        bool answer = false,
        string? sourceSession = null,
        string[]? skills = null,
        string? provenance = null)
    {
        var items = new StringBuilder($"{{\"$type\":\"text\",\"value\":{Text(text)}}}");
        foreach (var skill in skills ?? [])
        {
            items.Append($",{{\"$type\":\"skill\",\"name\":{Text(skill)},\"path\":{Text(UserSkillPath(skill))}}}");
        }

        foreach (var type in itemTypes ?? [])
        {
            items.Append(type == "skill"
                ? ",{\"$type\":\"skill\",\"name\":\"s\",\"path\":\"p\"}"
                : $",{{\"$type\":\"{type}\",\"path\":\"C:\\\\x\",\"displayName\":\"x\"{(type == "localImage" ? ",\"mediaType\":\"image/png\"" : string.Empty)}}}");
        }

        return Add($"{{\"$type\":\"contentCompleted\",\"kind\":\"User\",\"contentId\":\"u-{_lines.Count}\",\"content\":{Text(text)},\"details\":{{\"items\":[{items}]}}"
                   + (answer ? ",\"ask_id\":\"ask-1\"" : string.Empty)
                   + (sourceSession is not null ? $",\"source_session_id\":\"{sourceSession}\"" : string.Empty)
                   + (provenance is not null ? $",\"provenance\":{Text(provenance)}" : string.Empty)
                   + $",{Envelope(time, run)}");
    }

    public JournalBuilder Assistant(DateTimeOffset time, string run, string text = "an answer")
        => Add($"{{\"$type\":\"contentCompleted\",\"kind\":\"Assistant\",\"contentId\":\"a-{_lines.Count}\",\"content\":{Text(text)},{Envelope(time, run)}");

    public JournalBuilder Reasoning(DateTimeOffset time, string run, string text = "thinking")
        => Add($"{{\"$type\":\"contentCompleted\",\"kind\":\"Reasoning\",\"contentId\":\"r-{_lines.Count}\",\"content\":{Text(text)},{Envelope(time, run)}");

    public JournalBuilder Usage(
        DateTimeOffset time,
        string run,
        string model = "gpt-6.1-sol",
        long? input = 1000,
        long? output = 100,
        long? cacheRead = null,
        long? cacheWrite = null,
        long? cached = null,
        long? reasoning = null,
        double? cost = null,
        string? costUnit = null,
        double? duration = null,
        string? initiator = null,
        long window = 5000,
        long limit = 100000,
        string kind = "UsageUpdated",
        string? provider = null)
    {
        var op = new StringBuilder($"{{\"model\":\"{model}\"");
        void Number(string name, long? value)
        {
            if (value is { } v)
            {
                op.Append($",\"{name}\":{v}");
            }
        }

        Number("inputTokens", input);
        Number("outputTokens", output);
        Number("cacheReadTokens", cacheRead);
        Number("cacheWriteTokens", cacheWrite);
        Number("cachedInputTokens", cached);
        Number("reasoningTokens", reasoning);
        if (cost is { } c)
        {
            op.Append($",\"cost\":{c.ToString("R", CultureInfo.InvariantCulture)}");
        }

        if (duration is { } d)
        {
            op.Append($",\"durationMs\":{d.ToString("R", CultureInfo.InvariantCulture)}");
        }

        if (initiator is not null)
        {
            op.Append($",\"initiator\":\"{initiator}\"");
        }

        if (costUnit is not null)
        {
            op.Append($",\"costUnit\":\"{costUnit}\"");
        }

        op.Append('}');
        return Add($"{{\"$type\":\"sessionUpdate\",\"kind\":\"{kind}\",\"message\":\"usage\",\"usage\":{{\"window\":{{\"currentTokens\":{window},\"tokenLimit\":{limit},\"messageCount\":2,\"label\":\"w\"}},\"lastOperation\":{op},\"scope\":\"CurrentWindow\",\"source\":\"LocalProviderUsage\",\"updatedAt\":\"{Json(time)}\",\"currentTokens\":{window},\"tokenLimit\":{limit}}},{Envelope(time, run, provider)}");
    }

    public JournalBuilder Idle(DateTimeOffset time, string run, long input = 1000, long output = 100)
        => Add($"{{\"$type\":\"sessionUpdate\",\"kind\":\"Idle\",\"usage\":{{\"window\":{{\"currentTokens\":5000,\"tokenLimit\":100000}},\"lastOperation\":{{\"model\":\"gpt-6.1-sol\",\"inputTokens\":{input},\"outputTokens\":{output},\"cachedInputTokens\":0}},\"scope\":\"CurrentWindow\"}},{Envelope(time, run)}");

    public JournalBuilder Error(DateTimeOffset time, string run)
        => Add($"{{\"$type\":\"error\",\"message\":\"…\",\"exceptionInfo\":{{\"type\":\"T\",\"message\":\"…\",\"stackTrace\":\"…\",\"hResult\":-1}},{Envelope(time, run)}");

    public JournalBuilder Requested(DateTimeOffset time, string run, string id, string name, string argsJson = "{}")
        => Add($"{{\"$type\":\"activity\",\"kind\":\"ToolCall\",\"phase\":\"Requested\",\"activityId\":\"{id}\",\"name\":\"{name}\",\"details\":{{\"toolCallId\":\"{id}\",\"toolName\":\"{name}\",\"arguments\":{argsJson},\"readFiles\":[],\"modifiedFiles\":[]}},{Envelope(time, run)}");

    public JournalBuilder ToolStarted(DateTimeOffset time, string run, string id, string name, string argsJson = "{}", string[]? readFiles = null, string[]? modifiedFiles = null, string kind = "ToolCall")
        => Add($"{{\"$type\":\"activity\",\"kind\":\"{kind}\",\"phase\":\"Started\",\"activityId\":\"{id}\",\"name\":\"{name}\",\"details\":{{\"toolCallId\":\"{id}\",\"toolName\":\"{name}\",\"arguments\":{argsJson},\"readFiles\":{PathList(readFiles)},\"modifiedFiles\":{PathList(modifiedFiles)}}},{Envelope(time, run)}");

    public JournalBuilder ToolDone(
        DateTimeOffset time,
        string run,
        string id,
        string name,
        string phase = "Completed",
        string argsJson = "{}",
        string[]? readFiles = null,
        string[]? modifiedFiles = null,
        string? diff = null,
        string resultText = "ok",
        string kind = "ToolCall")
        => Add($"{{\"$type\":\"activity\",\"kind\":\"{kind}\",\"phase\":\"{phase}\",\"activityId\":\"{id}\",\"name\":\"{name}\""
               + (phase == "Failed" ? ",\"message\":\"…\"" : string.Empty)
               + $",\"details\":{{\"toolCallId\":\"{id}\",\"toolName\":\"{name}\",\"arguments\":{argsJson},\"readFiles\":{PathList(readFiles)},\"modifiedFiles\":{PathList(modifiedFiles)}"
               + (diff is null ? string.Empty : $",\"diff\":{Text(diff)}")
               + $",\"result\":{{\"success\":{(phase == "Failed" ? "false" : "true")},\"items\":[{{\"$type\":\"text\",\"value\":{Text(resultText)}}}]"
               + (phase == "Failed" ? ",\"error\":\"…\"" : string.Empty)
               + $"}}}},{Envelope(time, run)}");

    public JournalBuilder ToolOutput(DateTimeOffset time, string run, string id, string text = "output")
        => Add($"{{\"$type\":\"contentCompleted\",\"kind\":\"ToolOutput\",\"contentId\":\"o-{id}\",\"parentActivityId\":\"{id}\",\"content\":{Text(text)},\"details\":{{\"toolCallId\":\"{id}\"}},{Envelope(time, run)}");

    public JournalBuilder DiffUpdated(DateTimeOffset time, string run)
        => Add($"{{\"$type\":\"sessionUpdate\",\"kind\":\"DiffUpdated\",\"message\":\"diff\",\"details\":{{\"diff\":\"+x\\n-y\"}},{Envelope(time, run)}");

    public JournalBuilder Compaction(DateTimeOffset time, string run, string trigger = "threshold", long before = 200000, long after = 20000)
        => Add($"{{\"$type\":\"sessionUpdate\",\"kind\":\"CompactionCompleted\",\"message\":\"compacted\",\"details\":{{\"schema\":\"s\",\"contentId\":\"c\",\"trigger\":\"{trigger}\",\"summaryMarkdown\":\"…\",\"tokensBefore\":{before},\"tokensAfter\":{after},\"tokensRemoved\":{before - after}}},\"usage\":{{\"scope\":\"Compaction\"}},{Envelope(time, run)}");

    public JournalBuilder SystemPrompt(DateTimeOffset time, string run, int systemChars = 5000, int developerChars = 20000, string reason = "session_start",
        string agentPromptId = "default", IReadOnlyList<string>? boundSkills = null)
    {
        var usage = boundSkills is { Count: > 0 }
            ? $",\"agentPromptUsage\":{{\"promptName\":{JsonSerializer.Serialize(agentPromptId)},\"boundSkills\":{JsonSerializer.Serialize(boundSkills)}}}"
            : string.Empty;
        return Add($"{{\"$type\":\"system_prompt\",\"reason\":\"{reason}\",\"effectivePromptHash\":\"h\",\"agentPromptId\":{JsonSerializer.Serialize(agentPromptId)},\"systemMessage\":\"{new string('s', systemChars)}\",\"developerInstructions\":\"{new string('d', developerChars)}\",\"providerPayloadSummary\":{{\"channelMapping\":\"m\",\"appliedToProvider\":true,\"lossy\":false}},\"statistics\":{{\"systemApproxTokens\":1,\"developerApproxTokens\":2,\"totalApproxTokens\":{(systemChars + developerChars) / 4},\"systemChars\":{systemChars},\"developerChars\":{developerChars}}},\"change\":{{\"kind\":\"initial\",\"addedParts\":[],\"removedParts\":[],\"changedParts\":[]}}{usage},{Envelope(time, run)}");
    }

    public JournalBuilder LocalMessage(DateTimeOffset time, string run, string type = "local.assistantMessage")
        => AddRaw(type, "{\"role\":\"Assistant\",\"parts\":[{\"$type\":\"reasoning\",\"value\":\"…\"}]}", time, run);

    /// <summary>A record of a run of a script, written by the serializer of the application: no run of the session, the host as its provider.</summary>
    public JournalBuilder Workflow(DateTimeOffset time, AgentWorkflowEventKind kind, string scriptRun, Func<AgentWorkflowEvent, AgentWorkflowEvent>? fill = null, string callId = "exec-1")
    {
        var record = new AgentWorkflowEvent(new ModelProviderId("codealta"), SessionId, time, null, kind, scriptRun) { CallId = callId };
        return Add((fill?.Invoke(record) ?? record).ToJson());
    }

    /// <summary>A call a script made from the <c>exec</c> call <paramref name="parent"/>: its start and its end, with the step of the script in its details.</summary>
    public JournalBuilder ScriptCall(DateTimeOffset time, string? run, string parent, string id, string name, string step = "read")
    {
        var details = $"\"toolCallId\":\"{id}\",\"toolName\":\"{name}\",\"arguments\":{{}},\"readFiles\":[],\"modifiedFiles\":[]";
        var script = $",\"script\":{{\"stepId\":\"{step}\"}}";
        Add($"{{\"$type\":\"activity\",\"kind\":\"ToolCall\",\"phase\":\"Started\",\"activityId\":\"{id}\",\"parentActivityId\":\"{parent}\",\"name\":\"{name}\",\"details\":{{{details}{script}}},{Envelope(time, run)}");
        return Add($"{{\"$type\":\"activity\",\"kind\":\"ToolCall\",\"phase\":\"Completed\",\"activityId\":\"{id}\",\"parentActivityId\":\"{parent}\",\"name\":\"{name}\",\"details\":{{{details},\"result\":{{\"success\":true,\"items\":[{{\"$type\":\"text\",\"value\":\"ok\"}}]}}{script}}},{Envelope(time.AddSeconds(1), run)}");
    }

    /// <summary>The index of the first line of a run: where a fork or a rewind cuts the journal before that turn.</summary>
    public int FirstLineOf(string run)
    {
        var index = _lines.FindIndex(line => line.EndsWith($"\"runId\":\"{run}\"}}", StringComparison.Ordinal));
        return index >= 0 ? index : throw new ArgumentException($"No record of run '{run}'.", nameof(run));
    }

    /// <summary>
    /// The journal of a session that starts with the first lines of this one, as the application writes it: a header of its own
    /// that says from when its records are counted, the records under the identifier of the new session with their times and their
    /// runs (the header and the snapshots of the source are left out), then the snapshots of the new session.
    /// </summary>
    public JournalBuilder ForkTo(string sessionId, int lines, DateTimeOffset createdAt, DateTimeOffset countedFrom, string kind = "Fork", string? model = "gpt-6.1-sol")
    {
        var fork = new JournalBuilder(sessionId, Provider);
        fork.Header(createdAt, title: "A fork", countedFrom: countedFrom, forkKind: kind);
        foreach (var line in _lines.Take(lines))
        {
            if (!IsSnapshot(line))
            {
                fork.Add(line.Replace($"\"sessionId\":\"{SessionId}\",\"timestamp\"", $"\"sessionId\":\"{sessionId}\",\"timestamp\"", StringComparison.Ordinal));
            }
        }

        return fork.LocalSnapshot(createdAt).State(createdAt, model: model);
    }

    /// <summary>
    /// The journal of this session after a rewind, as the application writes it: its header with the count of the rewinds, the
    /// lines before the point as they were, then new snapshots.
    /// </summary>
    public JournalBuilder RewindTo(int lines, int rewindCount, DateTimeOffset at)
    {
        var rewound = new JournalBuilder(SessionId, Provider);
        var header = System.Text.RegularExpressions.Regex.Replace(_lines[0], ",\"rewind_count\":\\d+", string.Empty)
            .Replace(",\"working_directory\"", $",\"rewind_count\":{rewindCount},\"working_directory\"", StringComparison.Ordinal);
        rewound.Add(header);
        foreach (var line in _lines.Take(lines).Skip(1))
        {
            rewound.Add(line);
        }

        return rewound.LocalSnapshot(at).State(at);
    }

    private static bool IsSnapshot(string line)
        => line.Contains("\"backendEventType\":\"codealta.session", StringComparison.Ordinal) || line.Contains("\"backendEventType\":\"local.session", StringComparison.Ordinal);

    public byte[] ToBytes(bool trailingNewline = true)
    {
        var text = string.Join('\n', _lines) + (trailingNewline && _lines.Count > 0 ? "\n" : string.Empty);
        return new UTF8Encoding(false).GetBytes(text);
    }

    public MemoryStream ToStream(bool trailingNewline = true) => new(ToBytes(trailingNewline));

    private static string PathList(string[]? paths)
        => "[" + string.Join(',', (paths ?? []).Select(Text)) + "]";
}
