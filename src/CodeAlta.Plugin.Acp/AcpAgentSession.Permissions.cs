using System.Text.Json;
using CodeAlta.Acp;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Acp;

// The permission requests of the agent, answered by the permission mode of the session or by the user.
internal sealed partial class AcpAgentSession
{
    /// <summary>The permission modes of a session of an ACP provider: what CodeAlta answers without asking.</summary>
    public static IReadOnlyList<string> PermissionModes { get; } = ["default", "acceptEdits", "bypassPermissions"];

    private const int PermissionReasonLimit = 1000;

    private async Task AnswerPermissionAsync(Connection connection, RequestId requestId, JsonElement parameters)
    {
        var key = RequestIdKey(requestId);
        using var pending = connection.CreatePendingRequest(_lifetime.Token);
        connection.PendingRequests[key] = pending;
        string? optionId;
        try
        {
            pending.Token.ThrowIfCancellationRequested();
            optionId = await DecideAsync(connection, parameters, pending.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The turn was stopped or the agent sent $/cancel_request: the request is cancelled, as the protocol asks.
            optionId = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger?.Warn($"The permission request of {_options.AgentName} could not be answered: {ex.Message}");
            optionId = AcpPermissionOptions.Select(parameters, "reject_once", "reject_always");
        }
        finally
        {
            connection.PendingRequests.TryRemove(key, out _);
        }

        var outcome = AcpJson.Build(writer =>
        {
            writer.WriteStartObject();
            if (optionId is null)
            {
                writer.WriteString("outcome", "cancelled");
            }
            else
            {
                writer.WriteString("outcome", "selected");
                writer.WriteString("optionId", optionId);
            }

            writer.WriteEndObject();
        });
        try
        {
            await connection.Client.RespondToRequestAsync(requestId, new RequestPermissionResponse { Outcome = new RequestPermissionOutcome { Value = outcome } }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or AcpConnectionClosedException)
        {
        }
    }

    // Returns the option the request is answered with, or null to cancel it.
    private async Task<string?> DecideAsync(Connection connection, JsonElement parameters, CancellationToken cancellationToken)
    {
        AcpJson.TryGetObject(parameters, "toolCall", out var rawToolCall);
        var rawCallId = AcpJson.GetString(rawToolCall, "toolCallId");

        // Re-evaluate if permission-relevant cached metadata for this callId mutates while awaiting hooks or approval
        // (for example a contradictory tool_call_update arriving while a tool hook is pending).
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var cachedToolCall = rawCallId is { Length: > 0 } && connection.ToolCalls.TryGetValue(rawCallId, out var cached)
                ? cached
                : null;
            // ACP allows session/request_permission to send a minimal ToolCallUpdate (for example only toolCallId);
            // merge with the cached tool_call state so hooks, permission modes, and approval dialogs see full metadata.
            var toolCall = MergeToolCall(connection, rawToolCall);
            if (Standalone)
            {
                // A turn that belongs to no session runs no tool: even a read the permission modes allow is refused.
                _logger?.Info($"A tool call of {_options.AgentName} in a turn without tools was refused: {Limit(AcpJson.GetString(toolCall, "title") ?? "a tool")}");
                return AcpPermissionOptions.Select(parameters, "reject_once", "reject_always");
            }

            var callId = AcpJson.GetString(toolCall, "toolCallId");
            var kind = AcpJson.GetString(toolCall, "kind");

            string? permissionMode;
            AgentProviderRunContext? run;
            CodeAlta.Agent.Runtime.Tools.AgentToolInterceptor? interceptor;
            lock (_gate)
            {
                permissionMode = _permissionMode;
                run = _run;
                interceptor = _toolInterceptor;
            }

            var exposedTools = connection.Endpoint is not null ? ExposedTools : EmptyTools;
            var autoAllowInvalidated = cachedToolCall?.AutoAllowInvalidated == true;
            // If the raw permission request explicitly changes the tool name or title, evaluate hooks, mapping, and
            // approval against the raw request so cached wrapper metadata cannot mask it. (When a prior contradictory
            // update invalidated auto-allow, CacheToolCall already dropped stale inherited wrapper input while keeping
            // any new command/input supplied by the update.)
            var hasConflictingIdentity = HasConflictingExplicitIdentity(rawToolCall, cachedToolCall, toolCall, exposedTools);
            var evaluationToolCall = hasConflictingIdentity ? rawToolCall : toolCall;
            var (mappedName, mappedArguments, isCodeAltaTool) = AcpToolCalls.Map(
                evaluationToolCall,
                exposedTools,
                connection.WorkingDirectory);

            // The tool hooks of the session decide before anything else: a call they block is refused, in every mode.
            if (interceptor is not null && await BlockedByToolHooksAsync(connection, interceptor, evaluationToolCall, mappedName, mappedArguments, callId, cancellationToken).ConfigureAwait(false) is { } blocked)
            {
                _logger?.Info($"A tool call of {_options.AgentName} was refused by a tool hook: {Limit(blocked)}");
                return AcpPermissionOptions.Select(parameters, "reject_once", "reject_always");
            }

            if (HasPermissionMetadataChanged(connection, callId, cachedToolCall))
            {
                continue;
            }

            // Only auto-allow when the current permission request maps to the exact same live CodeAlta MCP call that
            // was successfully matched on this session's endpoint; never trust a callId alone across conflicting actions,
            // changed tool names/titles (in either tool_call_update or request_permission), changed file targets, or
            // explicit non-matching/malformed input.
            if (connection.Endpoint is not null && !autoAllowInvalidated && !hasConflictingIdentity && isCodeAltaTool && callId is not null &&
                _bridge.Find(callId) is { IsCodeAltaTool: true, IsMcpMatched: true, IsCompleted: false } matched &&
                string.Equals(matched.Name, mappedName, StringComparison.Ordinal) &&
                PermissionRequestMatchesMcpCall(rawToolCall, cachedToolCall, matched.Name, mappedArguments, matched.Arguments, exposedTools) &&
                !HasPermissionMetadataChanged(connection, callId, cachedToolCall))
            {
                return AcpPermissionOptions.Select(parameters, "allow_once", "allow_always");
            }

            if (AcpPermissionOptions.AllowsWithoutAsking(permissionMode, kind))
            {
                if (HasPermissionMetadataChanged(connection, callId, cachedToolCall))
                {
                    continue;
                }

                return AcpPermissionOptions.Select(parameters, "allow_once", "allow_always");
            }

            if (run is null)
            {
                return AcpPermissionOptions.Select(parameters, "reject_once", "reject_always");
            }

            if (callId is not null)
            {
                _bridge.MarkStarted(callId);
            }

            var request = CreatePermissionRequest(connection, evaluationToolCall, hasConflictingIdentity ? AcpJson.GetString(rawToolCall, "kind") : kind, callId ?? Guid.NewGuid().ToString("N"), parameters);
            var decision = await run.OnPermissionRequest(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (decision.Kind is AgentPermissionDecisionKind.AllowOnce or AgentPermissionDecisionKind.AllowForSession or AgentPermissionDecisionKind.AllowAlways &&
                HasPermissionMetadataChanged(connection, callId, cachedToolCall))
            {
                continue;
            }

            return decision.Kind switch
            {
                AgentPermissionDecisionKind.AllowOnce => AcpPermissionOptions.Select(parameters, "allow_once", "allow_always"),
                AgentPermissionDecisionKind.AllowForSession or AgentPermissionDecisionKind.AllowAlways => AcpPermissionOptions.Select(parameters, "allow_always", "allow_once"),
                AgentPermissionDecisionKind.Cancel => null,
                _ => AcpPermissionOptions.Select(parameters, "reject_once", "reject_always"),
            };
        }

        // Metadata kept mutating across repeated re-evaluations: fail closed by cancelling the stale permission request.
        return null;
    }

    private static bool HasPermissionMetadataChanged(Connection connection, string? callId, CachedToolCall? baseline)
    {
        if (callId is not { Length: > 0 })
        {
            return false;
        }

        if (!connection.ToolCalls.TryGetValue(callId, out var current))
        {
            return false;
        }

        return baseline is null ||
               current.PermissionVersion != baseline.PermissionVersion ||
               current.AutoAllowInvalidated != baseline.AutoAllowInvalidated;
    }

    // The protocol only says that the call is refused: the agent does not read the reason of the hook.
    private async Task<string?> BlockedByToolHooksAsync(
        Connection connection,
        CodeAlta.Agent.Runtime.Tools.AgentToolInterceptor interceptor,
        JsonElement toolCall,
        string name,
        JsonElement arguments,
        string? callId,
        CancellationToken cancellationToken)
    {
        try
        {
            AcpJson.TryGetObject(toolCall, "rawInput", out var input);
            var call = CodeAlta.Agent.Runtime.Tools.AgentToolHookCall.Create(
                new AgentToolInvocation(_providerId, _sessionId, callId ?? Guid.NewGuid().ToString("N"), name, arguments),
                spec: null,
                connection.WorkingDirectory,
                CodeAlta.Agent.Runtime.Tools.AgentToolHookCapabilities.Block,
                runByAgent: true,
                commandDirectory: AcpJson.GetString(input, "cwd"));
            return (await interceptor.BeforeToolCallAsync(call, cancellationToken).ConfigureAwait(false)).BlockMessage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
        {
            // Hooks that fail leave the decision to the permission mode, as without hooks.
            _logger?.Warn($"The tool hooks of a call of {_options.AgentName} failed: {ex.Message}");
            return null;
        }
    }

    // Returns true when a tool_call_update contradicts an already-identified CodeAlta tool call (especially one
    // already matched on MCP), so a subsequent permission request on that callId can never be auto-approved.
    private static bool IsContradictoryCodeAltaUpdate(
        JsonElement update,
        JsonElement mergedUpdate,
        CachedToolCall? existingCached,
        HarnessToolCall existingCall,
        IReadOnlyDictionary<string, AgentToolDefinition> exposedTools,
        string workingDirectory)
    {
        if (update.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (RawIdentityConflicts(update, existingCached, existingCall.Name, exposedTools))
        {
            return true;
        }

        if (!existingCall.IsMcpMatched)
        {
            return false;
        }

        if (AcpJson.GetString(update, "kind") is { } updateKind && updateKind is not ("other" or "execute"))
        {
            return true;
        }

        if (AcpJson.TryGetArray(update, "locations", out var updateLocations) && updateLocations.GetArrayLength() > 0)
        {
            return true;
        }

        if (HasExplicitRawInput(update))
        {
            if (!update.TryGetProperty("rawInput", out var rawInput) || rawInput.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            var (mappedName, mappedArguments, isCodeAlta) = AcpToolCalls.Map(mergedUpdate, exposedTools, workingDirectory);
            if (!isCodeAlta ||
                !string.Equals(mappedName, existingCall.Name, StringComparison.Ordinal) ||
                !JsonElement.DeepEquals(existingCall.Arguments, mappedArguments))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExplicitRawInput(JsonElement toolCall)
        => toolCall.ValueKind == JsonValueKind.Object &&
           toolCall.TryGetProperty("rawInput", out var rawInput) &&
           rawInput.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    // Returns true when the raw permission request explicitly supplies a tool name or title that contradicts the
    // merged CodeAlta tool (for example changing identity on an existing wrapped callId).
    private static bool HasConflictingExplicitIdentity(
        JsonElement rawToolCall,
        CachedToolCall? cachedToolCall,
        JsonElement mergedToolCall,
        IReadOnlyDictionary<string, AgentToolDefinition> exposedTools)
    {
        if (rawToolCall.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var (mergedName, _, mergedIsCodeAlta) = AcpToolCalls.Map(mergedToolCall, exposedTools, string.Empty);
        return mergedIsCodeAlta && RawIdentityConflicts(rawToolCall, cachedToolCall, mergedName, exposedTools);
    }

    private static bool RawIdentityConflicts(
        JsonElement rawToolCall,
        CachedToolCall? cachedToolCall,
        string expectedToolName,
        IReadOnlyDictionary<string, AgentToolDefinition> exposedTools)
    {
        if (AcpJson.GetString(rawToolCall, "name") is { Length: > 0 } rawName &&
            !AcpToolCalls.MatchesCodeAltaToolName(rawName, expectedToolName, exposedTools) &&
            !(cachedToolCall?.Name is { Length: > 0 } cachedName && string.Equals(rawName.Trim(), cachedName.Trim(), StringComparison.Ordinal)))
        {
            return true;
        }

        if (AcpJson.GetString(rawToolCall, "title") is { Length: > 0 } rawTitle &&
            !AcpToolCalls.MatchesCodeAltaToolName(rawTitle, expectedToolName, exposedTools) &&
            !(cachedToolCall?.Title is { Length: > 0 } cachedTitle && string.Equals(rawTitle.Trim(), cachedTitle.Trim(), StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    // Validates that the raw (unmerged) permission request does not contradict the live matched MCP call via a
    // different tool name or title, non-MCP kind, file locations, malformed rawInput, or explicitly different arguments.
    private static bool PermissionRequestMatchesMcpCall(
        JsonElement rawToolCall,
        CachedToolCall? cachedToolCall,
        string matchedName,
        JsonElement mappedArguments,
        JsonElement matchedArguments,
        IReadOnlyDictionary<string, AgentToolDefinition> exposedTools)
    {
        if (rawToolCall.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (RawIdentityConflicts(rawToolCall, cachedToolCall, matchedName, exposedTools))
        {
            return false;
        }

        if (AcpJson.GetString(rawToolCall, "kind") is { } rawKind &&
            rawKind is not ("other" or "execute"))
        {
            return false;
        }

        if (AcpJson.TryGetArray(rawToolCall, "locations", out var rawLocations) && rawLocations.GetArrayLength() > 0)
        {
            return false;
        }

        if (rawToolCall.TryGetProperty("rawInput", out var rawInput) &&
            rawInput.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            // Explicit rawInput on the permission request must be a valid object matching the live MCP arguments.
            if (rawInput.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return JsonElement.DeepEquals(matchedArguments, mappedArguments);
        }

        // Minimal / ID-only permission request (or Junie omitting rawInput): allow empty cached arguments or exact match.
        return IsEmptyObject(mappedArguments) || JsonElement.DeepEquals(matchedArguments, mappedArguments);
    }

    private static bool IsEmptyObject(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        using var enumerator = element.EnumerateObject();
        return !enumerator.MoveNext();
    }

    private AgentPermissionRequest CreatePermissionRequest(Connection connection, JsonElement toolCall, string? kind, string interactionId, JsonElement parameters)
    {
        var title = AcpJson.GetString(toolCall, "title");
        AcpJson.TryGetObject(toolCall, "rawInput", out var input);
        var reason = Limit(title ?? $"{_options.AgentName} asks to use a tool.");
        switch (kind)
        {
            case "execute":
                return new AgentCommandPermissionRequest(
                    _providerId,
                    _sessionId,
                    DateTimeOffset.UtcNow,
                    RunId: null,
                    InteractionId: interactionId,
                    ApprovalId: null,
                    Command: AcpToolCalls.FindCommand(input) ?? title ?? string.Empty,
                    WorkingDirectory: AcpJson.GetString(input, "cwd") ?? connection.WorkingDirectory,
                    Actions: null,
                    Reason: reason,
                    Network: null,
                    ProposedExecPolicyAmendment: null,
                    ProposedNetworkPolicyAmendments: null);
            case "edit" or "delete" or "move":
                var path = AcpToolCalls.FirstPath(toolCall, input);
                return new AgentFileChangePermissionRequest(
                    _providerId,
                    _sessionId,
                    DateTimeOffset.UtcNow,
                    RunId: null,
                    InteractionId: interactionId,
                    GrantRoot: connection.WorkingDirectory,
                    Reason: path is null ? reason : Limit($"{title ?? _options.AgentName + " edits a file"} ({path})"));
            default:
                // Another kind of action (fetching a page, a tool of an MCP server of the agent): the user sees what
                // the agent says it is about to do, with the input it gives.
                return new AgentCommandPermissionRequest(
                    _providerId,
                    _sessionId,
                    DateTimeOffset.UtcNow,
                    RunId: null,
                    InteractionId: interactionId,
                    ApprovalId: null,
                    Command: title ?? kind ?? "tool",
                    WorkingDirectory: connection.WorkingDirectory,
                    Actions: null,
                    Reason: Limit(input.ValueKind == JsonValueKind.Object ? $"{reason}\n{input.GetRawText()}" : reason),
                    Network: null,
                    ProposedExecPolicyAmendment: null,
                    ProposedNetworkPolicyAmendments: null);
        }
    }

    private static string Limit(string text) => text.Length > PermissionReasonLimit ? text[..PermissionReasonLimit] : text;
}

/// <summary>Chooses among the options of a permission request of an agent.</summary>
internal static class AcpPermissionOptions
{
    /// <summary>Returns the option of the first kind the request offers, else its first option, or null when it offers none.</summary>
    public static string? Select(JsonElement parameters, string kind, string fallbackKind)
    {
        if (!AcpJson.TryGetArray(parameters, "options", out var options))
        {
            return null;
        }

        string? fallback = null;
        string? first = null;
        foreach (var option in options.EnumerateArray())
        {
            var id = AcpJson.GetString(option, "optionId");
            if (id is null)
            {
                continue;
            }

            first ??= id;
            var optionKind = AcpJson.GetString(option, "kind");
            if (string.Equals(optionKind, kind, StringComparison.Ordinal))
            {
                return id;
            }

            if (string.Equals(optionKind, fallbackKind, StringComparison.Ordinal))
            {
                fallback ??= id;
            }
        }

        // An agent whose options name no kind of this side: allowing takes its first option, refusing none.
        return fallback ?? (kind.StartsWith("allow", StringComparison.Ordinal) ? first : null);
    }

    /// <summary>
    /// Whether a permission mode answers a request of a kind of action without asking: reads always, edits in
    /// <c>acceptEdits</c>, everything in <c>bypassPermissions</c>.
    /// </summary>
    public static bool AllowsWithoutAsking(string? permissionMode, string? kind)
        => permissionMode switch
        {
            "bypassPermissions" => true,
            "acceptEdits" => kind is "read" or "search" or "think" or "edit" or "delete" or "move",
            _ => kind is "read" or "search" or "think",
        };
}
