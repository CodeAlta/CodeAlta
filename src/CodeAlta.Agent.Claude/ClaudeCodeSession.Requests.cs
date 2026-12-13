using System.Buffers;
using System.Text.Json;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;

namespace CodeAlta.Agent.Claude;

// The requests of the CLI that the host of CodeAlta or one of its tools answers.
internal sealed partial class ClaudeCodeSession
{
    /// <summary>The tool Claude Code always loads, whatever the number of tools: the gateway to the host.</summary>
    internal const string AlwaysLoadedTool = "alta";

    // The tools Claude Code always loads: `alta`, and `exec` while the session has Code Mode, which its
    // instructions tell it to reach for first. A deferred one would wait for a tool search the model rarely makes.
    private static readonly System.Collections.Frozen.FrozenSet<string> AlwaysLoadedTools =
        System.Collections.Frozen.FrozenSet.Create(StringComparer.Ordinal, AlwaysLoadedTool, "exec");

    private const int PermissionReasonLimit = 1000;

    // Answers a permission prompt of the CLI with the permission policy of CodeAlta. The CLI only prompts for
    // what the settings of the user neither allow nor deny.
    private async Task<Action<Utf8JsonWriter>?> HandlePermissionAsync(string requestId, JsonElement request)
    {
        var toolName = ClaudeCodeJson.GetString(request, "tool_name") ?? string.Empty;
        var input = request.TryGetProperty("input", out var inputElement) && inputElement.ValueKind == JsonValueKind.Object
            ? inputElement
            : ClaudeCodeJson.EmptyObject;
        if (toolName.StartsWith(ClaudeCodeLauncher.McpToolPrefix, StringComparison.Ordinal))
        {
            // A tool of CodeAlta asks its own permissions when the session runs it.
            lock (_gate)
                if (DisabledToolRefusal(toolName, input) is { } refusal) return Deny(refusal, interrupt: false);
            return Allow(input, default);
        }

        AgentProviderRunContext? run;
        Task? runForOwnTurn;
        bool approvedByHooks;
        string? disabledToolRefusal;
        var prompt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        lock (_gate)
        {
            disabledToolRefusal = DisabledToolRefusal(toolName, input);
            runForOwnTurn = _runForOwnTurn?.Task;
            _permissionPrompts[requestId] = prompt;
            // The approval is for the call that was checked: another tool, or an input another hook of the CLI changed
            // since, is asked as usual.
            approvedByHooks = ClaudeCodeJson.GetString(request, "tool_use_id") is { } toolUseId && _approvedByHooks.Remove(toolUseId, out var approved)
                && string.Equals(approved.Tool, toolName, StringComparison.Ordinal) && JsonElement.DeepEquals(approved.Input, input);
        }

        try
        {
            // A permission request without a PreToolUse decision still cannot allow a disabled tool.
            if (disabledToolRefusal is not null) return Deny(disabledToolRefusal, interrupt: false);

            if (runForOwnTurn is not null)
            {
                // The CLI asks in a turn it started by itself: the run that shows the turn answers, not the one
                // that ended before it. A run that could not start does not leave the CLI waiting.
                try
                {
                    await runForOwnTurn.WaitAsync(OwnTurnRunTimeout, prompt.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }

            string? permissionMode;
            lock (_gate)
            {
                run = _run;
                permissionMode = _permissionMode;
            }

            var interactionId = ClaudeCodeJson.GetString(request, "tool_use_id") ?? requestId;
            bool withoutShell;
            CodeAlta.Agent.Runtime.Tools.AgentWriteGuard? writeGuard;
            lock (_gate)
            {
                withoutShell = _launchKey?.WithoutShell == true;
                writeGuard = _writeGuard;
            }

            if (withoutShell && ClaudeCodeLauncher.ShellTools.Split(',').Contains(toolName, StringComparer.Ordinal))
            {
                // The CLI was started without its shell tools; a setting of the user that allows one is not a reason to run it.
                return Deny("Shell commands are turned off for this session in CodeAlta: run none. Use the other tools of the session, or ask the user to run the command.",
                    interrupt: false);
            }

            if (string.Equals(toolName, "AskUserQuestion", StringComparison.Ordinal))
            {
                return await AskUserAsync(run, interactionId, input, prompt.Token).ConfigureAwait(false);
            }

            if (string.Equals(toolName, "ExitPlanMode", StringComparison.Ordinal) &&
                string.Equals(permissionMode, "plan", StringComparison.OrdinalIgnoreCase))
            {
                // Allowing it tells the model that the user approved its plan. Nobody did, and the session was
                // put in that mode on purpose. A session that was not is let out of it, below.
                return Deny(
                    "This session is in the plan mode of Claude Code by its permission mode in CodeAlta (its own, or the `permission_mode` of its provider): it is not left from within the session, and the user approved nothing. Give the plan as your answer.",
                    interrupt: false);
            }

            if (withoutShell && WriteRefusal(toolName, input, writeGuard) is { } refusal)
            {
                return Deny(refusal, interrupt: false);
            }

            if (withoutShell && !IsFileTool(toolName) && !ToolsAllowedWithoutShell.Contains(toolName))
            {
                // A CLI without its shell runs only the tools known to change nothing outside it: one that a newer CLI
                // or a setting adds is not one.
                return Deny($"`shell_command` is turned off for this session in CodeAlta, and {toolName} is not among the tools it runs without it. Use the other tools of the session, or ask the user.", interrupt: false);
            }

            var permission = CreatePermissionRequest(toolName, input, request, interactionId);
            if (permission is null)
            {
                // A tool CodeAlta knows and gates no more than its own: reads, searches, its lists, its sub-agents.
                return Allow(input, default);
            }

            if (run is null)
            {
                return Deny("No run of CodeAlta is active for this session.", interrupt: false);
            }

            if (approvedByHooks)
            {
                // The tool hooks approved this call for the user (the guard of an automation that allows the tool).
                return Allow(input, default);
            }

            // The CLI gives the model the message of a denial: what the user says with it goes there.
            var decision = await run.OnPermissionRequest(permission with { DenialTakesFeedback = true }, prompt.Token).ConfigureAwait(false);
            if (prompt.IsCancellationRequested)
            {
                // The prompt was withdrawn (answered on claude.ai, over Remote Control) or the turn was interrupted:
                // the cancel that closed the prompt in CodeAlta is not a decision of the user.
                return null;
            }

            if (decision.Kind == AgentPermissionDecisionKind.Cancel)
            {
                lock (_gate)
                {
                    _stoppedByDecision = true;
                }
            }

            var suggestions = request.TryGetProperty("permission_suggestions", out var proposed) && proposed.ValueKind == JsonValueKind.Array && proposed.GetArrayLength() > 0
                ? proposed
                : default;
            // "For the session" is the rule the CLI proposes. It proposes none where no rule would cover the request again
            // (a command it cannot name by a pattern, a tool with a confirmation of its own): the answer is then for this
            // call, since nothing here says what else the same words would act on (another folder, another worktree).
            return decision.Kind switch
            {
                AgentPermissionDecisionKind.AllowOnce => Allow(input, default),
                AgentPermissionDecisionKind.AllowForSession => Allow(input, suggestions),
                AgentPermissionDecisionKind.Cancel => Deny("The user cancelled this action in CodeAlta.", interrupt: true),
                _ => Deny(decision.DescribeDenial(), interrupt: false),
            };
        }
        catch (OperationCanceledException)
        {
            // The CLI withdrew the prompt, or the turn was interrupted: nothing waits for an answer.
            return null;
        }
        finally
        {
            lock (_gate)
            {
                _permissionPrompts.Remove(requestId);
            }

            prompt.Dispose();
        }
    }

    // What a CLI without its shell runs when it asks: reads, searches of the web, its lists and its questions, and the
    // way out of a worktree, which the user is asked about. The file tools are gated by the write guard and the
    // permission policy, the tools of CodeAlta by themselves.
    private static readonly System.Collections.Frozen.FrozenSet<string> ToolsAllowedWithoutShell = System.Collections.Frozen.FrozenSet.Create(StringComparer.Ordinal,
        "Read", "Glob", "Grep", "LS", "NotebookRead", "WebSearch", "WebFetch", "TodoWrite", "TodoRead", "ToolSearch",
        "TaskCreate", "TaskGet", "TaskList", "TaskUpdate", "TaskStop", "ListAgents", "PushNotification", "ReportFindings",
        "CronList", "CronDelete", "CronCreate", "ScheduleWakeup", "ExitWorktree");

    // The tools CodeAlta lets run without asking the user when the CLI asks about them: the ones above but the way out
    // of a worktree, which can remove work, and its sub-agents and plans. A command and a file change are asked as
    // such. Any other tool is asked by its name: the CLI asks about it for a reason (a confirmation of its own, as for
    // a worktree on an existing folder or a skill that brings its tools, or a tool of an MCP server the user did not
    // allow), and a tool a newer CLI adds is not known to be harmless.
    private static readonly System.Collections.Frozen.FrozenSet<string> ToolsAllowedWithoutAsking = System.Collections.Frozen.FrozenSet.Create(StringComparer.Ordinal,
    [
        .. ToolsAllowedWithoutShell.Where(static tool => tool != "ExitWorktree"),
        "Agent", "Task", "EnterPlanMode", "ExitPlanMode",
    ]);

    private static bool IsFileTool(string toolName) => toolName is "Edit" or "MultiEdit" or "Write" or "NotebookEdit";

    // What starts the name of a tool of an MCP server, as the CLI names it (`mcp__<server>__<tool>`).
    private const string McpToolNamePrefix = "mcp__";


    // Why a file tool of a CLI without its shell may not write where it asks, or null when it may.
    private static string? WriteRefusal(string toolName, JsonElement input, CodeAlta.Agent.Runtime.Tools.AgentWriteGuard? guard)
    {
        if (!IsFileTool(toolName))
        {
            return null;
        }

        var path = ClaudeCodeJson.GetString(input, "file_path") ?? ClaudeCodeJson.GetString(input, "notebook_path");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return $"{toolName} names no absolute path. `shell_command` is turned off for this session in CodeAlta: give the full path of the file.";
        }

        // A host that gives no guard to a session without the shell lets it write nothing.
        return guard is null
            ? $"{toolName} is refused: `shell_command` is turned off for this session in CodeAlta, and no folder was given where it writes."
            : guard.Check(path);
    }

    private AgentPermissionRequest? CreatePermissionRequest(string toolName, JsonElement input, JsonElement request, string interactionId)
    {
        var workingDirectory = _launchKey?.WorkingDirectory ?? Environment.CurrentDirectory;
        switch (toolName)
        {
            case "Bash":
            case "PowerShell":
            // Monitor runs a shell command too, and watches what it writes.
            case "Monitor" when !string.IsNullOrWhiteSpace(ClaudeCodeJson.GetString(input, "command")):
                var reason = ClaudeCodeJson.GetString(input, "description")
                             ?? ClaudeCodeJson.GetString(request, "description")
                             ?? ClaudeCodeJson.GetString(request, "title")
                             ?? "Claude Code requested local shell execution.";
                return new AgentCommandPermissionRequest(
                    _providerId,
                    _sessionId,
                    DateTimeOffset.UtcNow,
                    RunId: null,
                    InteractionId: interactionId,
                    ApprovalId: null,
                    Command: ClaudeCodeJson.GetString(input, "command") ?? string.Empty,
                    WorkingDirectory: workingDirectory,
                    Actions: null,
                    Reason: reason.Length > PermissionReasonLimit ? reason[..PermissionReasonLimit] : reason,
                    Network: null,
                    ProposedExecPolicyAmendment: null,
                    ProposedNetworkPolicyAmendments: null);
            case "Edit":
            case "MultiEdit":
            case "Write":
            case "NotebookEdit":
                var path = ClaudeCodeJson.GetString(input, "file_path") ?? ClaudeCodeJson.GetString(input, "notebook_path");
                return new AgentFileChangePermissionRequest(
                    _providerId,
                    _sessionId,
                    DateTimeOffset.UtcNow,
                    RunId: null,
                    InteractionId: interactionId,
                    GrantRoot: workingDirectory,
                    Reason: path is null
                        ? $"Claude Code requested filesystem edits via {toolName}."
                        : $"Claude Code requested filesystem edits via {toolName} affecting '{path}'.");
            default:
                if (ToolsAllowedWithoutAsking.Contains(toolName))
                {
                    return null;
                }

                // The call as the user reads it, as the approval of a tool call of an automation shows one: the tool
                // and its arguments. What the CLI says of its question comes with it.
                var asked = new[] { "description", "decision_reason", "title" }
                    .Select(name => ClaudeCodeJson.GetString(request, name))
                    .FirstOrDefault(static text => !string.IsNullOrWhiteSpace(text));
                var why = asked is null
                    ? $"Claude Code asks before it runs its {toolName} tool."
                    : $"Claude Code asks before it runs its {toolName} tool: {asked.Trim()}";
                return new AgentCommandPermissionRequest(
                    _providerId,
                    _sessionId,
                    DateTimeOffset.UtcNow,
                    RunId: null,
                    InteractionId: interactionId,
                    ApprovalId: null,
                    Command: toolName + " " + input.GetRawText(),
                    WorkingDirectory: workingDirectory,
                    Actions: null,
                    Reason: why.Length > PermissionReasonLimit ? why[..PermissionReasonLimit] : why,
                    Network: null,
                    ProposedExecPolicyAmendment: null,
                    ProposedNetworkPolicyAmendments: null);
        }
    }

    // The question tool of Claude Code is answered through the question form of CodeAlta.
    private async Task<Action<Utf8JsonWriter>?> AskUserAsync(AgentProviderRunContext? run, string interactionId, JsonElement input, CancellationToken cancellationToken)
    {
        if (run?.OnUserInputRequest is not { } ask)
        {
            // The run does not take live questions (the desktop application asks with `alta ask`): the refusal
            // names the way that works, so that the model does not conclude that nothing can be asked.
            bool hasGateway;
            lock (_gate)
            {
                hasGateway = _exposedTools.ContainsKey(ClaudeCodePrompts.GatewayTool);
            }

            return Deny(
                hasGateway
                    ? $"CodeAlta does not take questions through this tool in this run. To ask the user, call `{ClaudeCodeLauncher.McpToolPrefix}{ClaudeCodePrompts.GatewayTool}` with the args `ask --stdin` (`ask --help` gives the form), within the rules its instructions give for asking. Otherwise continue with your best judgment and state your assumptions."
                    : "Questions cannot be asked in this session. Continue with your best judgment and state your assumptions.",
                interrupt: false);
        }

        if (!ClaudeCodeJson.TryGetArray(input, "questions", out var questions) || questions.GetArrayLength() == 0)
        {
            return Deny("The question tool was called without a question.", interrupt: false);
        }

        var prompts = new List<AgentUserInputPrompt>();
        var texts = new List<string>();
        foreach (var question in questions.EnumerateArray())
        {
            var text = ClaudeCodeJson.GetString(question, "question");
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            List<AgentUserInputOption>? options = null;
            if (ClaudeCodeJson.TryGetArray(question, "options", out var optionElements))
            {
                options = [];
                foreach (var option in optionElements.EnumerateArray())
                {
                    if (ClaudeCodeJson.GetString(option, "label") is { Length: > 0 } label)
                    {
                        options.Add(new AgentUserInputOption(label, ClaudeCodeJson.GetString(option, "description")));
                    }
                }
            }

            prompts.Add(new AgentUserInputPrompt(
                $"question_{prompts.Count + 1}",
                text,
                ClaudeCodeJson.GetString(question, "header"),
                options is { Count: > 0 } ? options : null));
            texts.Add(text);
        }

        if (prompts.Count == 0)
        {
            return Deny("The question could not be read.", interrupt: false);
        }

        var response = await ask(
                new AgentUserInputRequest(_providerId, _sessionId, DateTimeOffset.UtcNow, run.RunId, interactionId, new AgentUserInputForm(prompts)),
                cancellationToken)
            .ConfigureAwait(false);

        var answers = new List<KeyValuePair<string, string>>(prompts.Count);
        for (var index = 0; index < prompts.Count; index++)
        {
            if (response.Answers.TryGetValue(prompts[index].Id, out var answer) && !string.IsNullOrWhiteSpace(answer))
            {
                answers.Add(new(texts[index], answer));
            }
        }

        if (answers.Count == 0)
        {
            return Deny("The user did not answer. Continue with your best judgment and state your assumptions.", interrupt: false);
        }

        // The tool returns the answers it is given back with its input.
        return writer =>
        {
            writer.WriteString("behavior", "allow");
            writer.WriteStartObject("updatedInput");
            foreach (var property in input.EnumerateObject())
            {
                if (!property.NameEquals("answers"))
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteStartObject("answers");
            foreach (var (question, answer) in answers)
            {
                writer.WriteString(question, answer);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        };
    }

    private static Action<Utf8JsonWriter> Allow(JsonElement input, JsonElement permissionSuggestions)
        => writer =>
        {
            writer.WriteString("behavior", "allow");
            writer.WritePropertyName("updatedInput");
            input.WriteTo(writer);
            if (permissionSuggestions.ValueKind == JsonValueKind.Array)
            {
                // "Allow for the session": the rules the CLI proposed for this prompt are applied.
                writer.WritePropertyName("updatedPermissions");
                permissionSuggestions.WriteTo(writer);
            }
        };

    private static Action<Utf8JsonWriter> Deny(string message, bool interrupt)
        => writer =>
        {
            writer.WriteString("behavior", "deny");
            writer.WriteString("message", message);
            if (interrupt)
            {
                writer.WriteBoolean("interrupt", true);
            }
        };

    private void CancelPermissionPrompt(string requestId)
    {
        lock (_gate)
        {
            if (_permissionPrompts.TryGetValue(requestId, out var prompt))
            {
                try
                {
                    prompt.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private void CancelPermissionPrompts()
    {
        CancellationTokenSource[] prompts;
        lock (_gate)
        {
            prompts = [.. _permissionPrompts.Values];
        }

        foreach (var prompt in prompts)
        {
            try
            {
                prompt.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    // The MCP server of CodeAlta, served over the control protocol. Returns whether a call was given to the
    // session of CodeAlta to run.
    private bool HandleMcpMessage(string requestId, JsonElement request)
    {
        if (!ClaudeCodeJson.TryGetObject(request, "message", out var message))
        {
            _ = SendSafelyAsync(connection => connection.RespondErrorAsync(requestId, "The MCP message is missing."));
            return false;
        }

        JsonElement? id = message.TryGetProperty("id", out var idElement) && idElement.ValueKind is JsonValueKind.Number or JsonValueKind.String
            ? idElement
            : null;
        var method = ClaudeCodeJson.GetString(message, "method");
        if (id is null)
        {
            // A notification has no answer of its own: the request that carried it is acknowledged.
            if (string.Equals(method, "notifications/initialized", StringComparison.Ordinal))
            {
                lock (_gate)
                {
                    _mcpInitialized = true;
                }
            }

            _ = SendSafelyAsync(connection => connection.RespondAsync(requestId, static writer =>
            {
                writer.WriteStartObject("mcp_response");
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteStartObject("result");
                writer.WriteEndObject();
                writer.WriteEndObject();
            }));
            return false;
        }

        ClaudeCodeJson.TryGetObject(message, "params", out var parameters);
        switch (method)
        {
            case "initialize":
                var protocolVersion = ClaudeCodeJson.GetString(parameters, "protocolVersion") ?? "2025-06-18";
                RespondMcp(requestId, id, writer =>
                {
                    writer.WriteString("protocolVersion", protocolVersion);
                    writer.WriteStartObject("capabilities");
                    writer.WriteStartObject("tools");
                    writer.WriteBoolean("listChanged", true);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    writer.WriteStartObject("serverInfo");
                    writer.WriteString("name", ClaudeCodeLauncher.McpServerName);
                    writer.WriteString("title", "CodeAlta");
                    writer.WriteString("version", "1");
                    writer.WriteEndObject();
                });
                return false;
            case "ping":
                RespondMcp(requestId, id, static _ => { });
                return false;
            case "tools/list":
                ReadOnlyMemory<byte> tools;
                lock (_gate)
                {
                    tools = _exposedToolsSignature;
                    _mcpInitialized = true;
                }

                RespondMcp(requestId, id, writer =>
                {
                    writer.WritePropertyName("tools");
                    writer.WriteRawValue(tools.Span, skipInputValidation: true);
                });
                return false;
            case "tools/call":
                return HandleMcpToolCall(requestId, id, parameters);
            default:
                _ = SendSafelyAsync(connection => connection.RespondAsync(requestId, writer =>
                {
                    writer.WriteStartObject("mcp_response");
                    writer.WriteString("jsonrpc", "2.0");
                    writer.WritePropertyName("id");
                    id.Value.WriteTo(writer);
                    writer.WriteStartObject("error");
                    writer.WriteNumber("code", -32601);
                    writer.WriteString("message", $"Method '{method}' is not supported.");
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }));
                return false;
        }
    }

    private static ReadOnlyMemory<byte> SerializeExposedTools(IReadOnlyDictionary<string, AgentToolDefinition> tools)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var (name, definition) in tools.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                var spec = definition.Spec;
                writer.WriteStartObject();
                writer.WriteString("name", name);
                writer.WriteString("description", spec.Description);
                writer.WritePropertyName("inputSchema");
                if (spec.InputSchema.ValueKind == JsonValueKind.Object)
                {
                    // Claude Code can skip a tool with a choice at the root unless it gets the schema merged.
                    var schema = AgentToolRootChoices.TryMerge(spec.InputSchema, out var merged) ? merged : spec.InputSchema;
                    schema.WriteTo(writer);
                }
                else
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "object");
                    writer.WriteEndObject();
                }

                // Pin the gateway, Code Mode and explicitly eager MCP tools. Leave ordinary plugins and
                // deferred MCP tools to the CLI's own ToolSearch.
                if (AlwaysLoadedTools.Contains(name) || (spec.Group is { Length: > 0 } && !spec.Deferred))
                {
                    writer.WriteStartObject("_meta");
                    writer.WriteBoolean("anthropic/alwaysLoad", true);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return buffer.WrittenMemory;
    }

    private bool HandleMcpToolCall(string requestId, JsonElement? id, JsonElement parameters)
    {
        var name = ClaudeCodeJson.GetString(parameters, "name") ?? string.Empty;
        var arguments = parameters.ValueKind == JsonValueKind.Object &&
                        parameters.TryGetProperty("arguments", out var argumentsElement) &&
                        argumentsElement.ValueKind == JsonValueKind.Object
            ? argumentsElement
            : ClaudeCodeJson.EmptyObject;
        var toolUseId = ClaudeCodeJson.TryGetObject(parameters, "_meta", out var meta)
            ? ClaudeCodeJson.GetString(meta, "claudecode/toolUseId")
            : null;
        var call = new McpToolCall(requestId, id, name, arguments);

        // The call belongs to a tool call of the main conversation, which the session of CodeAlta runs and
        // records, or to a subagent of the CLI, for which it is run here.
        ToolCallState? owner = null;
        AgentToolDefinition? definition;
        lock (_gate)
        {
            if (toolUseId is not null)
            {
                if (_toolCalls.TryGetValue(toolUseId, out var named) && named is { IsNative: true, McpMatched: false })
                {
                    owner = named;
                }
            }
            else
            {
                ToolCallState? byName = null;
                foreach (var candidate in _toolCallOrder)
                {
                    if (!candidate.IsNative ||
                        candidate.McpMatched ||
                        candidate.Result.Task.IsCompleted ||
                        !string.Equals(candidate.Name, name, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (ClaudeCodeJson.DeepEquals(candidate.Arguments, arguments))
                    {
                        owner = candidate;
                        break;
                    }

                    byName ??= candidate;
                }

                owner ??= byName;
            }

            if (owner is not null)
            {
                owner.McpMatched = true;
            }

            _exposedTools.TryGetValue(name, out definition);
        }

        owner?.Started.TrySetResult();
        // An announced call resolves against the run's full tool map, which also holds hidden tools.
        // Refuse it on both sides rather than waiting for a handler the session may not run.
        if (definition is null || (owner is not null && !string.Equals(owner.Name, name, StringComparison.Ordinal)))
        {
            var failure = Failure($"Tool '{name}' is not available in this session.");
            owner?.Result.TrySetResult(failure);
            _ = RespondToolResultAsync(call, failure);
            return owner is not null;
        }

        if (owner is not null)
        {
            owner.McpCall.TrySetResult(call);
            return true;
        }

        _ = RunDetachedToolAsync(call, definition);
        return false;
    }

    private async Task RunDetachedToolAsync(McpToolCall call, AgentToolDefinition definition)
    {
        AgentToolResult result;
        try
        {
            result = await definition.Handler(
                    new AgentToolInvocation(_providerId, _sessionId, $"claude-mcp-{Guid.NewGuid():N}", definition.Spec.Name, call.Arguments),
                    _lifetime.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = Failure($"Tool '{call.Name}' failed: {ex.Message}");
        }

        await RespondToolResultAsync(call, result).ConfigureAwait(false);
    }

    private Task RespondToolResultAsync(McpToolCall call, AgentToolResult result)
        => SendSafelyAsync(connection => connection.RespondAsync(call.ControlRequestId, writer =>
        {
            writer.WriteStartObject("mcp_response");
            writer.WriteString("jsonrpc", "2.0");
            if (call.JsonRpcId is { } id)
            {
                writer.WritePropertyName("id");
                id.WriteTo(writer);
            }

            writer.WriteStartObject("result");
            writer.WriteStartArray("content");
            var written = 0;
            foreach (var item in result.Items)
            {
                switch (item)
                {
                    case AgentToolResultItem.Text text:
                        WriteMcpText(writer, text.Value);
                        written++;
                        break;
                    case AgentToolResultItem.ImageUrl imageUrl:
                        WriteMcpText(writer, imageUrl.Url);
                        written++;
                        break;
                    case AgentToolResultItem.Image image:
                        WriteMcpImage(writer, image.Base64Data, image.MediaType);
                        written++;
                        break;
                    case AgentToolResultItem.LocalImage localImage:
                        try
                        {
                            WriteMcpImage(writer, Convert.ToBase64String(File.ReadAllBytes(localImage.Path)), localImage.MediaType);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            WriteMcpText(writer, $"[image {localImage.Path} could not be read: {ex.Message}]");
                        }

                        written++;
                        break;
                }
            }

            if (written == 0)
            {
                WriteMcpText(writer, result.Error ?? (result.Success ? "(no output)" : "The tool call failed."));
            }

            writer.WriteEndArray();
            writer.WriteBoolean("isError", !result.Success);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }));

    private void RespondMcp(string requestId, JsonElement? id, Action<Utf8JsonWriter> writeResult)
        => _ = SendSafelyAsync(connection => connection.RespondAsync(requestId, writer =>
        {
            writer.WriteStartObject("mcp_response");
            writer.WriteString("jsonrpc", "2.0");
            if (id is { } value)
            {
                writer.WritePropertyName("id");
                value.WriteTo(writer);
            }

            writer.WriteStartObject("result");
            writeResult(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }));

    private static void WriteMcpText(Utf8JsonWriter writer, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "text");
        writer.WriteString("text", text);
        writer.WriteEndObject();
    }

    private static void WriteMcpImage(Utf8JsonWriter writer, string base64Data, string mediaType)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "image");
        writer.WriteString("data", base64Data);
        writer.WriteString("mimeType", mediaType);
        writer.WriteEndObject();
    }
}
